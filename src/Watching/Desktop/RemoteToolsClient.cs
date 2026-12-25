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
using Watching.Common;

namespace Watching.Desktop;

/// <summary>远程管理接口返回了 401/403/其它非成功状态码。</summary>
public sealed class RemoteToolsException : Exception
{
    public HttpStatusCode Status { get; }

    /// <summary>服务端错误体里的机器可读原因（forbidden / confirm / denied / unavailable …）。</summary>
    public string Code { get; }

    /// <summary>服务端错误体里的中文说明。</summary>
    public string ServerError { get; }

    public RemoteToolsException(HttpStatusCode status, string message, string code = null, string serverError = null)
        : base(message)
    {
        Status = status;
        Code = code;
        ServerError = serverError;
    }

    public bool IsUnauthorized => Status == HttpStatusCode.Unauthorized;
    public bool IsForbidden => Status == HttpStatusCode.Forbidden;

    /// <summary>给用户看的说法：401 = 密码错，403 = 服务端没授权这台设备（或没开总开关）。</summary>
    public string FriendlyMessage
    {
        get
        {
            if (IsUnauthorized) return "密码错误：服务端拒绝了这个访问密码。";
            if (!string.IsNullOrEmpty(ServerError)) return ServerError;
            if (IsForbidden) return "需要服务端授权（第一次使用会在服务端弹窗确认）。";
            return "服务端返回 HTTP " + (int)Status;
        }
    }
}

/// <summary>
/// 服务端「任务管理器 / 窗口管理器」HTTP 接口的客户端（#16）。
/// 写法照 FilesClient：HttpClient + Basic 鉴权 + BaseUrl，一处只管一件事。
///
/// 它同时实现 <see cref="ITaskSource"/> / <see cref="IWindowSource"/>，
/// 所以客户端打开的 TaskManagerWindow / WindowManagerWindow 和
/// 服务端托盘里打开的窗口是同一份界面代码，只是数据源不同（远端 HTTP vs 本机直连）。
///
/// 两个危险操作（结束进程 / 关闭窗口）都会带上 confirm=1 —— 界面已经让用户确认过一次了；
/// 服务端对**没有** confirm=1 的请求一律拒绝。
/// </summary>
public sealed class RemoteToolsClient : ITaskSource, IWindowSource
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    /// <summary>第一次请求可能卡在服务端「授权确认」弹窗上（20 秒倒计时），超时给宽一点。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly string _host;
    private readonly int _port;

    /// <summary>报告给服务端确认弹窗的客户端名字（?name=）。</summary>
    public string ClientName { get; set; } = Environment.MachineName;

    public string BaseUrl { get; }

    /// <summary>状态栏/窗口标题用：「192.168.1.8:8899」。</summary>
    public string Describe => _host + ":" + _port;

    public RemoteToolsClient(string host, int port, string password)
    {
        _host = (host ?? "").Trim();
        if (_host.Length == 0) _host = "127.0.0.1";
        if (port <= 0) port = 8899;
        _port = port;

        BaseUrl = "http://" + _host + ":" + _port;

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

    /// <summary>和 MainWindow/FileBrowserWindow 一样：同一个服务端就别重开窗口。</summary>
    public bool MatchesConnection(string host, int port)
        { using (Watching.Common.Trace.Enter("RemoteToolsClient.MatchesConnection")) { return string.Equals(_host, (host ?? "").Trim(), StringComparison.OrdinalIgnoreCase) && _port == port; } }

    // ==================== ITaskSource ====================

    /// <summary>GET /api/tasks?sort=cpu|mem|name|pid|started</summary>
    public async Task<TaskListResponse> ListProcessesAsync(string sort, CancellationToken ct)
    { using (Watching.Common.Trace.Enter("RemoteToolsClient.ListProcessesAsync")) {
        string json = await GetJsonAsync("api/tasks?sort=" + Uri.EscapeDataString(sort ?? "cpu") + NameQuery(), ct)
            .ConfigureAwait(false);

        var resp = Parse<TaskListResponse>(json);
        if (resp == null) throw new RemoteToolsException(HttpStatusCode.OK, "服务端返回了空的进程列表");

        if (resp.processes == null) resp.processes = new List<TaskProcessInfo>();
        resp.processes.RemoveAll(x => x == null || x.pid <= 0);
        if (resp.count <= 0) resp.count = resp.processes.Count;
        return resp;
    } }

    /// <summary>POST /api/tasks/kill?pid=&amp;confirm=1 —— 结束进程（调用方必须先让用户确认）。</summary>
    public Task<RemoteOpResult> KillProcessAsync(int pid, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("RemoteToolsClient.KillProcessAsync")) { return PostOpAsync("api/tasks/kill?pid=" + pid + "&confirm=1" + NameQuery(), ct); } }

    /// <summary>POST /api/tasks/activate?pid= —— 把该进程主窗口切到前台。</summary>
    public Task<RemoteOpResult> ActivateProcessAsync(int pid, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("RemoteToolsClient.ActivateProcessAsync")) { return PostOpAsync("api/tasks/activate?pid=" + pid + NameQuery(), ct); } }

    /// <summary>POST /api/tasks/minimize?pid= —— 最小化该进程主窗口。</summary>
    public Task<RemoteOpResult> MinimizeProcessAsync(int pid, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("RemoteToolsClient.MinimizeProcessAsync")) { return PostOpAsync("api/tasks/minimize?pid=" + pid + NameQuery(), ct); } }

    // ==================== IWindowSource ====================

    /// <summary>GET /api/windows[?all=1]</summary>
    public async Task<WindowListResponse> ListWindowsAsync(bool includeUntitled, CancellationToken ct)
    { using (Watching.Common.Trace.Enter("RemoteToolsClient.ListWindowsAsync")) {
        string url = "api/windows?all=" + (includeUntitled ? "1" : "0") + NameQuery();
        string json = await GetJsonAsync(url, ct).ConfigureAwait(false);

        var resp = Parse<WindowListResponse>(json);
        if (resp == null) throw new RemoteToolsException(HttpStatusCode.OK, "服务端返回了空的窗口列表");

        if (resp.windows == null) resp.windows = new List<WindowInfo>();
        resp.windows.RemoveAll(x => x == null || x.hwnd == 0);
        if (resp.count <= 0) resp.count = resp.windows.Count;
        return resp;
    } }

    /// <summary>POST /api/windows/topmost?hwnd=&amp;on=1</summary>
    public Task<RemoteOpResult> SetTopmostAsync(long hwnd, bool on, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("RemoteToolsClient.SetTopmostAsync")) { return PostOpAsync("api/windows/topmost?hwnd=" + hwnd + "&on=" + (on ? "1" : "0") + NameQuery(), ct); } }

    /// <summary>
    /// POST /api/windows/move?hwnd=&amp;x=&amp;y=&amp;w=&amp;h=
    /// 只拼有值的参数：服务端看到缺项就当「这一项别动」（x/y 缺 → 不移动，w/h 缺 → 不改大小）。
    /// </summary>
    public Task<RemoteOpResult> MoveWindowAsync(long hwnd, int? x, int? y, int? w, int? h, CancellationToken ct)
    { using (Watching.Common.Trace.Enter("RemoteToolsClient.MoveWindowAsync")) {
        var url = new StringBuilder("api/windows/move?hwnd=");
        url.Append(hwnd);
        if (x.HasValue) url.Append("&x=").Append(x.Value);
        if (y.HasValue) url.Append("&y=").Append(y.Value);
        if (w.HasValue) url.Append("&w=").Append(w.Value);
        if (h.HasValue) url.Append("&h=").Append(h.Value);
        url.Append(NameQuery());

        return PostOpAsync(url.ToString(), ct);
    } }

    /// <summary>POST /api/windows/show?hwnd=&amp;show=1</summary>
    public Task<RemoteOpResult> ShowWindowAsync(long hwnd, bool show, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("RemoteToolsClient.ShowWindowAsync")) { return PostOpAsync("api/windows/show?hwnd=" + hwnd + "&show=" + (show ? "1" : "0") + NameQuery(), ct); } }

    /// <summary>POST /api/windows/close?hwnd=&amp;confirm=1 —— 关闭窗口（调用方必须先让用户确认）。</summary>
    public Task<RemoteOpResult> CloseWindowAsync(long hwnd, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("RemoteToolsClient.CloseWindowAsync")) { return PostOpAsync("api/windows/close?hwnd=" + hwnd + "&confirm=1" + NameQuery(), ct); } }

    /// <summary>POST /api/windows/activate?hwnd=</summary>
    public Task<RemoteOpResult> ActivateWindowAsync(long hwnd, CancellationToken ct)
        { using (Watching.Common.Trace.Enter("RemoteToolsClient.ActivateWindowAsync")) { return PostOpAsync("api/windows/activate?hwnd=" + hwnd + NameQuery(), ct); } }

    // ==================== 内部 ====================

    /// <summary>
    /// ?name=xxx（服务端弹窗确认时显示"谁在请求"）。
    /// 默认用 "&amp;" 拼：本文件里每个 URL 都自带 "?sort=" / "?pid=" 这类查询串了。
    /// </summary>
    private string NameQuery(string prefix = "&")
    { using (Watching.Common.Trace.Enter("RemoteToolsClient.NameQuery")) {
        string name = (ClientName ?? "").Trim();
        if (name.Length == 0) return "";
        return prefix + "name=" + Uri.EscapeDataString(name);
    } }

    private async Task<string> GetJsonAsync(string url, CancellationToken ct)
    { using (Watching.Common.Trace.Enter("RemoteToolsClient.GetJsonAsync")) {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(resp).ConfigureAwait(false);
        return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
    } }

    /// <summary>
    /// POST 一个操作接口。操作失败时服务端也会返回 RemoteOpResult（ok=false + 原因），
    /// 所以我们**不抛异常**，把结果原样交给界面去显示 —— 只有 401 这种不是 JSON 的才抛。
    /// </summary>
    private async Task<RemoteOpResult> PostOpAsync(string url, CancellationToken ct)
    { using (Watching.Common.Trace.Enter("RemoteToolsClient.PostOpAsync")) {
        using var content = new StringContent("", Encoding.UTF8, "text/plain");
        using var resp = await _http.PostAsync(url, content, ct).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new RemoteToolsException(HttpStatusCode.Unauthorized, "服务端需要访问密码（401）");
        }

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

        throw new RemoteToolsException(resp.StatusCode,
            "服务端返回 HTTP " + (int)resp.StatusCode + "，且响应不是 JSON（可能不是 Watching 服务端）");
    } }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp)
    { using (Watching.Common.Trace.Enter("RemoteToolsClient.EnsureSuccessAsync")) {
        if (resp.IsSuccessStatusCode) return;

        string body = null;
        try { body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false); } catch { }

        string code = null;
        string serverError = null;

        try
        {
            if (!string.IsNullOrWhiteSpace(body) && body.TrimStart().StartsWith("{", StringComparison.Ordinal))
            {
                var err = JsonSerializer.Deserialize<RemoteToolsErrorBody>(body, JsonOpts);
                if (err != null)
                {
                    code = string.IsNullOrEmpty(err.code) ? null : err.code;
                    serverError = string.IsNullOrEmpty(err.error) ? null : err.error;
                }
            }
        }
        catch { }

        string fallback;
        if (resp.StatusCode == HttpStatusCode.Unauthorized) fallback = "服务端需要访问密码（401）";
        else if (resp.StatusCode == HttpStatusCode.Forbidden) fallback = "服务端没有授权这台设备（403）";
        else fallback = "服务端返回 HTTP " + (int)resp.StatusCode;

        throw new RemoteToolsException(resp.StatusCode, serverError ?? fallback, code, serverError);
    } }

    /// <summary>错误体：{ok:false, code:"…", error:"中文"}。</summary>
    private sealed class RemoteToolsErrorBody
    {
        [JsonPropertyName("ok")] public bool ok { get; set; }
        [JsonPropertyName("code")] public string code { get; set; }
        [JsonPropertyName("error")] public string error { get; set; }
    }

    private static T Parse<T>(string json) where T : class
    { using (Watching.Common.Trace.Enter("RemoteToolsClient.Parse")) {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOpts);
        }
        catch (Exception ex)
        {
            throw new RemoteToolsException(HttpStatusCode.OK,
                "服务端返回的数据格式不对（可能版本不匹配）：" + ex.Message);
        }
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("RemoteToolsClient.Dispose")) {
        try { _http.Dispose(); } catch { }
    } }
}

// TracePatch:done
