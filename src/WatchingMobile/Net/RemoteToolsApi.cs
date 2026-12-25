using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Watching.Mobile;

// ---------------- 服务端 /api/tasks、/api/windows 的返回结构（#16 任务管理器 / 窗口管理器） ----------------
// 字段**逐个照抄服务端 Common/TaskWindowProtocol.cs 的 POCO**，JSON 名用 [JsonPropertyName] 钉死：
// 服务端发的是 workingSet / privateBytes / className / topmost …，名字对不上时
// PropertyNameCaseInsensitive 一点用都没有（workingSet ≠ memory），列表会整片空。
// 服务端用 WhenWritingNull 序列化，缺字段是常态，所以每个属性都得能缺省。
//
// 句柄：服务端同时发 hwnd（十进制，64 位系统上可能超过 2^53）和 handle（"0x30250"）。
// **所有操作接口回传 handle 字符串**，别回传整型 hwnd —— JS / Java 那边的 double 精度会把它改掉。

/// <summary>任务管理器里的一行：一个进程（GET /api/tasks → processes[]）。</summary>
public sealed class TaskProcessInfo
{
    [JsonPropertyName("pid")] public int pid { get; set; }

    /// <summary>进程名（不带 .exe）。</summary>
    [JsonPropertyName("name")] public string name { get; set; }

    /// <summary>主窗口标题（没有主窗口的进程是空串）。</summary>
    [JsonPropertyName("title")] public string title { get; set; }

    /// <summary>工作集（字节）：任务管理器里那个「内存」，含共享页。</summary>
    [JsonPropertyName("workingSet")] public long workingSet { get; set; }

    /// <summary>私有字节（字节）：只属于这个进程的部分。</summary>
    [JsonPropertyName("privateBytes")] public long privateBytes { get; set; }

    /// <summary>
    /// CPU 占用百分比（0~100，按整机算力归一化：4 核机器上吃满 1 核的进程是 25%）。
    /// 要两次采样相减，所以服务端**第一次采样**（以及刚启动的进程）这里是 0。
    /// </summary>
    [JsonPropertyName("cpu")] public double cpu { get; set; }

    /// <summary>启动时间的 Unix 毫秒（读不到就是 0）。</summary>
    [JsonPropertyName("startedMs")] public long startedMs { get; set; }

    /// <summary>启动时间 "yyyy-MM-dd HH:mm:ss"（读不到就是空串）。</summary>
    [JsonPropertyName("started")] public string started { get; set; }

    /// <summary>是不是当前前台窗口所属的进程。</summary>
    [JsonPropertyName("foreground")] public bool foreground { get; set; }

    /// <summary>界面是否响应（false = 卡死）。</summary>
    [JsonPropertyName("responding")] public bool responding { get; set; }

    /// <summary>
    /// false = 受保护进程 / 位数不同 / 权限不足：只读到了 pid 和名字，时间、内存、是否响应
    /// 这些字段不可信（通常全是 0），界面上要灰显，操作一律会回 denied。
    /// </summary>
    [JsonPropertyName("access")] public bool access { get; set; }

    // ---------------- 以下是给界面直接绑定的格式化文本（不进 JSON） ----------------

    /// <summary>行首的进程名（实在没有就显示 ?，别让整行空白）。</summary>
    [JsonIgnore]
    public string NameText => string.IsNullOrEmpty(name) ? "?" : name;

    /// <summary>CPU 那一栏的数字（受保护进程读不到 → "—"）。</summary>
    [JsonIgnore]
    public string CpuText => !access ? "—" : cpu.ToString("0.0") + "%";

    /// <summary>内存那一栏（工作集）。</summary>
    [JsonIgnore]
    public string MemoryText => !access || workingSet <= 0 ? "—" : RemoteToolsFormat.Bytes(workingSet);

    /// <summary>true = 受保护进程（服务端只会回 denied，别指望能操作）。</summary>
    [JsonIgnore]
    public bool IsProtected => !access;

    /// <summary>一行的状态摘要：「前台」「无响应」「受保护」的组合（可能同时好几个）。</summary>
    [JsonIgnore]
    public string StateText
    {
        get
        {
            string text = "";
            if (foreground) text = "前台";
            if (!responding) text = text.Length == 0 ? "无响应" : text + "/无响应";
            if (!access) text = text.Length == 0 ? "受保护" : text + "/受保护";
            return text;
        }
    }

    /// <summary>有没有主窗口（没有的话「切换到前台」「最小化」必然失败，可以提前提示）。</summary>
    [JsonIgnore]
    public bool HasWindow => !string.IsNullOrEmpty(title);
}

/// <summary>进程列表（GET /api/tasks?sort=…）。</summary>
public sealed class TaskListResponse
{
    [JsonPropertyName("ok")] public bool ok { get; set; }

    /// <summary>出错时的机器可读原因：forbidden / nosuchpid / denied / unavailable / error。</summary>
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

    /// <summary>true = 这是服务端第一次采样：所有 cpu 都是 0，下一次刷新才有百分比。</summary>
    [JsonPropertyName("firstSample")] public bool firstSample { get; set; }

    [JsonPropertyName("processes")] public List<TaskProcessInfo> processes { get; set; }
}

/// <summary>窗口管理器里的一行：一个顶层窗口（GET /api/windows → windows[]）。</summary>
public sealed class WindowInfo
{
    /// <summary>窗口句柄（十进制）。64 位系统上可能超过 2^53，回传服务端时别用它。</summary>
    [JsonPropertyName("hwnd")] public long hwnd { get; set; }

    /// <summary>句柄的十六进制文本（"0x30250"）：**所有操作接口的 hwnd 参数都传这个**。</summary>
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

    /// <summary>是否置顶（WS_EX_TOPMOST）。</summary>
    [JsonPropertyName("topmost")] public bool topmost { get; set; }

    /// <summary>是不是当前前台窗口。</summary>
    [JsonPropertyName("foreground")] public bool foreground { get; set; }

    // ---------------- 以下是给界面直接绑定的格式化文本（不进 JSON） ----------------

    /// <summary>操作接口要回传的句柄：优先用 handle，老服务端没给就自己拼十六进制。</summary>
    [JsonIgnore]
    public string HandleText => string.IsNullOrEmpty(handle) ? "0x" + hwnd.ToString("X") : handle;

    [JsonIgnore]
    public string ClassNameText => string.IsNullOrEmpty(className) ? "?" : className;

    [JsonIgnore]
    public string ProcessText => string.IsNullOrEmpty(process) ? "?" : process;

    /// <summary>
    /// 第一行显示什么：有标题就用标题。服务端在 ?all=1 时把无标题窗口写成 "(无标题)"，
    /// 这种情况按需求改显示类名（比一串「(无标题)」有用得多）。
    /// </summary>
    [JsonIgnore]
    public string DisplayTitle
    {
        get
        {
            string text = (title ?? "").Trim();
            if (text.Length == 0 || text == "(无标题)") return ClassNameText;
            return text;
        }
    }

    /// <summary>窗口左上角 "100,80"。</summary>
    [JsonIgnore]
    public string PositionText => x + "," + y;

    /// <summary>窗口大小 "800×600"。</summary>
    [JsonIgnore]
    public string SizeText => w + "×" + h;

    /// <summary>一行的状态摘要：置顶 / 最小化 / 最大化 / 隐藏 / 前台（可能同时好几个）。</summary>
    [JsonIgnore]
    public string StateText
    {
        get
        {
            string text = "";
            if (topmost) text = "置顶";
            if (minimized) text = Join(text, "最小化");
            if (maximized) text = Join(text, "最大化");
            if (!visible) text = Join(text, "隐藏");
            if (foreground) text = Join(text, "前台");
            return text.Length == 0 ? "普通" : text;
        }
    }

    private static string Join(string head, string tail) => head.Length == 0 ? tail : head + "/" + tail;
}

/// <summary>窗口列表（GET /api/windows[?all=1]）。</summary>
public sealed class WindowListResponse
{
    [JsonPropertyName("ok")] public bool ok { get; set; }
    [JsonPropertyName("code")] public string code { get; set; }
    [JsonPropertyName("error")] public string error { get; set; }

    /// <summary>窗口数（= windows.Count）。</summary>
    [JsonPropertyName("count")] public int count { get; set; }

    /// <summary>这份列表是否包含「无标题窗口」（?all=1）。</summary>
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

    /// <summary>失败原因：confirm / denied / protected / nosuchpid / nosuchwindow / forbidden …</summary>
    [JsonPropertyName("code")] public string code { get; set; }

    [JsonPropertyName("error")] public string error { get; set; }

    /// <summary>相关进程 PID（进程操作用）。</summary>
    [JsonPropertyName("pid")] public int pid { get; set; }

    /// <summary>相关窗口句柄（窗口操作用，十进制 —— 别拿来回传）。</summary>
    [JsonPropertyName("hwnd")] public long hwnd { get; set; }

    /// <summary>补充信息（例如「窗口已经关闭」「已置顶」）。</summary>
    [JsonPropertyName("message")] public string message { get; set; }

    /// <summary>给状态行 / Toast 用的失败说明（error 优先，没有就用 code）。</summary>
    [JsonIgnore]
    public string WhyText
    {
        get
        {
            if (!string.IsNullOrEmpty(error)) return error;
            if (!string.IsNullOrEmpty(code)) return code;
            return "未知原因";
        }
    }
}

/// <summary>任务 / 窗口接口返回了 401/403/其它非成功状态码。</summary>
public sealed class RemoteToolsApiException : Exception
{
    /// <summary>403 的统一说法（和服务端弹窗授权那套流程配套）。</summary>
    public const string ForbiddenHint = "需要服务端授权，第一次访问会在服务端弹窗确认";

    public HttpStatusCode Status { get; }

    /// <summary>服务端错误体里的机器可读原因（forbidden / confirm / denied / badhwnd …）。</summary>
    public string Code { get; }

    /// <summary>服务端错误体里的中文说明（{ok:false,code,error} 的 error）。</summary>
    public string ServerError { get; }

    public RemoteToolsApiException(HttpStatusCode status, string message, string code = null, string serverError = null)
        : base(message)
    {
        Status = status;
        Code = code;
        ServerError = serverError;
    }

    public bool IsUnauthorized => Status == HttpStatusCode.Unauthorized;

    public bool IsForbidden => Status == HttpStatusCode.Forbidden;

    /// <summary>401 = 密码错，403 = 服务端没授权这台设备（第一次会在服务端弹窗确认）。</summary>
    public string FriendlyMessage
    {
        get
        {
            if (IsUnauthorized) return "密码错误：服务端拒绝了这个访问密码";
            if (IsForbidden) return ForbiddenHint;
            if (!string.IsNullOrEmpty(ServerError)) return ServerError;
            return "服务端返回 HTTP " + (int)Status;
        }
    }
}

/// <summary>
/// 服务端「任务管理器 / 窗口管理器」HTTP 接口的手机端客户端（#16）。
/// 写法照 FilesApi：HttpClient + Basic 鉴权 + BaseUrl，一处只管一件事。
/// 服务端那边的 POCO 和桌面客户端用的是同一份（Common/TaskWindowProtocol.cs），
/// 这里只是把同名同类型的 POCO 抄一份，手机工程不引用 Watching.Common。
/// </summary>
public sealed class RemoteToolsApi : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    /// <summary>第一次请求可能卡在服务端「授权确认」弹窗上（有倒计时），超时给宽一点。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;

    public string BaseUrl { get; }

    /// <summary>
    /// 报告给服务端授权弹窗的设备名（?name=，可空：空就只显示 IP）。
    /// 由界面传进来（Android.OS.Build.Model），这层不碰 Android API。
    /// </summary>
    public string ClientName { get; set; }

    public RemoteToolsApi(string host, int port, string password)
    {
        BaseUrl = "http://" + host + ":" + port;

        _http = new HttpClient
        {
            BaseAddress = new Uri(BaseUrl + "/"),
            Timeout = RequestTimeout
        };

        if (!string.IsNullOrEmpty(password))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + password)));
        }
    }

    // ==================== 任务管理器 ====================

    /// <summary>GET /api/tasks?sort=cpu|mem|name|pid|started —— 进程列表。</summary>
    public async Task<TaskListResponse> GetTasksAsync(string sort, CancellationToken ct = default)
    {
        string url = "api/tasks?sort=" + Uri.EscapeDataString(string.IsNullOrEmpty(sort) ? "cpu" : sort) +
                     NameQuery();
        string json = await GetJsonAsync(url, ct).ConfigureAwait(false);

        var resp = Parse<TaskListResponse>(json);
        if (resp == null) throw new InvalidOperationException("服务端返回了空的进程列表");

        if (resp.processes == null) resp.processes = new List<TaskProcessInfo>();
        resp.processes.RemoveAll(x => x == null || x.pid <= 0);
        if (resp.count <= 0) resp.count = resp.processes.Count;
        return resp;
    }

    /// <summary>
    /// POST /api/tasks/kill?pid=&amp;confirm=1 —— 结束进程。
    /// 服务端对**没有** confirm=1 的请求一律回 400（code=confirm），所以调用方必须先让用户确认。
    /// </summary>
    public Task<RemoteOpResult> KillAsync(int pid, bool confirm, CancellationToken ct = default)
        => PostOpAsync("api/tasks/kill?pid=" + pid + (confirm ? "&confirm=1" : "") + NameQuery(), ct);

    /// <summary>POST /api/tasks/activate?pid= —— 把该进程的主窗口切到前台。</summary>
    public Task<RemoteOpResult> ActivateTaskAsync(int pid, CancellationToken ct = default)
        => PostOpAsync("api/tasks/activate?pid=" + pid + NameQuery(), ct);

    /// <summary>POST /api/tasks/minimize?pid= —— 最小化该进程的主窗口。</summary>
    public Task<RemoteOpResult> MinimizeAsync(int pid, CancellationToken ct = default)
        => PostOpAsync("api/tasks/minimize?pid=" + pid + NameQuery(), ct);

    // ==================== 窗口管理器 ====================

    /// <summary>GET /api/windows[?all=1] —— 顶层窗口列表（all=false 就不列无标题的系统辅助窗口）。</summary>
    public async Task<WindowListResponse> GetWindowsAsync(bool all, CancellationToken ct = default)
    {
        string url = "api/windows?all=" + (all ? "1" : "0") + NameQuery();
        string json = await GetJsonAsync(url, ct).ConfigureAwait(false);

        var resp = Parse<WindowListResponse>(json);
        if (resp == null) throw new InvalidOperationException("服务端返回了空的窗口列表");

        if (resp.windows == null) resp.windows = new List<WindowInfo>();
        resp.windows.RemoveAll(x => x == null || (x.hwnd == 0 && string.IsNullOrEmpty(x.handle)));
        if (resp.count <= 0) resp.count = resp.windows.Count;
        return resp;
    }

    /// <summary>POST /api/windows/topmost?hwnd=&amp;on=1|0 —— 置顶 / 取消置顶。</summary>
    public Task<RemoteOpResult> TopmostAsync(string handle, bool on, CancellationToken ct = default)
        => PostOpAsync("api/windows/topmost?hwnd=" + HandleQuery(handle) + "&on=" + (on ? "1" : "0") +
                       NameQuery(), ct);

    /// <summary>
    /// POST /api/windows/move?hwnd=&amp;x=&amp;y=&amp;w=&amp;h= —— 移动 / 缩放。
    /// 任一项传 null = 「这一项别动」：x/y 都有值才移动，w/h 都有值才改大小。
    /// </summary>
    public Task<RemoteOpResult> MoveAsync(string handle, int? x, int? y, int? w, int? h,
        CancellationToken ct = default)
    {
        var url = new StringBuilder("api/windows/move?hwnd=");
        url.Append(HandleQuery(handle));
        if (x.HasValue) url.Append("&x=").Append(x.Value);
        if (y.HasValue) url.Append("&y=").Append(y.Value);
        if (w.HasValue) url.Append("&w=").Append(w.Value);
        if (h.HasValue) url.Append("&h=").Append(h.Value);
        url.Append(NameQuery());
        return PostOpAsync(url.ToString(), ct);
    }

    /// <summary>POST /api/windows/show?hwnd=&amp;show=1|0 —— 显示 / 隐藏。</summary>
    public Task<RemoteOpResult> ShowAsync(string handle, bool show, CancellationToken ct = default)
        => PostOpAsync("api/windows/show?hwnd=" + HandleQuery(handle) + "&show=" + (show ? "1" : "0") +
                       NameQuery(), ct);

    /// <summary>
    /// POST /api/windows/close?hwnd=&amp;confirm=1 —— 关闭窗口（发 WM_CLOSE，不是强杀）。
    /// 服务端对**没有** confirm=1 的请求一律回 400（code=confirm），所以调用方必须先让用户确认。
    /// </summary>
    public Task<RemoteOpResult> CloseAsync(string handle, bool confirm, CancellationToken ct = default)
        => PostOpAsync("api/windows/close?hwnd=" + HandleQuery(handle) + (confirm ? "&confirm=1" : "") +
                       NameQuery(), ct);

    /// <summary>POST /api/windows/activate?hwnd= —— 切换到该窗口。</summary>
    public Task<RemoteOpResult> ActivateWindowAsync(string handle, CancellationToken ct = default)
        => PostOpAsync("api/windows/activate?hwnd=" + HandleQuery(handle) + NameQuery(), ct);

    // ==================== 内部 ====================

    /// <summary>
    /// ?name=xxx（服务端授权弹窗里显示「谁在请求」）。
    /// 默认用 "&amp;" 拼：本文件每个 URL 都自带 "?sort=" / "?pid=" 这类查询串了。
    /// </summary>
    private string NameQuery(string prefix = "&")
    {
        string name = (ClientName ?? "").Trim();
        if (name.Length == 0) return "";
        return prefix + "name=" + Uri.EscapeDataString(name);
    }

    /// <summary>hwnd 参数：传十六进制 handle（服务端十进制和 0x 两种都收）。</summary>
    private static string HandleQuery(string handle)
        => Uri.EscapeDataString((handle ?? "").Trim());

    private async Task<string> GetJsonAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(resp).ConfigureAwait(false);
        return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// POST 一个操作接口。操作失败时服务端也会返回 RemoteOpResult（ok=false + 原因），
    /// 所以我们**不抛异常**，把结果原样交给界面去显示 —— 只有 401 那种不是 JSON 的才抛。
    /// </summary>
    private async Task<RemoteOpResult> PostOpAsync(string url, CancellationToken ct)
    {
        using var content = new StringContent("", Encoding.UTF8, "text/plain");
        using var resp = await _http.PostAsync(url, content, ct).ConfigureAwait(false);

        // 401 是服务端鉴权层回的一小段纯文本，不是 RemoteOpResult：统一按「密码错」抛出去
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
            throw new RemoteToolsApiException(HttpStatusCode.Unauthorized, "服务端需要访问密码（401）");

        string body = null;
        try { body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false); } catch { }

        if (resp.IsSuccessStatusCode || !string.IsNullOrWhiteSpace(body))
        {
            RemoteOpResult parsed = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(body) && body.TrimStart().StartsWith("{", StringComparison.Ordinal))
                    parsed = JsonSerializer.Deserialize<RemoteOpResult>(body, JsonOpts);
            }
            catch
            {
                // 不是合法的 RemoteOpResult：下面按状态码兜底
            }

            if (parsed != null)
            {
                if (!parsed.ok && string.IsNullOrEmpty(parsed.code)) parsed.code = "http" + (int)resp.StatusCode;
                return parsed;
            }
        }

        throw new RemoteToolsApiException(resp.StatusCode,
            "服务端返回 HTTP " + (int)resp.StatusCode + "，且响应不是 JSON（可能不是 Watching 服务端）");
    }

    /// <summary>服务端错误体：{ok:false, code:"…", error:"中文"}（401 是纯文本，解析不出来就忽略）。</summary>
    private sealed class ServerErrorBody
    {
        [JsonPropertyName("ok")] public bool ok { get; set; }
        [JsonPropertyName("code")] public string code { get; set; }
        [JsonPropertyName("error")] public string error { get; set; }
    }

    /// <summary>401/403/其它非 2xx 统一抛 RemoteToolsApiException（带上服务端的 code/error）。</summary>
    private static async Task EnsureSuccessAsync(HttpResponseMessage resp)
    {
        if (resp.IsSuccessStatusCode) return;

        string body = null;
        try { body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false); } catch { }

        string code = null;
        string serverError = null;

        try
        {
            if (!string.IsNullOrWhiteSpace(body) && body.TrimStart().StartsWith("{", StringComparison.Ordinal))
            {
                var err = JsonSerializer.Deserialize<ServerErrorBody>(body, JsonOpts);
                if (err != null)
                {
                    code = string.IsNullOrEmpty(err.code) ? null : err.code;
                    serverError = string.IsNullOrEmpty(err.error) ? null : err.error;
                }
            }
        }
        catch
        {
            // 401 那种纯文本 body 不是 JSON：用状态码兜底
        }

        var status = resp.StatusCode;
        string fallback;
        if (status == HttpStatusCode.Unauthorized) fallback = "服务端需要访问密码（401）";
        else if (status == HttpStatusCode.Forbidden) fallback = RemoteToolsApiException.ForbiddenHint;
        else fallback = "服务端返回 HTTP " + (int)status;

        throw new RemoteToolsApiException(status, serverError ?? fallback, code, serverError);
    }

    private static T Parse<T>(string json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOpts);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("服务端返回的数据格式不对（可能版本不匹配）：" + ex.Message, ex);
        }
    }

    public void Dispose()
    {
        try { _http.Dispose(); } catch { }
    }
}

/// <summary>手机端的格式化小工具（服务端 Common/RemoteToolsFormat.cs 的精简副本，只留列表用得到的）。</summary>
public static class RemoteToolsFormat
{
    /// <summary>字节数 → "1.2 GB" / "256 MB" / "8 KB"（和 RecSegment.FormatSize 一致的写法）。</summary>
    public static string Bytes(long bytes)
    {
        if (bytes <= 0) return "";
        if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024 / 1024).ToString("0.##") + " GB";
        if (bytes >= 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("0.#") + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("0") + " KB";
        return bytes + " B";
    }

    /// <summary>Unix 毫秒 → "yyyy-MM-dd HH:mm:ss"（读不到就是空串）。</summary>
    public static string Time(long unixMs)
    {
        if (unixMs <= 0) return "";
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch { return ""; }
    }
}
