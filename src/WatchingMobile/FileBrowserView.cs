using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using Log = Android.Util.Log;

namespace Watching.Mobile;

/// <summary>
/// 安卓端的「文件」页：此电脑（盘符卡片）→ 目录列表 → 预览 / 下载。
///
/// 结构和 RecordingView 一样：一个盖在画面上层的 FrameLayout，
/// 由 MainActivity 决定什么时候打开/关闭；数据全部走服务端 /api/files/* 接口。
///
/// 列表每 5 秒自动刷新，**刷新不能丢掉用户正在看的位置**：
/// 用 ListView.FirstVisiblePosition + 第一行的 Top 记住位置，
/// 换完数据再 SetSelectionFromTop 放回去；恢复期间 _restoringScroll = true，
/// 所有滚动事件都不算「用户滑的」，恢复完才把标记清掉。
/// </summary>
public sealed class FileBrowserView : FrameLayout
{
    private const string LogTag = "Watching";
    private const int RefreshMs = 5000;

    /// <summary>
    /// 文本预览一次要多少个字符。服务端的 max 参数单位是**字符**（ReadTextPreview 把 max
    /// 当字符上限，1~200000 截断），不是 KB —— 以前按 KB 传 64，实际只拿到 64 个字符。
    /// 手机上一屏装不下太多，取 50000 足够翻几屏。
    /// </summary>
    private const int TextPreviewChars = 50000;
    private const long ImagePreviewLimit = 24L * 1024 * 1024;

    private static Color ColBg => Color.ParseColor("#0B0E14");
    private static Color ColPanel => Color.ParseColor("#161B26");
    private static Color ColFg => Color.ParseColor("#E6EAF2");
    private static Color ColDim => Color.ParseColor("#98A2B3");
    private static Color ColAccent => Color.ParseColor("#3B82F6");

    /// <summary>用户按了左上角「←」/系统的返回键：由 MainActivity 负责把本页藏起来。</summary>
    public event Action CloseRequested;

    private readonly Context _ctx;
    private readonly Handler _handler = new Handler(Looper.MainLooper);

    private readonly TextView _pathText;
    private readonly TextView _status;
    private readonly Button _upButton;
    private readonly ScrollView _drivesScroll;
    private readonly LinearLayout _drivesBox;
    private readonly LinearLayout _dirPanel;
    private readonly ListView _list;
    private readonly DirAdapter _adapter;

    private FilesApi _api;
    private CancellationTokenSource _cts = new();
    private CancellationTokenSource _downloadCts;

    private List<FsEntry> _entries = new();
    private List<FsDrive> _drives = new();

    private string _currentPath = "";
    private string _parentPath;
    private bool _canGoUp;
    private bool _showingDrives = true;
    private bool _busy;

    // ---- 保持滚动位置 ----
    /// <summary>true = 正在程序性恢复位置，这期间的滚动事件不算用户滑动。</summary>
    private bool _restoringScroll;
    /// <summary>用户亲手滑过（只有这时才用记下来的位置覆盖当前视图）。</summary>
    private bool _userScrolled;
    private int _savedFirst;
    private int _savedTop;

    private readonly Java.Lang.Runnable _autoRefresh;

    public FileBrowserView(Context context) : base(context)
    {
        _ctx = context;
        SetBackgroundColor(ColBg);
        Visibility = ViewStates.Gone;
        Clickable = true;           // 挡住下面的画面，别让点击穿透

        var root = new LinearLayout(context) { Orientation = Orientation.Vertical };
        AddView(root, new LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));

        // ---------------- 顶栏 ----------------
        var header = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetBackgroundColor(ColPanel);
        header.SetPadding(Dp(12), Dp(8), Dp(8), Dp(8));

        var title = new TextView(context) { Text = "📁 文件" };
        title.SetTextColor(ColFg);
        title.SetTextSize(Android.Util.ComplexUnitType.Sp, 16f);
        title.SetTypeface(null, TypefaceStyle.Bold);
        header.AddView(title, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent) { Weight = 1f });

        var refresh = FlatButton("刷新");
        refresh.Click += async (_, _) => { RestartAutoRefresh(); await RefreshAsync(showStatus: true); };
        header.AddView(refresh);

        var close = FlatButton("关闭");
        close.Click += (_, _) => CloseRequested?.Invoke();
        header.AddView(close);
        root.AddView(header, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        // ---------------- 路径行 ----------------
        var pathBar = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        pathBar.SetGravity(GravityFlags.CenterVertical);
        pathBar.SetPadding(Dp(8), Dp(2), Dp(8), Dp(2));

        _upButton = FlatButton("← 上一级");
        _upButton.Click += async (_, _) => { RestartAutoRefresh(); await GoUpAsync(); };
        pathBar.AddView(_upButton);

        var drivesButton = FlatButton("此电脑");
        drivesButton.Click += async (_, _) => { RestartAutoRefresh(); await LoadDrivesAsync(); };
        pathBar.AddView(drivesButton);

        _pathText = new TextView(context) { Text = "" };
        _pathText.SetTextColor(ColDim);
        _pathText.SetTextSize(Android.Util.ComplexUnitType.Sp, 11.5f);
        _pathText.Ellipsize = Android.Text.TextUtils.TruncateAt.Middle;
        _pathText.SetSingleLine(true);
        _pathText.SetPadding(Dp(8), 0, 0, 0);
        pathBar.AddView(_pathText, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent) { Weight = 1f });
        root.AddView(pathBar, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        // ---------------- 内容：盘符卡片 / 目录列表 ----------------
        var content = new FrameLayout(context);
        root.AddView(content, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0) { Weight = 1f });

        _drivesScroll = new ScrollView(context);
        _drivesBox = new LinearLayout(context) { Orientation = Orientation.Vertical };
        _drivesBox.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
        _drivesScroll.AddView(_drivesBox,
            new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
        content.AddView(_drivesScroll,
            new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));

        _dirPanel = new LinearLayout(context) { Orientation = Orientation.Vertical };
        _dirPanel.Visibility = ViewStates.Gone;
        content.AddView(_dirPanel,
            new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));

        _adapter = new DirAdapter(this, context, () => _entries);
        _list = new ListView(context) { Adapter = _adapter, DividerHeight = 1 };
        _list.SetBackgroundColor(ColBg);
        _list.ItemClick += (_, e) =>
        {
            if (e.Position < 0 || e.Position >= _entries.Count) return;
            RestartAutoRefresh();
            _ = OnEntryClickAsync(_entries[e.Position]);
        };
        _list.ScrollStateChanged += (_, e) =>
        {
            // 程序性恢复中：不是用户滑的，别记
            if (_restoringScroll) return;

            if (e.ScrollState == ScrollState.Idle)
            {
                RecordScroll();          // 手抬起来/惯性停了：把这时的位置记下来
            }
            else
            {
                _userScrolled = true;    // 用户正在滑
            }
        };
        _dirPanel.AddView(_list,
            new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0) { Weight = 1f });

        // ---------------- 状态行 ----------------
        _status = new TextView(context) { Text = "" };
        _status.SetTextColor(ColDim);
        _status.SetTextSize(Android.Util.ComplexUnitType.Sp, 11.5f);
        _status.SetPadding(Dp(12), Dp(6), Dp(12), Dp(6));
        root.AddView(_status, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        _autoRefresh = new Java.Lang.Runnable(() =>
        {
            if (Visibility == ViewStates.Visible) _ = RefreshAsync(showStatus: false);
            _handler.PostDelayed(_autoRefresh, RefreshMs);
        });
    }

    private int Dp(float value) => (int)(value * _ctx.Resources.DisplayMetrics.Density + 0.5f);

    private Button FlatButton(string text)
    {
        var b = new Button(_ctx) { Text = text };
        b.SetTextColor(ColFg);
        b.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        b.SetBackgroundColor(Android.Graphics.Color.ParseColor("#232A36"));
        b.SetPadding(Dp(9), Dp(4), Dp(9), Dp(4));
        b.SetMinWidth(0);
        b.SetMinimumWidth(0);
        b.SetMinHeight(0);
        b.SetMinimumHeight(0);
        b.SetAllCaps(false);
        return b;
    }

    // ==================== 对外接口 ====================

    /// <summary>打开文件页（带上当前连接用的地址/密码重新建 HTTP 客户端）。</summary>
    public void Open(string host, int port, string password)
    {
        if (string.IsNullOrEmpty(host)) return;

        try { _cts.Cancel(); } catch { }
        try { _api?.Dispose(); } catch { }

        _api = new FilesApi(host, port, password ?? "");
        _cts = new CancellationTokenSource();
        _entries = new List<FsEntry>();
        _drives = new List<FsDrive>();
        _currentPath = "";
        _parentPath = null;
        _canGoUp = false;
        _userScrolled = false;
        _adapter.NotifyDataSetChanged();
        _status.Text = "正在读取磁盘列表…";

        Visibility = ViewStates.Visible;
        _ = LoadDrivesAsync();

        try { _handler.RemoveCallbacks(_autoRefresh); } catch { }
        _handler.PostDelayed(_autoRefresh, RefreshMs);
    }

    /// <summary>退到后台：停掉自动刷新（别在后台耗电/耗流量）。</summary>
    public void PauseRefresh()
    {
        try { _handler.RemoveCallbacks(_autoRefresh); } catch { }
    }

    /// <summary>回到前台：恢复 5 秒自动刷新。</summary>
    public void ResumeRefresh()
    {
        if (Visibility != ViewStates.Visible) return;
        try { _handler.RemoveCallbacks(_autoRefresh); } catch { }
        _handler.PostDelayed(_autoRefresh, RefreshMs);
    }

    /// <summary>被关掉（返回键 / 断开连接）：取消在途请求、停刷新。</summary>
    public void Close()
    {
        Visibility = ViewStates.Gone;
        try { _handler.RemoveCallbacks(_autoRefresh); } catch { }
        try { _downloadCts?.Cancel(); } catch { }
        try { _cts.Cancel(); } catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _cts.Cancel(); } catch { }
            try { _downloadCts?.Cancel(); } catch { }
            try { _handler.RemoveCallbacksAndMessages(null); } catch { }
            try { _api?.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }

    // ==================== 刷新 ====================

    private async Task RefreshAsync(bool showStatus)
    {
        if (_api == null || _busy) return;

        // 下载/预览进行中不动列表，免得把用户正在看的东西刷掉
        if (_downloadCts != null) return;

        if (_showingDrives) await LoadDrivesAsync();
        else await LoadDirAsync(_currentPath, showStatus: showStatus);
    }

    /// <summary>用户自己点了按钮/换了目录：把（可能因为鉴权失败被暂停的）自动刷新接回来。</summary>
    private void RestartAutoRefresh()
    {
        if (Visibility != ViewStates.Visible) return;
        try
        {
            _handler.RemoveCallbacks(_autoRefresh);
            _handler.PostDelayed(_autoRefresh, RefreshMs);
        }
        catch { }
    }

    /// <summary>401/403：别再每 5 秒敲一次服务端，等用户点「刷新」再试。</summary>
    private void PauseAutoRefreshForAuth()
    {
        try { _handler.RemoveCallbacks(_autoRefresh); } catch { }
    }

    private async Task LoadDrivesAsync()
    {
        if (_api == null || _busy) return;
        _busy = true;

        int keepScrollY = 0;
        try { keepScrollY = _drivesScroll.ScrollY; } catch { }

        try
        {
            if (_drives.Count == 0) _status.Text = "正在读取磁盘列表…";

            var drives = await _api.GetDrivesAsync(_cts.Token);
            _drives = drives ?? new List<FsDrive>();

            BuildDriveCards();
            ShowDrives();

            _status.Text = _drives.Count == 0
                ? "服务端没有返回任何磁盘"
                : _drives.Count + " 个磁盘 · 点一下进去（每 5 秒自动刷新可用空间）";
        }
        catch (System.OperationCanceledException) { }
        catch (FilesApiException ex)
        {
            _status.Text = ex.FriendlyMessage;
            if (ex.IsUnauthorized || ex.IsForbidden) PauseAutoRefreshForAuth();
        }
        catch (Exception ex)
        {
            _status.Text = "读取磁盘列表失败：" + ex.Message + "\n请确认服务端在运行、手机和电脑在同一个 WiFi。";
            Log.Warn(LogTag, "读取磁盘列表失败: " + ex);
        }
        finally
        {
            _busy = false;
            try
            {
                int y = keepScrollY;
                _handler.Post(() => { try { _drivesScroll.ScrollTo(0, y); } catch { } });
            }
            catch { }
        }
    }

    private async Task LoadDirAsync(string path, bool showStatus)
    {
        if (_api == null || _busy) return;
        if (string.IsNullOrEmpty(path)) { await LoadDrivesAsync(); return; }

        _busy = true;
        bool sameDir = !_showingDrives &&
                       string.Equals((_currentPath ?? "").TrimEnd('\\'), (path ?? "").TrimEnd('\\'),
                           StringComparison.OrdinalIgnoreCase);

        if (showStatus || !sameDir) _status.Text = "正在读取 " + path + " …";

        try
        {
            var listing = await _api.GetFilesAsync(path, _cts.Token);

            _currentPath = string.IsNullOrEmpty(listing.path) ? path : listing.path;

            // 上一级 / 能不能往上：服务端说了算（canUp / parent，不是 canGoUp）
            _parentPath = listing.parent;
            _canGoUp = listing.canUp;
            _pathText.Text = _currentPath;
            _upButton.Text = string.IsNullOrEmpty(_parentPath) ? "← 此电脑" : "← 上一级";

            var newEntries = listing.entries ?? new List<FsEntry>();
            bool sameShape = sameDir && SameShape(newEntries, _entries);
            _entries = newEntries;

            ShowDir();
            ApplyEntries(sameShape);

            int dirs = 0;
            foreach (var entry in newEntries) if (entry.IsDirectory) dirs++;
            _status.Text = newEntries.Count == 0
                ? "这个目录是空的"
                : newEntries.Count + " 项（" + dirs + " 个文件夹 / " + (newEntries.Count - dirs) + " 个文件）" +
                  " · 点文件名看预览或下载";
        }
        catch (System.OperationCanceledException) { }
        catch (FilesApiException ex)
        {
            _status.Text = ex.FriendlyMessage;
            if (ex.IsUnauthorized || ex.IsForbidden) PauseAutoRefreshForAuth();
        }
        catch (Exception ex)
        {
            _status.Text = "读取目录失败：" + ex.Message;
            Log.Warn(LogTag, "读取目录失败: " + ex);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// 把新数据放进列表。
    /// 形状一样（同一个目录、文件没增删）就只重画可见行，连 NotifyDataSetChanged 都不发 ——
    /// 列表的滚动位置一个像素都不会动；形状变了才通知适配器，然后显式恢复位置。
    /// </summary>
    private void ApplyEntries(bool sameShape)
    {
        if (sameShape)
        {
            RefreshVisibleRows();
            return;
        }

        // 用户亲手滑过就用他滑到的位置，否则用当前屏幕上真实的位置（同一次刷新里两者通常一样）
        int first = _userScrolled ? _savedFirst : SafeFirstVisible();
        int top = _userScrolled ? _savedTop : SafeFirstTop();

        _restoringScroll = true;     // 先立标记：NotifyDataSetChanged 引起的滚动事件都要忽略
        try { _adapter.NotifyDataSetChanged(); } catch { }

        _handler.Post(() =>
        {
            try { _list.SetSelectionFromTop(first, top); } catch { }

            // 再等一次消息循环（布局做完）补一次，然后才允许记录用户的滚动
            _handler.Post(() =>
            {
                try { _list.SetSelectionFromTop(first, top); } catch { }
                _restoringScroll = false;
                _userScrolled = false;
            });
        });
    }

    private void RefreshVisibleRows()
    {
        try
        {
            int first = _list.FirstVisiblePosition;
            for (int i = 0; i < _list.ChildCount; i++)
            {
                if (!(_list.GetChildAt(i) is LinearLayout row) || row.ChildCount < 2) continue;

                int position = first + i;
                if (position < 0 || position >= _entries.Count) continue;

                if (row.GetChildAt(0) is TextView title) title.Text = TitleOf(_entries[position]);
                if (row.GetChildAt(1) is TextView meta) meta.Text = MetaOf(_entries[position]);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, "刷新可见行失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 用户亲手滚动时记下位置（只有这时才允许用记下来的位置覆盖当前视图）。
    /// 位置在顶部就不算「滑过」—— 列表刚建好/换目录时系统也会发一次 Idle，
    /// 不能把它当成用户滑到顶然后一直把列表钉在顶部。
    /// </summary>
    private void RecordScroll()
    {
        if (_restoringScroll || _showingDrives) return;
        try
        {
            _savedFirst = _list.FirstVisiblePosition;
            var first = _list.GetChildAt(0);
            _savedTop = first?.Top ?? 0;
            _userScrolled = _savedFirst > 0 || _savedTop != 0;
        }
        catch { }
    }

    private int SafeFirstVisible()
    {
        try { return _list.FirstVisiblePosition; } catch { return 0; }
    }

    private int SafeFirstTop()
    {
        try { return _list.GetChildAt(0)?.Top ?? 0; } catch { return 0; }
    }

    private static bool SameShape(List<FsEntry> a, List<FsEntry> b)
    {
        if (a == null || b == null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].name, b[i].name, StringComparison.Ordinal)) return false;
            if (a[i].IsDirectory != b[i].IsDirectory) return false;
        }
        return true;
    }

    // ==================== 界面切换 ====================

    private void ShowDrives()
    {
        _showingDrives = true;
        _drivesScroll.Visibility = ViewStates.Visible;
        _dirPanel.Visibility = ViewStates.Gone;
        _pathText.Text = "此电脑";
        _upButton.Text = "← 上一级";
    }

    private void ShowDir()
    {
        _showingDrives = false;
        _drivesScroll.Visibility = ViewStates.Gone;
        _dirPanel.Visibility = ViewStates.Visible;
    }

    private async Task GoUpAsync()
    {
        if (_showingDrives) return;

        string parent = _parentPath;
        if (!_canGoUp || string.IsNullOrEmpty(parent)) { await LoadDrivesAsync(); return; }
        await LoadDirAsync(parent, showStatus: true);
    }

    // ==================== 盘符卡片 ====================

    private void BuildDriveCards()
    {
        _drivesBox.RemoveAllViews();

        if (_drives.Count == 0)
        {
            var empty = new TextView(_ctx) { Text = "服务端没有返回任何磁盘" };
            empty.SetTextColor(ColDim);
            empty.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
            empty.SetPadding(Dp(4), Dp(8), Dp(4), Dp(8));
            _drivesBox.AddView(empty);
            return;
        }

        foreach (var drive in _drives)
        {
            var card = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
            card.SetBackgroundColor(ColPanel);
            card.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));

            var top = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
            top.SetGravity(GravityFlags.CenterVertical);

            var name = new TextView(_ctx) { Text = drive.NameText };
            name.SetTextColor(ColFg);
            name.SetTextSize(Android.Util.ComplexUnitType.Sp, 17f);
            name.SetTypeface(null, TypefaceStyle.Bold);
            top.AddView(name, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent) { Weight = 1f });

            var info = new TextView(_ctx) { Text = string.IsNullOrEmpty(drive.format) ? drive.LabelText : drive.LabelText + " · " + drive.format };
            info.SetTextColor(ColDim);
            info.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
            top.AddView(info);
            card.AddView(top, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

            var bar = new ProgressBar(_ctx, null, Android.Resource.Attribute.ProgressBarStyleHorizontal);
            bar.Max = 1000;
            bar.Progress = (int)Math.Round(drive.UsedPercentValue * 10);
            var barLp = new LinearLayout.LayoutParams(LayoutParams.MatchParent, Dp(6));
            barLp.TopMargin = Dp(9);
            card.AddView(bar, barLp);

            // 容量字段是 totalBytes / freeBytes（不是 total / free）；服务端还给了格式化好的 *_Text
            string freeSpace = string.IsNullOrEmpty(drive.freeText)
                ? RecSegment.FormatSize(drive.freeBytes) : drive.freeText;
            string totalSpace = string.IsNullOrEmpty(drive.totalText)
                ? RecSegment.FormatSize(drive.totalBytes) : drive.totalText;

            var space = new TextView(_ctx)
            {
                Text = "可用 " + freeSpace + " / 共 " + totalSpace +
                       "（已用 " + drive.UsedPercentValue.ToString("0.#") + "%）"
            };
            space.SetTextColor(ColDim);
            space.SetTextSize(Android.Util.ComplexUnitType.Sp, 11.5f);
            var spaceLp = new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent);
            spaceLp.TopMargin = Dp(6);
            card.AddView(space, spaceLp);

            string target = drive.name;
            card.Click += (_, _) => { RestartAutoRefresh(); _ = LoadDirAsync(target, showStatus: true); };

            var cardLp = new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent);
            cardLp.BottomMargin = Dp(10);
            _drivesBox.AddView(card, cardLp);
        }
    }

    // ==================== 点击：进目录 / 预览 ====================

    private async Task OnEntryClickAsync(FsEntry entry)
    {
        if (entry == null) return;

        if (entry.IsDirectory)
        {
            await LoadDirAsync(PathOf(entry), showStatus: true);
            return;
        }

        string ext = ExtOf(entry);

        // 文本：问服务端要前 TextPreviewChars 个字符（二进制服务端返回 415，会得到 null）
        if (IsTextLike(ext))
        {
            try
            {
                _status.Text = "正在读取文本预览…";
                string text = await _api.GetTextPreviewAsync(PathOf(entry), TextPreviewChars, _cts.Token);
                if (text != null)
                {
                    _status.Text = "文本预览：" + entry.name;
                    ShowTextPreview(entry, text);
                    return;
                }
            }
            catch (System.OperationCanceledException) { return; }
            catch (FilesApiException ex)
            {
                _status.Text = ex.FriendlyMessage;
                Toast.MakeText(_ctx, ex.FriendlyMessage, ToastLength.Long).Show();
                return;
            }
            catch (Exception ex)
            {
                Log.Warn(LogTag, "读取文本预览失败: " + ex.Message);
            }
        }

        if (IsImage(ext)) { _ = ShowImagePreviewAsync(entry); return; }

        if (IsMedia(ext)) { AskAndDownload(entry, "「" + entry.name + "」是音视频文件，手机里要看就得先下载到「下载/Watching」。"); return; }

        AskAndDownload(entry, "「" + entry.name + "」客户端预览不了。");
    }

    private async Task ShowImagePreviewAsync(FsEntry entry)
    {
        _status.Text = "正在下载图片预览…";
        try
        {
            string path = PathOf(entry);
            var bytes = await _api.DownloadBytesAsync(path, ImagePreviewLimit, _cts.Token);
            if (bytes == null)
            {
                _status.Text = "图片太大，预览不了";
                AskAndDownload(entry, "这张图片太大，预览不了。");
                return;
            }

            int maxDim = Math.Max(1024, _ctx.Resources.DisplayMetrics.WidthPixels);
            Bitmap bitmap = null;
            try { bitmap = await Task.Run(() => DecodeSampled(bytes, maxDim)); }
            catch (Exception ex) { Log.Warn(LogTag, "解码预览图片失败: " + ex.Message); }

            if (bitmap == null)
            {
                _status.Text = "这张图片解不开";
                AskAndDownload(entry, "这张图片解不开。");
                return;
            }

            _status.Text = "图片预览：" + entry.name;
            ShowImageDialog(entry, bitmap);
        }
        catch (System.OperationCanceledException) { }
        catch (FilesApiException ex)
        {
            _status.Text = ex.FriendlyMessage;
            Toast.MakeText(_ctx, ex.FriendlyMessage, ToastLength.Long).Show();
        }
        catch (Exception ex)
        {
            _status.Text = "图片预览失败：" + ex.Message;
            Log.Warn(LogTag, "图片预览失败: " + ex.Message);
        }
    }

    private static Bitmap DecodeSampled(byte[] bytes, int maxDim)
    {
        var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, bounds);

        int width = bounds.OutWidth;
        int height = bounds.OutHeight;
        int sample = 1;
        while (maxDim > 0 && (width / sample > maxDim || height / sample > maxDim)) sample *= 2;

        var options = new BitmapFactory.Options { InSampleSize = sample };
        return BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, options);
    }

    /// <summary>文本预览：只读、可选中、等宽字体（前 64KB，服务端截断）。</summary>
    private void ShowTextPreview(FsEntry entry, string text)
    {
        var activity = _ctx as Activity;
        if (activity == null) return;

        var box = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
        box.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));

        var detail = new TextView(_ctx)
        {
            Text = (text ?? "").Length + " 字符（最多 " + TextPreviewChars + "，服务端按字符截断）\n" +
                   PathOf(entry)
        };
        detail.SetTextColor(ColDim);
        detail.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        box.AddView(detail, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        var content = new TextView(_ctx) { Text = text ?? "" };
        content.SetTextColor(ColFg);
        content.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        content.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
        content.SetTextIsSelectable(true);
        var contentLp = new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent);
        contentLp.TopMargin = Dp(6);
        box.AddView(content, contentLp);

        var scroll = new ScrollView(_ctx);
        scroll.AddView(box);

        new AlertDialog.Builder(_ctx)
            .SetTitle("📄 " + entry.name)
            .SetView(scroll)
            .SetPositiveButton("关闭", (_, _) => { })
            .SetNeutralButton("下载", (_, _) => AskAndDownload(entry, "要下载「" + entry.name + "」吗？"))
            .Show();
    }

    private void ShowImageDialog(FsEntry entry, Bitmap bitmap)
    {
        var activity = _ctx as Activity;
        if (activity == null) return;

        var dialog = new Dialog(activity);
        var root = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        root.SetBackgroundColor(Color.ParseColor("#0B0E13"));
        root.SetPadding(Dp(6), Dp(6), Dp(6), Dp(6));

        var title = new TextView(activity) { Text = entry.name };
        title.SetTextColor(ColFg);
        title.SetTextSize(Android.Util.ComplexUnitType.Sp, 13f);
        title.SetSingleLine(true);
        title.Ellipsize = Android.Text.TextUtils.TruncateAt.Middle;
        root.AddView(title, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        var image = new ImageView(activity);
        image.SetImageBitmap(bitmap);
        image.SetScaleType(ImageView.ScaleType.FitCenter);
        image.SetBackgroundColor(Color.Black);
        root.AddView(image, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0) { Weight = 1f });

        var row = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(0, Dp(4), 0, 0);

        var close = FlatButton("关闭");
        close.Click += (_, _) => dialog.Dismiss();
        row.AddView(close);

        var download = FlatButton("下载");
        download.Click += (_, _) =>
        {
            dialog.Dismiss();
            AskAndDownload(entry, "要下载「" + entry.name + "」到「下载/Watching」吗？");
        };
        row.AddView(download);
        root.AddView(row, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        dialog.SetContentView(root);
        dialog.SetOnDismissListener(new DismissListener(() => { try { bitmap?.Recycle(); } catch { } }));
        dialog.Show();
    }

    private sealed class DismissListener : Java.Lang.Object, IDialogInterfaceOnDismissListener
    {
        private readonly Action _callback;
        public DismissListener(Action callback) { _callback = callback; }
        public void OnDismiss(IDialogInterface dialog) => _callback?.Invoke();
    }

    // ==================== 下载 ====================

    private void AskAndDownload(FsEntry entry, string question)
    {
        if (entry == null) return;

        new AlertDialog.Builder(_ctx)
            .SetTitle("下载到「下载/Watching」")
            .SetMessage(question + "\n\n大小 " + RecSegment.FormatSize(entry.size) + "，会直接流式写入手机存储。")
            .SetPositiveButton("下载", (_, _) => DownloadEntry(entry))
            .SetNegativeButton("取消", (_, _) => { })
            .Show();
    }

    private void DownloadEntry(FsEntry entry)
    {
        if (entry == null || _api == null) return;

        if (_downloadCts != null)
        {
            Toast.MakeText(_ctx, "已经有一个下载在进行", ToastLength.Short).Show();
            return;
        }

        // Android 7~9 写公共下载目录要存储权限：先交给 Activity 申请，
        // 授权成功后它会回调进来再下一次（这次先不下）
        var activity = _ctx as MainActivity;
        if (activity != null && !activity.EnsureStoragePermission(() => StartDownload(entry)))
        {
            _status.Text = "等待存储权限…";
            return;
        }

        StartDownload(entry);
    }

    private void StartDownload(FsEntry entry)
    {
        if (_api == null || entry == null || _downloadCts != null) return;

        var cts = new CancellationTokenSource();
        _downloadCts = cts;
        _status.Text = "正在下载 " + entry.name + " …";
        _ = RunDownloadAsync(entry, cts);
    }

    private async Task RunDownloadAsync(FsEntry entry, CancellationTokenSource cts)
    {
        string saved = null;
        long lastReport = 0;
        string path = PathOf(entry);

        try
        {
            saved = await FileDownloader.DownloadAsync(_ctx, _api, path, (received, total) =>
            {
                // 后台线程回调：300ms 才回一次 UI，别把界面刷爆
                long now = Android.OS.SystemClock.ElapsedRealtime();
                if (now - lastReport < 300) return;
                lastReport = now;

                string text = total > 0
                    ? "正在下载 " + entry.name + " · " + (received * 100 / total) + "% · " +
                      RecSegment.FormatSize(received) + " / " + RecSegment.FormatSize(total)
                    : "正在下载 " + entry.name + " · " + RecSegment.FormatSize(received);

                _handler.Post(() => _status.Text = text);
            }, cts.Token);
        }
        catch (System.OperationCanceledException) { }
        catch (Exception ex) { Log.Warn(LogTag, "下载失败: " + ex.Message); }
        finally
        {
            _downloadCts = null;
            try { cts.Dispose(); } catch { }
        }

        _handler.Post(() =>
        {
            if (saved == null)
            {
                _status.Text = "下载失败（检查存储权限 / 网络后重试）";
                Toast.MakeText(_ctx, "下载失败", ToastLength.Long).Show();
            }
            else
            {
                _status.Text = "已下载到 " + saved;
                Toast.MakeText(_ctx, "已保存到 " + saved, ToastLength.Long).Show();
            }
        });
    }

    // ==================== 小工具 ====================

    private static string Combine(string dir, string name)
    {
        if (string.IsNullOrEmpty(name)) return dir ?? "";
        if (string.IsNullOrEmpty(dir)) return name;
        if (dir.EndsWith("\\", StringComparison.Ordinal) || dir.EndsWith("/", StringComparison.Ordinal))
            return dir + name;
        return dir + "\\" + name;
    }

    /// <summary>
    /// 一项的完整路径：服务端 entries[] 里已经带了 path，优先用它；
    /// 只有老服务端没给 path 时才用「当前目录 + 名字」拼。
    /// </summary>
    private string PathOf(FsEntry entry)
    {
        if (entry == null) return _currentPath ?? "";
        if (!string.IsNullOrEmpty(entry.path)) return entry.path;
        return Combine(_currentPath, entry.name);
    }

    private static string ExtOf(FsEntry entry)
    {
        if (entry == null) return "";
        string ext = (entry.ext ?? "").Trim();
        if (ext.Length == 0)
        {
            int cut = (entry.name ?? "").LastIndexOf('.');
            if (cut >= 0 && cut < entry.name.Length - 1) ext = entry.name.Substring(cut + 1);
        }
        if (ext.StartsWith(".", StringComparison.Ordinal)) ext = ext.Substring(1);
        return ext.ToLowerInvariant();
    }

    private static string TitleOf(FsEntry entry)
    {
        if (entry == null) return "";
        if (entry.IsDirectory) return "📁  " + entry.name;
        return IconOf(ExtOf(entry)) + "  " + entry.name;
    }

    private static string MetaOf(FsEntry entry)
    {
        if (entry == null) return "";
        string time = FormatTime(entry.modified);
        if (entry.IsDirectory) return string.IsNullOrEmpty(time) ? "文件夹" : "文件夹 · " + time;
        return RecSegment.FormatSize(entry.size) + (string.IsNullOrEmpty(time) ? "" : " · " + time);
    }

    private static string IconOf(string ext)
    {
        switch (ext)
        {
            case "png": case "jpg": case "jpeg": case "bmp": case "gif": case "webp": case "heic":
                return "🖼";
            case "mp4": case "mkv": case "avi": case "mov": case "webm": case "3gp": case "ts":
                return "🎬";
            case "mp3": case "wav": case "flac": case "aac": case "m4a": case "ogg": case "amr":
                return "🎵";
            case "zip": case "rar": case "7z": case "gz": case "tar": case "apk":
                return "📦";
            default:
                return "📄";
        }
    }

    private static string FormatTime(string iso)
    {
        if (string.IsNullOrEmpty(iso)) return "";
        if (DateTime.TryParse(iso, System.Globalization.CultureInfo.CurrentCulture,
                System.Globalization.DateTimeStyles.None, out var time))
            return time.ToString("MM-dd HH:mm");
        return "";
    }

    private static bool IsTextLike(string ext)
    {
        switch (ext)
        {
            case "txt": case "log": case "md": case "json": case "xml": case "cs": case "js":
            case "css": case "html": case "htm": case "ini": case "cfg": case "conf": case "csv":
            case "yml": case "yaml": case "ps1": case "bat": case "cmd": case "sh": case "py":
            case "java": case "c": case "h": case "cpp": case "sql": case "properties": case "":
                return true;
            default:
                return false;
        }
    }

    private static bool IsImage(string ext)
    {
        switch (ext)
        {
            case "png": case "jpg": case "jpeg": case "bmp": case "gif": case "webp": case "heic":
                return true;
            default:
                return false;
        }
    }

    private static bool IsMedia(string ext)
    {
        switch (ext)
        {
            case "mp4": case "mkv": case "avi": case "mov": case "webm": case "3gp": case "ts":
            case "flv": case "wmv": case "mp3": case "wav": case "flac": case "aac": case "m4a":
            case "ogg": case "amr": case "wma":
                return true;
            default:
                return false;
        }
    }

    // ==================== 列表适配器 ====================

    private sealed class DirAdapter : BaseAdapter
    {
        private readonly FileBrowserView _owner;
        private readonly Context _ctx;
        private readonly Func<List<FsEntry>> _get;

        public DirAdapter(FileBrowserView owner, Context ctx, Func<List<FsEntry>> get)
        {
            _owner = owner;
            _ctx = ctx;
            _get = get;
        }

        public override int Count => _get().Count;

        public override Java.Lang.Object GetItem(int position) => null;

        public override long GetItemId(int position) => position;

        public override View GetView(int position, View convertView, ViewGroup parent)
        {
            var list = _get();
            if (position < 0 || position >= list.Count) return convertView ?? new View(_ctx);
            var entry = list[position];

            LinearLayout root;
            TextView title, meta;
            if (convertView is LinearLayout existing && existing.ChildCount == 2)
            {
                root = existing;
                title = (TextView)root.GetChildAt(0);
                meta = (TextView)root.GetChildAt(1);
            }
            else
            {
                root = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
                root.SetPadding(_owner.Dp(14), _owner.Dp(10), _owner.Dp(14), _owner.Dp(10));
                root.SetBackgroundColor(ColBg);

                title = new TextView(_ctx);
                title.SetTextColor(ColFg);
                title.SetTextSize(Android.Util.ComplexUnitType.Sp, 15f);
                title.SetSingleLine(true);
                title.Ellipsize = Android.Text.TextUtils.TruncateAt.Middle;
                root.AddView(title, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

                meta = new TextView(_ctx);
                meta.SetTextColor(ColDim);
                meta.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
                root.AddView(meta, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
            }

            title.Text = TitleOf(entry);
            meta.Text = MetaOf(entry);
            return root;
        }
    }
}
