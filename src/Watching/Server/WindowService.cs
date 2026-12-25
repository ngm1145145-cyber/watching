using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// 窗口管理器（#16）：EnumWindows 列出所有顶层窗口，并提供置顶 / 移动缩放 / 显示隐藏 /
/// 关闭 / 切换到前台这几个操作。
///
/// 全部走 P/Invoke（零第三方依赖、不用 System.Management），并且**每个操作都 try/catch**：
/// 受保护窗口（UAC 提权窗口、别的会话的窗口、已经销毁的窗口）只会返回一条明确的错误，
/// 绝不会把服务端搞崩。
///
/// net48/net10 都能编：只用 DllImport + [StructLayout]，不用任何新 API。
/// </summary>
public sealed class WindowService
{
    /// <summary>窗口标题的读取上限（GetWindowText 会按这个长度截断）。</summary>
    private const int TitleChars = 512;

    private const int ClassChars = 256;

    /// <summary>
    /// 我们自己通过「隐藏窗口」藏起来的句柄。
    /// 为什么要记：列表默认只列 IsWindowVisible 的窗口，隐藏之后窗口就从列表里消失了，
    /// 用户再也没法把它显示回来（只能去任务栏乱点）。记住这些句柄后，即使已经不可见，
    /// 它们仍然留在列表里（状态显示「隐藏」），点「显示」就能恢复。
    /// </summary>
    private readonly HashSet<long> _hiddenByUs = new HashSet<long>();

    private readonly object _hiddenGate = new object();

    /// <summary>最多记多少个（防止用户点了一万次隐藏把内存撑大）。</summary>
    private const int HiddenTrackMax = 128;

    // ---------------- 对外：列表 ----------------

    /// <summary>
    /// 列出顶层窗口。
    /// </summary>
    /// <param name="includeUntitled">
    /// false（默认）= 只要标题非空的窗口。系统里有一大堆「无标题的隐藏辅助窗口」
    /// （MSCTFIME UI / Default IME / GDI+ Hook Window …），默认不列出来免得列表没法看；
    /// true = 全都列（调试 / 找隐藏窗口时用）。
    /// </param>
    /// <param name="titleFilter">标题包含这个子串（忽略大小写，空 = 不过滤）。</param>
    /// <param name="processFilter">进程名或类名包含这个子串（忽略大小写，空 = 不过滤）。</param>
    public WindowListResponse List(bool includeUntitled, string titleFilter = null, string processFilter = null)
    { using (Watching.Common.Trace.Enter("WindowService.List")) {
        var sw = Stopwatch.StartNew();
        var response = new WindowListResponse
        {
            ok = true,
            all = includeUntitled,
            timestamp = RemoteToolsFormat.NowMs()
        };

        var list = new List<WindowInfo>(256);

        try
        {
            // 前台窗口的句柄：标记「前台」用，也用来给 SetForegroundWindow 失败兜底
            IntPtr foreground = IntPtr.Zero;
            try { foreground = WindowApi.GetForegroundWindow(); } catch { }

            // pid → 进程名 缓存：一次枚举里同一个进程会开很多窗口，别反复查
            var names = new Dictionary<int, string>();

            WindowApi.EnumWindows((hwnd, _) =>
            {
                try
                {
                    if (hwnd == IntPtr.Zero) return true;

                    bool visible;
                    try { visible = WindowApi.IsWindowVisible(hwnd); }
                    catch { visible = false; }

                    // 不可见的窗口只有「被我们自己藏起来的」才继续列（否则列表会被几百个
                    // 系统辅助窗口淹掉，而且用户也没办法把别的进程的隐藏窗口"找"出来）
                    if (!visible && !IsHiddenByUs(hwnd)) return true;

                    var info = Describe(hwnd, foreground, names, includeUntitled, visible);
                    if (info == null) return true;      // 跳过（无标题 / 被过滤掉）

                    if (!string.IsNullOrEmpty(titleFilter) &&
                        (info.title ?? "").IndexOf(titleFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        return true;

                    if (!string.IsNullOrEmpty(processFilter))
                    {
                        bool hit = (info.process ?? "").IndexOf(processFilter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   (info.className ?? "").IndexOf(processFilter, StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!hit) return true;
                    }

                    list.Add(info);
                }
                catch (Exception ex)
                {
                    // 单个窗口读失败不能影响整张列表
                    Log.Write("[窗口] 读取窗口信息失败：" + ex.Message);
                }

                return true;   // 继续枚举
            }, IntPtr.Zero);

            response.windows = list;
            response.count = list.Count;
        }
        catch (Exception ex)
        {
            Log.Error("[窗口] 枚举窗口失败", ex);
            response.ok = false;
            response.code = "error";
            response.error = "枚举窗口失败：" + ex.Message;
            response.windows = list;
            response.count = list.Count;
        }

        response.elapsedMs = (int)sw.ElapsedMilliseconds;
        return response;
    } }

    private bool IsHiddenByUs(IntPtr hwnd)
    { using (Watching.Common.Trace.Enter("WindowService.IsHiddenByUs")) {
        long key = hwnd.ToInt64();
        lock (_hiddenGate) return _hiddenByUs.Contains(key);
    } }

    private void TrackHidden(IntPtr hwnd)
    { using (Watching.Common.Trace.Enter("WindowService.TrackHidden")) {
        long key = hwnd.ToInt64();
        lock (_hiddenGate)
        {
            if (_hiddenByUs.Count >= HiddenTrackMax) _hiddenByUs.Clear();
            _hiddenByUs.Add(key);
        }
    } }

    private void UntrackHidden(IntPtr hwnd)
    { using (Watching.Common.Trace.Enter("WindowService.UntrackHidden")) {
        long key = hwnd.ToInt64();
        lock (_hiddenGate) _hiddenByUs.Remove(key);
    } }

    /// <summary>把一个窗口的当前状态读成 <see cref="WindowInfo"/>；不满足条件返回 null。</summary>
    private static WindowInfo Describe(IntPtr hwnd, IntPtr foreground, Dictionary<int, string> nameCache,
        bool includeUntitled, bool visible)
    { using (Watching.Common.Trace.Enter("WindowService.Describe")) {
        if (hwnd == IntPtr.Zero) return null;

        string title = ReadTitle(hwnd);
        bool hasTitle = !string.IsNullOrWhiteSpace(title);

        // 无标题的系统辅助窗口（MSCTFIME UI / Default IME / GDI+ Hook …）默认不列出来，
        // 否则几百行全是空标题；?all=1 时保留，但标题写成 "(无标题)" 让用户看得出这是什么。
        if (!hasTitle && !includeUntitled) return null;

        int pid;
        WindowApi.GetWindowThreadProcessId(hwnd, out pid);

        var info = new WindowInfo
        {
            hwnd = hwnd.ToInt64(),
            title = hasTitle ? title : "(无标题)",
            className = ReadClassName(hwnd),
            pid = pid,
            process = ProcessName(pid, nameCache),
            visible = visible
        };
        info.handle = "0x" + info.hwnd.ToString("X");

        WindowApi.RECT rect;
        if (WindowApi.GetWindowRect(hwnd, out rect))
        {
            info.x = rect.Left;
            info.y = rect.Top;
            info.w = rect.Right - rect.Left;
            info.h = rect.Bottom - rect.Top;
        }

        try { info.minimized = WindowApi.IsIconic(hwnd); } catch { }
        try { info.maximized = WindowApi.IsZoomed(hwnd); } catch { }
        try
        {
            int ex = WindowApi.GetWindowLong(hwnd, WindowApi.GWL_EXSTYLE);
            info.topmost = (ex & WindowApi.WS_EX_TOPMOST) != 0;
        }
        catch { }

        info.foreground = foreground != IntPtr.Zero && foreground == hwnd;
        return info;
    } }

    private static string ReadTitle(IntPtr hwnd)
    { using (Watching.Common.Trace.Enter("WindowService.ReadTitle")) {
        try
        {
            var sb = new StringBuilder(TitleChars);
            int n = WindowApi.GetWindowText(hwnd, sb, sb.Capacity);
            return n > 0 ? sb.ToString() : "";
        }
        catch { return ""; }
    } }

    private static string ReadClassName(IntPtr hwnd)
    { using (Watching.Common.Trace.Enter("WindowService.ReadClassName")) {
        try
        {
            var sb = new StringBuilder(ClassChars);
            int n = WindowApi.GetClassName(hwnd, sb, sb.Capacity);
            return n > 0 ? sb.ToString() : "";
        }
        catch { return ""; }
    } }

    private static string ProcessName(int pid, Dictionary<int, string> cache)
    { using (Watching.Common.Trace.Enter("WindowService.ProcessName")) {
        if (pid <= 0) return "";
        if (cache != null && cache.TryGetValue(pid, out var cached)) return cached;

        string name = "";
        try
        {
            using var p = Process.GetProcessById(pid);
            name = p.ProcessName;
        }
        catch
        {
            // 受保护进程 / 进程刚好退出：拿不到名字就不名字，不影响列表
            name = "";
        }

        if (cache != null) cache[pid] = name;
        return name;
    } }

    // ==================== 操作 ====================

    /// <summary>置顶 / 取消置顶（HWND_TOPMOST / HWND_NOTOPMOST）。</summary>
    public RemoteOpResult SetTopmost(long hwnd, bool on)
    { using (Watching.Common.Trace.Enter("WindowService.SetTopmost")) {
        try
        {
            var handle = new IntPtr(hwnd);
            string problem;
            if (!CheckWindow(handle, out problem)) return RemoteOpResult.Fail("nohwnd", problem);

            var target = on ? WindowApi.HWND_TOPMOST : WindowApi.HWND_NOTOPMOST;
            bool ok = WindowApi.SetWindowPos(handle, target, 0, 0, 0, 0,
                WindowApi.SWP_NOMOVE | WindowApi.SWP_NOSIZE | WindowApi.SWP_NOACTIVATE);

            var result = new RemoteOpResult { ok = ok, hwnd = hwnd };
            if (!ok)
            {
                result.code = "denied";
                result.error = "系统拒绝了对这个窗口的操作（" + LastError() + "）" +
                               "，通常是权限级别不同（UAC 提权窗口）或窗口已销毁";
            }
            else
            {
                result.message = on ? "已置顶" : "已取消置顶";
            }
            return result;
        }
        catch (Exception ex)
        {
            Log.Error("[窗口] 置顶失败 hwnd=" + hwnd, ex);
            return RemoteOpResult.Fail("error", "置顶失败：" + ex.Message);
        }
    } }

    /// <summary>
    /// 移动 / 缩放。任一项传 null 表示「这一项别动」：
    ///   x/y 都不给 → SWP_NOMOVE；w/h 都不给 → SWP_NOSIZE。
    /// </summary>
    public RemoteOpResult Move(long hwnd, int? x, int? y, int? w, int? h)
    { using (Watching.Common.Trace.Enter("WindowService.Move")) {
        try
        {
            var handle = new IntPtr(hwnd);
            string problem;
            if (!CheckWindow(handle, out problem)) return RemoteOpResult.Fail("nohwnd", problem);

            uint flags = WindowApi.SWP_NOZORDER | WindowApi.SWP_NOACTIVATE | WindowApi.SWP_NOOWNERZORDER;

            int posX = 0, posY = 0, sizeW = 0, sizeH = 0;
            bool move = x.HasValue && y.HasValue;
            bool size = w.HasValue && h.HasValue;

            if (!move) flags |= WindowApi.SWP_NOMOVE;
            else
            {
                posX = Compat.Clamp(x.Value, -32768, 32768);
                posY = Compat.Clamp(y.Value, -32768, 32768);
            }

            if (!size) flags |= WindowApi.SWP_NOSIZE;
            else
            {
                // 宽高下限 1：0 会让窗口消失，负数会被系统当成「最大化」之类的怪值
                sizeW = Compat.Clamp(w.Value, 1, 32768);
                sizeH = Compat.Clamp(h.Value, 1, 32768);
            }

            bool ok = WindowApi.SetWindowPos(handle, IntPtr.Zero, posX, posY, sizeW, sizeH, flags);

            var result = new RemoteOpResult { ok = ok, hwnd = hwnd };
            if (!ok)
            {
                result.code = "denied";
                result.error = "系统拒绝了对这个窗口的操作（" + LastError() + "）" +
                               "，通常是权限级别不同（UAC 提权窗口）或窗口已销毁";
            }
            else
            {
                result.message = move && size ? "已移动并缩放" : (move ? "已移动" : (size ? "已缩放" : "没有改动"));
            }
            return result;
        }
        catch (Exception ex)
        {
            Log.Error("[窗口] 移动失败 hwnd=" + hwnd, ex);
            return RemoteOpResult.Fail("error", "移动/缩放失败：" + ex.Message);
        }
    } }

    /// <summary>
    /// 显示 / 隐藏。显示时如果窗口是最小化的会顺便还原（否则用户点了「显示」还是看不见）。
    ///
    /// 隐藏的窗口本来会被列表过滤掉（IsWindowVisible=false），那用户就再也点不到「显示」了，
    /// 所以这里把「我们自己藏起来的句柄」记在 <see cref="_hiddenByUs"/> 里，
    /// 列表会继续列出它们（状态显示「隐藏」），点「显示」就能恢复。
    /// </summary>
    public RemoteOpResult Show(long hwnd, bool show)
    { using (Watching.Common.Trace.Enter("WindowService.Show")) {
        try
        {
            var handle = new IntPtr(hwnd);
            string problem;
            if (!CheckWindow(handle, out problem)) return RemoteOpResult.Fail("nohwnd", problem);

            if (show)
            {
                int cmd = WindowApi.SW_SHOW;
                try { if (WindowApi.IsIconic(handle)) cmd = WindowApi.SW_RESTORE; } catch { }
                WindowApi.ShowWindow(handle, cmd);
                UntrackHidden(handle);
            }
            else
            {
                WindowApi.ShowWindow(handle, WindowApi.SW_HIDE);
                TrackHidden(handle);
            }

            var result = RemoteOpResult.Ok(show ? "已显示" : "已隐藏（还在列表里，点「显示」可以恢复）");
            result.hwnd = hwnd;
            return result;
        }
        catch (Exception ex)
        {
            Log.Error("[窗口] 显示/隐藏失败 hwnd=" + hwnd, ex);
            return RemoteOpResult.Fail("error", "显示/隐藏失败：" + ex.Message);
        }
    } }

    /// <summary>
    /// 关闭窗口：PostMessage(WM_CLOSE)——和点右上角 ✕ 等价，**不是**强制结束进程，
    /// 对方程序可以弹「要保存吗」。目标进程没响应时消息会排队，函数照样返回成功。
    /// </summary>
    public RemoteOpResult Close(long hwnd)
    { using (Watching.Common.Trace.Enter("WindowService.Close")) {
        try
        {
            var handle = new IntPtr(hwnd);
            string problem;
            if (!CheckWindow(handle, out problem)) return RemoteOpResult.Fail("nohwnd", problem);

            bool ok = WindowApi.PostMessage(handle, WindowApi.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            var result = new RemoteOpResult { ok = ok, hwnd = hwnd };
            if (!ok)
            {
                result.code = "denied";
                result.error = "投递 WM_CLOSE 失败（" + LastError() + "）：窗口可能已销毁或权限不足";
            }
            else
            {
                // 只是"请求已送达"，对方还可能弹保存提示
                result.message = "已请求关闭（对方程序可能弹保存提示）";
            }
            return result;
        }
        catch (Exception ex)
        {
            Log.Error("[窗口] 关闭失败 hwnd=" + hwnd, ex);
            return RemoteOpResult.Fail("error", "关闭窗口失败：" + ex.Message);
        }
    } }

    /// <summary>
    /// 切换到该窗口（拉到前台）。Windows 有「前台窗口锁定」策略，直接 SetForegroundWindow
    /// 经常被拒，所以这里用标准的 AttachThreadInput 变通手法；
    /// 就算如此，跨权限级别（UAC 提权窗口）仍然会被系统拦下 —— 那种情况返回明确错误。
    /// </summary>
    public RemoteOpResult Activate(long hwnd)
    { using (Watching.Common.Trace.Enter("WindowService.Activate")) {
        try
        {
            var handle = new IntPtr(hwnd);
            string problem;
            if (!CheckWindow(handle, out problem)) return RemoteOpResult.Fail("nohwnd", problem);

            try { if (WindowApi.IsIconic(handle)) WindowApi.ShowWindow(handle, WindowApi.SW_RESTORE); }
            catch { }

            IntPtr foreground = IntPtr.Zero;
            uint foregroundThread = 0;
            uint targetThread = 0;
            uint currentThread = 0;
            bool attached1 = false;
            bool attached2 = false;

            try
            {
                foreground = WindowApi.GetForegroundWindow();
                int pidIgnored;
                if (foreground != IntPtr.Zero) foregroundThread = WindowApi.GetWindowThreadProcessId(foreground, out pidIgnored);
                targetThread = WindowApi.GetWindowThreadProcessId(handle, out pidIgnored);
                currentThread = WindowApi.GetCurrentThreadId();

                try
                {
                    if (foregroundThread != 0 && foregroundThread != currentThread)
                        attached1 = WindowApi.AttachThreadInput(currentThread, foregroundThread, true);
                }
                catch { }

                try
                {
                    if (targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread)
                        attached2 = WindowApi.AttachThreadInput(currentThread, targetThread, true);
                }
                catch { }

                try { WindowApi.BringWindowToTop(handle); } catch { }
                try { WindowApi.SetForegroundWindow(handle); } catch { }
            }
            finally
            {
                try { if (attached2) WindowApi.AttachThreadInput(currentThread, targetThread, false); } catch { }
                try { if (attached1) WindowApi.AttachThreadInput(currentThread, foregroundThread, false); } catch { }
            }

            // 校验一下：真的到前台了吗（AttachThreadInput 失败时 SetForegroundWindow 会静默失败）
            bool atForeground = false;
            try { atForeground = WindowApi.GetForegroundWindow() == handle; } catch { }

            var result = new RemoteOpResult { ok = atForeground, hwnd = hwnd };
            if (!atForeground)
            {
                result.code = "denied";
                result.error = "切换到了该窗口所在线程，但 Windows 前台锁定策略拒绝了激活" +
                               "（常见原因：这个窗口属于 UAC 提权进程 / 服务端没在前台 / 目标窗口不响应）";
            }
            else
            {
                result.message = "已切换到该窗口";
            }
            return result;
        }
        catch (Exception ex)
        {
            Log.Error("[窗口] 切换前台失败 hwnd=" + hwnd, ex);
            return RemoteOpResult.Fail("error", "切换前台失败：" + ex.Message);
        }
    } }

    // ==================== 内部 ====================

    /// <summary>操作前的通用校验：句柄是不是一个还活着的窗口。</summary>
    private static bool CheckWindow(IntPtr hwnd, out string problem)
    { using (Watching.Common.Trace.Enter("WindowService.CheckWindow")) {
        problem = null;
        if (hwnd == IntPtr.Zero)
        {
            problem = "没有给窗口句柄（hwnd）";
            return false;
        }

        try
        {
            if (!WindowApi.IsWindow(hwnd))
            {
                problem = "这个窗口已经不存在了（可能刚刚被关闭），刷新一下列表再试";
                return false;
            }
        }
        catch (Exception ex)
        {
            problem = "校验窗口句柄失败：" + ex.Message;
            return false;
        }

        return true;
    } }

    private static string LastError()
    { using (Watching.Common.Trace.Enter("WindowService.LastError")) {
        try
        {
            int code = Marshal.GetLastWin32Error();
            if (code == 0) return "没有返回错误码";
            return "错误码 " + code + "：" + new System.ComponentModel.Win32Exception(code).Message;
        }
        catch { return "未知错误"; }
    } }
}

/// <summary>
/// 窗口相关的 Win32 定义（只有这一个文件里的两个 Service 用）。
/// 全部 [StructLayout(LayoutKind.Sequential)]：RECT 就是 4 个 int，32/64 位都一样；
/// 句柄一律 IntPtr（32 位 4 字节 / 64 位 8 字节，由运行库决定，别写成 int）。
/// </summary>
internal static class WindowApi
{
    // ---- GetWindowLong 的下标 ----
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;

    public const int WS_EX_TOPMOST = 0x00000008;

    // ---- ShowWindow 命令 ----
    public const int SW_HIDE = 0;
    public const int SW_SHOWNORMAL = 1;
    public const int SW_SHOWMINIMIZED = 2;
    public const int SW_SHOW = 5;
    public const int SW_MINIMIZE = 6;
    public const int SW_RESTORE = 9;

    // ---- SetWindowPos 标志 ----
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_NOOWNERZORDER = 0x0200;

    public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

    public const int WM_CLOSE = 0x0010;

    /// <summary>空消息：只用来测对方窗口线程还回不回消息（判断「是否响应」）。</summary>
    public const int WM_NULL = 0x0000;

    // ---- SendMessageTimeout 的标志 ----
    public const uint SMTO_BLOCK = 0x0001;
    public const uint SMTO_ABORTIFHUNG = 0x0002;

    public const uint GW_OWNER = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder name, int maxCount);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    public static extern int GetWindowLong(IntPtr hWnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    /// <summary>
    /// 发一条消息并等最多 <paramref name="timeoutMs"/> 毫秒。
    /// 返回 IntPtr.Zero 表示超时 / 目标没响应 —— 任务管理器用它判断「是否响应」。
    /// </summary>
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeoutMs, out IntPtr result);
}

// TracePatch:done
