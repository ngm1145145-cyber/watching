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

/// <summary>任务管理器里的一行（ListView 的 ItemData）。</summary>
public sealed class TaskRow : INotifyPropertyChanged
{
    private TaskProcessInfo _info;

    public TaskRow(TaskProcessInfo info)
    {
        _info = info ?? new TaskProcessInfo();
    }

    public TaskProcessInfo Info => _info;

    public int Pid => _info.pid;

    public string PidText => _info.pid.ToString();

    public string Name => string.IsNullOrEmpty(_info.name) ? "(未知)" : _info.name;

    public string Title => _info.title;

    public string CpuText => _info.CpuText;

    public string MemoryText => _info.MemoryText;

    public string PrivateText => _info.PrivateText;

    public string StartedText => _info.StartedText;

    public string StateText => _info.StateText;

    /// <summary>过滤用：进程名 + 窗口标题，小写。</summary>
    public string SearchText => ((_info.name ?? "") + "\n" + (_info.title ?? "")).ToLowerInvariant();

    /// <summary>
    /// 自动刷新时用新数据原地更新（同一个 PID 的行对象不换）：
    /// 行对象不变 → ListView 的选中行和滚动位置都不会动。
    /// 空字符串当属性名 = 通知「所有属性都变了」。
    /// </summary>
    public void Update(TaskProcessInfo info)
    { using (Watching.Common.Trace.Enter("TaskRow.Update")) {
        _info = info ?? _info;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    } }

    public event PropertyChangedEventHandler PropertyChanged;
}

/// <summary>
/// 「任务管理器」窗口（#16）：PID / 进程名 / CPU% / 内存 / 启动时间 / 是否前台 / 是否响应，
/// 可以对选中进程做「切换到前台」「最小化」「结束进程」。
///
/// 数据源是 <see cref="ITaskSource"/>：
///   * 服务端托盘菜单打开 → LocalToolsSource（直接调 TaskService，不过 HTTP）
///   * 客户端 HUD 打开     → RemoteToolsClient（走 /api/tasks，服务端会先弹授权确认）
/// 界面代码只有这一份。
///
/// 刷新策略（硬性约束：不卡 UI、刷新不丢位置）：
///   * 每 2 秒自动刷新，数据在线程池上取（LocalToolsSource 内部 Task.Run / HTTP 本身异步）；
///   * 自动刷新**只原地更新数字**，不重排、不换 ItemsSource → 选中行和滚动位置完全不动；
///   * 手动「刷新」或切换排序才重排列表，重排前后按 PID 恢复选中、按偏移恢复滚动
///     （_restoringScroll 期间忽略 ScrollChanged，别把程序性滚动记成用户滚动）。
/// </summary>
public partial class TaskManagerWindow : Window
{
    /// <summary>自动刷新间隔（需求：2 秒）。</summary>
    private const int RefreshSeconds = 2;

    private readonly ITaskSource _source;
    private readonly DispatcherTimer _autoRefresh;
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>所有行（过滤交给 ICollectionView，集合本身保持服务端给的顺序）。</summary>
    private readonly ObservableCollection<TaskRow> _rows = new();

    /// <summary>PID → 行，自动刷新时按它原地更新。</summary>
    private readonly Dictionary<int, TaskRow> _byPid = new();

    private readonly ICollectionView _view;

    private string _filterText = "";
    private bool _closed;
    private bool _busy;

    // ---- 保持滚动 / 选中用的状态 ----
    private bool _restoringScroll;
    private double _savedOffset;
    private int _savedPid = -1;

    /// <summary>已经提示过「第一次采样 CPU 是空的」。</summary>
    private bool _firstSampleHintShown;

    public TaskManagerWindow(ITaskSource source)
        : this(source, null)
    {
    }

    /// <summary>
    /// <paramref name="titleSuffix"/> 拼在窗口标题后面（"本机" / "192.168.1.8:8899"）；
    /// 传 null 就用数据源自己的 <see cref="ITaskSource.Describe"/>。
    /// </summary>
    public TaskManagerWindow(ITaskSource source, string titleSuffix)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));
        _source = source;

        InitializeComponent();

        // #12 点击日志：一行覆盖该窗口所有按钮/勾选框（仅 --debug 时写入）
        try { ClickLog.Attach(this, "任务管理器"); } catch { }

        string suffix = titleSuffix ?? SafeDescribe();
        Title = "Watching · 任务管理器" + (string.IsNullOrEmpty(suffix) ? "" : " — " + suffix);
        SourceText.Text = string.IsNullOrEmpty(suffix) ? "未知来源" : suffix;

        // 过滤：视图过滤，集合本身不动（自动刷新的原地更新才不会把行过滤掉又加回来）
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = FilterRow;
        TaskList.ItemsSource = _view;

        // ScrollChanged 是冒泡事件：挂在 ListView 上就能收到里面 ScrollViewer 的滚动
        TaskList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(TaskList_ScrollChanged));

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
    { using (Watching.Common.Trace.Enter("TaskRow.SafeDescribe")) {
        try { return _source.Describe; } catch { return ""; }
    } }

    private void Cleanup()
    { using (Watching.Common.Trace.Enter("TaskRow.Cleanup")) {
        _closed = true;
        try { _autoRefresh.Stop(); } catch { }
        try { _lifetime.Cancel(); } catch { }
        try { _source.Dispose(); } catch { }
    } }

    // ==================== 刷新 ====================

    /// <summary>用户显式刷新：重排 + 恢复选中/滚动。</summary>
    private async void Refresh_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("TaskRow.Refresh_Click")) { await ReloadAsync(rebuild: true); } }

    private async void Sort_Changed(object sender, SelectionChangedEventArgs e)
    { using (Watching.Common.Trace.Enter("TaskRow.Sort_Changed")) {
        if (!IsLoaded) return;
        await ReloadAsync(rebuild: true);
    } }

    private void Filter_Changed(object sender, TextChangedEventArgs e)
    { using (Watching.Common.Trace.Enter("TaskRow.Filter_Changed")) {
        _filterText = (FilterBox.Text ?? "").Trim().ToLowerInvariant();
        try { _view?.Refresh(); } catch { }

        // 过滤只影响"看得见哪些行"，不动数据和选中（被过滤掉的选中行会取消选中）
        UpdateButtons();
        StatusText.Text = string.IsNullOrEmpty(_filterText)
            ? "匹配 " + _rows.Count + " 个进程"
            : "过滤「" + FilterBox.Text.Trim() + "」：" + VisibleCount() + " / " + _rows.Count + " 个进程";
    } }

    private int VisibleCount()
    { using (Watching.Common.Trace.Enter("TaskRow.VisibleCount")) {
        try { return _view == null ? _rows.Count : _view.Cast<object>().Count(); }
        catch { return _rows.Count; }
    } }

    private bool FilterRow(object item)
    { using (Watching.Common.Trace.Enter("TaskRow.FilterRow")) {
        if (string.IsNullOrEmpty(_filterText)) return true;
        var row = item as TaskRow;
        if (row == null) return false;
        return row.SearchText.IndexOf(_filterText, StringComparison.Ordinal) >= 0;
    } }

    /// <summary>自动刷新：只在窗口可见、没有别的请求在跑、没有弹窗时执行。</summary>
    private async Task AutoRefreshAsync()
    { using (Watching.Common.Trace.Enter("TaskRow.AutoRefreshAsync")) {
        if (_closed || !IsVisible || _busy) return;
        if (AutoRefreshCheck.IsChecked != true) return;
        await ReloadAsync(rebuild: false);
    } }

    /// <summary>
    /// 读一次进程列表。
    /// <paramref name="rebuild"/> = true：按当前排序重建集合（手动刷新 / 换排序）；
    /// false：原地更新（2 秒自动刷新，保住选中和滚动）。
    /// </summary>
    private async Task ReloadAsync(bool rebuild)
    { using (Watching.Common.Trace.Enter("TaskRow.ReloadAsync")) {
        if (_closed || _busy) return;
        _busy = true;

        try
        {
            string sort = CurrentSort();
            var resp = await _source.ListProcessesAsync(sort, _lifetime.Token);
            if (_closed) return;

            if (resp == null || !resp.ok)
            {
                StatusText.Text = "读取进程列表失败：" +
                                  (resp == null ? "服务端没有返回数据" : (resp.error ?? resp.code ?? "未知错误"));
                return;
            }

            ApplyResponse(resp, rebuild);
        }
        catch (OperationCanceledException) { }
        catch (RemoteToolsException ex)
        {
            StatusText.Text = ex.FriendlyMessage;
            Log.Write("[任务管理器] " + ex.FriendlyMessage);
        }
        catch (Exception ex)
        {
            StatusText.Text = "读取进程列表失败：" + ex.Message;
            Log.Error("[任务管理器] 读取进程列表失败", ex);
        }
        finally
        {
            _busy = false;
        }
    } }

    private void ApplyResponse(TaskListResponse resp, bool rebuild)
    { using (Watching.Common.Trace.Enter("TaskRow.ApplyResponse")) {
        var incoming = resp.processes ?? new List<TaskProcessInfo>();

        if (rebuild)
        {
            int keepPid = SelectedPid() > 0 ? SelectedPid() : _savedPid;
            double keepOffset = ListScrollHelper.Offset(TaskList);

            _restoringScroll = true;
            try
            {
                _rows.Clear();
                _byPid.Clear();
                foreach (var p in incoming)
                {
                    var row = new TaskRow(p);
                    _rows.Add(row);
                    _byPid[p.pid] = row;
                }
                _view.Refresh();       // 过滤条件重算（换排序后整表都变了）
            }
            catch (Exception ex)
            {
                Log.Error("[任务管理器] 重建列表失败", ex);
            }

            // 注意：_restoringScroll 到 RestorePosition 的最后一轮才放开（那里还要再补一次偏移），
            // 这里不能提前清掉，否则「换数据源导致的归零」会被记成用户滚动。
            RestorePosition(keepOffset, keepPid);
        }
        else
        {
            // 原地更新：行对象不换，ListView 不会重排、不会滚回顶部、选中也不丢
            var alive = new List<int>(incoming.Count);
            foreach (var p in incoming)
            {
                alive.Add(p.pid);
                if (_byPid.TryGetValue(p.pid, out var row))
                {
                    row.Update(p);
                }
                else
                {
                    // 新冒出来的进程：追加到末尾（不排序，免得动滚动位置）
                    row = new TaskRow(p);
                    _byPid[p.pid] = row;
                    _rows.Add(row);
                }
            }

            if (_byPid.Count > alive.Count)
            {
                var aliveSet = new HashSet<int>(alive);
                var dead = new List<TaskRow>();
                foreach (var pair in _byPid)
                {
                    if (!aliveSet.Contains(pair.Key)) dead.Add(pair.Value);
                }
                foreach (var row in dead)
                {
                    _byPid.Remove(row.Pid);
                    _rows.Remove(row);
                }
            }
        }

        UpdateButtons();
        UpdateStatus(resp, rebuild);
    } }

    private void UpdateStatus(TaskListResponse resp, bool rebuild)
    { using (Watching.Common.Trace.Enter("TaskRow.UpdateStatus")) {
        string mode = CurrentSortText();
        string prefix = string.IsNullOrEmpty(_filterText) ? "" : "过滤中：" + VisibleCount() + " / " + _rows.Count + " 个 · ";

        if (resp != null && resp.firstSample && !_firstSampleHintShown)
        {
            _firstSampleHintShown = true;
            HintText.Text = "第一次采样：CPU% 现在是空的（需要两次采样相减），" + RefreshSeconds + " 秒后自动出现数字。";
        }

        StatusText.Text = prefix + _rows.Count + " 个进程 · " + resp?.cpuCount + " 核 · " + mode +
                          (rebuild ? "" : " · 已自动刷新");
    } }

    private string CurrentSort()
    { using (Watching.Common.Trace.Enter("TaskRow.CurrentSort")) {
        try
        {
            var item = SortBox.SelectedItem as ComboBoxItem;
            return item?.Tag as string ?? "cpu";
        }
        catch { return "cpu"; }
    } }

    private string CurrentSortText()
    { using (Watching.Common.Trace.Enter("TaskRow.CurrentSortText")) {
        try
        {
            var item = SortBox.SelectedItem as ComboBoxItem;
            return item?.Content as string ?? "CPU";
        }
        catch { return "CPU"; }
    } }

    // ==================== 选中 / 滚动 ====================

    private TaskRow SelectedRow() { using (Watching.Common.Trace.Enter("TaskRow.SelectedRow")) { return TaskList.SelectedItem as TaskRow; } }

    private int SelectedPid()
    { using (Watching.Common.Trace.Enter("TaskRow.SelectedPid")) {
        var row = SelectedRow();
        return row == null ? -1 : row.Pid;
    } }

    private void TaskList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    { using (Watching.Common.Trace.Enter("TaskRow.TaskList_SelectionChanged")) {
        if (_restoringScroll) return;
        _savedPid = SelectedPid();
        UpdateButtons();
    } }

    private void TaskList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    { using (Watching.Common.Trace.Enter("TaskRow.TaskList_ScrollChanged")) {
        // 程序性恢复滚动中：这不是用户干的，别把他的位置记成 0
        if (_restoringScroll) return;
        if (Math.Abs(e.VerticalOffset - _savedOffset) < 0.5) return;

        _savedOffset = e.VerticalOffset;
        _savedPid = SelectedPid();
    } }

    /// <summary>
    /// 等布局做完再把滚动位置/选中行放回去，恢复期间忽略 ScrollChanged，
    /// 再补一次偏移（虚拟化列表的 extent 有时要等一次布局才准）。
    /// </summary>
    private void RestorePosition(double offset, int pid)
    { using (Watching.Common.Trace.Enter("TaskRow.RestorePosition")) {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _restoringScroll = true;
            try
            {
                if (pid > 0)
                {
                    foreach (var item in TaskList.Items)
                    {
                        var row = item as TaskRow;
                        if (row != null && row.Pid == pid)
                        {
                            TaskList.SelectedItem = row;
                            break;
                        }
                    }
                }

                ListScrollHelper.SetOffset(TaskList, offset);
                UpdateButtons();
            }
            catch (Exception ex)
            {
                Log.Error("[任务管理器] 恢复选中/滚动位置失败", ex);
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { ListScrollHelper.SetOffset(TaskList, offset); } catch { }
                _restoringScroll = false;
            }), DispatcherPriority.Background);
        }), DispatcherPriority.Loaded);
    } }

    private void UpdateButtons()
    { using (Watching.Common.Trace.Enter("TaskRow.UpdateButtons")) {
        var row = SelectedRow();
        bool has = row != null && !_closed;

        ActivateButton.IsEnabled = has;
        MinimizeButton.IsEnabled = has;
        KillButton.IsEnabled = has;
    } }

    // ==================== 操作 ====================

    private async void TaskList_MouseDoubleClick(object sender,
        System.Windows.Input.MouseButtonEventArgs e)
    { using (Watching.Common.Trace.Enter("TaskRow.TaskList_MouseDoubleClick")) {
        if (SelectedRow() == null) return;
        await RunActionAsync(SelectedRow(), "切换到前台",
            row => _source.ActivateProcessAsync(row.Pid, _lifetime.Token));
    } }

    private async void Activate_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("TaskRow.Activate_Click")) {
        var row = SelectedRow();
        if (row == null) return;
        await RunActionAsync(row, "切换到前台", r => _source.ActivateProcessAsync(r.Pid, _lifetime.Token));
    } }

    private async void Minimize_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("TaskRow.Minimize_Click")) {
        var row = SelectedRow();
        if (row == null) return;
        await RunActionAsync(row, "最小化", r => _source.MinimizeProcessAsync(r.Pid, _lifetime.Token));
    } }

    private async void Kill_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("TaskRow.Kill_Click")) {
        var row = SelectedRow();
        if (row == null) return;

        string title = string.IsNullOrEmpty(row.Title) ? "" : "\n\n窗口标题：" + row.Title;
        if (!Confirm("结束进程",
                "确定要结束「" + row.Name + "」（PID " + row.Pid + "）吗？" + title +
                "\n\n这个程序会被强制关闭，未保存的数据会丢失。" +
                (row.Pid <= 8 ? "\n\n⚠ 这是系统关键进程，结束它可能导致系统不稳定。" : ""),
                MessageBoxImage.Warning))
            return;

        await RunActionAsync(row, "结束进程", r => _source.KillProcessAsync(r.Pid, _lifetime.Token));
    } }

    /// <summary>跑一个操作：暂停自动刷新 → 调数据源 → 状态栏显示结果 → 刷新一次列表。</summary>
    private async Task RunActionAsync(TaskRow row, string what,
        Func<TaskRow, Task<RemoteOpResult>> action)
    { using (Watching.Common.Trace.Enter("TaskRow.RunActionAsync")) {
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
            Log.Write("[任务管理器] " + what + "失败：" + ex.FriendlyMessage);
        }
        catch (Exception ex)
        {
            StatusText.Text = what + "失败：" + ex.Message;
            Log.Error("[任务管理器] " + what + "失败", ex);
        }
        finally
        {
            if (timerWasRunning && !_closed) _autoRefresh.Start();
        }

        await ReloadAsync(rebuild: false);
    } }

    /// <summary>二次确认框（弹窗期间暂停自动刷新，免得列表在对话框底下换数据）。</summary>
    private bool Confirm(string title, string message, MessageBoxImage icon)
    { using (Watching.Common.Trace.Enter("TaskRow.Confirm")) {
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

    /// <summary>
    /// 服务端托盘菜单用：本机任务管理器（直接调 TaskService，不走 HTTP、不需要授权）。
    /// </summary>
    public static void ShowLocal(Server.TaskService tasks, Server.WindowService windows)
    { using (Watching.Common.Trace.Enter("TaskRow.ShowLocal")) {
        try
        {
            var window = new TaskManagerWindow(new Server.LocalToolsSource(tasks, windows), "本机");
            window.Show();
            window.Activate();
        }
        catch (Exception ex)
        {
            Log.Error("[任务管理器] 打开本机任务管理器失败", ex);
        }
    } }
}

// TracePatch:done
