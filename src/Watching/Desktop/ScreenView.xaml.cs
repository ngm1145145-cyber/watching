using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageSource = System.Windows.Media.ImageSource;
using System.Windows.Threading;
using Watching.Common;
using UserControl = System.Windows.Controls.UserControl;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using MouseWheelEventArgs = System.Windows.Input.MouseWheelEventArgs;
using Point = System.Windows.Point;
using Key = System.Windows.Input.Key;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using ModifierKeys = System.Windows.Input.ModifierKeys;
using Keyboard = System.Windows.Input.Keyboard;
using Cursors = System.Windows.Input.Cursors;

namespace Watching.Desktop;

/// <summary>
/// 画面显示控件：负责显示最新帧、缩放/拖动、全屏切换、远程输入、统计信息。
/// 主窗口和全屏窗口共用它。
/// </summary>
public partial class ScreenView : UserControl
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
    private FrameClient _client;
    private System.Windows.Media.Imaging.BitmapSource _image;
    private DispatcherTimer _hudTimer;
    private DispatcherTimer _statTimer;
    private Point _dragStart;
    private Point _offsetStart;
    private bool _dragging;
    private bool _hudVisible = true;

    public bool AllowRemoteInput { get; set; }
    public bool IsFullscreenHosted { get; set; }

    public event Action FullscreenToggleRequested;

    /// <summary>用户点了 HUD 上的「声音」：由主窗口打开声音窗口（需要连接地址）。</summary>
    public event Action AudioRequested;

    /// <summary>用户点了 HUD 上的「命令」：由主窗口打开远程命令窗口。</summary>
    public event Action CommandRequested;
    public event Action ExitRequested;

    public ScreenView()
    {
        InitializeComponent();

        _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _hudTimer.Tick += (_, _) => { _hudTimer.Stop(); SetHud(!IsFullscreenHosted || ShowHudWhenFullscreen); };

        _statTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _statTimer.Tick += (_, _) => UpdateStatusPill();
        _statTimer.Start();

        MouseMove += OnImageMouseMove;
        MouseLeftButtonDown += OnImageMouseDown;
        MouseLeftButtonUp += OnImageMouseUp;
        MouseRightButtonDown += OnImageMouseRightDown;
        MouseRightButtonUp += OnImageMouseRightUp;
        MouseWheel += OnImageWheel;
        MouseMove += (_, _) => ShowHud();
        SizeChanged += (_, _) => UpdateLayoutMode();

        // #25 本地录屏的收尾时机：
        //  * 宿主窗口关了（关窗口 / 全屏窗口退出）→ 只收尾文件，退出途中不再起 MP4 转换；
        //  * 整个程序退出 → 兜底再收一次（两个都调也不会重复收尾，Stop() 是幂等的）。
        //  注意：**不要**在 Unloaded 里停 —— 进出全屏时这个控件会被搬到另一个窗口，
        //  Unloaded/Loaded 会各触发一次，那样一按 F11 就把录制掐了。
        Loaded += (_, _) => HookHostWindow();
        Dispatcher.ShutdownStarted += (_, _) => StopLocalRecording(convertMp4: false);
    }

    public bool ShowHudWhenFullscreen { get; set; } = true;

    public System.Windows.Media.Imaging.BitmapSource CurrentImage => _image;

    public void Attach(FrameClient client)
    { using (Watching.Common.Trace.Enter("ScreenView.Attach")) {
        // 换了一路连接（重连 / 换服务端）：先把正在录的那一场收尾，
        // 否则两个服务端的画面会写进同一个 .mjpg，文件里帧尺寸都不一样。
        if (_recorder != null && _recorder.IsRecording) StopLocalRecording(convertMp4: true);

        if (_client != null && !ReferenceEquals(_client, client))
        {
            _client.FrameReceived -= OnFrame;
            _client.StatsUpdated -= OnStats;
            _client.MessageReceived -= OnMessage;
            _client.StateChanged -= OnClientStateChanged;
        }

        _client = client;
        if (_client == null) return;

        _client.FrameReceived += OnFrame;
        _client.StatsUpdated += OnStats;
        _client.MessageReceived += OnMessage;
        _client.StateChanged += OnClientStateChanged;
    } }

    // ---------------- 渲染 ----------------

    private void OnFrame(object sender, FrameEventArgs e)
    {
        _image = e.Image;
        ScreenImage.Source = _image;
        UpdateLayoutMode();

        FeedRecorder(e);
    }

    /// <summary>
    /// #25 把这一帧交给本地录制器（两条通道，都不做 IO、都不阻塞）：
    ///
    ///  * **服务端发的是整帧**：原始 JPEG 直接入队，零成本、零画质损失；
    ///  * **服务端发的是增量分块**：分块是碎片不能直接写盘，但此刻 <paramref name="e"/>.Image
    ///    已经是合成好的完整画面 —— 在 UI 线程抄一份像素交给录制器，由它在后台编码成完整 JPEG。
    ///    没有这条通道，服务端默认开增量时整帧每 150 帧才来一张（≈7.5 秒），录出来就是幻灯片。
    ///
    /// 抄像素约 1~3ms（1600×900），并且录制器自己限了补帧帧率、最多 2 张在编，
    /// 服务端整帧够密时这条通道一次都不会触发。
    /// </summary>
    private void FeedRecorder(FrameEventArgs e)
    { using (Watching.Common.Trace.Enter("ScreenView.FeedRecorder")) {
        var recorder = _recorder;
        if (recorder == null || !recorder.IsRecording) return;

        if (!e.IsDelta)
        {
            if (e.JpegData != null && e.JpegLength > 0)
                recorder.Submit(e.JpegData, e.JpegOffset, e.JpegLength);
            return;
        }

        if (e.Image == null) return;

        var frame = recorder.TryBeginPixels(e.Image.PixelWidth, e.Image.PixelHeight, e.Image.Format);
        if (frame == null) return;   // 节流中 / 上一张还在编 / 刚写过帧：这一帧不用补

        try
        {
            e.Image.CopyPixels(frame.Buffer, frame.Stride, 0);
        }
        catch (Exception ex)
        {
            Log.Write("[本地录屏] 取画面像素失败（这一帧不补）：" + ex.Message);
            recorder.ReleasePixels(frame);
            return;
        }

        recorder.SubmitPixels(frame);
    } }
    private void OnStats(object sender, ClientStats stats)
    { using (Watching.Common.Trace.Enter("ScreenView.OnStats")) {
        _lastStats = stats;
        UpdateStatusPill();
    } }

    private ClientStats _lastStats;

    private void OnMessage(object sender, ServerMessage msg)
    { using (Watching.Common.Trace.Enter("ScreenView.OnMessage")) {
        if (msg.Type == "error" && !string.IsNullOrEmpty(msg.Message))
        {
            ErrorPill.Text = msg.Message;
            ErrorPill.Visibility = Visibility.Visible;
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            t.Tick += (_, _) => { t.Stop(); ErrorPill.Visibility = Visibility.Collapsed; };
            t.Start();
        }
    } }

    private void UpdateStatusPill()
    { using (Watching.Common.Trace.Enter("ScreenView.UpdateStatusPill")) {
        var s = _lastStats;
        if (s == null)
        {
            StatusPill.Text = "等待画面…";
            UpdateRecPill();
            return;
        }
        string res = s.Width > 0 ? $" · {s.Width}×{s.Height}" : "";
        string tip = FitToggle.IsChecked == true ? "适应窗口" : $"{(int)(ZoomSlider.Value * 100)}%";
        string delta = s.DeltaRatio > 0.01 ? $" · 增量 {s.DeltaRatio:P0}" : "";
        StatusPill.Text = $"{s.Fps:F0} fps · {s.Kbps:F0} KB/s{res}{delta} · {tip}";
        StatusPill.Visibility = Visibility.Visible;

        if (IsFullscreenHosted)
        {
            MirrorStatus.Text = StatusPill.Text;
        }

        UpdateRecPill();    // #25：录制中的话，把「已录 xx MB · 时长」也刷一下
    } }

    private void UpdateLayoutMode()
    { using (Watching.Common.Trace.Enter("ScreenView.UpdateLayoutMode")) {
        bool fit = FitToggle.IsChecked == true;
        if (fit)
        {
            ScreenImage.Stretch = Stretch.Uniform;
            ScreenImage.Width = double.NaN;
            ScreenImage.Height = double.NaN;
            ScreenImage.RenderTransform = null;
            ZoomSlider.IsEnabled = false;
        }
        else
        {
            ScreenImage.Stretch = Stretch.Fill;
            ScreenImage.Width = _image?.PixelWidth ?? 0;
            ScreenImage.Height = _image?.PixelHeight ?? 0;
            ScreenImage.RenderTransform = new ScaleTransform(ZoomSlider.Value, ZoomSlider.Value);
            ScreenImage.RenderTransformOrigin = new Point(0.5, 0.5);
            ZoomSlider.IsEnabled = true;
        }
    } }

    // ---------------- HUD ----------------

    private void ShowHud()
    { using (Watching.Common.Trace.Enter("ScreenView.ShowHud")) {
        SetHud(true);
        if (IsFullscreenHosted && ShowHudWhenFullscreen)
        {
            _hudTimer.Stop();
            _hudTimer.Start();
        }
    } }

    private void SetHud(bool visible)
    { using (Watching.Common.Trace.Enter("ScreenView.SetHud")) {
        _hudVisible = visible;
        Hud.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        Cursor = visible ? Cursors.Arrow : Cursors.None;
    } }

    private void Hud_MouseEnter(object sender, MouseEventArgs e) { using (Watching.Common.Trace.Enter("ScreenView.Hud_MouseEnter")) { SetHud(true); } }

    private void Fit_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("ScreenView.Fit_Click")) {
        FitToggle.IsChecked = true;
        ZoomSlider.Value = 1.0;
        UpdateLayoutMode();
    } }

    private void Zoom_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    { using (Watching.Common.Trace.Enter("ScreenView.Zoom_Changed")) {
        if (!IsLoaded) return;
        if (FitToggle.IsChecked == true && e.NewValue != 1.0)
            FitToggle.IsChecked = false;
        UpdateLayoutMode();
        UpdateStatusPill();
    } }

    private void Fit_Changed(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("ScreenView.Fit_Changed")) {
        if (!IsLoaded) return;
        UpdateLayoutMode();
        UpdateStatusPill();
    } }

    private int _qualityLevel = 1;

    private void Quality_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("ScreenView.Quality_Click")) {
        if (_client == null) return;
        _qualityLevel = (_qualityLevel + 1) % 3;
        switch (_qualityLevel)
        {
            case 0: _client.SetQuality(60, 20, 1600); QualityButton.Content = "画质:流畅"; break;
            case 1: _client.SetQuality(80, 30, 2560); QualityButton.Content = "画质:中"; break;
            default: _client.SetQuality(92, 60, 0); QualityButton.Content = "画质:高清"; break;
        }
    } }

    private void Sound_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("ScreenView.Sound_Click")) { AudioRequested?.Invoke(); } }

    private void Command_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("ScreenView.Command_Click")) { CommandRequested?.Invoke(); } }

    // ---------------- #16 任务管理器 / 窗口管理器 ----------------

    /// <summary>已打开的远程工具窗口（同一个服务端就复用，换了服务端就重开）。</summary>
    private TaskManagerWindow _taskWindow;

    private WindowManagerWindow _windowWindow;

    /// <summary>这两个窗口当前连的是哪个服务端（host|port），换连接要重开。</summary>
    private string _toolsKey;

    private void Tasks_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("ScreenView.Tasks_Click")) { OpenToolsWindow(tasks: true); } }

    private void Windows_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("ScreenView.Windows_Click")) { OpenToolsWindow(tasks: false); } }

    /// <summary>
    /// HUD 上的「📋 任务 / 🗔 窗口」：用当前连接的地址和密码另开一个窗口
    /// （数据走 /api/tasks、/api/windows，服务端第一次会弹窗确认授权）。
    /// </summary>
    private void OpenToolsWindow(bool tasks)
    { using (Watching.Common.Trace.Enter("ScreenView.OpenToolsWindow")) {
        string what = tasks ? "任务管理器" : "窗口管理器";

        if (_client == null || string.IsNullOrEmpty(_client.Host))
        {
            ShowTransientMessage("请先连接到服务端，再打开" + what + "。");
            return;
        }

        string host = _client.Host;
        int port = _client.Port > 0 ? _client.Port : 8899;
        string key = host + "|" + port;

        // 换了服务端：把还在看的旧窗口关掉（它们连的是上一台机器）
        if (!string.Equals(key, _toolsKey, StringComparison.OrdinalIgnoreCase))
        {
            CloseToolsWindows();
            _toolsKey = key;
        }

        try
        {
            if (tasks)
            {
                if (_taskWindow != null)
                {
                    _taskWindow.Activate();
                    return;
                }

                var source = new RemoteToolsClient(host, port, _client.Password) { ClientName = DisplayNameForServer() };
                var window = new TaskManagerWindow(source, host + ":" + port);
                window.Closed += (_, _) => _taskWindow = null;
                _taskWindow = window;
                ShowToolsWindow(window);
            }
            else
            {
                if (_windowWindow != null)
                {
                    _windowWindow.Activate();
                    return;
                }

                var source = new RemoteToolsClient(host, port, _client.Password) { ClientName = DisplayNameForServer() };
                var window = new WindowManagerWindow(source, host + ":" + port);
                window.Closed += (_, _) => _windowWindow = null;
                _windowWindow = window;
                ShowToolsWindow(window);
            }
        }
        catch (Exception ex)
        {
            Log.Error("打开" + what + "失败", ex);
            ShowTransientMessage("打开" + what + "失败：" + ex.Message);
        }
    } }

    private string DisplayNameForServer()
    { using (Watching.Common.Trace.Enter("ScreenView.DisplayNameForServer")) {
        try
        {
            return _client != null && !string.IsNullOrEmpty(_client.DisplayName)
                ? _client.DisplayName
                : Environment.MachineName;
        }
        catch { return Environment.MachineName; }
    } }

    /// <summary>
    /// 显示工具窗口。全屏时宿主窗口是 Topmost 的，普通窗口会被压在下面，
    /// 所以只有在「宿主自己是 Topmost」时才设 Owner（Owner 天然盖在宿主上面）；
    /// 平时不设 Owner，关掉主窗口也不会顺手把它们关掉。
    /// </summary>
    private void ShowToolsWindow(Window window)
    { using (Watching.Common.Trace.Enter("ScreenView.ShowToolsWindow")) {
        try
        {
            var owner = Window.GetWindow(this);
            if (owner != null && owner.IsVisible && owner.Topmost && !ReferenceEquals(owner, window))
            {
                try { window.Owner = owner; } catch { }
            }
        }
        catch { }

        window.Show();
        window.Activate();
    } }

    private void CloseToolsWindows()
    { using (Watching.Common.Trace.Enter("ScreenView.CloseToolsWindows")) {
        try { _taskWindow?.Close(); } catch { }
        try { _windowWindow?.Close(); } catch { }
        _taskWindow = null;
        _windowWindow = null;
    } }

    /// <summary>用画面区顶部那行红字提示一句（不弹模态框，不挡远程操作），默认 4 秒后自动消失。</summary>
    private void ShowTransientMessage(string text, double seconds = 4)
    { using (Watching.Common.Trace.Enter("ScreenView.ShowTransientMessage")) {
        try
        {
            ErrorPill.Text = text;
            ErrorPill.Visibility = Visibility.Visible;

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(1, seconds)) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try { ErrorPill.Visibility = Visibility.Collapsed; } catch { }
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            Log.Write("显示提示失败（忽略）：" + ex.Message);
        }
    } }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("ScreenView.Fullscreen_Click")) { FullscreenToggleRequested?.Invoke(); } }

    private void Exit_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("ScreenView.Exit_Click")) { ExitRequested?.Invoke(); } }

    private void Snapshot_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_image == null) return;
            var dir = System.IO.Path.Combine(
                ScreenshotFolder(), "Watching");
            System.IO.Directory.CreateDirectory(dir);
            var file = System.IO.Path.Combine(dir, $"watching-{DateTime.Now:yyyyMMdd-HHmmss}.png");

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(_image));
            using var fs = System.IO.File.Create(file);
            encoder.Save(fs);

            ErrorPill.Text = "已保存到 " + file;
            ErrorPill.Visibility = Visibility.Visible;
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            t.Tick += (_, _) => { t.Stop(); ErrorPill.Visibility = Visibility.Collapsed; };
            t.Start();
        }
        catch (Exception ex)
        {
            Log.Error("保存截图失败", ex);
        }
    }

    // ---------------- #25 本地录屏（纯客户端，文件落在 下载\Watching） ----------------
    //
    // 数据流（两条通道，都在 FrameReceived 里分流，绝不阻塞 UI）：
    //   1. 服务端发整帧 → LocalRecorder.Submit(原始 JPEG)         → 零成本直写
    //   2. 服务端发增量分块 → 合成好的整张画面 CopyPixels 一份像素 → 后台编码成 JPEG 再写
    //     （服务端默认开增量时整帧很稀疏，只写整帧录出来就是幻灯片，所以必须补帧）
    //   → 后台写盘线程按 MJPEG 顺序拼接 → 下载\Watching\<yyyy-MM-dd_HH-mm-ss>.mjpg
    //
    // 分块碎片永远不落盘（写进去整个 .mjpg 就播不出来了）。
    // 分段：每段 10 分钟或 500MB 切新段；容量：目录里本功能的 .mjpg/.mp4 超 2GB 删最旧的段。
    // 有 ffmpeg.exe 时，停止后由后台线程把 .mjpg 转成同名 .mp4（保留 .mjpg）。

    /// <summary>本地录制器（第一次用到时才建）。</summary>
    private LocalRecorder _recorder;

    /// <summary>最近一次录好的文件（「打开录屏文件夹」用它定位）。</summary>
    private string _lastRecordingFile;

    /// <summary>当前挂着的宿主窗口（进出全屏会换人，见 <see cref="HookHostWindow"/>）。</summary>
    private Window _hostWindow;

    private LocalRecorder Recorder => _recorder ??= new LocalRecorder();

    private void Record_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("ScreenView.Record_Click")) {
        if (Recorder.IsRecording) StopLocalRecording(convertMp4: true);
        else StartLocalRecording();
    } }

    private void StartLocalRecording()
    { using (Watching.Common.Trace.Enter("ScreenView.StartLocalRecording")) {
        if (_client == null)
        {
            ShowTransientMessage("请先连接到服务端，再开始录屏。");
            return;
        }

        try
        {
            Recorder.Start();
            UpdateRecordingUi();
            ShowTransientMessage("开始录屏：存到 下载\\Watching（服务端只发增量分块时，客户端本地补成整帧，CPU 会略升）。", 5);
        }
        catch (Exception ex)
        {
            Log.Error("开始本地录屏失败", ex);
            ShowTransientMessage("开始录屏失败：" + ex.Message, 6);
        }
    } }

    /// <summary>
    /// 停止录制并收尾（把队列里剩下的几帧写完、关闭文件），然后提示保存位置。
    /// <paramref name="convertMp4"/>：停止后在后台转 MP4；关窗口/退出程序的收尾路径传 false
    /// （只保证 .mjpg 干净落盘，不在这时候起外部进程）。
    /// </summary>
    private void StopLocalRecording(bool convertMp4)
    { using (Watching.Common.Trace.Enter("ScreenView.StopLocalRecording")) {
        if (_recorder == null || !_recorder.IsRecording) return;

        RecordingResult result = null;
        try { result = _recorder.Stop(); }
        catch (Exception ex) { Log.Error("停止本地录屏失败", ex); }

        UpdateRecordingUi();

        if (result == null || string.IsNullOrEmpty(result.LastFile))
        {
            // 一整帧都没写成：不建空文件，也不弹框，只提示一句（细节写日志）。
            Log.Write("[本地录屏] 这场录制没有写出任何帧，未生成文件" +
                      $"（收到 {_recorder?.Frames ?? 0} 帧、跳过非整帧 {_recorder?.SkippedFrames ?? 0}）");
            ShowTransientMessage("已停止录制：这段时间没收到画面，没生成文件。", 6);
            return;
        }

        _lastRecordingFile = result.LastFile;
        try { OpenFolderButton.Visibility = Visibility.Visible; } catch { }

        ShowTransientMessage(
            "已保存到 下载\\Watching\\" + System.IO.Path.GetFileName(result.LastFile) +
            "（" + LocalRecorder.FormatMb(result.Bytes) + " MB · " + result.Frames + " 帧 · " +
            LocalRecorder.FormatClock(result.Elapsed) + "）", 8);

        if (convertMp4)
            LocalRecorder.ConvertToMp4InBackground(result.Files, result.Fps, OnMp4Converted);
    } }

    /// <summary>ffmpeg 转 MP4 的回调（后台线程）：没 ffmpeg 时是 null，静默什么都不提示。</summary>
    private void OnMp4Converted(string summary)
    { using (Watching.Common.Trace.Enter("ScreenView.OnMp4Converted")) {
        if (string.IsNullOrEmpty(summary)) return;
        try { Dispatcher.BeginInvoke(new Action(() => ShowTransientMessage(summary, 6))); }
        catch { }
    } }

    /// <summary>「打开录屏文件夹」：在资源管理器里选中刚录好的那个文件。</summary>
    private void OpenRecordingFolder_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("ScreenView.OpenRecordingFolder_Click")) {
        try
        {
            string file = _lastRecordingFile;
            if (!string.IsNullOrEmpty(file) && System.IO.File.Exists(file))
            {
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + file + "\"");
                return;
            }

            // 文件被删/改名了：退一步直接把目录打开
            string folder = Recorder.Folder;
            System.IO.Directory.CreateDirectory(folder);
            System.Diagnostics.Process.Start("explorer.exe", "\"" + folder + "\"");
        }
        catch (Exception ex)
        {
            Log.Error("打开录屏文件夹失败", ex);
            ShowTransientMessage("打开文件夹失败：" + ex.Message);
        }
    } }

    /// <summary>录屏按钮的文字/高亮，跟着录制状态走（录制中 = 红底白字的「⏹ 停止」）。</summary>
    private void UpdateRecordingUi()
    { using (Watching.Common.Trace.Enter("ScreenView.UpdateRecordingUi")) {
        try
        {
            bool recording = _recorder != null && _recorder.IsRecording;

            RecordButton.Content = recording ? "⏹ 停止" : "⏺ 录屏";
            if (recording)
            {
                // 用主题里的 Danger（红）；万一资源没合并进来也能退化成一个本地红刷子
                var red = TryFindResource("Danger") as System.Windows.Media.Brush;
                if (red == null)
                    red = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44));

                RecordButton.Background = red;
                RecordButton.Foreground = System.Windows.Media.Brushes.White;
            }
            else
            {
                // 还原成 FlatButton 样式里定义的默认外观
                RecordButton.ClearValue(System.Windows.Controls.Control.BackgroundProperty);
                RecordButton.ClearValue(System.Windows.Controls.Control.ForegroundProperty);
            }

            UpdateRecPill();
        }
        catch (Exception ex)
        {
            Log.Write("刷新录屏按钮失败（忽略）：" + ex.Message);
        }
    } }

    /// <summary>
    /// 状态行里的「⏺ 录制中 · 已录 12.3 MB · 00:01:32」。
    /// 复用状态栏那个 700ms 的定时器刷新（<see cref="UpdateStatusPill"/>），不额外开定时器。
    /// </summary>
    private void UpdateRecPill()
    { using (Watching.Common.Trace.Enter("ScreenView.UpdateRecPill")) {
        try
        {
            if (_recorder == null || !_recorder.IsRecording)
            {
                if (RecPill.Visibility != Visibility.Collapsed) RecPill.Visibility = Visibility.Collapsed;
                return;
            }

            string text = "⏺ 录制中 · 已录 " + LocalRecorder.FormatMb(_recorder.TotalBytes) + " MB · " +
                          LocalRecorder.FormatClock(_recorder.Elapsed);

            // 这一场用过「本地补帧」（服务端只发增量时客户端自己编码整帧）就标一下，
            // 让用户知道录制期间本机 CPU 会比平时高一点。
            if (_recorder.EncodedFrames > 0) text += " · 本地补帧";

            if (!string.Equals(RecPill.Text, text, StringComparison.Ordinal)) RecPill.Text = text;
            RecPill.Visibility = Visibility.Visible;

            // 全屏时角落那行状态（HUD 会隐藏）也带上录制信息
            if (IsFullscreenHosted) MirrorStatus.Text = StatusPill.Text + " · " + text;
        }
        catch { }
    } }

    /// <summary>
    /// 盯住当前宿主窗口（主窗口 / 全屏窗口）：它一关就把录制收尾。
    /// 进出全屏时这个控件会被搬到另一个窗口上，所以每次 Loaded 都重新挂一次。
    /// </summary>
    private void HookHostWindow()
    { using (Watching.Common.Trace.Enter("ScreenView.HookHostWindow")) {
        try
        {
            var window = Window.GetWindow(this);

            // 全屏窗口只是临时的「搬运目的地」（进出全屏时控件会被搬过去再搬回来），
            // 它的 Closed 在「退出全屏」时也会触发 —— 不能当成主窗口，否则一按 Esc 就把录制掐了。
            if (window is FullscreenWindow) return;

            if (ReferenceEquals(window, _hostWindow)) return;

            if (_hostWindow != null) _hostWindow.Closed -= OnHostWindowClosed;
            _hostWindow = window;
            if (_hostWindow != null) _hostWindow.Closed += OnHostWindowClosed;
        }
        catch (Exception ex)
        {
            Log.Write("挂宿主窗口失败（忽略）：" + ex.Message);
        }
    } }

    private void OnHostWindowClosed(object sender, EventArgs e)
    { using (Watching.Common.Trace.Enter("ScreenView.OnHostWindowClosed")) {
        try { if (_hostWindow != null) _hostWindow.Closed -= OnHostWindowClosed; } catch { }
        StopLocalRecording(convertMp4: false);
    } }

    /// <summary>
    /// 断开 / 掉线 / 换了连接：把正在录的那一场收尾。
    /// 文件必须关掉 —— 没关闭的 .mjpg 最后一段的缓冲会丢，而且用户会以为是「录制坏了」。
    /// 掉线（Failed，客户端还在后台重连）只收尾文件，不顺手起 ffmpeg 转换，免得跟重连抢 CPU。
    /// </summary>
    private void OnClientStateChanged(object sender, ClientState state)
    { using (Watching.Common.Trace.Enter("ScreenView.OnClientStateChanged")) {
        if (state != ClientState.Closed && state != ClientState.Failed && state != ClientState.Idle) return;
        if (_recorder == null || !_recorder.IsRecording) return;
        StopLocalRecording(convertMp4: state == ClientState.Closed);
    } }

    // ---------------- 远程输入 ----------------

    private bool TryMapPoint(Point p, out double nx, out double ny)
    { using (Watching.Common.Trace.Enter("ScreenView.TryMapPoint")) {
        nx = ny = 0;
        if (_image == null || !AllowRemoteInput) return false;

        double iw = _image.PixelWidth, ih = _image.PixelHeight;
        double cw = ActualWidth, ch = ActualHeight;
        if (iw <= 0 || ih <= 0 || cw <= 0) return false;

        bool fit = FitToggle.IsChecked == true;
        double scale = fit ? Math.Min(cw / iw, ch / ih) : ZoomSlider.Value;
        double dw = iw * scale, dh = ih * scale;
        double dx = (cw - dw) / 2, dy = (ch - dh) / 2;

        double x = (p.X - dx) / dw;
        double y = (p.Y - dy) / dh;
        if (x < -0.05 || x > 1.05 || y < -0.05 || y > 1.05) return false;

        nx = Compat.Clamp(x, 0, 1);
        ny = Compat.Clamp(y, 0, 1);
        return true;
    } }

    private long _lastMoveSentTick;
    private double _lastMoveX = -1, _lastMoveY = -1;

    private void OnImageMouseMove(object sender, MouseEventArgs e)
    { using (Watching.Common.Trace.Enter("ScreenView.OnImageMouseMove")) {
        var p = e.GetPosition(this);

        if (_dragging && FitToggle.IsChecked != true)
        {
            ZoomSlider.Value = Math.Max(0.2, Math.Min(6, ZoomSlider.Value));
            return;
        }

        if (!AllowRemoteInput) return;
        if (!TryMapPoint(p, out var nx, out var ny)) return;

        // 限流到 50Hz，并且位置没实质变化就不发（鼠标事件本身可能几百 Hz）
        long now = Compat.NowMs;
        if (now - _lastMoveSentTick < 20) return;
        if (Math.Abs(nx - _lastMoveX) < 0.0008 && Math.Abs(ny - _lastMoveY) < 0.0008) return;

        _lastMoveSentTick = now;
        _lastMoveX = nx;
        _lastMoveY = ny;

        _client?.Send(new ClientMessage
        {
            Type = "input",
            Kind = "move",
            X = Math.Round(nx, 4),
            Y = Math.Round(ny, 4)
        });
    } }

    private void OnImageMouseDown(object sender, MouseButtonEventArgs e)
    { using (Watching.Common.Trace.Enter("ScreenView.OnImageMouseDown")) {
        var p = e.GetPosition(this);
        if (AllowRemoteInput && TryMapPoint(p, out var nx, out var ny))
        {
            _client?.Send(new ClientMessage { Type = "input", Kind = "down", Button = "left", X = nx, Y = ny });
        }
        else if (FitToggle.IsChecked != true)
        {
            _dragging = true;
            _dragStart = p;
            _offsetStart = new Point(0, 0);
            CaptureMouse();
        }
    } }

    private void OnImageMouseUp(object sender, MouseButtonEventArgs e)
    { using (Watching.Common.Trace.Enter("ScreenView.OnImageMouseUp")) {
        if (_dragging)
        {
            _dragging = false;
            ReleaseMouseCapture();
            return;
        }

        var p = e.GetPosition(this);
        if (AllowRemoteInput && TryMapPoint(p, out var nx, out var ny))
            _client?.Send(new ClientMessage { Type = "input", Kind = "up", Button = "left", X = nx, Y = ny });
    } }

    private void OnImageMouseRightDown(object sender, MouseButtonEventArgs e)
    { using (Watching.Common.Trace.Enter("ScreenView.OnImageMouseRightDown")) {
        var p = e.GetPosition(this);
        if (AllowRemoteInput && TryMapPoint(p, out var nx, out var ny))
            _client?.Send(new ClientMessage { Type = "input", Kind = "down", Button = "right", X = nx, Y = ny });
    } }

    private void OnImageMouseRightUp(object sender, MouseButtonEventArgs e)
    { using (Watching.Common.Trace.Enter("ScreenView.OnImageMouseRightUp")) {
        var p = e.GetPosition(this);
        if (AllowRemoteInput && TryMapPoint(p, out var nx, out var ny))
            _client?.Send(new ClientMessage { Type = "input", Kind = "up", Button = "right", X = nx, Y = ny });
    } }

    private void OnImageWheel(object sender, MouseWheelEventArgs e)
    { using (Watching.Common.Trace.Enter("ScreenView.OnImageWheel")) {
        if (AllowRemoteInput &&
            Keyboard.Modifiers.HasFlag(ModifierKeys.Control) == false &&
            _client != null)
        {
            var p = e.GetPosition(this);
            if (TryMapPoint(p, out var nx, out var ny))
            {
                _client.Send(new ClientMessage
                {
                    Type = "input", Kind = "wheel", Delta = e.Delta, X = nx, Y = ny
                });
                return;
            }
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            FitToggle.IsChecked = false;
            ZoomSlider.Value = Compat.Clamp(ZoomSlider.Value * (e.Delta > 0 ? 1.1 : 0.9), 0.2, 6);
            UpdateLayoutMode();
            e.Handled = true;
        }
    } }

    /// <summary>键盘转发（仅在服务端开启远程控制时）。</summary>
    public void ForwardKey(Key key, ModifierKeys modifiers)
    { using (Watching.Common.Trace.Enter("ScreenView.ForwardKey")) {
        if (!AllowRemoteInput || _client == null) return;

        string name = key switch
        {
            Key.Enter => "enter",
            Key.Space => "space",
            Key.Back => "backspace",
            Key.Escape => "esc",
            Key.Tab => "tab",
            Key.Left => "left",
            Key.Right => "right",
            Key.Up => "up",
            Key.Down => "down",
            Key.Delete => "delete",
            Key.Home => "home",
            Key.End => "end",
            Key.PageUp => "pageup",
            Key.PageDown => "pagedown",
            _ => key.ToString()
        };

        _client.Send(new ClientMessage
        {
            Type = "input",
            Kind = "key",
            Key = name,
            Ctrl = modifiers.HasFlag(ModifierKeys.Control),
            Alt = modifiers.HasFlag(ModifierKeys.Alt),
            Shift = modifiers.HasFlag(ModifierKeys.Shift),
            Win = modifiers.HasFlag(ModifierKeys.Windows)
        });
    } }
}

// TracePatch:done
