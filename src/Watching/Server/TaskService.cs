using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// 任务管理器（#16）：本机进程列表 + 结束进程 / 切换到前台 / 最小化。
///
/// 数据来源用 <see cref="Process"/>（够用，且零第三方依赖；不用 System.Management）。
/// CPU% 靠两次 <see cref="Process.TotalProcessorTime"/> 采样相减：
/// 第一次调用所有进程都是 0%，从第二次开始才是真实值 —— 和任务管理器刚打开时一样。
///
/// 全部包 try/catch：受保护进程（System / 杀软 / 提权进程）读不到详情时只把
/// access 标成 false，不会抛异常、更不会让服务端崩。
///
/// net48/net10 都能编：只用 Process + DllImport。
/// </summary>
public sealed class TaskService
{
    /// <summary>CPU 采样的上一次数据（pid → 累计 CPU 时间 + 采样时刻）。</summary>
    private struct CpuSample
    {
        public long Ticks;    // TotalProcessorTime.Ticks（100ns）
        public long Ms;       // Compat.NowMs（单调毫秒）
    }

    private readonly object _gate = new object();
    private readonly Dictionary<int, CpuSample> _prev = new Dictionary<int, CpuSample>();
    private readonly int _cpuCount = Math.Max(1, Environment.ProcessorCount);
    private readonly WindowService _windows;

    /// <summary>是否已经做过第一次采样（第一次必然全是 0%）。</summary>
    private bool _sampled;

    public TaskService(WindowService windows = null)
    {
        _windows = windows ?? new WindowService();
    }

    // ==================== 列表 ====================

    /// <summary>
    /// 枚举进程。<paramref name="sort"/> 支持 cpu（默认）/ mem / name / pid / started。
    /// 多次调用之间靠 <see cref="_prev"/> 算 CPU%，所以并发调用要串行化（lock 住整段）。
    /// </summary>
    public TaskListResponse List(string sort)
    { using (Watching.Common.Trace.Enter("TaskService.List")) {
        var response = new TaskListResponse
        {
            ok = true,
            sort = NormalizeSort(sort),
            cpuCount = _cpuCount,
            timestamp = RemoteToolsFormat.NowMs()
        };

        var sw = Stopwatch.StartNew();
        var list = new List<TaskProcessInfo>(256);

        lock (_gate)
        {
            bool firstSample = !_sampled;

            long now = Compat.NowMs;
            long foregroundPid = ForegroundPid();
            var next = new Dictionary<int, CpuSample>(_prev.Count + 16);

            Process[] all = null;
            try
            {
                all = Process.GetProcesses();
            }
            catch (Exception ex)
            {
                Log.Error("[任务] 枚举进程失败", ex);
                response.ok = false;
                response.code = "error";
                response.error = "枚举进程失败：" + ex.Message;
                response.processes = list;
                response.count = 0;
                response.elapsedMs = (int)sw.ElapsedMilliseconds;
                return response;
            }

            foreach (var p in all)
            {
                if (p == null) continue;

                try
                {
                    var info = Describe(p, now, foregroundPid, next);
                    if (info != null) list.Add(info);
                }
                catch (Exception ex)
                {
                    // 单个进程出事不影响整张表
                    Log.Write("[任务] 读取进程信息失败：" + ex.Message);
                }
                finally
                {
                    try { p.Dispose(); } catch { }
                }
            }

            // 采样表换新的（死掉的 pid 顺便被清掉，不会无限增长）
            _prev.Clear();
            foreach (var pair in next) _prev[pair.Key] = pair.Value;

            _sampled = true;
            response.firstSample = firstSample;
        }

        Sort(list, response.sort);

        response.processes = list;
        response.count = list.Count;
        response.elapsedMs = (int)sw.ElapsedMilliseconds;
        return response;
    } }

    /// <summary>读取一个进程；进程刚好退出时返回 null。</summary>
    private TaskProcessInfo Describe(Process p, long nowMs, long foregroundPid, Dictionary<int, CpuSample> next)
    { using (Watching.Common.Trace.Enter("TaskService.Describe")) {
        int pid;
        try { pid = p.Id; } catch { return null; }

        var info = new TaskProcessInfo
        {
            pid = pid,
            name = SafeName(p),
            title = "",
            responding = true,
            access = true
        };

        // ---- CPU：两次 TotalProcessorTime 相减 ----
        try
        {
            var total = p.TotalProcessorTime;
            var sample = new CpuSample { Ticks = total.Ticks, Ms = nowMs };
            next[pid] = sample;

            if (_prev.TryGetValue(pid, out var prev))
            {
                long elapsedMs = nowMs - prev.Ms;
                double usedMs = (sample.Ticks - prev.Ticks) / 10000.0;   // TimeSpan tick = 100ns
                if (elapsedMs > 0 && usedMs > 0)
                {
                    // 归一化到整机算力：4 核机器吃满 1 核 = 25%（和任务管理器一致）
                    info.cpu = Compat.Clamp(usedMs / elapsedMs / _cpuCount * 100.0, 0, 100);
                }
            }
        }
        catch
        {
            // 受保护进程拿不到 CPU 时间：保持 0，不记日志（每次刷新都会失败，日志会被刷爆）
            info.access = false;
        }

        // ---- 内存 / 响应 / 启动时间 / 主窗口 ----
        try
        {
            info.workingSet = p.WorkingSet64;
            info.privateBytes = p.PrivateMemorySize64;
        }
        catch { info.access = false; }

        try
        {
            var start = p.StartTime;
            info.startedMs = new DateTimeOffset(start).ToUnixTimeMilliseconds();
            info.started = start.ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch
        {
            // 权限不足时 StartTime 会抛，留空
            info.startedMs = 0;
            info.started = "";
        }

        IntPtr mainWindow = IntPtr.Zero;
        try
        {
            mainWindow = p.MainWindowHandle;
            if (mainWindow != IntPtr.Zero)
            {
                // 主窗口标题：有主窗口的进程才有，用它来区分同名进程（一堆 chrome.exe）
                try { info.title = p.MainWindowTitle ?? ""; } catch { }
            }
        }
        catch { info.access = false; }

        // 「是否响应」不用 Process.Responding（它对卡死进程会阻塞最多 5 秒），
        // 改成自己发 WM_NULL + SMTO_ABORTIFHUNG + 120ms 超时，2 秒刷新也不会卡。
        info.responding = IsWindowResponding(mainWindow);
        info.foreground = pid > 0 && pid == foregroundPid;

        return info;
    } }

    private static string SafeName(Process p)
    { using (Watching.Common.Trace.Enter("TaskService.SafeName")) {
        try { return p.ProcessName ?? ""; }
        catch { return ""; }
    } }

    /// <summary>当前前台窗口属于哪个进程（拿不到返回 -1）。</summary>
    private static long ForegroundPid()
    { using (Watching.Common.Trace.Enter("TaskService.ForegroundPid")) {
        try
        {
            var hwnd = WindowApi.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return -1;
            int pid;
            WindowApi.GetWindowThreadProcessId(hwnd, out pid);
            return pid;
        }
        catch { return -1; }
    } }

    /// <summary>
    /// 窗口是不是「有响应」：发一个 WM_NULL 过去，120ms 内回得来就算响应。
    /// 没有窗口的进程（后台服务）算响应 —— 它根本没有界面可以卡。
    /// </summary>
    private static bool IsWindowResponding(IntPtr hwnd)
    { using (Watching.Common.Trace.Enter("TaskService.IsWindowResponding")) {
        if (hwnd == IntPtr.Zero) return true;
        try
        {
            IntPtr result;
            return WindowApi.SendMessageTimeout(hwnd, WindowApi.WM_NULL, IntPtr.Zero, IntPtr.Zero,
                WindowApi.SMTO_ABORTIFHUNG | WindowApi.SMTO_BLOCK, 120, out result) != IntPtr.Zero;
        }
        catch
        {
            // 发不过去（权限）也不冤枉人家卡死
            return true;
        }
    } }

    private static string NormalizeSort(string sort)
    { using (Watching.Common.Trace.Enter("TaskService.NormalizeSort")) {
        string s = (sort ?? "").Trim().ToLowerInvariant();
        switch (s)
        {
            case "cpu":
            case "mem":
            case "memory":
            case "name":
            case "pid":
            case "started":
            case "start":
                return s == "memory" ? "mem" : (s == "start" ? "started" : s);
            default:
                return "cpu";
        }
    } }

    private static void Sort(List<TaskProcessInfo> list, string sort)
    { using (Watching.Common.Trace.Enter("TaskService.Sort")) {
        switch (sort)
        {
            case "mem":
                list.Sort((a, b) => b.workingSet.CompareTo(a.workingSet));
                break;

            case "name":
                list.Sort((a, b) => string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase));
                break;

            case "pid":
                list.Sort((a, b) => a.pid.CompareTo(b.pid));
                break;

            case "started":
                list.Sort((a, b) => a.startedMs.CompareTo(b.startedMs));
                break;

            default: // cpu
                list.Sort((a, b) =>
                {
                    int byCpu = b.cpu.CompareTo(a.cpu);
                    return byCpu != 0 ? byCpu : b.workingSet.CompareTo(a.workingSet);
                });
                break;
        }
    } }

    // ==================== 操作 ====================

    /// <summary>
    /// 结束进程。**危险操作**：HTTP 端点必须带 confirm=1 才会调到这里，
    /// 本机窗口是先弹确认框再调。受保护进程返回明确的错误码 denied。
    /// </summary>
    public RemoteOpResult Kill(int pid)
    { using (Watching.Common.Trace.Enter("TaskService.Kill")) {
        if (pid <= 0) return Fail(pid, "badpid", "PID 不合法");

        int self;
        try { self = Process.GetCurrentProcess().Id; }
        catch { self = -1; }

        if (pid == self) return Fail(pid, "self", "这是 Watching 服务端自己（PID " + pid + "），不能结束");
        if (pid == 4) return Fail(pid, "protected", "System 进程（PID 4）不能被结束");
        if (pid == 0) return Fail(pid, "idle", "Idle 进程（PID 0）不能被结束");

        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill();

            // 等最多 3 秒确认真的退了（有些进程 Kill 之后还要慢慢清理）
            bool exited = false;
            try { exited = p.WaitForExit(3000); } catch { }

            var ok = RemoteOpResult.Ok(exited
                ? "已结束进程 " + pid
                : "结束请求已发出，进程还在退出中（某些进程会残留一会儿）");
            ok.pid = pid;
            return ok;
        }
        catch (ArgumentException)
        {
            return Fail(pid, "nosuchpid", "PID " + pid + " 的进程已经不存在了（可能刚刚自己退出）");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return Fail(pid, "denied",
                "权限不足，系统拒绝结束 PID " + pid + "（" + ex.Message + "）。" +
                "受保护进程 / 杀毒软件 / 以更高权限运行的程序需要服务端也以管理员身份启动");
        }
        catch (InvalidOperationException)
        {
            return Fail(pid, "nosuchpid", "PID " + pid + " 的进程已经退出了");
        }
        catch (NotSupportedException ex)
        {
            return Fail(pid, "denied", "这个进程不支持远程结束：" + ex.Message);
        }
        catch (Exception ex)
        {
            Log.Error("[任务] 结束进程失败 pid=" + pid, ex);
            return Fail(pid, "error", "结束进程失败：" + ex.Message);
        }
    } }

    /// <summary>把该进程的主窗口拉到前台。</summary>
    public RemoteOpResult Activate(int pid)
    { using (Watching.Common.Trace.Enter("TaskService.Activate")) {
        try
        {
            if (pid <= 0) return Fail(pid, "badpid", "PID 不合法");

            IntPtr hwnd;
            string problem;
            if (!TryGetMainWindow(pid, out hwnd, out problem)) return Fail(pid, "nowindow", problem);

            var result = _windows.Activate(hwnd.ToInt64());
            result.pid = pid;
            result.hwnd = hwnd.ToInt64();
            return result;
        }
        catch (Exception ex)
        {
            Log.Error("[任务] 切换前台失败 pid=" + pid, ex);
            return Fail(pid, "error", "切换前台失败：" + ex.Message);
        }
    } }

    /// <summary>最小化该进程的主窗口。</summary>
    public RemoteOpResult Minimize(int pid)
    { using (Watching.Common.Trace.Enter("TaskService.Minimize")) {
        try
        {
            if (pid <= 0) return Fail(pid, "badpid", "PID 不合法");

            IntPtr hwnd;
            string problem;
            if (!TryGetMainWindow(pid, out hwnd, out problem)) return Fail(pid, "nowindow", problem);

            bool ok = WindowApi.ShowWindow(hwnd, WindowApi.SW_MINIMIZE);

            var result = new RemoteOpResult { ok = ok, pid = pid, hwnd = hwnd.ToInt64() };
            if (ok) result.message = "已最小化";
            else
            {
                result.code = "denied";
                result.error = "系统拒绝最小化这个窗口（权限级别不同）";
            }
            return result;
        }
        catch (Exception ex)
        {
            Log.Error("[任务] 最小化失败 pid=" + pid, ex);
            return Fail(pid, "error", "最小化失败：" + ex.Message);
        }
    } }

    /// <summary>取进程的主窗口句柄；没有主窗口（后台进程）给出明确理由。</summary>
    private static bool TryGetMainWindow(int pid, out IntPtr hwnd, out string problem)
    {
        hwnd = IntPtr.Zero;
        problem = null;

        try
        {
            using var p = Process.GetProcessById(pid);
            hwnd = p.MainWindowHandle;
        }
        catch (ArgumentException)
        {
            problem = "PID " + pid + " 的进程已经不存在了";
            return false;
        }
        catch (Exception ex)
        {
            problem = "读取进程主窗口失败：" + ex.Message;
            return false;
        }

        if (hwnd == IntPtr.Zero || !WindowApi.IsWindow(hwnd))
        {
            problem = "这个进程没有可见的主窗口（后台进程 / 窗口都隐藏了）";
            return false;
        }

        return true;
    }

    private static RemoteOpResult Fail(int pid, string code, string error)
    { using (Watching.Common.Trace.Enter("TaskService.Fail")) {
        var result = RemoteOpResult.Fail(code, error);
        result.pid = pid;
        return result;
    } }
}

// TracePatch:done
