using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Watching.Common;

// ============================================================================
// #16 内置任务管理器 + 窗口管理器：协议（HTTP JSON）与数据源抽象
//
// 这一份文件被三个地方共用：
//   * 服务端 TaskService / WindowService  → 生产数据（本机）
//   * 服务端 HTTP 端点 /api/tasks /api/windows → 直接 JsonSerializer.Serialize 这些 POCO
//   * 桌面客户端 RemoteToolsClient       → 反序列化同一批 POCO
// 所以字段名和注释只写一遍，两边不会漂。
//
// 硬性约束（Win7/net48 也要编）：
//   * 只认 [JsonPropertyName] / [JsonIgnore]（net48 的 JSON 是 Compat\Json.cs 的替代实现）；
//   * 不用 DateTime（统一发 "yyyy-MM-dd HH:mm:ss" 字符串 + Unix 毫秒数字）；
//   * 不用 JsonNumberHandling / 自定义 converter；
//   * 所有字段都必须能缺省（服务端 DefaultIgnoreCondition=WhenWritingNull，没值就是没这个键）。
// ============================================================================

/// <summary>任务管理器里的一行：一个进程（GET /api/tasks → processes[]）。</summary>
public sealed class TaskProcessInfo
{
    [JsonPropertyName("pid")] public int pid { get; set; }

    /// <summary>进程名（不带 .exe）。</summary>
    [JsonPropertyName("name")] public string name { get; set; }

    /// <summary>主窗口标题（没有主窗口的进程是空串）。</summary>
    [JsonPropertyName("title")] public string title { get; set; }

    /// <summary>工作集（字节）：任务管理器里那个「内存(专用工作集)」，含共享页。</summary>
    [JsonPropertyName("workingSet")] public long workingSet { get; set; }

    /// <summary>私有字节（字节）：提交大小里只属于这个进程的部分。</summary>
    [JsonPropertyName("privateBytes")] public long privateBytes { get; set; }

    /// <summary>
    /// CPU 占用百分比（0~100，已按「整机算力」归一化：跟任务管理器一样，
    /// 4 核机器上一个吃满 1 核的进程显示 25%）。
    /// 需要两次采样相减，**第一次采样（以及刚启动的进程）这里给 0**。
    /// </summary>
    [JsonPropertyName("cpu")] public double cpu { get; set; }

    /// <summary>启动时间的 Unix 毫秒（读不到就是 0）。</summary>
    [JsonPropertyName("startedMs")] public long startedMs { get; set; }

    /// <summary>启动时间 "yyyy-MM-dd HH:mm:ss"（读不到就是空串）。</summary>
    [JsonPropertyName("started")] public string started { get; set; }

    /// <summary>是不是当前前台窗口所属的进程。</summary>
    [JsonPropertyName("foreground")] public bool foreground { get; set; }

    /// <summary>界面是否响应（false = 卡死；拿不到详情时按 true 算，避免误报）。</summary>
    [JsonPropertyName("responding")] public bool responding { get; set; }

    /// <summary>
    /// false = 受保护进程 / 位数不同 / 权限不足，只读到了 pid 和名字，
    /// 时间、内存、是否响应这些字段不可信（通常全是 0）。客户端要灰显这类行。
    /// </summary>
    [JsonPropertyName("access")] public bool access { get; set; }

    // ---------------- 以下是给界面直接绑定的格式化文本（不进 JSON） ----------------

    [JsonIgnore]
    public string CpuText => cpu <= 0 ? "" : cpu.ToString("0.0") + "%";

    [JsonIgnore]
    public string MemoryText => RemoteToolsFormat.Bytes(workingSet);

    [JsonIgnore]
    public string PrivateText => RemoteToolsFormat.Bytes(privateBytes);

    [JsonIgnore]
    public string StartedText => string.IsNullOrEmpty(started) ? "" : started;

    /// <summary>一行的状态摘要：「前台」「无响应」「受限」。</summary>
    [JsonIgnore]
    public string StateText
    {
        get
        {
            string text = "";
            if (foreground) text = "前台";
            if (!responding) text = text.Length == 0 ? "无响应" : text + " · 无响应";
            if (!access) text = text.Length == 0 ? "受限" : text + " · 受限";
            return text;
        }
    }
}

/// <summary>GET /api/tasks 的返回。</summary>
public sealed class TaskListResponse
{
    [JsonPropertyName("ok")] public bool ok { get; set; }

    /// <summary>出错时的机器可读原因：forbidden / confirm / nosuchpid / denied / unavailable / error。</summary>
    [JsonPropertyName("code")] public string code { get; set; }

    [JsonPropertyName("error")] public string error { get; set; }

    /// <summary>实际生效的排序：cpu / mem / name / pid / started。</summary>
    [JsonPropertyName("sort")] public string sort { get; set; }

    /// <summary>进程数（= processes.Count）。</summary>
    [JsonPropertyName("count")] public int count { get; set; }

    /// <summary>逻辑 CPU 数（CPU% 就是按它归一的）。</summary>
    [JsonPropertyName("cpuCount")] public int cpuCount { get; set; }

    /// <summary>枚举耗时（毫秒）。</summary>
    [JsonPropertyName("elapsedMs")] public int elapsedMs { get; set; }

    /// <summary>服务端生成这份列表的时刻（Unix 毫秒）。</summary>
    [JsonPropertyName("timestamp")] public long timestamp { get; set; }

    /// <summary>
    /// true = 这是服务端**第一次**采样：所有 cpu 都是 0，等下一次刷新才有百分比。
    /// 客户端可以在状态栏提示一句「正在采样…」。
    /// </summary>
    [JsonPropertyName("firstSample")] public bool firstSample { get; set; }

    [JsonPropertyName("processes")] public List<TaskProcessInfo> processes { get; set; }
}

/// <summary>窗口管理器里的一行：一个顶层窗口（GET /api/windows → windows[]）。</summary>
public sealed class WindowInfo
{
    /// <summary>窗口句柄（十进制）。64 位系统上 HWND 可能超过 2^53，JS 端请用 <see cref="handle"/>。</summary>
    [JsonPropertyName("hwnd")] public long hwnd { get; set; }

    /// <summary>句柄的十六进制文本（"0x000A0B2C"），前端显示 / 回传都可以直接用它。</summary>
    [JsonPropertyName("handle")] public string handle { get; set; }

    [JsonPropertyName("title")] public string title { get; set; }

    /// <summary>窗口类名（"Chrome_WidgetWin_1"、"Notepad" …）。</summary>
    [JsonPropertyName("className")] public string className { get; set; }

    /// <summary>所属进程名（不带 .exe）。</summary>
    [JsonPropertyName("process")] public string process { get; set; }

    [JsonPropertyName("pid")] public int pid { get; set; }

    /// <summary>窗口矩形（屏幕像素，左上角 x / y）。</summary>
    [JsonPropertyName("x")] public int x { get; set; }

    [JsonPropertyName("y")] public int y { get; set; }

    [JsonPropertyName("w")] public int w { get; set; }

    [JsonPropertyName("h")] public int h { get; set; }

    [JsonPropertyName("visible")] public bool visible { get; set; }

    [JsonPropertyName("minimized")] public bool minimized { get; set; }

    [JsonPropertyName("maximized")] public bool maximized { get; set; }

    /// <summary>是否置顶（WS_EX_TOPMOST 或 SetWindowPos 设过 HWND_TOPMOST）。</summary>
    [JsonPropertyName("topmost")] public bool topmost { get; set; }

    /// <summary>是不是当前前台窗口。</summary>
    [JsonPropertyName("foreground")] public bool foreground { get; set; }

    // ---------------- 界面绑定用的格式化文本（不进 JSON） ----------------

    [JsonIgnore]
    public string HwndText => string.IsNullOrEmpty(handle) ? "0x" + hwnd.ToString("X") : handle;

    [JsonIgnore]
    public string PositionText => x + ", " + y;

    [JsonIgnore]
    public string SizeText => w + " × " + h;

    [JsonIgnore]
    public string StateText
    {
        get
        {
            string text = "";
            if (minimized) text = "最小化";
            else if (maximized) text = "最大化";
            else text = "普通";
            if (!visible) text = text + " · 隐藏";
            if (topmost) text = text + " · 置顶";
            if (foreground) text = text + " · 前台";
            return text;
        }
    }

    /// <summary>过滤用的「标题 + 进程名 + 类名」小写拼串。</summary>
    [JsonIgnore]
    public string SearchText =>
        ((title ?? "") + "\n" + (process ?? "") + "\n" + (className ?? "")).ToLowerInvariant();
}

/// <summary>GET /api/windows 的返回。</summary>
public sealed class WindowListResponse
{
    [JsonPropertyName("ok")] public bool ok { get; set; }
    [JsonPropertyName("code")] public string code { get; set; }
    [JsonPropertyName("error")] public string error { get; set; }

    /// <summary>窗口数（= windows.Count）。</summary>
    [JsonPropertyName("count")] public int count { get; set; }

    /// <summary>是否包含「无标题窗口」（?all=1）。</summary>
    [JsonPropertyName("all")] public bool all { get; set; }

    [JsonPropertyName("elapsedMs")] public int elapsedMs { get; set; }
    [JsonPropertyName("timestamp")] public long timestamp { get; set; }

    [JsonPropertyName("windows")] public List<WindowInfo> windows { get; set; }
}

/// <summary>
/// 一次操作（结束进程 / 关窗口 / 移动 …）的结果。
/// ok=false 时 <see cref="code"/> 是机器可读原因、<see cref="error"/> 是给用户看的中文说明。
/// </summary>
public sealed class RemoteOpResult
{
    [JsonPropertyName("ok")] public bool ok { get; set; }
    [JsonPropertyName("code")] public string code { get; set; }
    [JsonPropertyName("error")] public string error { get; set; }

    /// <summary>相关进程 PID（进程操作用）。</summary>
    [JsonPropertyName("pid")] public int pid { get; set; }

    /// <summary>相关窗口句柄（窗口操作用）。</summary>
    [JsonPropertyName("hwnd")] public long hwnd { get; set; }

    /// <summary>补充信息（例如「窗口已经关闭」「已置顶」）。</summary>
    [JsonPropertyName("message")] public string message { get; set; }

    public static RemoteOpResult Ok(string message = null) { using (Watching.Common.Trace.Enter("RemoteOpResult.Ok")) { return new RemoteOpResult { ok = true, message = message }; } }

    public static RemoteOpResult Fail(string code, string error) { using (Watching.Common.Trace.Enter("RemoteOpResult.Fail")) { return new RemoteOpResult { ok = false, code = code ?? "error", error = error ?? "" }; } }

    [JsonIgnore]
    public bool Failed => !ok;
}

// ============================================================================
// 数据源抽象：同一个 WPF 界面既能接本机（服务端托盘打开的窗口），
// 也能接远端（客户端通过 HTTP）。两边的按钮/列表/刷新逻辑只写一遍。
// ============================================================================

/// <summary>任务管理器的数据源（本机 or 远端）。</summary>
public interface ITaskSource : IDisposable
{
    /// <summary>给窗口标题/状态栏用的来源说明，例如「本机」或「192.168.1.8:8899」。</summary>
    string Describe { get; }

    /// <summary>GET /api/tasks?sort=… —— 进程列表。</summary>
    Task<TaskListResponse> ListProcessesAsync(string sort, CancellationToken ct);

    /// <summary>结束进程（危险操作：调用方必须先让用户确认）。</summary>
    Task<RemoteOpResult> KillProcessAsync(int pid, CancellationToken ct);

    /// <summary>切换到该进程的主窗口（拉到前台）。</summary>
    Task<RemoteOpResult> ActivateProcessAsync(int pid, CancellationToken ct);

    /// <summary>最小化该进程的主窗口。</summary>
    Task<RemoteOpResult> MinimizeProcessAsync(int pid, CancellationToken ct);
}

/// <summary>窗口管理器的数据源（本机 or 远端）。</summary>
public interface IWindowSource : IDisposable
{
    string Describe { get; }

    /// <summary>GET /api/windows —— 顶层窗口列表。</summary>
    Task<WindowListResponse> ListWindowsAsync(bool includeUntitled, CancellationToken ct);

    /// <summary>置顶 / 取消置顶。</summary>
    Task<RemoteOpResult> SetTopmostAsync(long hwnd, bool on, CancellationToken ct);

    /// <summary>
    /// 移动 / 缩放。任一项传 null = 「这一项别动」：
    /// x 和 y 都有值才移动，w 和 h 都有值才改大小。
    /// </summary>
    Task<RemoteOpResult> MoveWindowAsync(long hwnd, int? x, int? y, int? w, int? h, CancellationToken ct);

    /// <summary>显示 / 隐藏。</summary>
    Task<RemoteOpResult> ShowWindowAsync(long hwnd, bool show, CancellationToken ct);

    /// <summary>关闭窗口（危险操作：调用方必须先让用户确认；发的是 WM_CLOSE，不是强杀）。</summary>
    Task<RemoteOpResult> CloseWindowAsync(long hwnd, CancellationToken ct);

    /// <summary>切换到该窗口（拉到前台）。</summary>
    Task<RemoteOpResult> ActivateWindowAsync(long hwnd, CancellationToken ct);
}

/// <summary>格式化小工具（界面 / 服务端共用，避免两处各写一套单位）。</summary>
public static class RemoteToolsFormat
{
    /// <summary>字节数 → "1.2 GB" / "256 MB" / "8.0 KB"。</summary>
    public static string Bytes(long bytes)
    { using (Watching.Common.Trace.Enter("RemoteOpResult.Bytes")) {
        if (bytes <= 0) return "";
        if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024 / 1024).ToString("0.##") + " GB";
        if (bytes >= 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("0.#") + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("0") + " KB";
        return bytes + " B";
    } }

    /// <summary>Unix 毫秒 → 本地时间 "yyyy-MM-dd HH:mm:ss"。</summary>
    public static string Time(long unixMs)
    { using (Watching.Common.Trace.Enter("RemoteOpResult.Time")) {
        if (unixMs <= 0) return "";
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch { return ""; }
    } }

    /// <summary>Unix 毫秒（拿不到返回 0）。</summary>
    public static long NowMs()
    { using (Watching.Common.Trace.Enter("RemoteOpResult.NowMs")) {
        try { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); } catch { return 0; }
    } }

    /// <summary>把 "12345" / "0x3039" 这类文本解析成句柄（两个端点都接受这两种写法）。</summary>
    public static bool TryParseHandle(string text, out long value)
    { using (Watching.Common.Trace.Enter("RemoteOpResult.TryParseHandle")) {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(s.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out value);

        return long.TryParse(s, out value);
    } }
}

// TracePatch:done
