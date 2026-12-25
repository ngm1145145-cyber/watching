using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Watching.Common;
using MessageBox = System.Windows.MessageBox;

namespace Watching.Desktop;

/// <summary>窗口管理器里的一行（ListView 的 ItemData）。</summary>
public sealed class WindowRow : INotifyPropertyChanged
{
    private WindowInfo _info;

    public WindowRow(WindowInfo info)
    {
        _info = info ?? new WindowInfo();
    }

    public WindowInfo Info => _info;

    public long Hwnd => _info.hwnd;

    public string HwndText => _info.HwndText;

    public string Title => string.IsNullOrEmpty(_info.title) ? "(无标题)" : _info.title;

    public string ClassName => _info.className;

    public string Process => _info.process;

    public string PidText => _info.pid.ToString();

    public string PositionText => _info.PositionText;

    public string SizeText => _info.SizeText;

    public string StateText => _info.StateText;

    public bool Visible => _info.visible;

    public bool Topmost => _info.topmost;

    public int X => _info.x;

    public int Y => _info.y;

    public int W => _info.w;

    public int H => _info.h;

    /// <summary>过滤用：标题 + 进程名 + 类名，小写。</summary>
    public string SearchText => _info.SearchText;

    /// <summary>原地更新（同一个句柄的行对象不换 → 选中和滚动都不动）。</summary>
    public void Update(WindowInfo info)
    { using (Watching.Common.Trace.Enter("WindowRow.Update")) {
        _info = info ?? _info;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    } }

    public event PropertyChangedEventHandler PropertyChanged;
}

/// <summary>
/// 「窗口管理器」窗口（#16）：列出所有顶层可见窗口（句柄 / 标题 / 类名 / 所属进程 / 位置尺寸 /
/// 最小化·最大化·隐藏·置顶），可以置顶 / 移动缩放 / 显示隐藏 / 关闭 / 切换到该窗口。
///
/// 数据源是 <see cref="IWindowSource"/>：
///   * 服务端托盘菜单打开 → LocalToolsSource（直接调 WindowService）
///   * 客户端 HUD 打开     → RemoteToolsClient（走 /api/windows，服务端会先弹授权确认）
///
/// 刷新策略和 TaskManagerWindow 完全一致：每 2 秒自动刷新、只原地更新数字、
/// 手动刷新/换过滤才重排，重排前后按句柄恢复选中、按偏移恢复滚动。
/// 过滤（按标题/进程）在本地做（ICollectionView），所以打字是即时的、不发请求。
/// </summary>
public partial class WindowManagerWindow : Window
{
    private const int RefreshSeconds = 2;

    private readonly IWindowSource _source;
    private readonly DispatcherTimer _autoRefresh;
    private readonly CancellationTokenSource _lifetime = new();

    private readonly ObservableCollection<WindowRow> _rows = new();
    private readonly Dictionary<long, WindowRow> _byHwnd = new();
    private readonly ICollectionView _view;

    private string _filterText = "";
    private bool _closed;
    private bool _busy;

    private bool _restoringScroll;
    private double _savedOffset;
    private long _savedHwnd;

    public WindowManagerWindow(IWindowSource source)
        : this(source, null)
    {
    }

    public WindowManagerWindow(IWindowSource source, string titleSuffix)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));
        _source = source;

        InitializeComponent();

        // #12 点击日志：一行覆盖该窗口所有按钮/勾选框（仅 --debug 时写入）
        try { ClickLog.Attach(this, "窗口管理器"); } catch { }

        string suffix = titleSuffix ?? SafeDescribe();
        Title = "Watching · 窗口管理器" + (string.IsNullOrEmpty(suffix) ? "" : " — " + suffix);
        SourceText.Text = string.IsNullOrEmpty(suffix) ? "未知来源" : suffix;

        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = FilterRow;
        WindowList.ItemsSource = _view;

        WindowList.AddHandler(ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler(WindowList_ScrollChanged));

        _autoRefresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(RefreshSeconds) };
        _autoRefresh.Tick += async (_, _) => await AutoRefreshAsync();

        Loaded += async (_, _) =>
        {
            _autoRefresh.Start();
            await ReloadAsync(rebuild: true);
        };

        Closed += (_, _) => Cleanup();
    }

    private string SafeDescribe()
    { using (Watching.Common.Trace.Enter("WindowRow.SafeDescribe")) {
        try { return _source.Describe; } catch { return ""; }
    } }

    private void Cleanup()
    { using (Watching.Common.Trace.Enter("WindowRow.Cleanup")) {
        _closed = true;
        try { _autoRefresh.Stop(); } catch { }
        try { _lifetime.Cancel(); } catch { }
        try { _source.Dispose(); } catch { }
    } }

    // ==================== 刷新 ====================

    private async void Refresh_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("WindowRow.Refresh_Click")) { await ReloadAsync(rebuild: true); } }

    private async void Untitled_Changed(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("WindowRow.Untitled_Changed")) {
        if (!IsLoaded) return;
        await ReloadAsync(rebuild: true);
    } }

    private void Filter_Changed(object sender, TextChangedEventArgs e)
    { using (Watching.Common.Trace.Enter("WindowRow.Filter_Changed")) {
        _filterText = (FilterBox.Text ?? "").Trim().ToLowerInvariant();
        try { _view?.Refresh(); } catch { }
        UpdateButtons();

        StatusText.Text = string.IsNullOrEmpty(_filterText)
            ? _rows.Count + " 个窗口"
            : "过滤「" + FilterBox.Text.Trim() + "」：" + VisibleCount() + " / " + _rows.Count + " 个窗口";
    } }

    private int VisibleCount()
    { using (Watching.Common.Trace.Enter("WindowRow.VisibleCount")) {
        try { return _view == null ? _rows.Count : _view.Cast<object>().Count(); }
        catch { return _rows.Count; }
    } }

    private bool FilterRow(object item)
    { using (Watching.Common.Trace.Enter("WindowRow.FilterRow")) {
        if (string.IsNullOrEmpty(_filterText)) return true;
        var row = item as WindowRow;
        if (row == null) return false;
        return row.SearchText.IndexOf(_filterText, StringComparison.Ordinal) >= 0;
    } }

    private async Task AutoRefreshAsync()
    { using (Watching.Common.Trace.Enter("WindowRow.AutoRefreshAsync")) {
        if (_closed || !IsVisible || _busy) return;
        if (AutoRefreshCheck.IsChecked != true) return;
        await ReloadAsync(rebuild: false);
    } }

    private async Task ReloadAsync(bool rebuild)
    { using (Watching.Common.Trace.Enter("WindowRow.ReloadAsync")) {
        if (_closed || _busy) return;
        _busy = true;

        try
        {
            bool includeUntitled = UntitledCheck.IsChecked == true;
            var resp = await _source.ListWindowsAsync(includeUntitled, _lifetime.Token);
            if (_closed) return;

            if (resp == null || !resp.ok)
            {
                StatusText.Text = "读取窗口列表失败：" +
                                  (resp == null ? "服务端没有返回数据" : (resp.error ?? resp.code ?? "未知错误"));
                return;
            }

            ApplyResponse(resp, rebuild);
        }
        catch (OperationCanceledException) { }
        catch (RemoteToolsException ex)
        {
            StatusText.Text = ex.FriendlyMessage;
            Log.Write("[窗口管理器] " + ex.FriendlyMessage);
        }
        catch (Exception ex)
        {
            StatusText.Text = "读取窗口列表失败：" + ex.Message;
            Log.Error("[窗口管理器] 读取窗口列表失败", ex);
        }
        finally
        {
            _busy = false;
        }
    } }

    private void ApplyResponse(WindowListResponse resp, bool rebuild)
    { using (Watching.Common.Trace.Enter("WindowRow.ApplyResponse")) {
        var incoming = resp.windows ?? new List<WindowInfo>();

        if (rebuild)
        {
            long keepHwnd = SelectedHwnd() != 0 ? SelectedHwnd() : _savedHwnd;
            double keepOffset = ListScrollHelper.Offset(WindowList);

            _restoringScroll = true;
            try
            {
                _rows.Clear();
                _byHwnd.Clear();
                foreach (var w in incoming)
                {
                    var row = new WindowRow(w);
                    _rows.Add(row);
                    _byHwnd[w.hwnd] = row;
                }
                _view.Refresh();
            }
            catch (Exception ex)
            {
                Log.Error("[窗口管理器] 重建列表失败", ex);
            }

            RestorePosition(keepOffset, keepHwnd);
        }
        else
        {
            // 原地更新：行对象不换，ListView 不重排、不滚回顶部、选中不丢
            var alive = new List<long>(incoming.Count);
            foreach (var w in incoming)
            {
                alive.Add(w.hwnd);
                if (_byHwnd.TryGetValue(w.hwnd, out var row))
                {
                    row.Update(w);
                }
                else
                {
                    row = new WindowRow(w);
                    _byHwnd[w.hwnd] = row;
                    _rows.Add(row);
                }
            }

            if (_byHwnd.Count > alive.Count)
            {
                var aliveSet = new HashSet<long>(alive);
                var dead = new List<WindowRow>();
                foreach (var pair in _byHwnd)
                {
                    if (!aliveSet.Contains(pair.Key)) dead.Add(pair.Value);
                }
                foreach (var row in dead)
                {
                    _byHwnd.Remove(row.Hwnd);
                    _rows.Remove(row);
                }
            }
        }

        UpdateButtons();
        FillPositionBoxes(SelectedRow());

        string filter = string.IsNullOrEmpty(_filterText) ? "" : "过滤中：" + VisibleCount() + " / " + _rows.Count + " 个 · ";
        StatusText.Text = filter + _rows.Count + " 个窗口" + (rebuild ? "" : " · 已自动刷新");
    } }

    // ==================== 选中 / 滚动 ====================

    private WindowRow SelectedRow() { using (Watching.Common.Trace.Enter("WindowRow.SelectedRow")) { return WindowList.SelectedItem as WindowRow; } }

    private long SelectedHwnd()
    { using (Watching.Common.Trace.Enter("WindowRow.SelectedHwnd")) {
        var row = SelectedRow();
        return row == null ? 0 : row.Hwnd;
    } }

    private void WindowList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    { using (Watching.Common.Trace.Enter("WindowRow.WindowList_SelectionChanged")) {
        if (_restoringScroll) return;
        _savedHwnd = SelectedHwnd();
        UpdateButtons();
        FillPositionBoxes(SelectedRow());
    } }

    private void WindowList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    { using (Watching.Common.Trace.Enter("WindowRow.WindowList_ScrollChanged")) {
        if (_restoringScroll) return;
        if (Math.Abs(e.VerticalOffset - _savedOffset) < 0.5) return;

        _savedOffset = e.VerticalOffset;
        _savedHwnd = SelectedHwnd();
    } }

    /// <summary>
    /// 把选中窗口的位置/尺寸填进输入框（用户正在某个框里打字时不要抢他的输入）。
    /// </summary>
    private void FillPositionBoxes(WindowRow row)
    { using (Watching.Common.Trace.Enter("WindowRow.FillPositionBoxes")) {
        if (row == null) return;
        if (XBox.IsKeyboardFocusWithin || YBox.IsKeyboardFocusWithin ||
            WBox.IsKeyboardFocusWithin || HBox.IsKeyboardFocusWithin) return;

        try
        {
            XBox.Text = row.X.ToString();
            YBox.Text = row.Y.ToString();
            WBox.Text = row.W.ToString();
            HBox.Text = row.H.ToString();
        }
        catch { }
    } }

    private void RestorePosition(double offset, long hwnd)
    { using (Watching.Common.Trace.Enter("WindowRow.RestorePosition")) {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _restoringScroll = true;
            try
            {
                if (hwnd != 0)
                {
                    foreach (var item in WindowList.Items)
                    {
                        var row = item as WindowRow;
                        if (row != null && row.Hwnd == hwnd)
                        {
                            WindowList.SelectedItem = row;
                            break;
                        }
                    }
                }

                ListScrollHelper.SetOffset(WindowList, offset);
                UpdateButtons();
            }
            catch (Exception ex)
            {
                Log.Error("[窗口管理器] 恢复选中/滚动位置失败", ex);
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { ListScrollHelper.SetOffset(WindowList, offset); } catch { }
                _restoringScroll = false;
            }), DispatcherPriority.Background);
        }), DispatcherPriority.Loaded);
    } }

    private void UpdateButtons()
    { using (Watching.Common.Trace.Enter("WindowRow.UpdateButtons")) {
        var row = SelectedRow();
        bool has = row != null && !_closed;

        TopmostButton.IsEnabled = has;
        ShowButton.IsEnabled = has;
        ActivateButton.IsEnabled = has;
        CloseButton.IsEnabled = has;
        MoveButton.IsEnabled = has;

        if (!has) return;

        TopmostButton.Content = row.Topmost ? "⬇ 取消置顶" : "⬆ 置顶";
        ShowButton.Content = row.Visible ? "🙈 隐藏窗口" : "👁 显示窗口";
    } }

    // ==================== 操作 ====================

    private async void WindowList_MouseDoubleClick(object sender,
        System.Windows.Input.MouseButtonEventArgs e)
    { using (Watching.Common.Trace.Enter("WindowRow.WindowList_MouseDoubleClick")) {
        var row = SelectedRow();
        if (row == null) return;
        await RunActionAsync(row, "切换到该窗口", r => _source.ActivateWindowAsync(r.Hwnd, _lifetime.Token));
    } }

    private async void Topmost_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("WindowRow.Topmost_Click")) {
        var row = SelectedRow();
        if (row == null) return;

        bool on = !row.Topmost;
        await RunActionAsync(row, on ? "置顶" : "取消置顶",
            r => _source.SetTopmostAsync(r.Hwnd, on, _lifetime.Token));
    } }

    private async void Show_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("WindowRow.Show_Click")) {
        var row = SelectedRow();
        if (row == null) return;

        bool show = !row.Visible;
        if (!show && !Confirm("隐藏窗口",
                "确定要隐藏「" + row.Title + "」吗？\n\n" +
                "窗口会从这台电脑的屏幕上消失（进程还在跑）。隐藏后它仍然留在列表里，" +
                "随时可以点「显示窗口」恢复。",
                MessageBoxImage.Question))
            return;

        await RunActionAsync(row, show ? "显示窗口" : "隐藏窗口",
            r => _source.ShowWindowAsync(r.Hwnd, show, _lifetime.Token));
    } }

    private async void Activate_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("WindowRow.Activate_Click")) {
        var row = SelectedRow();
        if (row == null) return;
        await RunActionAsync(row, "切换到该窗口", r => _source.ActivateWindowAsync(r.Hwnd, _lifetime.Token));
    } }

    private async void Close_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("WindowRow.Close_Click")) {
        var row = SelectedRow();
        if (row == null) return;

        if (!Confirm("关闭窗口",
                "确定要关闭「" + row.Title + "」吗？\n\n" +
                "进程：" + (string.IsNullOrEmpty(row.Process) ? "?" : row.Process) + "（PID " + row.PidText + "）\n" +
                "类名：" + row.ClassName + "\n\n" +
                "这和点窗口右上角的 ✕ 一样，对方程序可能会弹「要保存吗」；未保存的数据有丢失风险。",
                MessageBoxImage.Warning))
            return;

        await RunActionAsync(row, "关闭窗口", r => _source.CloseWindowAsync(r.Hwnd, _lifetime.Token));
    } }

    private async void Move_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("WindowRow.Move_Click")) {
        var row = SelectedRow();
        if (row == null) return;

        int? x, y, w, h;
        if (!TryReadBox(XBox, "X", out x)) return;
        if (!TryReadBox(YBox, "Y", out y)) return;
        if (!TryReadBox(WBox, "宽", out w)) return;
        if (!TryReadBox(HBox, "高", out h)) return;

        // 服务器按「成对」处理：只有 x 没有 y 就没法移动，先在客户端挡住
        if (x.HasValue != y.HasValue)
        {
            MessageBox.Show(this, "X 和 Y 要一起填（只填一个没法移动窗口）。", "Watching",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (w.HasValue != h.HasValue)
        {
            MessageBox.Show(this, "宽和高要一起填（只填一个没法缩放窗口）。", "Watching",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!x.HasValue && !w.HasValue)
        {
            MessageBox.Show(this, "位置和尺寸都空着，没有可应用的改动。", "Watching",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await RunActionAsync(row, "移动/缩放",
            r => _source.MoveWindowAsync(r.Hwnd, x, y, w, h, _lifetime.Token));
    } }

    /// <summary>读一个输入框：空 = null（这一项不动），非法数字 = 提示并返回 false。</summary>
    private bool TryReadBox(System.Windows.Controls.TextBox box, string name, out int? value)
    { using (Watching.Common.Trace.Enter("WindowRow.TryReadBox")) {
        value = null;
        string text = (box.Text ?? "").Trim();
        if (text.Length == 0) return true;

        if (int.TryParse(text, out var parsed))
        {
            value = parsed;
            return true;
        }

        MessageBox.Show(this, "「" + name + "」填的不是整数：" + text, "Watching",
            MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    } }

    private async Task RunActionAsync(WindowRow row, string what,
        Func<WindowRow, Task<RemoteOpResult>> action)
    { using (Watching.Common.Trace.Enter("WindowRow.RunActionAsync")) {
        if (row == null) return;

        bool timerWasRunning = _autoRefresh.IsEnabled;
        _autoRefresh.Stop();
        StatusText.Text = "正在" + what + "…";

        try
        {
            var result = await action(row);
            if (_closed) return;

            if (result == null)
            {
                StatusText.Text = "服务端没有返回结果";
            }
            else if (result.ok)
            {
                StatusText.Text = string.IsNullOrEmpty(result.message)
                    ? what + "成功"
                    : what + "：" + result.message;
            }
            else
            {
                StatusText.Text = what + "失败：" +
                                  (string.IsNullOrEmpty(result.error) ? (result.code ?? "未知原因") : result.error);
            }
        }
        catch (OperationCanceledException) { }
        catch (RemoteToolsException ex)
        {
            StatusText.Text = what + "失败：" + ex.FriendlyMessage;
            Log.Write("[窗口管理器] " + what + "失败：" + ex.FriendlyMessage);
        }
        catch (Exception ex)
        {
            StatusText.Text = what + "失败：" + ex.Message;
            Log.Error("[窗口管理器] " + what + "失败", ex);
        }
        finally
        {
            if (timerWasRunning && !_closed) _autoRefresh.Start();
        }

        await ReloadAsync(rebuild: false);
    } }

    private bool Confirm(string title, string message, MessageBoxImage icon)
    { using (Watching.Common.Trace.Enter("WindowRow.Confirm")) {
        bool timerWasRunning = _autoRefresh.IsEnabled;
        _autoRefresh.Stop();
        try
        {
            return MessageBox.Show(this, message, "Watching · " + title,
                       MessageBoxButton.YesNo, icon, MessageBoxResult.No) == MessageBoxResult.Yes;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (timerWasRunning && !_closed) _autoRefresh.Start();
        }
    } }

    // ==================== 简单工厂 ====================

    /// <summary>服务端托盘菜单用：本机窗口管理器（直接调 WindowService，不走 HTTP、不需要授权）。</summary>
    public static void ShowLocal(Server.TaskService tasks, Server.WindowService windows)
    { using (Watching.Common.Trace.Enter("WindowRow.ShowLocal")) {
        try
        {
            var window = new WindowManagerWindow(new Server.LocalToolsSource(tasks, windows), "本机");
            window.Show();
            window.Activate();
        }
        catch (Exception ex)
        {
            Log.Error("[窗口管理器] 打开本机窗口管理器失败", ex);
        }
    } }
}

// TracePatch:done
