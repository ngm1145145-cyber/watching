using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Watching.Common;
using MessageBox = System.Windows.MessageBox;

namespace Watching.Desktop;

/// <summary>
/// 一段录屏在列表里的样子（以及回放需要的派生数据：时长、真实帧率）。
/// </summary>
public sealed class SegmentItem
{
    public SegmentInfo Info { get; }

    /// <summary>服务端有没有同名 MP4 / MKV（有就显示「▶ 视频」按钮）。</summary>
    public bool mp4 => Info != null && Info.mp4;


    public SegmentItem(SegmentInfo info)
    {
        Info = info;

        Title = info.file.EndsWith(".mjpg", StringComparison.OrdinalIgnoreCase)
            ? info.file.Substring(0, info.file.Length - 5)
            : info.file;

        // 新格式：2026-11-06_21-00.mjpg（5 分钟一段）；老格式：2026-11-01_19.mjpg（每小时一段）
        if (DateTime.TryParseExact(Title, "yyyy-MM-dd_HH-mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var seg))
        {
            Title = seg.ToString("yyyy-MM-dd HH:mm");
        }
        else if (DateTime.TryParseExact(Title, "yyyy-MM-dd_HH", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var hour))
        {
            Title = hour.ToString("yyyy-MM-dd HH:00") + " – " + hour.AddHours(1).ToString("HH:00");
        }

        var start = ParseTime(info.start);
        var end = ParseTime(info.end);
        Duration = start.HasValue && end.HasValue && end.Value > start.Value
            ? end.Value - start.Value
            : TimeSpan.Zero;

        // 关键：索引里的 fps 固定写 5，但「画面没变就不写帧」，实际帧数远少于 5×时长。
        // 按真实时间轴回放 = 帧数 / 实际时长，这样一小时就是看一小时，不会 2 倍速。
        double real = Duration.TotalSeconds > 1 && info.frames > 1
            ? (info.frames - 1) / Duration.TotalSeconds
            : (info.fps > 0 ? info.fps : 5);
        PlaybackFps = Compat.Clamp(real, 1.0, 15.0);

        Meta = $"{info.frames} 帧 · {FormatSize(info.bytes)}" +
               (Duration.TotalSeconds > 1 ? " · " + FormatDuration(Duration) : "");

        TimeText = (start.HasValue ? "起始 " + start.Value.ToString("HH:mm:ss") : "起始时间未知") +
                   $" · 回放 {PlaybackFps:0.#} fps";
    }

    public string File => Info.file;
    public string Title { get; }
    public string Meta { get; }
    public string TimeText { get; }
    public int Frames => Info.frames;
    public long Bytes => Info.bytes;
    public double PlaybackFps { get; }
    public TimeSpan Duration { get; }

    public static DateTime? ParseTime(string iso)
    { using (Watching.Common.Trace.Enter("SegmentItem.ParseTime")) {
        if (string.IsNullOrEmpty(iso)) return null;
        if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var dto))
            return dto.LocalDateTime;
        if (DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
            return dt;
        return null;
    } }

    public static string FormatSize(long bytes)
    { using (Watching.Common.Trace.Enter("SegmentItem.FormatSize")) {
        if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024 / 1024).ToString("0.##") + " GB";
        if (bytes >= 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("0.#") + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("0") + " KB";
        return bytes + " B";
    } }

    public static string FormatDuration(TimeSpan d)
    { using (Watching.Common.Trace.Enter("SegmentItem.FormatDuration")) {
        if (d.TotalHours >= 1) return $"{(int)d.TotalHours} 小时 {d.Minutes} 分";
        if (d.TotalMinutes >= 1) return $"{d.Minutes} 分 {d.Seconds} 秒";
        return $"{d.Seconds} 秒";
    } }
}

/// <summary>
/// 「录屏」标签页：左侧服务端上的段列表，右侧逐帧回放。
/// 播放只拉单帧（/frame?i=N），不整段下载 —— 1.5GB 的录屏也能秒开、随便拖。
/// </summary>
public partial class RecordingsView : System.Windows.Controls.UserControl
{
    /// <summary>截图/保存帧的输出目录（#25）：优先「下载」，没有就退回「图片」。</summary>
    private static string ScreenshotFolder()
    {
        try
        {
            string downloads = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (System.IO.Directory.Exists(downloads)) return downloads;
        }
        catch { }

        return Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
    }
    private RecordingsClient _client;
    private string _configuredKey;

    private SegmentItem _current;
    private int _index;
    private bool _playing;
    private bool _settingSeek;
    private int _renderSeq;
    private byte[] _currentJpeg;
    private bool _loadedOnce;

    // 录屏音频：选中某段时把它的 .wav 拉下来，回放时跟着画面一起放
    private byte[] _audioPcm;
    private bool _soundOn = true;
    private AudioPlayer _audioPlayer;
    private CancellationTokenSource _audioCts;
    private Task _audioTask;
    private CancellationTokenSource _audioLoadCts;
    private List<SegmentItem> _items = new();

    private readonly DispatcherTimer _playTimer;
    private readonly DispatcherTimer _seekTimer;      // 拖进度条时防抖，别每动一像素发一次请求
    private readonly DispatcherTimer _autoRefresh;    // 录制中的段一直在变长，10 秒刷一次列表

    private readonly Dictionary<string, byte[]> _frameCache = new();
    private readonly Queue<string> _frameOrder = new();
    private const int FrameCacheLimit = 160;          // 一帧 ~100KB，最多留 16MB

    public RecordingsView()
    {
        InitializeComponent();

        Loaded += async (_, _) => { try { await LoadStorageAsync(); } catch { } };

        // #23 导出音轨：右键菜单（不占按钮位）
        var menu = new System.Windows.Controls.ContextMenu();
        var exportAudio = new System.Windows.Controls.MenuItem { Header = "导出这一段的声音到「下载」" };
        exportAudio.Click += async (_, _) => await ExportAudioAsync();
        menu.Items.Add(exportAudio);
        ContextMenu = menu;

        _playTimer = new DispatcherTimer(DispatcherPriority.Render);
        _playTimer.Tick += PlayTick;

        _seekTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
        _seekTimer.Tick += (_, _) =>
        {
            _seekTimer.Stop();
            if (_current != null) ShowFrame((int)Seek.Value);
        };

        _autoRefresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _autoRefresh.Tick += async (_, _) => { if (!_playing) await RefreshAsync(silent: true); };
        _autoRefresh.Start();

        // 切到别的标签页 / 窗口关闭时别让声音继续放
        Unloaded += (_, _) => Stop();
    }

    /// <summary>换了服务端/密码就重建 HTTP 客户端并清空当前状态。</summary>
    public void Configure(string host, int port, string password)
    { using (Watching.Common.Trace.Enter("SegmentItem.Configure")) {
        host = (host ?? "").Trim();
        if (host.Length == 0) host = "127.0.0.1";
        if (port <= 0) port = 8899;

        var key = host + "|" + port + "|" + (password ?? "");
        if (key == _configuredKey) return;

        Stop();
        try { _client?.Dispose(); } catch { }
        _client = new RecordingsClient(host, port, password);
        _configuredKey = key;
        _loadedOnce = false;

        _current = null;
        _currentJpeg = null;
        _frameCache.Clear();
        _frameOrder.Clear();
        _items.Clear();
        SegList.ItemsSource = null;
        FrameImage.Source = null;
        SetPlayerEnabled(false);
        CountText.Text = "加载中…";
        ShowPlaceholder("正在读取服务端的录屏列表…", busy: true);
    } }

    /// <summary>首次切到本页时才真的去拉列表（没连接/没打开过就别发请求）。</summary>
    public async void LoadIfNeeded()
    { using (Watching.Common.Trace.Enter("SegmentItem.LoadIfNeeded")) {
        if (_loadedOnce || _client == null) return;
        _loadedOnce = true;
        await RefreshAsync();
    } }

    // ---------------- 列表 ----------------

    private async void Refresh_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("SegmentItem.Refresh_Click")) { await RefreshAsync(); } }

    /// <summary>切换 MJPEG / MP4 分栏：重新读一次列表并按类型筛选（#7）。</summary>
    private async void RecKind_Changed(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SegmentItem.RecKind_Changed")) {
        // 初始化时 IsChecked=True 也会触发，此时还没 Loaded / 没有客户端，直接跳过
        if (!IsLoaded || _client == null) return;
        try { await RefreshAsync(); }
        catch (Exception ex) { Log.Error("[录屏] 切换分栏失败", ex); }
    } }

    private async Task RefreshAsync(bool silent = false)
    { using (Watching.Common.Trace.Enter("SegmentItem.RefreshAsync")) {
        if (_client == null) return;

        if (!silent)
        {
            RefreshButton.IsEnabled = false;
            if (_items.Count == 0) ShowPlaceholder("正在读取服务端的录屏列表…", busy: true);
        }

        try
        {
            var list = await _client.GetIndexAsync();

            // 已有选中项时保留它（录制中的那段会一直变长，刷新不该把播放打断）
            var keepFile = _current?.File;
            var items = new List<SegmentItem>();
            foreach (var info in list ?? new List<SegmentInfo>())
            {
                if (info == null || string.IsNullOrEmpty(info.file)) continue;
                items.Add(new SegmentItem(info));
            }

            // #7：MP4 栏只列「已经有 MP4 文件」的段（服务端 info.mp4）
            if (Mp4Tab != null && Mp4Tab.IsChecked == true)
            {
                var onlyMp4 = new List<SegmentItem>();
                foreach (var it in items) if (it.mp4) onlyMp4.Add(it);
                items = onlyMp4;
            }

            _items = items;
            SegList.ItemsSource = items;
            CountText.Text = items.Count == 0
                ? (Mp4Tab != null && Mp4Tab.IsChecked == true ? "还没有 MP4（勾选「同时录制 MP4」后录的段才有）" : "没有录屏")
                : items.Count + " 段";

            if (items.Count == 0)
            {
                ShowPlaceholder("服务端还没有录屏。\n在服务端设置窗口里勾选「自动录屏」即可开始录制。", busy: false);
                _current = null;
                SetPlayerEnabled(false);
                return;
            }

            if (keepFile != null)
            {
                var keep = items.FirstOrDefault(x => x.File == keepFile);
                if (keep != null) SegList.SelectedItem = keep;
            }

            // 第一次打开（或之前没选中）：直接选最新的一段，点开录屏页就能看到画面
            if (SegList.SelectedItem == null) SegList.SelectedIndex = 0;
            else if (_current == null) ShowPlaceholder("左侧选一段录屏", busy: false);
        }
        catch (UnauthorizedAccessException ex)
        {
            CountText.Text = "需要密码";
            ShowPlaceholder(ex.Message + "。\n请在顶部「密码」里填对，再切回本页。", busy: false);
        }
        catch (Exception ex)
        {
            CountText.Text = "读取失败";
            ShowPlaceholder("读取录屏列表失败：" + ex.Message +
                            "\n\n请确认服务端正在运行，且顶部 IP / 端口填对了。", busy: false);
            Log.Error("读取录屏列表失败", ex);
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            HideBusy();
        }
    } }

    private void SegList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    { using (Watching.Common.Trace.Enter("SegmentItem.SegList_SelectionChanged")) {
        if (SegList.SelectedItem is not SegmentItem item) return;

        // 列表刷新后对象会换新，但文件名没变就还是同一段：只更新引用，别把播放进度重置
        if (_current != null && _current.File == item.File)
        {
            _current = item;
            _settingSeek = true;
            Seek.Maximum = Math.Max(0, item.Frames - 1);
            if (_index > Seek.Maximum) _index = (int)Seek.Maximum;
            Seek.Value = _index;
            _settingSeek = false;
            SetPlayerEnabled(true);
            return;
        }

        Stop();
        _current = item;
        _currentJpeg = null;
        _index = 0;

        _settingSeek = true;
        Seek.Minimum = 0;
        Seek.Maximum = Math.Max(0, item.Frames - 1);
        Seek.Value = 0;
        _settingSeek = false;

        SetPlayerEnabled(true);
        _ = LoadAudioAsync(item);
        ShowFrame(0);
    } }

    /// <summary>刷新顶部「存储」一行：各文件夹占用 / 磁盘可用 / 还能录多少 / 推荐盘（#7/#12/#18）。</summary>
    private async Task LoadStorageAsync()
    { using (Watching.Common.Trace.Enter("SegmentItem.LoadStorageAsync")) {
        if (_client == null) { if (StorageText != null) StorageText.Text = ""; return; }

        var json = await _client.GetStorageJsonAsync().ConfigureAwait(true);
        if (StorageText == null) return;

        if (string.IsNullOrWhiteSpace(json)) { StorageText.Text = "存储信息不可用"; return; }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;

            var parts = new System.Collections.Generic.List<string>();

            if (root.TryGetProperty("folders", out var folders) && folders.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                int i = 0;
                foreach (var f in folders.EnumerateArray())
                {
                    string path = f.TryGetProperty("path", out var p) ? (p.GetString() ?? "") : "";
                    double usedGb = f.TryGetProperty("usedBytes", out var u) ? u.GetInt64() / 1024.0 / 1024 / 1024 : 0;
                    double capGb = f.TryGetProperty("capBytes", out var c) ? c.GetInt64() / 1024.0 / 1024 / 1024 : 0;
                    double freeGb = f.TryGetProperty("diskFreeBytes", out var fr) ? fr.GetInt64() / 1024.0 / 1024 / 1024 : 0;
                    double canGb = f.TryGetProperty("writableBytes", out var w) ? w.GetInt64() / 1024.0 / 1024 / 1024 : 0;

                    string label = (i == 0 ? "主 " : "备 " + i + " ") + System.IO.Path.GetFileName(path.TrimEnd('\\'));
                    if (string.IsNullOrWhiteSpace(label.Trim())) label = path;

                    parts.Add($"{label} {usedGb:0.0}/{capGb:0.0} GB（盘剩 {freeGb:0.0} GB，还能录 {canGb:0.0} GB）");
                    i++;
                }
            }

            if (root.TryGetProperty("drives", out var drives) && drives.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var d in drives.EnumerateArray())
                {
                    bool recommended = d.TryGetProperty("recommended", out var r) && r.GetBoolean();
                    if (!recommended) continue;
                    string name = d.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
                    double free = d.TryGetProperty("freeBytes", out var fr2) ? fr2.GetInt64() / 1024.0 / 1024 / 1024 : 0;
                    parts.Add($"推荐 {name}（{free:0.0} GB 空闲）");
                    break;
                }
            }

            StorageText.Text = parts.Count == 0 ? "还没有配置录屏文件夹" : string.Join("　·　", parts);
        }
        catch (Exception ex)
        {
            StorageText.Text = "存储信息解析失败：" + ex.Message;
        }
    } }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    { using (Watching.Common.Trace.Enter("SegmentItem.OnMouseMove")) {
        base.OnMouseMove(e);

        if (!_panning) return;

        var now = e.GetPosition(this);
        FramePan.X += now.X - _panStart.X;
        FramePan.Y += now.Y - _panStart.Y;
        _panStart = now;
    } }

    protected override void OnMouseLeftButtonUp(System.Windows.Input.MouseButtonEventArgs e)
    { using (Watching.Common.Trace.Enter("SegmentItem.OnMouseLeftButtonUp")) {
        base.OnMouseLeftButtonUp(e);

        if (!_panning) return;
        _panning = false;
        FrameImage.ReleaseMouseCapture();
    } }

    /// <summary>把这一段的麦克风音频（.wav）另存到「下载\Watching」（#23）。</summary>
    private async Task ExportAudioAsync()
    { using (Watching.Common.Trace.Enter("SegmentItem.ExportAudioAsync")) {
        if (_current == null || _client == null) return;

        try
        {
            var bytes = await _client.GetAudioAsync(_current.Info.file).ConfigureAwait(true);
            if (bytes == null || bytes.Length <= 44)
            {
                System.Windows.MessageBox.Show("这一段没有录到声音（服务端录音开关或麦克风没开）。", "Watching");
                return;
            }

            string folder = System.IO.Path.Combine(ScreenshotFolder(), "Watching");
            System.IO.Directory.CreateDirectory(folder);

            string name = System.IO.Path.GetFileNameWithoutExtension(_current.Info.file) + ".wav";
            string path = System.IO.Path.Combine(folder, name);
            System.IO.File.WriteAllBytes(path, bytes);

            System.Windows.MessageBox.Show("已保存：" + path, "Watching");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show("导出音频失败：" + ex.Message, "Watching");
        }
    } }

    // ---------------- 放大回放（#8） ----------------

    private System.Windows.Point _panStart;
    private bool _panning;

    private void Frame_MouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        double factor = e.Delta > 0 ? 1.15 : 1 / 1.15;
        double next = Math.Max(1.0, Math.Min(6.0, FrameZoom.ScaleX * factor));

        FrameZoom.ScaleX = next;
        FrameZoom.ScaleY = next;

        if (next <= 1.01)
        {
            FramePan.X = 0;
            FramePan.Y = 0;
        }

        e.Handled = true;
    }

    private void Frame_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            FrameZoom.ScaleX = 1;
            FrameZoom.ScaleY = 1;
            FramePan.X = 0;
            FramePan.Y = 0;
            return;
        }

        if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed && FrameZoom.ScaleX > 1.01)
        {
            _panning = true;
            _panStart = e.GetPosition(this);
            FrameImage.CaptureMouse();
        }
    }

    private void SetPlayerEnabled(bool on)
    { using (Watching.Common.Trace.Enter("SegmentItem.SetPlayerEnabled")) {
        PlayButton.IsEnabled = on && _current != null && _current.Frames > 1;
        Seek.IsEnabled = on && _current != null && _current.Frames > 1;
        SaveButton.IsEnabled = on;
        DeleteButton.IsEnabled = on;
        VideoButton.IsEnabled = on && _current != null && _current.mp4;
        VideoButton.Content = _current == null ? "▶ 视频"
            : _current.mp4 ? "▶ MP4" : "无 MP4";
    } }

    // ---------------- 打开 MP4 / MKV ----------------

    private async void Video_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SegmentItem.Video_Click")) {
        if (_current == null || _client == null) return;

        string ext = _current.mp4 ? "mp4" : null;
        if (ext == null) return;

        VideoButton.IsEnabled = false;
        string old = (string)VideoButton.Content;
        VideoButton.Content = "下载中…";

        try
        {
            var bytes = await _client.GetVideoAsync(_current.Info.file, ext).ConfigureAwait(true);
            if (bytes == null || bytes.Length == 0)
            {
                System.Windows.MessageBox.Show("服务端上这一段没有 " + ext.ToUpperInvariant() + " 文件。", "Watching",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
                return;
            }

            string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Watching");
            System.IO.Directory.CreateDirectory(folder);
            string path = System.IO.Path.Combine(folder,
                System.IO.Path.GetFileNameWithoutExtension(_current.Info.file) + "." + ext);
            System.IO.File.WriteAllBytes(path, bytes);

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show("打开视频失败：" + ex.Message, "Watching",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
        finally
        {
            VideoButton.Content = old;
            VideoButton.IsEnabled = _current != null && _current.mp4;
        }
    } }

    // ---------------- 播放 ----------------

    private void Play_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SegmentItem.Play_Click")) {
        if (_current == null) return;

        if (_playing)
        {
            Stop();
            return;
        }
        if (_current.Frames <= 1) return;

        _playing = true;
        PlayButton.Content = "⏸ 暂停";
        _playTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(40, 1000.0 / _current.PlaybackFps));
        _playTimer.Start();
        StartAudioFrom(_index);
    } }

    private void PlayTick(object sender, EventArgs e)
    {
        if (!_playing || _current == null) return;

        int next = _index + 1;
        if (next >= _current.Frames) next = 0;      // 循环，方便盯着某一段看
        ShowFrame(next);
    }

    private void Stop()
    { using (Watching.Common.Trace.Enter("SegmentItem.Stop")) {
        _playing = false;
        _playTimer.Stop();
        if (PlayButton != null) PlayButton.Content = "▶ 播放";
        StopAudio();
    } }

    private void ShowFrame(int index)
    {
        if (_current == null) return;

        int max = Math.Max(0, _current.Frames - 1);
        if (index < 0) index = 0;
        if (index > max) index = max;
        _index = index;

        _settingSeek = true;
        Seek.Value = index;
        _settingSeek = false;

        var position = _current.PlaybackFps > 0
            ? TimeSpan.FromSeconds(index / _current.PlaybackFps)
            : TimeSpan.Zero;
        PosText.Text = $"{index + 1} / {_current.Frames} · {position:mm\\:ss}";

        var file = _current.File;
        var cached = TryGetCached(file, index);
        if (cached != null)
        {
            Render(cached);
            Prefetch(file, index + 1, 6);
            return;
        }

        int seq = ++_renderSeq;
        _ = LoadAndShow(file, index, seq);
    }

    private async Task LoadAndShow(string file, int index, int seq)
    { using (Watching.Common.Trace.Enter("SegmentItem.LoadAndShow")) {
        try
        {
            var bytes = await _client.GetFrameAsync(file, index);
            if (bytes == null || seq != _renderSeq) return;
            if (_current == null || _current.File != file) return;

            PutCached(file, index, bytes);
            Render(bytes);
            Prefetch(file, index + 1, 6);
        }
        catch (Exception ex)
        {
            Log.Error("取录屏帧失败", ex);
        }
    } }

    private void Render(byte[] jpeg)
    { using (Watching.Common.Trace.Enter("SegmentItem.Render")) {
        try
        {
            var bmp = Decode(jpeg);
            if (bmp == null) return;
            _currentJpeg = jpeg;
            FrameImage.Source = bmp;
            Placeholder.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            Log.Error("解码录屏帧失败", ex);
        }
    } }

    private static BitmapSource Decode(byte[] jpeg)
    { using (Watching.Common.Trace.Enter("SegmentItem.Decode")) {
        using var ms = new MemoryStream(jpeg);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    } }

    /// <summary>顺手把后面几帧也取回来，播放时不会每帧都等一次网络。</summary>
    private void Prefetch(string file, int start, int count)
    { using (Watching.Common.Trace.Enter("SegmentItem.Prefetch")) {
        if (_client == null || _current == null) return;
        int frames = _current.Frames;
        int end = Math.Min(start + count, frames);

        for (int i = start; i < end; i++)
        {
            if (HasCached(file, i)) continue;
            int index = i;
            _ = Task.Run(async () =>
            {
                try
                {
                    var bytes = await _client.GetFrameAsync(file, index);
                    if (bytes != null) PutCached(file, index, bytes);
                }
                catch { /* 预取失败无所谓，显示那一帧时会重试 */ }
            });
        }
    } }

    private string CacheKey(string file, int index) { using (Watching.Common.Trace.Enter("SegmentItem.CacheKey")) { return file + "#" + index; } }

    private bool HasCached(string file, int index)
    { using (Watching.Common.Trace.Enter("SegmentItem.HasCached")) {
        lock (_frameCache) return _frameCache.ContainsKey(CacheKey(file, index));
    } }

    private byte[] TryGetCached(string file, int index)
    { using (Watching.Common.Trace.Enter("SegmentItem.TryGetCached")) {
        lock (_frameCache)
        {
            return _frameCache.TryGetValue(CacheKey(file, index), out var bytes) ? bytes : null;
        }
    } }

    private void PutCached(string file, int index, byte[] bytes)
    { using (Watching.Common.Trace.Enter("SegmentItem.PutCached")) {
        var key = CacheKey(file, index);
        lock (_frameCache)
        {
            if (_frameCache.ContainsKey(key)) return;
            _frameCache[key] = bytes;
            _frameOrder.Enqueue(key);
            while (_frameOrder.Count > FrameCacheLimit)
            {
                var old = _frameOrder.Dequeue();
                _frameCache.Remove(old);
            }
        }
    } }

    private void Seek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    { using (Watching.Common.Trace.Enter("SegmentItem.Seek_ValueChanged")) {
        if (_settingSeek || _current == null) return;

        // 用户自己拖的：先暂停，再防抖取帧
        Stop();
        _seekTimer.Stop();
        _seekTimer.Start();
    } }

    private void Seek_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e) { using (Watching.Common.Trace.Enter("SegmentItem.Seek_DragStarted")) { Stop(); } }

    // ---------------- 录屏音频（麦克风）----------------

    /// <summary>选中某段时把它的 .wav 拉下来并解码成 PCM16；没有音频就禁用「声音」按钮。</summary>
    private async Task LoadAudioAsync(SegmentItem item)
    { using (Watching.Common.Trace.Enter("SegmentItem.LoadAudioAsync")) {
        try { _audioLoadCts?.Cancel(); } catch { }
        _audioLoadCts = new CancellationTokenSource();
        var token = _audioLoadCts.Token;

        _audioPcm = null;
        if (AudioButton != null)
        {
            AudioButton.Content = "🔇 无声音";
            AudioButton.IsEnabled = false;
        }

        if (_client == null) return;

        try
        {
            var wav = await _client.GetAudioAsync(item.File, token);
            if (token.IsCancellationRequested || _current != item) return;

            if (wav == null || wav.Length <= 44)
            {
                return;      // 这一段没录声音
            }

            _audioPcm = AudioCodec.Decode(wav, 44, wav.Length - 44);
            if (AudioButton != null)
            {
                AudioButton.IsEnabled = _audioPcm.Length > 0;
                AudioButton.Content = _soundOn ? "🔊 声音:开" : "🔇 声音:关";
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error("读取录屏音频失败", ex);
        }
    } }

    private void Audio_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SegmentItem.Audio_Click")) {
        _soundOn = !_soundOn;
        AudioButton.Content = _audioPcm == null || _audioPcm.Length == 0
            ? "🔇 无声音"
            : (_soundOn ? "🔊 声音:开" : "🔇 声音:关");

        if (!_soundOn) StopAudio();
        else if (_playing) StartAudioFrom(_index);
    } }

    /// <summary>从第 frameIndex 帧对应的时刻开始放这一段的声音。</summary>
    private void StartAudioFrom(int frameIndex)
    { using (Watching.Common.Trace.Enter("SegmentItem.StartAudioFrom")) {
        StopAudio();
        if (!_soundOn || _audioPcm == null || _audioPcm.Length == 0 || _current == null) return;

        double fps = _current.PlaybackFps <= 0 ? 5 : _current.PlaybackFps;
        long offset = (long)(frameIndex / fps * AudioCodec.SampleRate) * 2;   // PCM16：每采样 2 字节
        offset -= offset % 2;
        if (offset < 0 || offset >= _audioPcm.Length) return;

        try
        {
            _audioPlayer = new AudioPlayer(-1);      // -1 = 系统默认播放设备
        }
        catch (Exception ex)
        {
            Log.Error("打开播放设备失败", ex);
            if (AudioButton != null) AudioButton.Content = "🔇 播放设备打不开";
            return;
        }

        var cts = new CancellationTokenSource();
        _audioCts = cts;
        var pcm = _audioPcm;
        var player = _audioPlayer;
        long position = offset;

        _audioTask = Task.Run(() =>
        {
            try
            {
                const int chunk = 3200;              // 100ms 一块，和播放器的缓冲对齐
                while (!cts.IsCancellationRequested && position < pcm.Length)
                {
                    int count = (int)Math.Min(chunk, pcm.Length - position);
                    player.Write(pcm, (int)position, count);
                    position += count;
                }
            }
            catch { }
        });
    } }

    private void StopAudio()
    { using (Watching.Common.Trace.Enter("SegmentItem.StopAudio")) {
        var cts = _audioCts;
        _audioCts = null;
        try { cts?.Cancel(); } catch { }
        try { _audioTask?.Wait(200); } catch { }
        _audioTask = null;
        try { _audioPlayer?.Dispose(); } catch { }
        _audioPlayer = null;
        try { cts?.Dispose(); } catch { }
    } }
    // ---------------- 删除 / 保存 ----------------

    private async void Delete_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SegmentItem.Delete_Click")) {
        if (_current == null || _client == null) return;

        var result = MessageBox.Show(Window.GetWindow(this),
            "删除服务端上的这一段录屏？\n\n" + _current.File + "\n" + _current.Meta + "\n\n删除后无法恢复。",
            "Watching · 删除录屏", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (result != MessageBoxResult.OK) return;

        Stop();
        DeleteButton.IsEnabled = false;
        try
        {
            var ok = await _client.DeleteAsync(_current.File);
            if (!ok)
            {
                MessageBox.Show(Window.GetWindow(this), "删除失败：服务端没有删除这个文件（可能已被清理）。",
                    "Watching", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            _current = null;
            _currentJpeg = null;
            FrameImage.Source = null;
            SetPlayerEnabled(false);
            ShowPlaceholder("已删除。", busy: false);
        }
        catch (Exception ex)
        {
            Log.Error("删除录屏失败", ex);
            MessageBox.Show(Window.GetWindow(this), "删除失败：" + ex.Message,
                "Watching", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            DeleteButton.IsEnabled = true;
            await RefreshAsync(silent: true);
        }
    } }

    private void Save_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SegmentItem.Save_Click")) {
        if (_currentJpeg == null) return;
        try
        {
            var dir = Path.Combine(
                ScreenshotFolder(), "Watching");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"watching-rec-{DateTime.Now:yyyyMMdd-HHmmss}.png");

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Decode(_currentJpeg)));
            using (var fs = File.Create(file)) encoder.Save(fs);

            PosText.Text = "已保存到 图片\\Watching";
        }
        catch (Exception ex)
        {
            Log.Error("保存录屏帧失败", ex);
            MessageBox.Show(Window.GetWindow(this), "保存失败：" + ex.Message,
                "Watching", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    } }

    // ---------------- 小工具 ----------------

    private void ShowPlaceholder(string text, bool busy)
    { using (Watching.Common.Trace.Enter("SegmentItem.ShowPlaceholder")) {
        HintText.Text = text;
        Busy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (FrameImage.Source == null) Placeholder.Visibility = Visibility.Visible;
    } }

    private void HideBusy() { using (Watching.Common.Trace.Enter("SegmentItem.HideBusy")) { Busy.Visibility = Visibility.Collapsed; } }
}

// TracePatch:done
