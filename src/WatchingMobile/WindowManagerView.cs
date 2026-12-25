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
/// 安卓端的「窗口管理器」页（#16）：服务端顶层窗口列表 + 置顶 / 显示隐藏 / 切换 / 移动缩放 / 关闭。
///
/// 结构和 FileBrowserView、TaskManagerView 一样：一个盖在画面上层的 FrameLayout，
/// 由 MainActivity 决定什么时候打开/关闭；数据走服务端 /api/windows 接口
/// （Basic 鉴权，第一次访问服务端会弹窗让电脑那边确认一次）。
///
/// 列表每 2 秒自动刷新，刷新同样**不能丢掉用户正在看的位置**：
/// 形状没变（句柄顺序一样）就只重画可见行，连 NotifyDataSetChanged 都不发；
/// 形状变了才 NotifyDataSetChanged，然后按 FirstVisiblePosition + Top 用
/// SetSelectionFromTop 放回去（恢复期间 _restoringScroll = true，滚动事件都不算用户滑的）。
///
/// 句柄一律用服务端发的十六进制字符串 handle（"0x30250"）回传，
/// 不用整型 hwnd：64 位系统上 HWND 会超过 2^53，走到 Java/JS 那边精度就没了。
/// </summary>
public sealed class WindowManagerView : FrameLayout
{
    private const string LogTag = "Watching";

    /// <summary>自动刷新间隔（需求：2 秒）。</summary>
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
    private static Color ColInput => Color.ParseColor("#161B26");

    /// <summary>用户按了顶栏「关闭」/ 系统的返回键：由 MainActivity 负责把本页藏起来。</summary>
    public event Action CloseRequested;

    private readonly Context _ctx;
    private readonly Handler _handler = new Handler(Looper.MainLooper);

    private readonly CheckBox _untitled;
    private readonly ListView _list;
    private readonly WindowAdapter _adapter;
    private readonly TextView _status;
    private readonly Button _retry;

    private RemoteToolsApi _api;
    private CancellationTokenSource _cts = new();

    private List<WindowInfo> _windows = new();

    /// <summary>「显示无标题」开关 = GET /api/windows?all=1。</summary>
    private bool _all;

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

    public WindowManagerView(Context context) : base(context)
    {
        _ctx = context;
        SetBackgroundColor(ColBg);
        Visibility = ViewStates.Gone;
        Clickable = true;           // 挡住下面的画面，别让点击穿透

        var root = new LinearLayout(context) { Orientation = Orientation.Vertical };
        AddView(root, new LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));

        // ---------------- 顶栏：标题 + 显示无标题 + 刷新 + 关闭 ----------------
        var header = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetBackgroundColor(ColPanel);
        header.SetPadding(Dp(12), Dp(6), Dp(8), Dp(6));

        var title = new TextView(context) { Text = "🗔 窗口管理器" };
        title.SetTextColor(ColFg);
        title.SetTextSize(Android.Util.ComplexUnitType.Sp, 16f);
        title.SetTypeface(null, TypefaceStyle.Bold);
        title.SetSingleLine(true);
        header.AddView(title, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent) { Weight = 1f });

        // 服务端默认只列「有标题」的窗口（系统里有一大堆无标题的辅助窗口）；
        // 打勾就是 ?all=1，全列出来（标题是空的服务端会写成「(无标题)」，行首改显示类名）。
        _untitled = new CheckBox(context) { Text = "显示无标题", Checked = false };
        _untitled.SetTextColor(ColDim);
        _untitled.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        _untitled.SetPadding(0, 0, Dp(4), 0);
        header.AddView(_untitled);

        var refresh = FlatButton("刷新");
        refresh.Click += async (_, _) => { RestartAutoRefresh(); await RefreshAsync(showStatus: true); };
        header.AddView(refresh);

        var close = FlatButton("关闭");
        close.Click += (_, _) => CloseRequested?.Invoke();
        header.AddView(close);

        root.AddView(header, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        // 勾选改了要重新读一遍（列表内容整片变了，所以回到顶部）
        _untitled.CheckedChange += (_, e) =>
        {
            _all = e.IsChecked;
            _userScrolled = false;
            _savedFirst = 0;
            _savedTop = 0;
            _authBlocked = false;
            RestartAutoRefresh();
            _ = RefreshAsync(showStatus: true, resetScroll: true);
        };

        // ---------------- 列表 ----------------
        _adapter = new WindowAdapter(this, context, () => _windows);
        _list = new ListView(context) { Adapter = _adapter, DividerHeight = 1 };
        _list.SetBackgroundColor(ColBg);
        _list.ItemClick += (_, e) =>
        {
            if (e.Position < 0 || e.Position >= _windows.Count) return;
            ShowActions(_windows[e.Position]);
        };
        // 长按也弹同一个菜单（菜单里有「移动 / 缩放」，省得先点一下再找）
        _list.ItemLongClick += (_, e) =>
        {
            if (e.Position < 0 || e.Position >= _windows.Count) return;
            ShowActions(_windows[e.Position]);
            e.Handled = true;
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

    /// <summary>移动 / 缩放对话框里的数字输入框（允许负号：多显示器时坐标可能是负的）。</summary>
    private EditText NumberField(int value)
    {
        var et = new EditText(_ctx);
        et.SetTextColor(ColFg);
        et.SetHintTextColor(Color.ParseColor("#5B6675"));
        et.SetTextSize(Android.Util.ComplexUnitType.Sp, 14f);
        et.SetSingleLine(true);
        et.SetBackgroundColor(ColInput);
        et.SetPadding(Dp(9), Dp(7), Dp(9), Dp(7));
        et.InputType = Android.Text.InputTypes.ClassNumber | Android.Text.InputTypes.NumberFlagSigned;
        et.Text = value.ToString();
        return et;
    }

    /// <summary>「标签 + 输入框」一格（横向两格一行：X/Y 一行，宽/高 一行）。</summary>
    private void AddNumberField(LinearLayout row, string label, EditText box, bool leftMargin)
    {
        var cell = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
        var lp = new LinearLayout.LayoutParams(0, LayoutParams.WrapContent) { Weight = 1f };
        if (leftMargin) lp.LeftMargin = Dp(8);

        var text = new TextView(_ctx) { Text = label };
        text.SetTextColor(ColDim);
        text.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        cell.AddView(text, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        var boxLp = new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent);
        boxLp.TopMargin = Dp(2);
        cell.AddView(box, boxLp);

        row.AddView(cell, lp);
    }

    // ==================== 对外接口 ====================

    /// <summary>打开窗口管理器（带上当前连接用的地址/密码重新建 HTTP 客户端）。</summary>
    public void Open(string host, int port, string password)
    {
        if (string.IsNullOrEmpty(host)) return;

        try { _cts.Cancel(); } catch { }
        try { _api?.Dispose(); } catch { }

        _api = new RemoteToolsApi(host, port, password ?? "") { ClientName = Android.OS.Build.Model };
        _cts = new CancellationTokenSource();

        _windows = new List<WindowInfo>();
        _userScrolled = false;
        _savedFirst = 0;
        _savedTop = 0;
        _authBlocked = false;
        try { _adapter.NotifyDataSetChanged(); } catch { }
        _status.Text = "正在读取窗口列表…";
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

        _windows = new List<WindowInfo>();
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
    /// 读一次窗口列表。<paramref name="resetScroll"/> = true（换了「显示无标题」）时回到顶部，
    /// 否则按「形状是否一样」决定原地更新还是换数据再恢复位置。
    /// </summary>
    private async Task RefreshAsync(bool showStatus, bool resetScroll = false)
    {
        if (_api == null || _busy) return;

        _busy = true;
        if (showStatus) _status.Text = "正在读取窗口列表…";

        try
        {
            var resp = await _api.GetWindowsAsync(_all, _cts.Token);

            if (resp == null || !resp.ok)
            {
                _status.Text = "读取窗口列表失败：" +
                               (resp == null ? "服务端没有返回数据" : (resp.error ?? resp.code ?? "未知错误"));
                return;
            }

            Apply(resp, resetScroll);
        }
        catch (System.OperationCanceledException) { }
        catch (RemoteToolsApiException ex)
        {
            if (_api == null) return;       // 已经被 Close 清了：别再往状态行写
            _status.Text = DescribeApiError(ex, "读取窗口列表失败");
        }
        catch (Exception ex)
        {
            if (_api == null) return;
            _status.Text = "读取窗口列表失败：" + ex.Message +
                           "\n请确认服务端在运行、手机和电脑在同一个 WiFi。";
            Log.Warn(LogTag, "读取窗口列表失败: " + ex);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>把新数据放进列表：形状一样就只重画可见行，否则换数据后恢复滚动位置。</summary>
    private void Apply(WindowListResponse resp, bool resetScroll)
    {
        var incoming = resp.windows ?? new List<WindowInfo>();

        bool sameShape = !resetScroll && SameShape(incoming, _windows);
        _windows = incoming;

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

        _status.Text = _windows.Count + " 个窗口" + (_all ? "（含无标题）" : "") + " · 点一行可以做操作";
    }

    /// <summary>
    /// 数据形状变了（窗口增减 / 换了「显示无标题」）：通知适配器后把滚动位置放回去。
    /// 用户亲手滑过就用他滑到的位置，否则用当前屏幕上真实的位置。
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
                if (position < 0 || position >= _windows.Count) continue;

                BindRow(row, _windows[position]);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, "刷新可见行失败: " + ex.Message);
        }
    }

    /// <summary>把一行两段文字刷成这个窗口的（只改文本和颜色，不动布局）。</summary>
    private void BindRow(LinearLayout row, WindowInfo w)
    {
        if (row == null || w == null || row.ChildCount < 2) return;
        if (!(row.GetChildAt(0) is TextView title) || !(row.GetChildAt(1) is TextView meta)) return;

        title.Text = w.DisplayTitle;      // 无标题（服务端写成 "(无标题)"）时显示类名
        title.SetTextColor(w.visible ? ColFg : ColDim);

        // 第二行：类名 · 进程 · 位置 尺寸 · 状态
        meta.Text = w.ClassNameText + " · " + w.ProcessText + " · " +
                    w.PositionText + " " + w.SizeText + " · " + w.StateText;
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

    /// <summary>形状一样 = 数量一样、每行的句柄和顺序都一样。</summary>
    private static bool SameShape(List<WindowInfo> a, List<WindowInfo> b)
    {
        if (a == null || b == null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].HandleText, b[i].HandleText, StringComparison.Ordinal)) return false;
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

    // ==================== 操作 ====================

    /// <summary>
    /// 点一行（或长按）：弹操作菜单。
    /// 菜单项按当前状态变：置顶 / 取消置顶、显示窗口 / 隐藏窗口。
    /// </summary>
    private void ShowActions(WindowInfo w)
    {
        if (w == null) return;

        string title = w.DisplayTitle + "\n" + w.HandleText + " · PID " + w.pid;

        string[] items =
        {
            w.topmost ? "取消置顶" : "置顶",
            w.visible ? "隐藏窗口" : "显示窗口",
            "切换到该窗口",
            "移动 / 缩放",
            "关闭窗口"
        };

        PauseAutoRefresh();     // 菜单开着的时候别刷新，免得列表在底下换数据

        var dialog = new AlertDialog.Builder(_ctx)
            .SetTitle(title)
            .SetItems(items, (_, e) =>
            {
                if (e.Which == 0)
                    _ = RunActionAsync(w, w.topmost ? "取消置顶" : "置顶",
                        () => _api.TopmostAsync(w.HandleText, !w.topmost, _cts.Token));
                else if (e.Which == 1)
                    _ = ToggleShowAsync(w);
                else if (e.Which == 2)
                    _ = RunActionAsync(w, "切换到该窗口",
                        () => _api.ActivateWindowAsync(w.HandleText, _cts.Token));
                else if (e.Which == 3)
                    ShowMoveDialog(w);
                else
                    ConfirmClose(w);
            })
            .SetNegativeButton("取消", (_, _) => { })
            .Create();

        dialog.DismissEvent += (_, _) => RestartAutoRefresh();
        dialog.Show();
    }

    /// <summary>显示 / 隐藏。隐藏会让窗口从对方屏幕上消失（进程还在跑），所以先问一句。</summary>
    private async Task ToggleShowAsync(WindowInfo w)
    {
        if (w == null) return;

        if (!w.visible)
        {
            await RunActionAsync(w, "显示窗口", () => _api.ShowAsync(w.HandleText, true, _cts.Token));
            return;
        }

        PauseAutoRefresh();

        var dialog = new AlertDialog.Builder(_ctx)
            .SetTitle("隐藏窗口")
            .SetMessage("确定要隐藏「" + w.DisplayTitle + "」吗？\n\n" +
                        "窗口会从这台电脑的屏幕上消失（进程还在跑）。隐藏后它仍然留在列表里，" +
                        "随时可以点「显示窗口」恢复。")
            .SetPositiveButton("隐藏", (_, e) =>
            {
                _ = RunActionAsync(w, "隐藏窗口", () => _api.ShowAsync(w.HandleText, false, _cts.Token));
            })
            .SetNegativeButton("取消", (_, _) => { })
            .Create();

        dialog.DismissEvent += (_, _) => RestartAutoRefresh();
        dialog.Show();
    }

    /// <summary>关闭窗口要二次确认（发的是 WM_CLOSE，对方程序可能会弹「要保存吗」）。</summary>
    private void ConfirmClose(WindowInfo w)
    {
        if (w == null) return;

        string message = "确定要关闭「" + w.DisplayTitle + "」吗？\n\n" +
                         "进程：" + w.ProcessText + "（PID " + w.pid + "）\n" +
                         "类名：" + w.ClassNameText + " · 句柄 " + w.HandleText + "\n\n" +
                         "这和点窗口右上角的 ✕ 一样，对方程序可能会弹「要保存吗」；未保存的数据有丢失风险。";

        var dialog = new AlertDialog.Builder(_ctx)
            .SetTitle("关闭窗口")
            .SetMessage(message)
            .SetPositiveButton("关闭窗口", (_, e) =>
            {
                _ = RunActionAsync(w, "关闭窗口",
                    () => _api.CloseAsync(w.HandleText, true, _cts.Token));
            })
            .SetNegativeButton("取消", (_, _) => { })
            .Create();

        dialog.DismissEvent += (_, _) => RestartAutoRefresh();
        dialog.Show();
    }

    /// <summary>
    /// 「移动 / 缩放」：弹一个自己搭的小对话框（X / Y / 宽 / 高 四个输入框，预填当前值）。
    /// 用 AlertDialog + SetView + 自建按钮（UpdateDialog 就是这么干的），
    /// 这样校验不过时可以不关对话框，也不用去 GetButton 绑定。
    /// </summary>
    private void ShowMoveDialog(WindowInfo w)
    {
        if (w == null) return;
        var activity = _ctx as Activity;
        if (activity == null) return;

        PauseAutoRefresh();

        var box = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        box.SetPadding(Dp(18), Dp(14), Dp(18), Dp(8));

        var title = new TextView(activity) { Text = "移动 / 缩放" };
        title.SetTextColor(ColFg);
        title.SetTextSize(Android.Util.ComplexUnitType.Sp, 16f);
        title.SetTypeface(null, TypefaceStyle.Bold);
        box.AddView(title, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

        var who = new TextView(activity) { Text = w.DisplayTitle + "\n" + w.HandleText };
        who.SetTextColor(ColDim);
        who.SetTextSize(Android.Util.ComplexUnitType.Sp, 11.5f);
        var whoLp = new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent);
        whoLp.TopMargin = Dp(4);
        box.AddView(who, whoLp);

        // X / Y 一行
        var xBox = NumberField(w.x);
        var yBox = NumberField(w.y);
        var posRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        AddNumberField(posRow, "X（左边）", xBox, leftMargin: false);
        AddNumberField(posRow, "Y（上边）", yBox, leftMargin: true);
        var posLp = new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent);
        posLp.TopMargin = Dp(12);
        box.AddView(posRow, posLp);

        // 宽 / 高 一行
        var wBox = NumberField(w.w);
        var hBox = NumberField(w.h);
        var sizeRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        AddNumberField(sizeRow, "宽度", wBox, leftMargin: false);
        AddNumberField(sizeRow, "高度", hBox, leftMargin: true);
        var sizeLp = new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent);
        sizeLp.TopMargin = Dp(8);
        box.AddView(sizeRow, sizeLp);

        var hint = new TextView(activity)
        {
            Text = "X / Y 是窗口左上角（屏幕像素），宽 / 高是窗口大小。留空 = 这一项不动。"
        };
        hint.SetTextColor(ColDim);
        hint.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        var hintLp = new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent);
        hintLp.TopMargin = Dp(10);
        box.AddView(hint, hintLp);

        var dialog = new AlertDialog.Builder(activity).SetView(box).Create();
        dialog.SetCanceledOnTouchOutside(true);

        var buttons = new LinearLayout(activity) { Orientation = Orientation.Horizontal };

        var apply = FlatButton("应用");
        apply.SetTextColor(ColAccent);
        apply.Click += (_, _) =>
        {
            int? x, y, cw, ch;
            if (!TryReadNumber(xBox, "X", out x)) return;
            if (!TryReadNumber(yBox, "Y", out y)) return;
            if (!TryReadNumber(wBox, "宽", out cw)) return;
            if (!TryReadNumber(hBox, "高", out ch)) return;

            // 服务端按「成对」处理：只有 X 没有 Y 就没法移动，先在手机这边挡住
            if (x.HasValue != y.HasValue)
            {
                Toast.MakeText(_ctx, "X 和 Y 要一起填（只填一个没法移动窗口）。", ToastLength.Long).Show();
                return;
            }
            if (cw.HasValue != ch.HasValue)
            {
                Toast.MakeText(_ctx, "宽和高要一起填（只填一个没法缩放窗口）。", ToastLength.Long).Show();
                return;
            }
            if (!x.HasValue && !cw.HasValue)
            {
                Toast.MakeText(_ctx, "位置和尺寸都空着，没有可应用的改动。", ToastLength.Short).Show();
                return;
            }

            try { dialog.Dismiss(); } catch { }
            _ = RunActionAsync(w, "移动 / 缩放",
                () => _api.MoveAsync(w.HandleText, x, y, cw, ch, _cts.Token));
        };
        buttons.AddView(apply);

        var cancel = FlatButton("取消");
        cancel.Click += (_, _) => { try { dialog.Dismiss(); } catch { } };
        var cancelLp = new LinearLayout.LayoutParams(LayoutParams.WrapContent, LayoutParams.WrapContent);
        cancelLp.LeftMargin = Dp(8);
        buttons.AddView(cancel, cancelLp);

        var buttonsLp = new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent);
        buttonsLp.TopMargin = Dp(12);
        box.AddView(buttons, buttonsLp);

        dialog.DismissEvent += (_, _) => RestartAutoRefresh();
        dialog.Show();
    }

    /// <summary>读一个输入框：空 = null（这一项不动），非法数字 = 提示一句并返回 false（对话框不关）。</summary>
    private bool TryReadNumber(EditText box, string name, out int? value)
    {
        value = null;
        string text = (box?.Text ?? "").Trim();
        if (text.Length == 0) return true;

        int parsed;
        if (int.TryParse(text, out parsed))
        {
            value = parsed;
            return true;
        }

        Toast.MakeText(_ctx, "「" + name + "」填的不是整数：" + text, ToastLength.Long).Show();
        return false;
    }

    /// <summary>
    /// 跑一个操作：暂停自动刷新 → 调接口 → 状态行/Toast 显示结果 → 再刷新一次列表。
    /// 服务端失败时回的是 RemoteOpResult（ok=false + code/error），不是异常，所以这里两种都要处理。
    /// </summary>
    private async Task RunActionAsync(WindowInfo w, string what, Func<Task<RemoteOpResult>> action)
    {
        if (w == null || action == null) return;
        if (_api == null) { _status.Text = "还没有连接到服务端"; return; }

        PauseAutoRefresh();
        _status.Text = "正在" + what + "…（" + w.DisplayTitle + "）";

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

    /// <summary>两行一行的适配器：第一行窗口标题（无标题时是类名），第二行「类名 · 进程 · 位置 尺寸 · 状态」。</summary>
    private sealed class WindowAdapter : BaseAdapter
    {
        private readonly WindowManagerView _owner;
        private readonly Context _ctx;
        private readonly Func<List<WindowInfo>> _get;

        public WindowAdapter(WindowManagerView owner, Context ctx, Func<List<WindowInfo>> get)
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
                existing.GetChildAt(0) is TextView && existing.GetChildAt(1) is TextView)
            {
                root = existing;
            }
            else
            {
                root = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
                root.SetPadding(_owner.Dp(14), _owner.Dp(9), _owner.Dp(14), _owner.Dp(9));
                root.SetBackgroundColor(ColBg);

                // 第一行：窗口标题（无标题时显示类名）
                var title = new TextView(_ctx);
                title.SetTextColor(ColFg);
                title.SetTextSize(Android.Util.ComplexUnitType.Sp, 15f);
                title.SetSingleLine(true);
                title.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
                root.AddView(title,
                    new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));

                // 第二行：类名 · 进程 · 位置 尺寸 · 状态（放不下就换行，别把「状态」截掉）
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
