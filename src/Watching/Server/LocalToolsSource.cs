using System.Threading;
using System.Threading.Tasks;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// 本机的数据源（#16）：把 <see cref="TaskService"/> / <see cref="WindowService"/> 包装成
/// 和远端 HTTP 客户端同一套 <see cref="ITaskSource"/> / <see cref="IWindowSource"/> 接口。
///
/// 这样那个 WPF 界面（TaskManagerWindow / WindowManagerWindow）只写一遍：
/// 服务端托盘里打开就是「本机」，客户端打开就是「远端」，按钮和列表逻辑完全一致。
///
/// 所有调用都丢到线程池（Task.Run）：枚举进程要几十毫秒、结束进程还要等最多 3 秒，
/// 直接在 UI 线程跑会把界面顶住（硬性约束：刷新不卡 UI）。
/// </summary>
public sealed class LocalToolsSource : ITaskSource, IWindowSource
{
    private readonly TaskService _tasks;
    private readonly WindowService _windows;

    public LocalToolsSource(TaskService tasks, WindowService windows)
    {
        _tasks = tasks;
        _windows = windows;
    }

    /// <summary>本机模式：服务端自己就是被管理的那台电脑。</summary>
    public string Describe => "本机";

    // ---------------- ITaskSource ----------------

    public Task<TaskListResponse> ListProcessesAsync(string sort, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("LocalToolsSource.ListProcessesAsync")) { return Task.Run(() => _tasks.List(sort), ct); } }

    public Task<RemoteOpResult> KillProcessAsync(int pid, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("LocalToolsSource.KillProcessAsync")) { return Task.Run(() => _tasks.Kill(pid), ct); } }

    public Task<RemoteOpResult> ActivateProcessAsync(int pid, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("LocalToolsSource.ActivateProcessAsync")) { return Task.Run(() => _tasks.Activate(pid), ct); } }

    public Task<RemoteOpResult> MinimizeProcessAsync(int pid, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("LocalToolsSource.MinimizeProcessAsync")) { return Task.Run(() => _tasks.Minimize(pid), ct); } }

    // ---------------- IWindowSource ----------------

    public Task<WindowListResponse> ListWindowsAsync(bool includeUntitled, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("LocalToolsSource.ListWindowsAsync")) { return Task.Run(() => _windows.List(includeUntitled), ct); } }

    public Task<RemoteOpResult> SetTopmostAsync(long hwnd, bool on, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("LocalToolsSource.SetTopmostAsync")) { return Task.Run(() => _windows.SetTopmost(hwnd, on), ct); } }

    public Task<RemoteOpResult> MoveWindowAsync(long hwnd, int? x, int? y, int? w, int? h, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("LocalToolsSource.MoveWindowAsync")) { return Task.Run(() => _windows.Move(hwnd, x, y, w, h), ct); } }

    public Task<RemoteOpResult> ShowWindowAsync(long hwnd, bool show, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("LocalToolsSource.ShowWindowAsync")) { return Task.Run(() => _windows.Show(hwnd, show), ct); } }

    public Task<RemoteOpResult> CloseWindowAsync(long hwnd, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("LocalToolsSource.CloseWindowAsync")) { return Task.Run(() => _windows.Close(hwnd), ct); } }

    public Task<RemoteOpResult> ActivateWindowAsync(long hwnd, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("LocalToolsSource.ActivateWindowAsync")) { return Task.Run(() => _windows.Activate(hwnd), ct); } }

    /// <summary>
    /// 什么都不释放：TaskService / WindowService 归 ServerHost 所有，托盘窗口关掉以后
    /// CPU 采样表还要继续给下一个窗口（和 HTTP 请求）用。
    /// </summary>
    public void Dispose() { using (Watching.Common.Trace.Enter("LocalToolsSource.Dispose")) { } }
}

// TracePatch:done
