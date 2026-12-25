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
/// 安卓端的「任务管理器」页（#16）：服务端进程列表 + 切换到前台 / 最小化 / 结束进程。
///
/// 结构和 FileBrowserView 一样：一个盖在画面上层的 FrameLayout，
/// 由 MainActivity 决定什么时候打开/关闭；数据全部走服务端 /api/tasks 接口
/// （Basic 鉴权，第一次访问服务端会弹窗让电脑那边确认一次）。
///
/// 列表每 2 秒自动刷新，**刷新不能丢掉用户正在看的位置**：
///   * 形状没变（PID 顺序一样）→ 只重画可见行，连 NotifyDataSetChanged 都不发，
///     滚动位置一个像素都不会动；
///   * 形状变了（进程增减 / 换排序）→ 记下 FirstVisiblePosition + 第一行的 Top，
///     NotifyDataSetChanged 之后用 SetSelectionFromTop 放回去；
///     恢复期间 _restoringScroll = true，所有滚动事件都不算「用户滑的」。
/// </summary>
public sealed class TaskManagerView : FrameLayout
{
    private const string LogTag = "Watching";

    /// <summary>自动刷新间隔（需求：2 秒，比文件页的 5 秒勤，CPU / 内存要跟得上）。</summary>
    private const int RefreshMs = 2000;

    /// <summary>403 的统一说法（和状态行旁边那个「重试」按钮配套）。</summary>
    private const string AuthHint = RemoteToolsApiException.ForbiddenHint;

    // 配色照需求给的规范色值
    private static Color ColBg => Color.ParseColor("#0B0E13");
    private static Color ColPanel => Color.ParseColor("#0E1116");
    private static Color ColBorder => Color.ParseColor("#232A36");
    private static Color ColFg => Color.ParseColor("#E6EAF2");
    private static Color ColDim => Color.ParseColor("#98A2B3");
    private static Color ColAccent => Color.ParseColor("#3B82F6");

    /// <summary>排序按钮点一次换一种：CPU → 内存 → 进程名（对应服务端的 sort=cpu|mem|name）。</summary>
    private static readonly string[] SortValues = { "cpu", "mem", "name" };
    private static readonly string[] SortNames = { "CPU", "内存", "进程名" };

    /// <summary>用户按了顶栏「关闭」/ 系统的返回键：由 MainActivity 负责把本页藏起来。</summary>
    public event Action CloseRequested;

    private readonly Context _ctx;
    private readonly Handler _handler = new Handler(Looper.MainLooper);

    private readonly Button _sortButton;
    private readonly ListView _list;
    private readonly TaskAdapter _adapter;
    private readonly TextView _status;
    private readonly Button _retry;

    private RemoteToolsApi _api;
    private CancellationTokenSource _cts = new();

    private List<TaskProcessInfo> _items = new();
    private int _sortIndex;
    private bool _busy;

    /// <summary>true = 上一次是 401/403，自动刷新已经停了，等用户点「重试」（读成功一次就清掉）。</summary>
    private bool _authBlocked;

    // ---- 保持滚动位置（和 FileBrowserView 完全一套） ----
    /// <summary>true = 正在程序性恢复位置，这期间的滚动事件不算用户滑动。</summary>
    private bool _restoringScroll;

    /// <summary>用户亲手滑过（只有这时才用记下来的位置覆盖当前视图）。</summary>
    private bool _userScrolled;

    private int _savedFirst;
    private int _savedTop;

    private readonly Java.Lang.Runnable _autoRefresh;

    public TaskManagerView(Context context) : base(context)
    {
        _ctx = context;
        SetBackgroundColor(ColBg);
        Visibility = ViewStates.Gone;
        Clickable = true;           // 挡住下面的画面，别让点击穿透

        var root = new LinearLayout(context) { Orientation = Orientation.Vertical };
        AddView(root, new LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));

        // ---------------- 顶栏：标题 + 排序 + 刷新 + 关闭 ----------------
        var header = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetBackgroundColor(ColPanel);
        header.SetPadding(Dp(12), Dp(8), Dp(8), Dp(8));

        var title = new TextView(context) { Text = "📋 任务管理器" };
        title.SetTextColor(ColFg);
        title.SetTextSize(Android.Util.ComplexUnitType.Sp, 16f);
        title.SetTypeface(null, TypefaceStyle.Bold);
        title.SetSingleLine(true);
        header.AddView(title, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent) { Weight = 1f });

        _sortButton = FlatButton("排序:" + SortNames[0]);
        _sortButton.Click += async (_, _) => await CycleSortAsync();
        header.AddView(_sortButton);

        var refresh = FlatButton("刷新");
        refresh.Click += async (_, _) => { RestartAutoRefresh(); await RefreshAsync(showStatus: true); };
        header.AddView(refresh);

        var close = FlatButton("关闭");
        close.Click += (_, _) => CloseRequested?.Invoke();
        header.AddView(close);

        root.AddView(header, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        // ---------------- 列表 ----------------
        _adapter = new TaskAdapter(this, context, () => _items);
        _list = new ListView(context) { Adapter = _adapter, DividerHeight = 1 };
        _list.SetBackgroundColor(ColBg);
        _list.ItemClick += (_, e) =>
        {
            if (e.Position < 0 || e.Position >= _items.Count) return;
            ShowActions(_items[e.Position]);
        };
        _list.ScrollStateChanged += (_, e) =>
        {
            // 程序性恢复中：不是用户滑的，别记
            if (_restoringScroll) return;

            if (e.ScrollState == ScrollState.Idle) RecordScroll();   // 手抬起来/惯性停了：记位置
            else _userScrolled = true;                               // 用户正在滑
        };
        root.AddView(_list, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0) { Weight = 1f });

        // ---------------- 状态行（403 时旁边多一个「重试」） ----------------
        var statusRow = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        statusRow.SetGravity(GravityFlags.CenterVertical);
        statusRow.SetPadding(Dp(12), Dp(6), Dp(8), Dp(6));
        statusRow.SetBackgroundColor(ColPanel);

        _status = new TextView(context) { Text = "" };
        _status.SetTextColor(ColDim);
        _status.SetTextSize(Android.Util.ComplexUnitType.Sp, 11.5f);
        statusRow.AddView(_status, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent) { Weight = 1f });

        _retry = FlatButton("重试");
        _retry.Visibility = ViewStates.Gone;
        _retry.Click += async (_, _) => { RestartAutoRefresh(); await RefreshAsync(showStatus: true); };
        statusRow.AddView(_retry);

        root.AddView(statusRow, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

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
        b.SetBackgroundColor(ColBorder);
        b.SetPadding(Dp(9), Dp(4), Dp(9), Dp(4));
        b.SetMinWidth(0);
        b.SetMinimumWidth(0);
        b.SetMinHeight(0);
        b.SetMinimumHeight(0);
        b.SetAllCaps(false);
        return b;
    }

    // ==================== 对外接口 ====================

    /// <summary>打开任务管理器（带上当前连接用的地址/密码重新建 HTTP 客户端）。</summary>
    public void Open(string host, int port, string password)
    {
        if (string.IsNullOrEmpty(host)) return;

        try { _cts.Cancel(); } catch { }
        try { _api?.Dispose(); } catch { }

        _api = new RemoteToolsApi(host, port, password ?? "") { ClientName = Android.OS.Build.Model };
        _cts = new CancellationTokenSource();

        _items = new List<TaskProcessInfo>();
        _sortIndex = 0;
        _sortButton.Text = "排序:" + SortNames[_sortIndex];
        _userScrolled = false;
        _savedFirst = 0;
        _savedTop = 0;
        _authBlocked = false;
        try { _adapter.NotifyDataSetChanged(); } catch { }
        _status.Text = "正在读取进程列表…";
        ShowRetry(false);

        Visibility = ViewStates.Visible;
        _ = RefreshAsync(showStatus: true);

        RestartAutoRefresh();
    }

    /// <summary>退到后台：停掉 2 秒自动刷新（别在后台耗电/耗流量）。</summary>
    public void PauseRefresh()
    {
        try { _handler.RemoveCallbacks(_autoRefresh); } catch { }
    }

    /// <summary>回到前台：恢复 2 秒自动刷新。</summary>
    public void ResumeRefresh()
    {
        if (Visibility != ViewStates.Visible) return;
        try { _handler.RemoveCallbacks(_autoRefresh); } catch { }
        _handler.PostDelayed(_autoRefresh, RefreshMs);
    }

    /// <summary>被关掉（返回键 / 断开连接）：取消在途请求、停刷新、清空列表。</summary>
    public void Close()
    {
        Visibility = ViewStates.Gone;
        try { _handler.RemoveCallbacks(_autoRefresh); } catch { }
        try { _cts.Cancel(); } catch { }
        try { _api?.Dispose(); } catch { }
        _api = null;

        _items = new List<TaskProcessInfo>();
        try { _adapter.NotifyDataSetChanged(); } catch { }
        _userScrolled = false;
        _restoringScroll = false;
        _status.Text = "";
        ShowRetry(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _cts.Cancel(); } catch { }
            try { _handler.RemoveCallbacksAndMessages(null); } catch { }
            try { _api?.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }

    // ==================== 刷新 ====================

    /// <summary>
    /// 读一次进程列表。<paramref name="resetScroll"/> = true（换排序）时回到顶部，
    /// 否则按「形状是否一样」决定原地更新还是换数据再恢复位置。
    /// </summary>
    private async Task RefreshAsync(bool showStatus, bool resetScroll = false)
    {
        if (_api == null || _busy) return;

        _busy = true;
        if (showStatus) _status.Text = "正在读取进程列表…";

        try
        {
            var resp = await _api.GetTasksAsync(SortValues[_sortIndex], _cts.Token);

            if (resp == null || !resp.ok)
            {
                _status.Text = "读取进程列表失败：" +
                               (resp == null ? "服务端没有返回数据" : (resp.error ?? resp.code ?? "未知错误"));
                return;
            }

            Apply(resp, resetScroll);
        }
        catch (System.OperationCanceledException) { }
        catch (RemoteToolsApiException ex)
        {
            if (_api == null) return;       // 已经被 Close 清了：别再往状态行写
            _status.Text = DescribeApiError(ex, "读取进程列表失败");
        }
        catch (Exception ex)
        {
            if (_api == null) return;
            _status.Text = "读取进程列表失败：" + ex.Message +
                           "\n请确认服务端在运行、手机和电脑在同一个 WiFi。";
            Log.Warn(LogTag, "读取进程列表失败: " + ex);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>把新数据放进列表：形状一样就只重画可见行，否则换数据后恢复滚动位置。</summary>
    private void Apply(TaskListResponse resp, bool resetScroll)
    {
        var incoming = resp.processes ?? new List<TaskProcessInfo>();

        bool sameShape = !resetScroll && SameShape(incoming, _items);
        _items = incoming;

        _authBlocked = false;
        ShowRetry(false);       // 这次读成功了，403 的「重试」收起来
        RestartAutoRefresh();   // 之前被鉴权挡住的自动刷新，这里重新接上

        if (sameShape)
        {
            RefreshVisibleRows();
        }
        else
        {
            ApplyList(resetScroll);
        }

        _status.Text = Describe(resp);
    }

    private string Describe(TaskListResponse resp)
    {
        string text = _items.Count + " 个进程 · " + resp.cpuCount + " 核 · 排序:" + SortNames[_sortIndex];
        if (resp.firstSample) text += " · 第一次采样，CPU 要等下一次刷新才有数字";
        else text += " · 点一行可以做操作";
        return text;
    }

    /// <summary>
    /// 数据形状变了（进程增减 / 换排序）：通知适配器后把滚动位置放回去。
    /// 用户亲手滑过就用他滑到的位置，否则用当前屏幕上真实的位置（同一次刷新里两者通常一样）。
    /// </summary>
    private void ApplyList(bool resetScroll)
    {
        int first = resetScroll ? 0 : (_userScrolled ? _savedFirst : SafeFirstVisible());
        int top = resetScroll ? 0 : (_userScrolled ? _savedTop : SafeFirstTop());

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

    /// <summary>只把屏幕上看得见的行重画一遍：不发 NotifyDataSetChanged，滚动位置不动。</summary>
    private void RefreshVisibleRows()
    {
        try
        {
            int first = _list.FirstVisiblePosition;
            for (int i = 0; i < _list.ChildCount; i++)
            {
                if (!(_list.GetChildAt(i) is LinearLayout row) || row.ChildCount < 2) continue;

                int position = first + i;
                if (position < 0 || position >= _items.Count) continue;

                BindRow(row, _items[position]);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, "刷新可见行失败: " + ex.Message);
        }
    }

    /// <summary>把一行两段文字刷成这个进程的（只改文本和颜色，不动布局）。</summary>
    private void BindRow(LinearLayout row, TaskProcessInfo p)
    {
        if (row == null || p == null || row.ChildCount < 2) return;
        if (!(row.GetChildAt(0) is LinearLayout line1) || line1.ChildCount < 2) return;
        if (!(row.GetChildAt(1) is TextView meta)) return;

        var name = line1.GetChildAt(0) as TextView;
        var cpu = line1.GetChildAt(1) as TextView;

        if (name != null)
        {
            name.Text = p.NameText;
            name.SetTextColor(p.IsProtected ? ColDim : ColFg);    // 受保护进程灰显
        }

        if (cpu != null)
        {
            cpu.Text = "CPU " + p.CpuText;
            cpu.SetTextColor(p.IsProtected ? ColDim : ColAccent);
        }

        meta.Text = "PID " + p.pid + " · 内存 " + p.MemoryText +
                    (p.StateText.Length == 0 ? "" : " · " + p.StateText);
    }

    /// <summary>
    /// 用户亲手滚动时记下位置（只有这时才允许用记下来的位置覆盖当前视图）。
    /// 位置在顶部就不算「滑过」—— 列表刚建好时系统也会发一次 Idle，
    /// 不能把它当成用户滑到顶然后一直把列表钉在顶部。
    /// </summary>
    private void RecordScroll()
    {
        if (_restoringScroll) return;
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

    /// <summary>形状一样 = 数量一样、每行的 PID 和顺序都一样（服务端已经排好序了）。</summary>
    private static bool SameShape(List<TaskProcessInfo> a, List<TaskProcessInfo> b)
    {
        if (a == null || b == null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].pid != b[i].pid) return false;
        }
        return true;
    }

    // ==================== 自动刷新 ====================

    /// <summary>用户自己点了按钮：把（可能因为鉴权失败被暂停的）自动刷新接回来。</summary>
    private void RestartAutoRefresh()
    {
        if (Visibility != ViewStates.Visible) return;

        // 401/403 之后别再自己敲服务端：等用户到电脑上点完「允许」再点「重试」。
        // 读成功一次（Apply）会把 _authBlocked 清掉并重新接上。
        if (_authBlocked) { PauseAutoRefresh(); return; }

        try
        {
            _handler.RemoveCallbacks(_autoRefresh);
            _handler.PostDelayed(_autoRefresh, RefreshMs);
        }
        catch { }
    }

    private void PauseAutoRefresh()
    {
        try { _handler.RemoveCallbacks(_autoRefresh); } catch { }
    }

    /// <summary>排序按钮：CPU → 内存 → 进程名 → CPU，换排序后回到列表顶部。</summary>
    private async Task CycleSortAsync()
    {
        _sortIndex = (_sortIndex + 1) % SortValues.Length;
        _sortButton.Text = "排序:" + SortNames[_sortIndex];
        _userScrolled = false;
        _savedFirst = 0;
        _savedTop = 0;

        RestartAutoRefresh();
        await RefreshAsync(showStatus: true, resetScroll: true);
    }

    // ==================== 操作 ====================

    /// <summary>点一行：弹操作菜单（切换到前台 / 最小化 / 结束进程）。</summary>
    private void ShowActions(TaskProcessInfo p)
    {
        if (p == null) return;

        string title = p.NameText + "（PID " + p.pid + "）" +
                       (string.IsNullOrEmpty(p.title) ? "" : "\n" + p.title);

        PauseAutoRefresh();     // 菜单开着的时候别刷新，免得列表在底下换数据

        var dialog = new AlertDialog.Builder(_ctx)
            .SetTitle(title)
            .SetItems(new[] { "切换到前台", "最小化", "结束进程" }, (_, e) =>
            {
                if (e.Which == 0)
                    _ = RunActionAsync(p, "切换到前台", () => _api.ActivateTaskAsync(p.pid, _cts.Token));
                else if (e.Which == 1)
                    _ = RunActionAsync(p, "最小化", () => _api.MinimizeAsync(p.pid, _cts.Token));
                else
                    ConfirmKill(p);
            })
            .SetNegativeButton("取消", (_, _) => { })
            .Create();

        dialog.DismissEvent += (_, _) => RestartAutoRefresh();
        dialog.Show();
    }

    /// <summary>结束进程要二次确认（文案里带 PID 和进程名，免得点错行）。</summary>
    private void ConfirmKill(TaskProcessInfo p)
    {
        if (p == null) return;

        string message = "确定要结束「" + p.NameText + "」（PID " + p.pid + "）吗？" +
                         (string.IsNullOrEmpty(p.title) ? "" : "\n\n窗口标题：" + p.title) +
                         "\n\n这个程序会被强制关闭，未保存的数据会丢失。" +
                         (p.pid <= 8 ? "\n\n⚠ 这是系统关键进程，结束它可能导致系统不稳定。" : "");

        var dialog = new AlertDialog.Builder(_ctx)
            .SetTitle("结束进程")
            .SetMessage(message)
            .SetPositiveButton("结束进程", (_, e) =>
            {
                _ = RunActionAsync(p, "结束进程", () => _api.KillAsync(p.pid, true, _cts.Token));
            })
            .SetNegativeButton("取消", (_, _) => { })
            .Create();

        dialog.DismissEvent += (_, _) => RestartAutoRefresh();
        dialog.Show();
    }

    /// <summary>
    /// 跑一个操作：暂停自动刷新 → 调接口 → 状态行/Toast 显示结果 → 再刷新一次列表。
    /// 服务端失败时回的是 RemoteOpResult（ok=false + code/error），不是异常，所以这里两种都要处理。
    /// </summary>
    private async Task RunActionAsync(TaskProcessInfo p, string what, Func<Task<RemoteOpResult>> action)
    {
        if (p == null || action == null) return;
        if (_api == null) { _status.Text = "还没有连接到服务端"; return; }

        PauseAutoRefresh();
        _status.Text = "正在" + what + "…（" + p.NameText + "，PID " + p.pid + "）";

        string report = null;
        bool ok = false;

        try
        {
            var result = await action();

            if (result == null)
            {
                report = what + "失败：服务端没有返回结果";
            }
            else if (result.ok)
            {
                ok = true;
                report = string.IsNullOrEmpty(result.message) ? what + "成功" : what + "：" + result.message;
            }
            else
            {
                report = what + "失败：" + result.WhyText;
                if (string.Equals(result.code, "forbidden", StringComparison.OrdinalIgnoreCase))
                {
                    // 服务端还没授权这台设备（总开关没开 / 弹窗还没点允许）
                    _authBlocked = true;
                    ShowRetry(true);
                    report = AuthHint;
                }
            }
        }
        catch (System.OperationCanceledException) { return; }
        catch (RemoteToolsApiException ex)
        {
            ok = false;
            report = DescribeApiError(ex, what + "失败");
        }
        catch (Exception ex)
        {
            report = what + "失败：" + ex.Message;
            Log.Warn(LogTag, what + "失败: " + ex);
        }
        finally
        {
            // 鉴权失败时 RestartAutoRefresh 自己会跳过（等用户点「重试」）
            RestartAutoRefresh();
        }

        if (!string.IsNullOrEmpty(report))
        {
            _status.Text = report;
            try { Toast.MakeText(_ctx, report, ok ? ToastLength.Short : ToastLength.Long).Show(); } catch { }
        }

        await RefreshAsync(showStatus: false);
    }

    // ==================== 401 / 403 ====================

    /// <summary>
    /// 403（服务端还没授权这台设备）/ 401（密码错）：按需求显示统一说法 + 亮出「重试」，
    /// 并且停掉自动刷新 —— 别再每 2 秒敲一次服务端，等用户到电脑上点完「允许」再重试。
    /// 返回的就是写进状态行的文字（调用方要弹 Toast 时直接用，别自己再拼一遍）。
    /// </summary>
    private string DescribeApiError(RemoteToolsApiException ex, string prefix)
    {
        if (ex == null) return prefix;

        if (ex.IsForbidden)
        {
            _authBlocked = true;
            ShowRetry(true);
            PauseAutoRefresh();
            return AuthHint + (string.IsNullOrEmpty(ex.ServerError) ? "" : "\n服务端说：" + ex.ServerError);
        }

        if (ex.IsUnauthorized)
        {
            _authBlocked = true;
            ShowRetry(true);
            PauseAutoRefresh();
            return prefix + "：" + ex.FriendlyMessage;
        }

        Log.Warn(LogTag, prefix + ": " + ex.FriendlyMessage);
        return prefix + "：" + ex.FriendlyMessage;
    }

    private void ShowRetry(bool show)
    {
        try { _retry.Visibility = show ? ViewStates.Visible : ViewStates.Gone; } catch { }
    }

    // ==================== 列表适配器 ====================

    /// <summary>两行一行的适配器：第一行「进程名 + 右对齐 CPU」，第二行「PID · 内存 · 状态」。</summary>
    private sealed class TaskAdapter : BaseAdapter
    {
        private readonly TaskManagerView _owner;
        private readonly Context _ctx;
        private readonly Func<List<TaskProcessInfo>> _get;

        public TaskAdapter(TaskManagerView owner, Context ctx, Func<List<TaskProcessInfo>> get)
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

            LinearLayout root;
            if (convertView is LinearLayout existing && existing.ChildCount == 2 &&
                existing.GetChildAt(0) is LinearLayout)
            {
                root = existing;
            }
            else
            {
                root = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
                root.SetPadding(_owner.Dp(14), _owner.Dp(9), _owner.Dp(14), _owner.Dp(9));
                root.SetBackgroundColor(ColBg);

                // 第一行：进程名（粗体，占满剩余宽度）+ 右对齐的 CPU
                var line1 = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
                line1.SetGravity(GravityFlags.CenterVertical);

                var name = new TextView(_ctx);
                name.SetTextColor(ColFg);
                name.SetTextSize(Android.Util.ComplexUnitType.Sp, 15f);
                name.SetTypeface(null, TypefaceStyle.Bold);
                name.SetSingleLine(true);
                name.Ellipsize = Android.Text.TextUtils.TruncateAt.Middle;
                line1.AddView(name,
                    new LinearLayout.LayoutParams(0, LayoutParams.WrapContent) { Weight = 1f });

                var cpu = new TextView(_ctx);
                cpu.SetTextColor(ColAccent);
                cpu.SetTextSize(Android.Util.ComplexUnitType.Sp, 13f);
                cpu.SetSingleLine(true);
                var cpuLp = new LinearLayout.LayoutParams(LayoutParams.WrapContent, LayoutParams.WrapContent);
                cpuLp.LeftMargin = _owner.Dp(8);
                line1.AddView(cpu, cpuLp);

                root.AddView(line1,
                    new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

                // 第二行：PID · 内存 · 状态
                var meta = new TextView(_ctx);
                meta.SetTextColor(ColDim);
                meta.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
                root.AddView(meta,
                    new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
            }

            _owner.BindRow(root, list[position]);
            return root;
        }
    }
}
