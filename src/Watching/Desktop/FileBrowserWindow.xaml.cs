using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Watching.Common;
using WpfBorder = System.Windows.Controls.Border;
using WpfButton = System.Windows.Controls.Button;
using WpfGrid = System.Windows.Controls.Grid;
using WpfImage = System.Windows.Controls.Image;
using WpfListViewItem = System.Windows.Controls.ListViewItem;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfScrollViewer = System.Windows.Controls.ScrollViewer;
using WpfStackPanel = System.Windows.Controls.StackPanel;
using WpfTextBlock = System.Windows.Controls.TextBlock;
using WpfTextBox = System.Windows.Controls.TextBox;
using MessageBox = System.Windows.MessageBox;

namespace Watching.Desktop;

/// <summary>目录里的一行（ListView 的 ItemData）。</summary>
public sealed class FileItem : INotifyPropertyChanged
{
    private FileEntry _entry;

    public FileItem(string dirPath, FileEntry entry)
    {
        DirPath = dirPath;
        _entry = entry;

        // 服务端 entries[] 里已经带了完整路径（path），优先用它；
        // 老服务端没给 path 才用「当前目录 + 名字」自己拼。
        FullPath = !string.IsNullOrEmpty(entry?.path) ? entry.path : Combine(dirPath, entry?.name);
    }

    public string DirPath { get; }

    /// <summary>这个文件/目录在服务端上的完整路径。</summary>
    public string FullPath { get; }

    public FileEntry Entry => _entry;

    public string Name => _entry?.name ?? "";

    /// <summary>服务端字段是 isDir（不是 dir），kind 是同一件事的字符串形态。</summary>
    public bool IsDir => _entry != null && _entry.IsDirectory;

    /// <summary>名称前面带个图标，文件夹/图片/音视频一眼能分出来。</summary>
    public string DisplayText => (IsDir ? "📁  " : IconFor(_entry?.ext)) + Name;

    public string SizeText => IsDir ? "" : FormatSize(_entry?.size ?? 0);

    /// <summary>服务端字段是 modified（"yyyy-MM-dd HH:mm:ss"），不是 mtime。</summary>
    public string TimeText => FormatTime(_entry?.modified);

    public string TypeText => IsDir ? "文件夹" : KindText(_entry?.ext);

    /// <summary>
    /// 自动刷新时用新数据原地更新（同一个目录的多半只是时间和大小变了）。
    /// 不换 ItemsSource，ListView 的滚动位置就一个像素都不会动。
    /// </summary>
    public void Update(FileEntry entry)
    { using (Watching.Common.Trace.Enter("FileItem.Update")) {
        _entry = entry;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    } }

    public event PropertyChangedEventHandler PropertyChanged;

    // ---------------- 小工具 ----------------

    public static string Combine(string dir, string name)
    { using (Watching.Common.Trace.Enter("FileItem.Combine")) {
        if (string.IsNullOrEmpty(name)) return dir ?? "";
        if (string.IsNullOrEmpty(dir)) return name;
        if (dir.EndsWith("\\", StringComparison.Ordinal) || dir.EndsWith("/", StringComparison.Ordinal))
            return dir + name;
        return dir + "\\" + name;
    } }

    public static string FormatSize(long bytes)
    { using (Watching.Common.Trace.Enter("FileItem.FormatSize")) {
        if (bytes < 0) bytes = 0;
        if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024 / 1024).ToString("0.##") + " GB";
        if (bytes >= 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("0.#") + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("0") + " KB";
        return bytes + " B";
    } }

    public static string FormatTime(string iso)
    { using (Watching.Common.Trace.Enter("FileItem.FormatTime")) {
        if (string.IsNullOrEmpty(iso)) return "";
        if (DateTime.TryParse(iso, CultureInfo.CurrentCulture, DateTimeStyles.None, out var time) ||
            DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
            return time.ToString("yyyy-MM-dd HH:mm");
        return iso;
    } }

    public static string IconFor(string ext)
    { using (Watching.Common.Trace.Enter("FileItem.IconFor")) {
        switch (NormalizeExt(ext))
        {
            case "png": case "jpg": case "jpeg": case "bmp": case "gif": case "webp":
            case "ico": case "tif": case "tiff":
                return "🖼  ";
            case "mp4": case "mkv": case "avi": case "mov": case "wmv": case "flv": case "webm":
            case "mpg": case "mpeg": case "ts":
                return "🎬  ";
            case "mp3": case "wav": case "flac": case "aac": case "m4a": case "ogg": case "wma":
                return "🎵  ";
            case "txt": case "log": case "md": case "json": case "xml": case "cs": case "js":
            case "css": case "html": case "htm": case "ini": case "csv": case "ps1": case "bat":
                return "📄  ";
            case "zip": case "rar": case "7z": case "gz": case "tar": case "bz2":
                return "📦  ";
            case "exe": case "msi": case "dll":
                return "⚙  ";
            default:
                return "📄  ";
        }
    } }

    public static string KindText(string ext)
    { using (Watching.Common.Trace.Enter("FileItem.KindText")) {
        string e = NormalizeExt(ext);
        if (e.Length == 0) return "文件";
        return e + " 文件";
    } }

    public static string NormalizeExt(string ext)
    { using (Watching.Common.Trace.Enter("FileItem.NormalizeExt")) {
        var value = (ext ?? "").Trim();
        if (value.StartsWith(".", StringComparison.Ordinal)) value = value.Substring(1);
        return value.ToLowerInvariant();
    } }
}

/// <summary>盘符卡片（「此电脑」那一页）。</summary>
public sealed class DriveItem
{
    private readonly DriveEntry _entry;

    public DriveItem(DriveEntry entry)
    {
        _entry = entry ?? new DriveEntry();
    }

    public string Name => string.IsNullOrEmpty(_entry.name) ? "?" : _entry.name;

    public string Format => string.IsNullOrEmpty(_entry.format) ? "" : _entry.format;

    public string LabelText => string.IsNullOrEmpty(_entry.label) ? "本地磁盘" : _entry.label;

    /// <summary>已用百分比：优先用服务端 usedPercent，缺了就拿 usedBytes/totalBytes 算。</summary>
    public double UsedPercent => _entry.UsedPercentValue;

    /// <summary>容量文本：优先用服务端给的 totalText/freeText（它在服务端就用同一套单位格式化好）。</summary>
    public string SpaceText =>
        "可用 " + FreeText + " / 共 " + TotalText +
        "（已用 " + UsedPercent.ToString("0.#") + "%）";

    private string FreeText => string.IsNullOrEmpty(_entry.freeText)
        ? FileItem.FormatSize(_entry.freeBytes) : _entry.freeText;

    private string TotalText => string.IsNullOrEmpty(_entry.totalText)
        ? FileItem.FormatSize(_entry.totalBytes) : _entry.totalText;
}

/// <summary>
/// 「服务端文件」窗口：盘符 → 目录 → 预览 / 下载。
/// 数据全部来自服务端 HTTP 接口（/api/files/*），和录屏页一样是只读浏览，
/// 不会让服务端多抓一次屏。
///
/// 重点：列表每 5 秒自动刷新一次，**刷新不能丢掉用户的滚动位置**。
/// 做法是刷新前后记住 ScrollViewer.VerticalOffset + SelectedIndex，
/// 换完数据再恢复；恢复期间把 _restoringScroll 置 true，让 ScrollChanged 处理器
/// 不要把「程序性滚动」当成用户滚动记下来。
/// </summary>
public partial class FileBrowserWindow : Window
{
    private const int RefreshSeconds = 5;

    /// <summary>
    /// 文本预览一次要多少个字符。服务端的 max 参数单位是**字符**（ReadTextPreview 把
    /// max 当字符上限，1~200000 截断），不是 KB —— 以前按 KB 传 512，实际只拿到 512 个字。
    /// </summary>
    private const int TextPreviewChars = 200000;
    private const long ImagePreviewLimit = 48L * 1024 * 1024;

    private readonly FilesClient _client;
    private readonly string _connectionKey;
    private readonly DispatcherTimer _autoRefresh;
    private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();

    private List<FileItem> _items = new();
    private string _currentPath = "";

    /// <summary>服务端给的上一级目录（null = 已经在盘符根 / 「此电脑」）。</summary>
    private string _parentPath;

    /// <summary>服务端说还能不能往上（false = 盘符根，点「上一级」回「此电脑」）。</summary>
    private bool _canUp;

    private bool _showingDrives = true;
    private bool _busy;

    /// <summary>正在跑 5 秒自动刷新：出错只改状态栏，别每 5 秒弹一个对话框。</summary>
    private bool _silent;

    // ---- 保持滚动位置用的状态 ----
    /// <summary>true = 现在正在程序性恢复位置（ScrollChanged 事件里直接忽略）。</summary>
    private bool _restoringScroll;
    /// <summary>用户自己滚动/点选留下的位置，程序性恢复期间不会被覆盖。</summary>
    private double _savedOffset;
    private int _savedSelectedIndex = -1;

    private CancellationTokenSource _downloadCts;
    private bool _closed;

    public FileBrowserWindow(string host, int port, string password)
    {
        InitializeComponent();

        // #12 点击日志：一行覆盖该窗口所有按钮/勾选框（仅 --debug 时写入）
        try { ClickLog.Attach(this, "文件浏览"); } catch { }

        host = (host ?? "").Trim();
        if (host.Length == 0) host = "127.0.0.1";
        if (port <= 0) port = 8899;

        _connectionKey = host + "|" + port + "|" + (password ?? "");
        _client = new FilesClient(host, port, password);

        // ScrollChanged 是冒泡事件：挂在外层 ListView 上就能收到里面 ScrollViewer 的滚动
        DirList.AddHandler(System.Windows.Controls.ScrollViewer.ScrollChangedEvent,
            new System.Windows.Controls.ScrollChangedEventHandler(DirList_ScrollChanged));

        _autoRefresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(RefreshSeconds) };
        _autoRefresh.Tick += async (_, _) => await SilentRefreshAsync();

        Loaded += async (_, _) =>
        {
            _autoRefresh.Start();
            await LoadDrivesAsync();
        };

        Closed += (_, _) => Cleanup();
    }

    /// <summary>同一个服务端就不用重开窗口（MainWindow 里判断用）。</summary>
    public bool MatchesConnection(string host, int port, string password)
        { using (Watching.Common.Trace.Enter("FileItem.MatchesConnection")) { return _connectionKey == (host ?? "") + "|" + port + "|" + (password ?? ""); } }

    private void Cleanup()
    { using (Watching.Common.Trace.Enter("FileItem.Cleanup")) {
        _closed = true;
        try { _autoRefresh.Stop(); } catch { }
        try { _lifetime.Cancel(); } catch { }
        try { _downloadCts?.Cancel(); } catch { }
        try { _client?.Dispose(); } catch { }
    } }

    // ==================== 刷新（含 5 秒自动刷新） ====================

    private async Task SilentRefreshAsync()
    { using (Watching.Common.Trace.Enter("FileItem.SilentRefreshAsync")) {
        if (_closed || _busy) return;

        // 下载/预览正在进行时不动列表，免得把用户正在看的东西刷掉
        if (_downloadCts != null) return;

        _silent = true;
        try
        {
            if (_showingDrives) await LoadDrivesAsync();
            else await LoadDirAsync(_currentPath, resetPosition: false);
        }
        finally { _silent = false; }
    } }

    /// <summary>用户自己点了按钮/换了目录：把（可能因为鉴权失败被暂停的）自动刷新接回来。</summary>
    private void RestartAutoRefresh()
    { using (Watching.Common.Trace.Enter("FileItem.RestartAutoRefresh")) {
        if (_closed) return;
        try
        {
            _autoRefresh.Stop();
            _autoRefresh.Start();
        }
        catch { }
    } }

    private async Task LoadDrivesAsync()
    { using (Watching.Common.Trace.Enter("FileItem.LoadDrivesAsync")) {
        if (_closed || _busy) return;
        _busy = true;

        bool wasDrives = _showingDrives;
        double keepScroll = DrivesScroll.VerticalOffset;
        try
        {
            var drives = await _client.GetDrivesAsync(_lifetime.Token);
            if (_closed) return;

            var items = new List<DriveItem>();
            foreach (var d in drives) items.Add(new DriveItem(d));

            DriveList.ItemsSource = items;
            ShowDrives();

            // 「此电脑」没有父目录，也谈不上能不能往上
            _parentPath = null;
            _canUp = false;

            DrivesHint.Text = items.Count == 0
                ? "服务端没有返回任何磁盘"
                : "这台电脑上的磁盘 · " + items.Count + " 个（每 " + RefreshSeconds + " 秒自动刷新可用空间）";
            StatusText.Text = items.Count == 0 ? "服务端没有返回任何磁盘" : "点一个磁盘进去；也可以把路径粘到上面的地址栏按回车";
            UpButton.IsEnabled = false;
            DownloadButton.IsEnabled = false;

            // 从目录退回「此电脑」时才清地址栏；5 秒自动刷新不能把用户正在输的路径擦掉
            if (!wasDrives && !PathBox.IsKeyboardFocusWithin) PathBox.Text = "";

            DrivesScroll.ScrollToVerticalOffset(keepScroll);
        }
        catch (OperationCanceledException) { }
        catch (FilesHttpException ex) { ShowHttpError(ex, "读取磁盘列表"); }
        catch (Exception ex)
        {
            StatusText.Text = "读取磁盘列表失败：" + ex.Message;
            Log.Error("读取服务端磁盘列表失败", ex);
        }
        finally { _busy = false; }
    } }

    /// <summary>读取一个目录并显示。<paramref name="resetPosition"/> = 换目录（从顶部开始）。</summary>
    private async Task LoadDirAsync(string path, bool resetPosition)
    { using (Watching.Common.Trace.Enter("FileItem.LoadDirAsync")) {
        if (_closed || _busy) return;
        if (string.IsNullOrEmpty(path)) path = "";

        _busy = true;

        // 换目录：把用户位置清掉，别让上一个目录记下来的偏移量带到新目录
        if (resetPosition) { _savedOffset = 0; _savedSelectedIndex = -1; }

        // 同一个目录的自动刷新：先记下用户现在的滚动位置和选中行
        bool sameDir = !_showingDrives && !resetPosition &&
                       string.Equals((_currentPath ?? "").TrimEnd('\\'), path.TrimEnd('\\'),
                           StringComparison.OrdinalIgnoreCase);

        double keepOffset = sameDir ? CurrentScrollOffset() : 0;
        int keepIndex = sameDir ? DirList.SelectedIndex : -1;

        try
        {
            var listing = await _client.GetFilesAsync(path, _lifetime.Token);
            if (_closed) return;

            _currentPath = string.IsNullOrEmpty(listing.path) ? path : listing.path;

            // 上一级 / 能不能往上：服务端说了算（canUp 是 boolean，parent 是完整路径）
            _parentPath = listing.parent;
            _canUp = listing.canUp;

            // 用户正在地址栏里输路径时别抢他的输入（5 秒自动刷新每次都跑这里）
            if (!PathBox.IsKeyboardFocusWithin) PathBox.Text = _currentPath;
            UpButton.IsEnabled = true;      // 盘符根目录下点它 = 回「此电脑」

            var newItems = new List<FileItem>();
            foreach (var entry in listing.entries) newItems.Add(new FileItem(_currentPath, entry));

            // 目录没变、列表形状也没变：原地更新（大小/时间），滚动位置完全不受影响
            if (sameDir && SameShape(newItems, _items))
            {
                for (int i = 0; i < newItems.Count; i++) _items[i].Update(newItems[i].Entry);
            }
            else
            {
                _items = newItems;
                SetItemsSource(newItems);
            }

            ShowDir();

            int dirs = 0;
            foreach (var item in newItems) if (item.IsDir) dirs++;
            StatusText.Text = newItems.Count == 0
                ? "这个目录是空的"
                : newItems.Count + " 项（" + dirs + " 个文件夹 / " + (newItems.Count - dirs) + " 个文件）" +
                  (sameDir ? " · 已自动刷新" : "");

            // 恢复位置：换目录从 0 开始；自动刷新回到用户原来的位置
            RestorePosition(resetPosition ? 0 : keepOffset, resetPosition ? -1 : keepIndex);
        }
        catch (OperationCanceledException) { }
        catch (FilesHttpException ex) { ShowHttpError(ex, "读取目录 " + path); }
        catch (Exception ex)
        {
            StatusText.Text = "读取目录失败：" + ex.Message;
            Log.Error("读取服务端目录失败：" + path, ex);
        }
        finally { _busy = false; }
    } }

    /// <summary>换 ItemsSource 会让 ListView 自己滚回顶部，这段期间的 ScrollChanged 一律忽略。</summary>
    private void SetItemsSource(List<FileItem> items)
    { using (Watching.Common.Trace.Enter("FileItem.SetItemsSource")) {
        _restoringScroll = true;
        try
        {
            DirList.ItemsSource = items;
        }
        catch (Exception ex)
        {
            Log.Error("设置文件列表数据源失败", ex);
        }
        finally
        {
            // 兜底：万一没走到 RestorePosition，别让标记一直卡在 true（那样就再也不记位置了）
            Dispatcher.BeginInvoke(new Action(() => _restoringScroll = false), DispatcherPriority.Background);
        }
    } }

    /// <summary>
    /// 等布局做完再把滚动位置/选中行放回去。
    /// 恢复期间 _restoringScroll = true：ScrollChanged 里直接 return，
    /// 这样「程序性滚动」不会被记成用户的滚动位置（尤其是换数据源导致的归零）。
    /// </summary>
    private void RestorePosition(double offset, int selectedIndex)
    { using (Watching.Common.Trace.Enter("FileItem.RestorePosition")) {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _restoringScroll = true;
            try
            {
                if (selectedIndex >= 0 && selectedIndex < DirList.Items.Count)
                    DirList.SelectedIndex = selectedIndex;

                SetScrollOffset(offset);

                // 选中行恢复了，按钮状态也跟着对齐（SelectionChanged 在恢复期间被忽略掉了）
                DownloadButton.IsEnabled = SelectedFile() != null;
            }
            catch (Exception ex)
            {
                Log.Error("恢复文件列表滚动位置失败", ex);
            }

            // 再等一轮：虚拟化列表的 extent 有时要等一次布局才准，这里补一次再放开标记
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { SetScrollOffset(offset); } catch { }
                _restoringScroll = false;
            }), DispatcherPriority.Background);
        }), DispatcherPriority.Loaded);
    } }

    private void DirList_ScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
    { using (Watching.Common.Trace.Enter("FileItem.DirList_ScrollChanged")) {
        // 程序性恢复滚动中：这不是用户干的，别把他的位置记成 0
        if (_restoringScroll) return;

        if (Math.Abs(e.VerticalOffset - _savedOffset) < 0.5) return;

        // 能走到这里的只有用户自己的滚动（滚轮 / 拖滚动条 / 键盘），这才允许改变位置
        _savedOffset = e.VerticalOffset;
        _savedSelectedIndex = DirList.SelectedIndex;
    } }

    private double CurrentScrollOffset()
    { using (Watching.Common.Trace.Enter("FileItem.CurrentScrollOffset")) {
        var viewer = FindScrollViewer(DirList);
        double offset = viewer == null ? 0 : viewer.VerticalOffset;
        // 极端情况下取不到实时值，退回最后一次记录的用户位置
        return offset > 0 ? offset : _savedOffset;
    } }

    private void SetScrollOffset(double offset)
    { using (Watching.Common.Trace.Enter("FileItem.SetScrollOffset")) {
        if (offset < 0) offset = 0;
        var viewer = FindScrollViewer(DirList);
        if (viewer != null) viewer.ScrollToVerticalOffset(offset);
    } }

    private static WpfScrollViewer FindScrollViewer(DependencyObject root)
    { using (Watching.Common.Trace.Enter("FileItem.FindScrollViewer")) {
        if (root == null) return null;

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is WpfScrollViewer viewer) return viewer;
            var nested = FindScrollViewer(child);
            if (nested != null) return nested;
        }
        return null;
    } }

    private static bool SameShape(List<FileItem> a, List<FileItem> b)
    { using (Watching.Common.Trace.Enter("FileItem.SameShape")) {
        if (a == null || b == null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Name, b[i].Name, StringComparison.Ordinal)) return false;
            if (a[i].IsDir != b[i].IsDir) return false;
        }
        return true;
    } }

    // ==================== 界面切换 ====================

    private void ShowDrives()
    { using (Watching.Common.Trace.Enter("FileItem.ShowDrives")) {
        _showingDrives = true;
        DrivesScroll.Visibility = Visibility.Visible;
        DirList.Visibility = Visibility.Collapsed;
        Title = "Watching · 服务端文件（此电脑）";
    } }

    private void ShowDir()
    { using (Watching.Common.Trace.Enter("FileItem.ShowDir")) {
        _showingDrives = false;
        DrivesScroll.Visibility = Visibility.Collapsed;
        DirList.Visibility = Visibility.Visible;
        Title = "Watching · 服务端文件 · " + _currentPath;
    } }

    // ==================== 顶部按钮 ====================

    private async void Up_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("FileItem.Up_Click")) {
        if (_showingDrives) return;
        RestartAutoRefresh();

        // 上一级以服务端为准：canUp=false（盘符根 / 此电脑）就直接回「此电脑」，
        // 否则用服务端给的 parent（不再自己切字符串，路径带链接/长路径时那个不可靠）
        string parent = _canUp ? _parentPath : null;
        if (string.IsNullOrEmpty(parent)) parent = ParentOf(_currentPath);   // 老服务端没给 parent 时兜底
        if (string.IsNullOrEmpty(parent)) { await LoadDrivesAsync(); return; }
        await LoadDirAsync(parent, resetPosition: true);
    } }

    private async void Drives_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("FileItem.Drives_Click")) {
        RestartAutoRefresh();
        await LoadDrivesAsync();
    } }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("FileItem.Refresh_Click")) {
        RestartAutoRefresh();
        if (_showingDrives) await LoadDrivesAsync();
        else await LoadDirAsync(_currentPath, resetPosition: false);   // 手动刷新也保持位置
    } }

    private async void PathBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    { using (Watching.Common.Trace.Enter("FileItem.PathBox_KeyDown")) {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        RestartAutoRefresh();

        string path = (PathBox.Text ?? "").Trim().Trim('"', ' ');
        if (path.Length == 0) { await LoadDrivesAsync(); return; }

        // 允许直接粘 "D:" / "D:/Media" 这种写法
        if (path.Length == 2 && path[1] == ':') path += "\\";
        path = path.Replace('/', '\\');

        await LoadDirAsync(path, resetPosition: true);
    } }

    private async void Drive_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("FileItem.Drive_Click")) {
        if (!(sender is WpfButton button)) return;
        string name = button.Tag as string;
        if (string.IsNullOrEmpty(name)) return;
        RestartAutoRefresh();
        await LoadDirAsync(name, resetPosition: true);
    } }

    /// <summary>路径的上一级；已经是盘符根目录（D:\ ）就返回空，表示「此电脑」。</summary>
    private static string ParentOf(string path)
    { using (Watching.Common.Trace.Enter("FileItem.ParentOf")) {
        if (string.IsNullOrEmpty(path)) return null;

        string trimmed = path.TrimEnd('\\', '/');
        if (trimmed.Length == 0) return null;
        if (trimmed.Length == 2 && trimmed[1] == ':') return null;   // "D:" / "D:\"

        int cut = trimmed.LastIndexOfAny(new[] { '\\', '/' });
        if (cut < 0) return null;

        string parent = trimmed.Substring(0, cut);
        if (parent.Length == 2 && parent[1] == ':') return parent + "\\";
        return parent;
    } }

    // ==================== 列表交互 ====================

    private void DirList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    { using (Watching.Common.Trace.Enter("FileItem.DirList_SelectionChanged")) {
        if (_restoringScroll) return;

        _savedSelectedIndex = DirList.SelectedIndex;
        DownloadButton.IsEnabled = DirList.SelectedItem is FileItem item && !item.IsDir;
    } }

    private async void DirList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    { using (Watching.Common.Trace.Enter("FileItem.DirList_MouseDoubleClick")) {
        var item = ItemAt(e.OriginalSource as DependencyObject);
        if (item == null) return;

        RestartAutoRefresh();
        if (item.IsDir) await LoadDirAsync(item.FullPath, resetPosition: true);
        else await OpenFileAsync(item);
    } }

    /// <summary>只在双击到某一行时才算数（双击空白处不该打开上次选中的文件）。</summary>
    private FileItem ItemAt(DependencyObject source)
    { using (Watching.Common.Trace.Enter("FileItem.ItemAt")) {
        if (source == null) return null;
        var container = System.Windows.Controls.ItemsControl.ContainerFromElement(DirList, source);
        if (container is WpfListViewItem row && row.DataContext is FileItem item) return item;
        return null;
    } }

    private FileItem SelectedFile()
        { using (Watching.Common.Trace.Enter("FileItem.SelectedFile")) { return DirList.SelectedItem is FileItem item && !item.IsDir ? item : null; } }

    // ==================== 运行程序 / 历史程序（#新功能） ====================

    private static bool IsProgram(string ext)
    {
        switch (ext)
        {
            case ".exe": case ".bat": case ".cmd": case ".lnk":
            case ".msi": case ".com": case ".scr": case ".vbs": case ".ps1":
                return true;
            default: return false;
        }
    }

    /// <summary>
    /// 双击 exe 时弹「取消 / 运行并永久信任」。已永久信任过的（历史程序里有）就直接跑，
    /// 不再打扰。信任关系只记在**本客户端**的 ProgramHistory 里。
    /// </summary>
    private async Task AskAndRunProgramAsync(FileItem item)
    { using (Watching.Common.Trace.Enter("FileItem.AskAndRunProgramAsync")) {
        if (item == null) return;
        string path = item.FullPath;

        if (!Watching.Desktop.ProgramHistory.Trusted(path))
        {
            var r = MessageBox.Show(this,
                "要在服务端这台电脑上运行下面的程序吗？\n\n" + path +
                "\n\n文件：" + item.Name + "\n\n" +
                "点「是」= 运行并永久信任（以后不再询问）；点「否」= 取消。",
                "Watching · 运行程序",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (r != MessageBoxResult.Yes) return;
        }

        try
        {
            StatusText.Text = "正在启动程序：" + item.Name;
            await _client.RunProgramAsync(path, _lifetime.Token).ConfigureAwait(true);
            Watching.Desktop.ProgramHistory.Add(path);
            StatusText.Text = "已启动程序：" + item.Name;
            Log.Write("[文件] 启动程序：" + path);
        }
        catch (FilesHttpException ex)
        {
            StatusText.Text = ex.FriendlyMessage;
            MessageBox.Show(this, ex.FriendlyMessage + "\n\n" + path, "Watching · 运行程序",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            Log.Error("[文件] 启动程序失败：" + path, ex);
            StatusText.Text = "启动失败：" + ex.Message;
        }
    } }

    /// <summary>「⏱ 历史程序」按钮：显示本客户端打开过的程序，点一下直接运行。</summary>
    private void History_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("FileItem.History_Click")) {
        try
        {
            var win = new Watching.Desktop.HistoryProgramsWindow(_client, _lifetime.Token) { Owner = this };
            win.ShowDialog();
        }
        catch (Exception ex) { Log.Error("[文件] 打开历史程序失败", ex); }
    } }

    // ==================== 预览 ====================

    private async Task OpenFileAsync(FileItem item)
    { using (Watching.Common.Trace.Enter("FileItem.OpenFileAsync")) {
        if (item == null || item.IsDir) return;

        string ext = string.IsNullOrEmpty(item.Entry?.ext)
            ? FileItem.NormalizeExt(Path.GetExtension(item.Name))
            : FileItem.NormalizeExt(item.Entry.ext);

        // 可执行程序：走「运行并永久信任」确认，不再当普通文件去预览/下载
        if (IsProgram(ext)) { await AskAndRunProgramAsync(item); return; }

        // 文本类：先问服务端要一小段正文（服务端返回 415 就是「不是文本」）
        if (IsTextLike(ext))
        {
            try
            {
                StatusText.Text = "正在读取文本预览…";
                var text = await _client.GetTextPreviewAsync(item.FullPath, TextPreviewChars, _lifetime.Token);
                if (_closed) return;
                if (text != null)
                {
                    StatusText.Text = "文本预览：" + item.Name;
                    ShowTextPreview(item, text);
                    return;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (FilesHttpException ex)
            {
                StatusText.Text = ex.FriendlyMessage;
                MessageBox.Show(this, ex.FriendlyMessage + "\n\n" + item.FullPath, "Watching · 文件",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            catch (Exception ex)
            {
                Log.Error("读取文本预览失败：" + item.FullPath, ex);
            }
        }

        if (IsImage(ext)) { await ShowImagePreviewAsync(item); return; }

        if (IsMedia(ext)) { AskAndPlay(item); return; }

        AskAndDownload(item);
    } }

    private async Task ShowImagePreviewAsync(FileItem item)
    { using (Watching.Common.Trace.Enter("FileItem.ShowImagePreviewAsync")) {
        StatusText.Text = "正在下载图片预览：" + item.Name;
        try
        {
            // 图片只能走下载接口（preview 接口对二进制返回 415），超过 48MB 就不预览了
            var bytes = await _client.DownloadBytesAsync(item.FullPath, ImagePreviewLimit, _lifetime.Token);
            if (_closed) return;

            if (bytes == null)
            {
                StatusText.Text = "图片太大，预览不了";
                AskAndDownload(item);
                return;
            }

            var source = DecodeImage(bytes);
            if (source == null)
            {
                StatusText.Text = "这张图片客户端解不开";
                AskAndDownload(item);
                return;
            }

            var detail = await BuildDetailTextAsync(item);
            var image = new WpfImage
            {
                Source = source,
                Stretch = System.Windows.Media.Stretch.Uniform,
                Margin = new Thickness(6)
            };

            var scroll = new WpfScrollViewer
            {
                Content = image,
                VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
                Background = (System.Windows.Media.Brush)FindResource("Bg")
            };

            StatusText.Text = "图片预览：" + item.Name;
            ShowPreviewWindow(item, "图片预览", detail, scroll, 940, 760);
        }
        catch (OperationCanceledException) { }
        catch (FilesHttpException ex)
        {
            StatusText.Text = ex.FriendlyMessage;
            MessageBox.Show(this, ex.FriendlyMessage + "\n\n" + item.FullPath, "Watching · 文件",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            StatusText.Text = "图片预览失败：" + ex.Message;
            Log.Error("图片预览失败：" + item.FullPath, ex);
        }
    } }

    private void ShowTextPreview(FileItem item, string text)
    { using (Watching.Common.Trace.Enter("FileItem.ShowTextPreview")) {
        var box = new WpfTextBox
        {
            Text = text ?? "",
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 12,
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            Background = (System.Windows.Media.Brush)FindResource("Bg"),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8)
        };

        var detail = (text ?? "").Length + " 字符（预览最多 " + TextPreviewChars + "，服务端按字符截断）\n" + item.FullPath;
        ShowPreviewWindow(item, "文本预览", detail, box, 900, 700);
    } }

    /// <summary>一个够用的预览窗口：标题 + 详情行 + 内容 + 下载/关闭。</summary>
    private void ShowPreviewWindow(FileItem item, string kind, string detail, FrameworkElement content,
        double width, double height)
    { using (Watching.Common.Trace.Enter("FileItem.ShowPreviewWindow")) {
        var window = new Window
        {
            Title = "Watching · " + kind + " · " + item.Name,
            Width = width,
            Height = height,
            MinWidth = 420,
            MinHeight = 320,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (System.Windows.Media.Brush)FindResource("Bg")
        };

        var grid = new WpfGrid { Margin = new Thickness(14) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var head = new WpfStackPanel { Margin = new Thickness(0, 0, 0, 10) };
        head.Children.Add(new WpfTextBlock
        {
            Text = item.Name,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold
        });
        if (!string.IsNullOrEmpty(detail))
        {
            head.Children.Add(new WpfTextBlock
            {
                Text = detail,
                Foreground = (System.Windows.Media.Brush)FindResource("FgDim"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            });
        }
        WpfGrid.SetRow(head, 0);
        grid.Children.Add(head);

        var host = new WpfBorder
        {
            Background = (System.Windows.Media.Brush)FindResource("Panel"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = content
        };
        WpfGrid.SetRow(host, 1);
        grid.Children.Add(host);

        var buttons = new WpfStackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };

        var download = new WpfButton
        {
            Content = "⬇ 下载到…",
            Style = (Style)FindResource("AccentButton")
        };
        download.Click += async (_, _) => await DownloadAsync(item);
        buttons.Children.Add(download);

        var close = new WpfButton
        {
            Content = "关闭",
            Style = (Style)FindResource("FlatButton"),
            Margin = new Thickness(8, 0, 0, 0)
        };
        close.Click += (_, _) => window.Close();
        buttons.Children.Add(close);

        WpfGrid.SetRow(buttons, 2);
        grid.Children.Add(buttons);

        window.Content = grid;
        window.Show();
    } }

    /// <summary>音视频：客户端没法内嵌播放，确认后下载到临时目录再交给系统播放器。</summary>
    private void AskAndPlay(FileItem item)
    { using (Watching.Common.Trace.Enter("FileItem.AskAndPlay")) {
        long size = item.Entry?.size ?? 0;
        var result = MessageBox.Show(this,
            "「" + item.Name + "」是音视频文件，客户端里不能直接播放。\n\n" +
            "要用系统默认播放器打开吗？会先下载到临时目录（" + FileItem.FormatSize(size) + "）。",
            "Watching · 预览", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (result != MessageBoxResult.OK) return;

        _ = PlayWithSystemPlayerAsync(item);
    } }

    private async Task PlayWithSystemPlayerAsync(FileItem item)
    { using (Watching.Common.Trace.Enter("FileItem.PlayWithSystemPlayerAsync")) {
        try
        {
            string folder = Path.Combine(Path.GetTempPath(), "Watching", "preview");
            Directory.CreateDirectory(folder);
            string target = Path.Combine(folder, item.Name);

            if (!await DownloadToAsync(item, target)) return;
            if (!File.Exists(target)) return;

            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "打开失败：" + ex.Message, "Watching · 文件",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    } }

    private void AskAndDownload(FileItem item)
    { using (Watching.Common.Trace.Enter("FileItem.AskAndDownload")) {
        var result = MessageBox.Show(this,
            "「" + item.Name + "」客户端预览不了。\n\n要下载到「下载\\Watching」吗？",
            "Watching · 文件", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (result != MessageBoxResult.OK) return;

        _ = DownloadAsync(item);
    } }

    private static ImageSource DecodeImage(byte[] bytes)
    { using (Watching.Common.Trace.Enter("FileItem.DecodeImage")) {
        try
        {
            using (var ms = new MemoryStream(bytes))
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = ms;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }
        }
        catch (Exception ex)
        {
            Log.Error("解码预览图片失败", ex);
            return null;
        }
    } }

    /// <summary>预览窗口顶部那一行：大小 / 时间 / 属性 / 尺寸 / 时长（详情接口拿不到就算了）。</summary>
    private async Task<string> BuildDetailTextAsync(FileItem item)
    { using (Watching.Common.Trace.Enter("FileItem.BuildDetailTextAsync")) {
        try
        {
            var detail = await _client.GetDetailAsync(item.FullPath, _lifetime.Token);
            if (detail == null) return item.FullPath;

            var sb = new StringBuilder();
            sb.Append(FileItem.FormatSize(detail.size));
            string modified = FileItem.FormatTime(detail.modified);
            if (modified.Length > 0) sb.Append(" · 修改 ").Append(modified);
            if (!string.IsNullOrEmpty(detail.attributes)) sb.Append(" · ").Append(detail.attributes);

            // 服务端的 kind 只说 file/dir；能不能在线看要看 preview（image/video/audio/text/binary/directory）
            if (!string.IsNullOrEmpty(detail.preview))
                sb.Append(" · ").Append(PreviewTextOf(detail.preview));

            // 图片尺寸 / 音视频参数是平铺的顶层字段（服务端没有嵌套的 extra 对象）
            if (detail.HasMediaInfo)
            {
                if (detail.width.HasValue && detail.width.Value > 0 &&
                    detail.height.HasValue && detail.height.Value > 0)
                    sb.Append(" · ").Append(detail.width.Value).Append('×').Append(detail.height.Value);

                if (detail.durationSeconds.HasValue && detail.durationSeconds.Value > 0)
                    sb.Append(" · 时长 ").Append(FormatDuration(detail.durationSeconds.Value));

                if (detail.bitrateKbps.HasValue && detail.bitrateKbps.Value > 0)
                    sb.Append(" · ").Append(detail.bitrateKbps.Value).Append(" kbps");
            }

            sb.Append('\n').Append(item.FullPath);
            return sb.ToString();
        }
        catch (OperationCanceledException) { return item.FullPath; }
        catch (Exception ex)
        {
            Log.Error("读取文件详情失败：" + item.FullPath, ex);
            return item.FullPath;
        }
    } }

    private static string FormatDuration(double seconds)
    { using (Watching.Common.Trace.Enter("FileItem.FormatDuration")) {
        var span = TimeSpan.FromSeconds(seconds);
        if (span.TotalHours >= 1) return (int)span.TotalHours + " 小时 " + span.Minutes + " 分";
        if (span.TotalMinutes >= 1) return span.Minutes + " 分 " + span.Seconds + " 秒";
        return span.Seconds + " 秒";
    } }

    /// <summary>服务端 preview 字段（image/video/audio/text/binary/directory）→ 人能看的说法。</summary>
    private static string PreviewTextOf(string preview)
    { using (Watching.Common.Trace.Enter("FileItem.PreviewTextOf")) {
        switch ((preview ?? "").Trim().ToLowerInvariant())
        {
            case "image": return "图片";
            case "video": return "视频";
            case "audio": return "音频";
            case "text": return "文本";
            case "binary": return "二进制";
            case "directory": return "文件夹";
            default: return preview;
        }
    } }

    // ==================== 下载 ====================

    private async void Download_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("FileItem.Download_Click")) {
        var item = SelectedFile();
        if (item == null)
        {
            StatusText.Text = "先在列表里选中一个文件";
            return;
        }
        await DownloadAsync(item);
    } }

    /// <summary>选保存位置（默认「下载\Watching」）再流式下载。</summary>
    private async Task DownloadAsync(FileItem item)
    { using (Watching.Common.Trace.Enter("FileItem.DownloadAsync")) {
        if (item == null || item.IsDir) return;

        if (_downloadCts != null)
        {
            StatusText.Text = "已经有一个下载在进行，等它下完（或点「取消下载」）";
            return;
        }

        string folder = DefaultDownloadFolder();
        try { Directory.CreateDirectory(folder); } catch { }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "下载到",
            InitialDirectory = Directory.Exists(folder)
                ? folder
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            FileName = item.Name,
            AddExtension = false,
            OverwritePrompt = true,
            Filter = "所有文件 (*.*)|*.*"
        };

        bool? picked = dialog.ShowDialog(this);
        if (picked != true) return;

        await DownloadToAsync(item, dialog.FileName);
    } }

    /// <summary>真正下载：流式（ResponseHeadersRead），边下边写盘，进度显示在底部状态栏。</summary>
    private async Task<bool> DownloadToAsync(FileItem item, string target)
    { using (Watching.Common.Trace.Enter("FileItem.DownloadToAsync")) {
        if (item == null || string.IsNullOrEmpty(target)) return false;
        if (_downloadCts != null)
        {
            StatusText.Text = "已经有一个下载在进行";
            return false;
        }

        var cts = new CancellationTokenSource();
        _downloadCts = cts;

        DownloadBar.Value = 0;
        DownloadBar.Visibility = Visibility.Visible;
        CancelDownloadButton.Visibility = Visibility.Visible;
        StatusText.Text = "正在下载 " + item.Name + "…";

        var progress = new Progress<FileDownloadProgress>(report =>
        {
            if (_closed) return;
            if (report.Total > 0)
            {
                double percent = Compat.Clamp(report.Received * 100.0 / report.Total, 0, 100);
                DownloadBar.Value = percent * 10.0;     // 进度条 0~1000
                StatusText.Text = "正在下载 " + item.Name + " · " + percent.ToString("0.#") + "% · " +
                                  FileItem.FormatSize(report.Received) + " / " + FileItem.FormatSize(report.Total);
            }
            else
            {
                DownloadBar.Value = 0;
                StatusText.Text = "正在下载 " + item.Name + " · " + FileItem.FormatSize(report.Received);
            }
        });

        try
        {
            using (var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None,
                       81920, useAsync: true))
            {
                await _client.DownloadToStreamAsync(item.FullPath, file, progress, cts.Token);
            }

            StatusText.Text = "已下载到 " + target;
            Log.Write("下载服务端文件完成：" + item.FullPath + " -> " + target);
            return true;
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "下载已取消";
            TryDelete(target);
            return false;
        }
        catch (FilesHttpException ex)
        {
            StatusText.Text = ex.FriendlyMessage;
            MessageBox.Show(this, ex.FriendlyMessage + "\n\n" + item.FullPath, "Watching · 下载",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            TryDelete(target);
            return false;
        }
        catch (Exception ex)
        {
            StatusText.Text = "下载失败：" + ex.Message;
            MessageBox.Show(this, "下载失败：" + ex.Message + "\n\n" + item.FullPath, "Watching · 下载",
                MessageBoxButton.OK, MessageBoxImage.Error);
            TryDelete(target);
            return false;
        }
        finally
        {
            _downloadCts = null;
            try { cts.Dispose(); } catch { }
            DownloadBar.Visibility = Visibility.Collapsed;
            DownloadBar.Value = 0;
            CancelDownloadButton.Visibility = Visibility.Collapsed;
        }
    } }

    private void CancelDownload_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("FileItem.CancelDownload_Click")) {
        try { _downloadCts?.Cancel(); } catch { }
        StatusText.Text = "正在取消下载…";
    } }

    private static void TryDelete(string path)
    { using (Watching.Common.Trace.Enter("FileItem.TryDelete")) {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    } }

    /// <summary>默认下载目录：用户目录下的「下载\Watching」（和录屏、截图的保存位置一致）。</summary>
    private static string DefaultDownloadFolder()
    { using (Watching.Common.Trace.Enter("FileItem.DefaultDownloadFolder")) {
        try
        {
            string downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(downloads)) return Path.Combine(downloads, "Watching");
        }
        catch { }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Watching");
    } }

    // ==================== 类型判断 / 错误提示 ====================

    private static bool IsTextLike(string ext)
    { using (Watching.Common.Trace.Enter("FileItem.IsTextLike")) {
        switch (ext)
        {
            case "txt": case "log": case "md": case "json": case "xml": case "cs": case "js":
            case "ts": case "css": case "html": case "htm": case "ini": case "cfg": case "conf":
            case "csv": case "yml": case "yaml": case "ps1": case "bat": case "cmd": case "sh":
            case "py": case "java": case "c": case "h": case "cpp": case "hpp": case "sql":
            case "properties": case "gitignore": case "":
                return true;
            default:
                return false;
        }
    } }

    private static bool IsImage(string ext)
    { using (Watching.Common.Trace.Enter("FileItem.IsImage")) {
        switch (ext)
        {
            case "png": case "jpg": case "jpeg": case "bmp": case "gif": case "webp":
            case "ico": case "tif": case "tiff":
                return true;
            default:
                return false;
        }
    } }

    private static bool IsMedia(string ext)
    { using (Watching.Common.Trace.Enter("FileItem.IsMedia")) {
        switch (ext)
        {
            case "mp4": case "mkv": case "avi": case "mov": case "wmv": case "flv": case "webm":
            case "mpg": case "mpeg": case "ts": case "m4v":
            case "mp3": case "wav": case "flac": case "aac": case "m4a": case "ogg": case "wma":
                return true;
            default:
                return false;
        }
    } }

    /// <summary>401 = 密码错，403 = 服务端还没授权这台设备（第一次会在服务端弹窗确认）。</summary>
    private void ShowHttpError(FilesHttpException ex, string what)
    { using (Watching.Common.Trace.Enter("FileItem.ShowHttpError")) {
        if (_closed) return;

        StatusText.Text = what + "失败：" + ex.FriendlyMessage;

        // 鉴权/授权失败：别每 5 秒再敲一次服务端，等用户点「刷新」再试
        if (ex.IsUnauthorized || ex.IsForbidden)
        {
            try { _autoRefresh.Stop(); } catch { }
            StatusText.Text += "　（自动刷新已暂停，处理好后点「刷新」）";
        }

        // 自动刷新失败只写状态栏，不弹窗（否则每 5 秒一个对话框）
        if (_silent) return;

        MessageBox.Show(this, what + "失败。\n\n" + ex.FriendlyMessage, "Watching · 文件",
            MessageBoxButton.OK, MessageBoxImage.Warning);
    } }
}

// TracePatch:done
