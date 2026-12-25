using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// 内置 HTTP + WebSocket 服务器（零第三方依赖）。
///   GET /                    手机 / 通用网页客户端
///   GET /mobile/…            手机客户端静态资源
///   GET /pc/…                电脑网页客户端静态资源
///   GET /api/info            设备信息（JSON）
///   GET /api/snapshot        当前画面截图（JPEG）
///   GET /health              健康检查
///   WS  /ws                  画面流
/// </summary>
public sealed class NetServer : IDisposable
{
    private readonly AppConfig _config;
    private readonly CaptureHub _hub;
    private readonly ServerHost _host;
    private TcpListener _listener;
    private TcpListener _httpsListener;
    private Thread _acceptThread;
    private Thread _httpsAcceptThread;
    private System.Security.Cryptography.X509Certificates.X509Certificate2 _tlsCert;
    private volatile bool _running;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public event Action<ClientConnection> ClientConnected;

    public NetServer(AppConfig config, CaptureHub hub, ServerHost host)
    {
        _config = config;
        _hub = hub;
        _host = host;
    }

    public void Start()
    { using (Watching.Common.Trace.Enter("NetServer.Start")) {
        // HTTP 端口无条件启动：这是「HTTPS 失败自动降为 HTTP」的地基，
        // 无论证书生成/安装/HTTPS 端口监听出什么问题，HTTP 永远可用。
        _listener = new TcpListener(IPAddress.Any, _config.Port);
        _listener.Start(64);
        _running = true;
        _acceptThread = new Thread(() => AcceptLoop(false)) { IsBackground = true, Name = "watching-accept" };
        _acceptThread.Start();

        // #HTTPS：默认开启，但每一步失败都只记日志、绝不抛（自动降级）
        try
        {
            _tlsCert = HttpsCertificate.Ensure();
            if (_tlsCert != null)
            {
                HttpsCertificate.InstallCa();      // 静默提权后有权限；失败也只影响浏览器提示
                _httpsListener = new TcpListener(IPAddress.Any, _config.Port + 1);
                _httpsListener.Start(64);
                _httpsAcceptThread = new Thread(() => AcceptLoop(true)) { IsBackground = true, Name = "watching-accept-https" };
                _httpsAcceptThread.Start();
                Log.Write("[HTTPS] 已启用：https://<本机>:" + (_config.Port + 1) + "（HTTP " + _config.Port + " 同时保留）");
            }
            else Log.Write("[HTTPS] 证书不可用，已自动降级为仅 HTTP");
        }
        catch (Exception ex)
        {
            Log.Write("[HTTPS] 启用失败，已自动降级为仅 HTTP：" + ex.Message);
            try { _httpsListener?.Stop(); } catch { }
            _httpsListener = null;
        }
    } }

    private void AcceptLoop(bool https)
    {
        TcpListener listener = https ? _httpsListener : _listener;
        while (_running)
        {
            try
            {
                var tcp = listener.AcceptTcpClient();
                TuneSocket(tcp);

                // 记一笔：排查「手机连不上」时，这一行能区分
                // 「包根本没到本机」和「到了但被拒绝」
                try
                {
                    var remote = tcp.Client.RemoteEndPoint as IPEndPoint;
                    if (remote != null)
                    {
                        NetworkActivity.Record("TCP连接", remote.Address.ToString(), "端口 " + remote.Port);
                        if (!IPAddress.IsLoopback(remote.Address))
                            Log.Write($"收到局域网 TCP 连接：{remote.Address}:{remote.Port}");
                    }
                }
                catch { }

                var t = new Thread(() => HandleTcp(tcp, https)) { IsBackground = true };
                t.Start();
            }
            catch (Exception ex)
            {
                if (_running) Log.Error("接受连接失败", ex);
                Thread.Sleep(200);
            }
        }
    }

    /// <summary>
    /// 针对「连续推画面」这种场景调 socket：
    ///   NoDelay      —— 关掉 Nagle，单帧立刻发出去，少几十毫秒延迟
    ///   发送缓冲区   —— 调到 256KB，避免突发大帧时阻塞发送线程
    ///   接收缓冲区   —— 64KB 足够（客户端只发小的控制消息）
    ///   KeepAlive    —— 客户端异常掉线（比如手机断 WiFi）能被及时发现
    /// </summary>
    private static void TuneSocket(TcpClient tcp)
    { using (Watching.Common.Trace.Enter("NetServer.TuneSocket")) {
        try
        {
            tcp.NoDelay = true;
            tcp.SendBufferSize = 256 * 1024;
            tcp.ReceiveBufferSize = 64 * 1024;
            tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        }
        catch (Exception ex)
        {
            Log.Write("调整 socket 参数失败（不影响功能）：" + ex.Message);
        }
    } }

    // ---------------- 请求解析 ----------------

    private sealed class HttpRequestInfo
    {
        public string Method;
        public string Path;
        public string Query;
        public string Version;
        public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
        public string WebSocketKey;
        public string Authorization;

        /// <summary>
        /// 读请求头的时候可能「多读」到请求体的前几个字节（POST 的头部和第一包数据常在一个 TCP 段里），
        /// 那部分必须留在这里交给处理方，否则上行音频的第一包就被吞了。
        /// </summary>
        public byte[] BodyPrefix;

        public bool IsWebSocket => !string.IsNullOrEmpty(WebSocketKey);
        public bool WantsGzip => Headers.TryGetValue("Accept-Encoding", out var v) &&
                                 v.Contains("gzip", StringComparison.OrdinalIgnoreCase);

        public string QueryValue(string key)
        { using (Watching.Common.Trace.Enter("NetServer.QueryValue")) {
            if (string.IsNullOrEmpty(Query)) return null;
            foreach (var part in Query.Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq < 0) continue;
                if (string.Equals(part.Substring(0, eq), key, StringComparison.OrdinalIgnoreCase))
                    return Uri.UnescapeDataString(part.Substring(eq + 1));
            }
            return null;
        } }

        public string BasicPassword()
        { using (Watching.Common.Trace.Enter("NetServer.BasicPassword")) {
            if (string.IsNullOrEmpty(Authorization)) return null;
            if (!Authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                var raw = Encoding.UTF8.GetString(Convert.FromBase64String(Authorization.Substring(6).Trim()));
                int c = raw.IndexOf(':');
                return c >= 0 ? raw.Substring(c + 1) : raw;
            }
            catch { return null; }
        } }
    }

    private static async Task<HttpRequestInfo> ReadRequestAsync(Stream stream, CancellationToken ct)
    { using (Watching.Common.Trace.Enter("NetServer.ReadRequestAsync")) {
        var buffer = new byte[8192];
        int total = 0;
        int headerEnd = -1;

        while (total < buffer.Length)
        {
            int n = await Compat.ReadAsync(stream, buffer, total, buffer.Length - total, ct);
            if (n <= 0) return null;
            total += n;
            headerEnd = FindHeaderEnd(buffer, total);
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0) return null;

        var text = Encoding.UTF8.GetString(buffer, 0, headerEnd);
        var lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
        if (lines.Length == 0) return null;

        var first = lines[0].Split(' ');
        if (first.Length < 2) return null;

        var req = new HttpRequestInfo { Method = first[0].ToUpperInvariant(), Version = first.Length > 2 ? first[2] : "HTTP/1.1" };

        string target = first[1];
        int q = target.IndexOf('?');
        if (q >= 0)
        {
            req.Path = target.Substring(0, q);
            req.Query = target.Substring(q + 1);
        }
        else
        {
            req.Path = target;
        }

        for (int i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            int c = line.IndexOf(':');
            if (c <= 0) continue;
            var name = line.Substring(0, c).Trim();
            var value = line.Substring(c + 1).Trim();
            req.Headers[name] = value;
        }

        req.Headers.TryGetValue("Sec-WebSocket-Key", out var key);
        req.WebSocketKey = key;
        req.Headers.TryGetValue("Authorization", out var auth);
        req.Authorization = auth;

        // 头部之后已经读进来的字节属于请求体（POST 上传），原样留着
        int bodyStart = headerEnd + 4;
        if (bodyStart < total)
        {
            req.BodyPrefix = new byte[total - bodyStart];
            Array.Copy(buffer, bodyStart, req.BodyPrefix, 0, req.BodyPrefix.Length);
        }

        return req;
    } }

    private static int FindHeaderEnd(byte[] buf, int len)
    { using (Watching.Common.Trace.Enter("NetServer.FindHeaderEnd")) {
        for (int i = 0; i + 3 < len; i++)
        {
            if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10)
                return i;
        }
        return -1;
    } }

    // ---------------- 处理 ----------------

    private void HandleTcp(TcpClient tcp, bool https)
    { using (Watching.Common.Trace.Enter("NetServer.HandleTcp")) {
        Stream stream = null;
        try
        {
            stream = tcp.GetStream();

            // #HTTPS：包一层 SslStream，握手失败就关掉这条连接（HTTP 端口仍在，
            // 客户端/网页会自动降级回 http://，服务端不受影响）
            if (https)
            {
                if (_tlsCert == null) { tcp.Close(); return; }
                var ssl = new System.Net.Security.SslStream(stream, false);
                ssl.AuthenticateAsServer(_tlsCert, false,
                    System.Security.Authentication.SslProtocols.Tls12 |
                    System.Security.Authentication.SslProtocols.Tls13, false);
                stream = ssl;
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            var req = ReadRequestAsync(stream, cts.Token).GetAwaiter().GetResult();
            if (req == null) { tcp.Close(); return; }

            // 记下来源 IP：密码校验失败时按这个 IP 累计失败次数、递增冷却（防爆破）
            try
            {
                var ep = tcp.Client.RemoteEndPoint as System.Net.IPEndPoint;
                _lastReqKey = ep != null ? ep.Address.ToString() : "?";
            }
            catch { _lastReqKey = "?"; }

            // #12 网络详细日志：每个 HTTP 请求一行（方法 / 路径 / 来源 / 是否带密码）
            try
            {
                if (DebugMode.Enabled)
                {
                    string peer = "?";
                    try { peer = tcp.Client.RemoteEndPoint?.ToString() ?? "?"; } catch { }
                    DebugMode.Write("HTTP-REQ", req.Method + " " + req.Path + "  来自 " + peer +
                        "  认证=" + (Authorized(req) ? "是" : "否"));
                }
            }
            catch { }

            if (req.IsWebSocket)
            {
                if (!Authorized(req))
                {
                    WriteHttpResponse(stream, 401, "Unauthorized", "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("需要访问密码"), headOnly: false);
                    tcp.Close();
                    return;
                }
                HandleWebSocket(tcp, stream, req);
                return;
            }

            HandleHttp(tcp, stream, req);
        }
        catch (Exception)
        {
            try { tcp.Close(); } catch { }
        }
    } }

    // ---------------- 网页会话（每次访问要密码，站内跳转免输） ----------------

    /// <summary>会话令牌 → 过期时刻（ms）。密码校验成功后签发，HttpOnly Cookie 保存。</summary>
    private readonly System.Collections.Generic.Dictionary<string, long> _sessions =
        new System.Collections.Generic.Dictionary<string, long>();

    private const string SessionCookie = "wsession";
    private const long SessionTtlMs = 30 * 60 * 1000;      // 30 分钟

    private static string GetCookie(HttpRequestInfo req, string name)
    {
        try
        {
            string raw;
            if (!req.Headers.TryGetValue("Cookie", out raw) || string.IsNullOrEmpty(raw)) return null;
            foreach (var part in raw.Split(';'))
            {
                var kv = part.Trim();
                int eq = kv.IndexOf('=');
                if (eq <= 0) continue;
                if (string.Equals(kv.Substring(0, eq), name, StringComparison.OrdinalIgnoreCase))
                    return kv.Substring(eq + 1);
            }
        }
        catch { }
        return null;
    }

    /// <summary>校验并续期会话令牌。</summary>
    private bool SessionValid(HttpRequestInfo req)
    {
        try
        {
            string token = GetCookie(req, SessionCookie);
            if (string.IsNullOrEmpty(token)) return false;
            lock (_authGate)
            {
                long exp;
                if (!_sessions.TryGetValue(token, out exp)) return false;
                if (Watching.Common.Compat.NowMs > exp) { _sessions.Remove(token); return false; }
                return true;
            }
        }
        catch { return false; }
    }

    /// <summary>签发新会话令牌（密码校验成功后调用）。</summary>
    private string IssueSession()
    {
        string token = Watching.Common.Compat.RandomBytes(24) == null
            ? Guid.NewGuid().ToString("N")
            : Convert.ToBase64String(Watching.Common.Compat.RandomBytes(24)).Replace("+", "-").Replace("/", "_").Replace("=", "");
        lock (_authGate)
        {
            // 顺手清理过期令牌，避免字典无限增长
            var dead = new System.Collections.Generic.List<string>();
            long now = Watching.Common.Compat.NowMs;
            foreach (var kv in _sessions) if (kv.Value < now) dead.Add(kv.Key);
            foreach (var k in dead) _sessions.Remove(k);

            _sessions[token] = Watching.Common.Compat.NowMs + SessionTtlMs;
        }
        return token;
    }

    /// <summary>把会话 Cookie 塞进响应的附加头。</summary>
    private static Dictionary<string, string> SessionHeaders(string token)
    {
        return new Dictionary<string, string>
        {
            { "Set-Cookie", SessionCookie + "=" + token + "; Path=/; Max-Age=" + (SessionTtlMs / 1000) + "; HttpOnly; SameSite=Lax" }
        };
    }

    private bool Authorized(HttpRequestInfo req)
    { using (Watching.Common.Trace.Enter("NetServer.Authorized")) {
        if (!_config.AccessControlActive) return true;

        // 冷却期内直接拒绝（防爆破）：不比对密码、不返回任何提示细节
        if (AuthThrottled()) return false;

        // ① 网页会话 Cookie（站内跳转免重复输入密码）
        if (SessionValid(req)) { ClearAuthFailure(req); return true; }

        // ① 握手期专用头：X-Watching-Auth（客户端把密码放在头里，不落 URL、不进日志）
        //    WebSocket 握手和 HTTP 请求都能用；密码校验完全在服务端做（PBKDF2 比对）。
        string header = null;
        try { req.Headers.TryGetValue("X-Watching-Auth", out header); } catch { }

        // ② 兼容老客户端的两种方式：Basic 认证头 / ?pwd=
        var pwd = header ?? req.BasicPassword() ?? req.QueryValue("pwd");

        bool ok = _config.CheckAccessPassword(pwd);
        if (!ok) { NoteAuthFailure(req); return false; }

        ClearAuthFailure(req);
        return true;
    } }

    // ---------------- 防爆破：按来源 IP 递增延迟 + 失败计数 ----------------

    private readonly object _authGate = new object();
    private readonly System.Collections.Generic.Dictionary<string, (int fails, long nextAllowedMs, int frozen)> _authFails =
        new System.Collections.Generic.Dictionary<string, (int, long, int)>();

    private static string AuthKey(HttpRequestInfo req, System.Net.Sockets.TcpClient tcp)
    {
        try
        {
            var ep = tcp?.Client?.RemoteEndPoint as System.Net.IPEndPoint;
            if (ep != null) return ep.Address.ToString();
        }
        catch { }
        return "?";
    }

    /// <summary>记录一次失败：连续失败按 1s、2s、4s…（上限 5 分钟）线性放大冷却时间。</summary>
    private void NoteAuthFailure(HttpRequestInfo req)
    {
        try
        {
            string key = _lastReqKey;
            lock (_authGate)
            {
                int fails = 1; long next = 0; int frozen = 0;
                if (_authFails.TryGetValue(key, out var cur)) { fails = cur.fails + 1; frozen = cur.frozen; }
                long delayMs = (long)Math.Min(300_000, 1000 * Math.Pow(2, Math.Min(8, fails - 1)));
                next = Watching.Common.Compat.NowMs + delayMs;
                _authFails[key] = (fails, next, frozen);
                Log.Write("[安全] 访问密码校验失败（" + key + "），连续 " + fails + " 次，冷却 " + (delayMs / 1000) + " 秒");
            }
        }
        catch { }
    }

    private void ClearAuthFailure(HttpRequestInfo req)
    {
        try { lock (_authGate) { _authFails.Remove(_lastReqKey); } } catch { }
    }

    /// <summary>这个来源 IP 现在是否被冷却挡住。</summary>
    private bool AuthThrottled()
    {
        try
        {
            lock (_authGate)
            {
                if (!_authFails.TryGetValue(_lastReqKey, out var cur)) return false;
                return Watching.Common.Compat.NowMs < cur.nextAllowedMs;
            }
        }
        catch { return false; }
    }

    /// <summary>当前请求的来源标识（进入请求处理时赋值）。</summary>
    private string _lastReqKey = "?";

    private void HandleWebSocket(TcpClient tcp, Stream stream, HttpRequestInfo req)
    { using (Watching.Common.Trace.Enter("NetServer.HandleWebSocket")) {
        var accept = WebSocketProtocol.ComputeAccept(req.WebSocketKey);
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 101 Switching Protocols\r\n");
        sb.Append("Upgrade: websocket\r\n");
        sb.Append("Connection: Upgrade\r\n");
        sb.Append("Sec-WebSocket-Accept: ").Append(accept).Append("\r\n");
        sb.Append("\r\n");
        var bytes = Encoding.ASCII.GetBytes(sb.ToString());
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();

        var client = new ClientConnection(tcp, stream, _hub, _config, _host);
        _host.RegisterClient(client);
        ClientConnected?.Invoke(client);
        client.Start();
    } }

    private void HandleHttp(TcpClient tcp, Stream stream, HttpRequestInfo req)
    { using (Watching.Common.Trace.Enter("NetServer.HandleHttp")) {
        try
        {
            // POST 只有「对讲」的音频上行用（/api/talk），别的接口仍然只读
            if (req.Method != "GET" && req.Method != "HEAD" && req.Method != "DELETE" && req.Method != "POST")
            {
                WriteHttpResponse(stream, 405, "Method Not Allowed", "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("只支持 GET"));
                return;
            }

            string path = (req.Path ?? "/").Split('?')[0];
            if (path.Length == 0) path = "/";

            switch (path)
            {
                case "/":
                case "/index.html":
                case "/mobile":
                case "/mobile/":
                    // 网页版：没会话就跳转到专门的密码页（不弹浏览器自带的基础认证框）
                    if (!Authorized(req)) { RedirectToLogin(stream, path); return; }
                    ServeResource(stream, req, "web/mobile/index.html", "text/html; charset=utf-8");
                    return;

                case "/pc":
                case "/pc/":
                    if (!Authorized(req)) { RedirectToLogin(stream, path); return; }
                    ServeResource(stream, req, "web/pc/index.html", "text/html; charset=utf-8");
                    return;

                // #安全：专门的密码页（本身不需要认证），以及它的后端校验接口
                case "/login.html":
                    ServeResource(stream, req, "web/login.html", "text/html; charset=utf-8");
                    return;

                case "/api/login":
                    HandleLogin(stream, req);
                    return;

                case "/health":
                    WriteHttpResponse(stream, 200, "OK", "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("ok"));
                    return;

                case "/api/info":
                    if (!Authorized(req)) { Unauthorized(stream); return; }
                    WriteHttpResponse(stream, 200, "OK", "application/json; charset=utf-8",
                        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(BuildInfo(), JsonOpts)));
                    return;

                case "/api/snapshot":
                    if (!Authorized(req)) { Unauthorized(stream); return; }
                    ServeSnapshot(stream);
                    return;

                case "/favicon.ico":
                    WriteHttpResponse(stream, 204, "No Content", "image/x-icon", Array.Empty<byte>());
                    return;
            }

            // 存储统计（#7/#18）：各录屏文件夹 + 各磁盘占用
            if (string.Equals(path, "/api/storage", StringComparison.OrdinalIgnoreCase))
            {
                if (!Authorized(req)) { Unauthorized(stream); return; }
                var text = _host?.StorageJson() ?? "{}";
                WriteHttpResponse(stream, 200, "OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(text));
                return;
            }

            // 录屏自检（Win7 排查用：浏览器打开 http://127.0.0.1:8899/api/selftest）
            if (string.Equals(path, "/api/selftest", StringComparison.OrdinalIgnoreCase))
            {
                if (!Authorized(req)) { Unauthorized(stream); return; }
                var text = _host?.RecordingSelfTest() ?? "服务端未初始化";
                Log.Write("[录屏][自检] 通过 HTTP 调用");
                WriteHttpResponse(stream, 200, "OK", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text));
                return;
            }

            // ---------------- 录屏（服务端只录，客户端通过这 4 条接口看） ----------------
            if (path.StartsWith("/api/recordings", StringComparison.OrdinalIgnoreCase))
            {
                if (!Authorized(req)) { Unauthorized(stream); return; }
                var rec = _host?.Recorder;
                if (rec == null)
                {
                    WriteHttpResponse(stream, 404, "Not Found", "application/json; charset=utf-8",
                        Encoding.UTF8.GetBytes("{\"error\":\"自动录屏未开启\"}"));
                    return;
                }

                var rest = path.Substring("/api/recordings".Length).TrimStart('/');
                if (rest.Length == 0)
                {
                    WriteHttpResponse(stream, 200, "OK", "application/json; charset=utf-8", rec.BuildIndexJson());
                    return;
                }

                if (rest.EndsWith("/mp4", StringComparison.OrdinalIgnoreCase))
                {
                    string ext = "mp4";
                    var videoRest = rest.Substring(0, rest.Length - ext.Length - 1);
                    var stream2 = rec.OpenVideo(videoRest, ext);
                    if (stream2 == null)
                    {
                        WriteHttpResponse(stream, 404, "Not Found", "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("no " + ext));
                        return;
                    }

                    using (stream2)
                    using (var ms = new System.IO.MemoryStream())
                    {
                        stream2.CopyTo(ms);
                        WriteHttpResponse(stream, 200, "OK",
                            ext == "mp4" ? "video/mp4" : "video/x-matroska", ms.ToArray());
                    }
                    return;
                }

                if (rest.EndsWith("/audio", StringComparison.OrdinalIgnoreCase))
                {
                    var audioFile = rest.Substring(0, rest.Length - "/audio".Length);
                    var wav = rec.ReadAudioWav(audioFile);
                    if (wav == null)
                    {
                        WriteHttpResponse(stream, 404, "Not Found", "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("no audio"));
                        return;
                    }
                    WriteHttpResponse(stream, 200, "OK", "audio/wav", wav);
                    return;
                }

                if (rest.EndsWith("/frame", StringComparison.OrdinalIgnoreCase))
                {
                    var file = rest.Substring(0, rest.Length - "/frame".Length);
                    // 注意：req.Path 在解析时已经按 '?' 切开了，参数要从 req.Query 里取。
                    // 以前这里去 req.Path 找 '?' 永远找不到，结果无论 i 是多少都返回第 0 帧。
                    int index = 0;
                    var iq = req.QueryValue("i");
                    if (iq != null) int.TryParse(iq, out index);
                    var frame = rec.ReadFrame(file, index);
                    if (frame == null)
                    {
                        WriteHttpResponse(stream, 404, "Not Found", "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("no frame"));
                        return;
                    }
                    WriteHttpResponse(stream, 200, "OK", "image/jpeg", frame);
                    return;
                }

                if (string.Equals(req.Method, "DELETE", StringComparison.OrdinalIgnoreCase))
                {
                    var ok = rec.DeleteFile(rest);
                    WriteHttpResponse(stream, ok ? 200 : 404, ok ? "OK" : "Not Found",
                        "application/json; charset=utf-8",
                        Encoding.UTF8.GetBytes(ok ? "{\"ok\":true}" : "{\"error\":\"not found\"}"));
                    return;
                }

                using (var fs = rec.OpenFile(rest))
                {
                    if (fs == null)
                    {
                        WriteHttpResponse(stream, 404, "Not Found", "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("not found"));
                        return;
                    }
                    using var ms = new MemoryStream();
                    fs.CopyTo(ms);
                    WriteHttpResponse(stream, 200, "OK", "video/x-motion-jpeg", ms.ToArray());
                }
                return;
            }

            // ---------------- 对讲（#19：客户端说 → 服务端听；和 /api/audio 正好相反） ----------------
            if (path.StartsWith("/api/talk", StringComparison.OrdinalIgnoreCase))
            {
                if (!Authorized(req)) { Unauthorized(stream); return; }
                if (_host == null)
                {
                    WriteHttpResponse(stream, 503, "Service Unavailable", "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("no host"));
                    return;
                }

                if (req.Method == "POST")
                {
                    StreamTalk(tcp, stream, req);
                    return;
                }

                WriteTalkInfo(stream);
                return;
            }

            // ---------------- 麦克风声音（实时监听 + 设备枚举） ----------------
            if (path.StartsWith("/api/audio", StringComparison.OrdinalIgnoreCase))
            {
                if (!Authorized(req)) { Unauthorized(stream); return; }
                if (_host == null)
                {
                    WriteHttpResponse(stream, 503, "Service Unavailable", "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("no host"));
                    return;
                }

                if (string.Equals(path, "/api/audio/devices", StringComparison.OrdinalIgnoreCase))
                {
                    var devices = MicCapture.GetDeviceNames();
                    var payload = new
                    {
                        devices,
                        current = _host.Mic.IsRunning ? _host.Mic.CurrentDevice : _host.Config.RecordMicDevice,
                        running = _host.Mic.IsRunning,
                        listeners = _host.Audio.SubscriberCount,
                        recordMicAudio = _host.Config.RecordMicAudio,
                        captureSystemAudio = _host.Config.CaptureSystemAudio,
                        systemAudioStatus = _host.SystemAudioStatus()
                    };
                    WriteHttpResponse(stream, 200, "OK", "application/json; charset=utf-8",
                        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts)));
                    return;
                }

                int device = _host.Config.RecordMicDevice;
                var devText = req.QueryValue("dev");
                if (!string.IsNullOrEmpty(devText) && int.TryParse(devText, out var parsedDevice)) device = parsedDevice;

                StreamAudio(stream, device);
                return;
            }

            // ---------------- 文件浏览 / 下载 / 预览（#26 #27 #28 #29 #33） ----------------
            // 全部要过两道门：① 访问密码（Authorized）② 文件访问授权（#33，首次要在本机弹窗确认）
            if (path.StartsWith("/api/files", StringComparison.OrdinalIgnoreCase))
            {
                if (!Authorized(req)) { Unauthorized(stream); return; }
                HandleFiles(tcp, stream, req, path);
                return;
            }

            // ---------------- 任务管理器 / 窗口管理器（#16） ----------------
            // 两道门：① 访问密码（Authorized）② 远程管理授权（#16，首次要在本机弹窗确认）
            if (path.StartsWith("/api/tasks", StringComparison.OrdinalIgnoreCase))
            {
                if (!Authorized(req)) { Unauthorized(stream); return; }
                HandleTasks(tcp, stream, req, path);
                return;
            }

            if (path.StartsWith("/api/windows", StringComparison.OrdinalIgnoreCase))
            {
                if (!Authorized(req)) { Unauthorized(stream); return; }
                HandleWindows(tcp, stream, req, path);
                return;
            }

            if (path.StartsWith("/mobile/", StringComparison.OrdinalIgnoreCase))
            {
                if (!Authorized(req)) { Unauthorized(stream); return; }
                var rel = path.Substring("/mobile/".Length);
                var logical = "web/mobile/" + rel.Replace("..", "").TrimStart('/');
                ServeResource(stream, req, logical, MimeFor(rel));
                return;
            }

            if (path.StartsWith("/pc/", StringComparison.OrdinalIgnoreCase))
            {
                if (!Authorized(req)) { Unauthorized(stream); return; }
                var rel = path.Substring("/pc/".Length);
                var logical = "web/pc/" + rel.Replace("..", "").TrimStart('/');
                ServeResource(stream, req, logical, MimeFor(rel));
                return;
            }

            // 根路径下的静态资源（手机客户端页面用相对路径引用 style.css / app.js）
            if (!path.Contains(".."))
            {
                var rel = path.TrimStart('/');
                if (rel.Length > 0 && rel.IndexOf('/') < 0)
                {
                    var mobileLogical = "web/mobile/" + rel;
                    if (ResourceHelper.Read(mobileLogical) != null)
                    {
                        if (!Authorized(req)) { Unauthorized(stream); return; }
                        ServeResource(stream, req, mobileLogical, MimeFor(rel));
                        return;
                    }

                    var pcLogical = "web/pc/" + rel;
                    if (ResourceHelper.Read(pcLogical) != null)
                    {
                        if (!Authorized(req)) { Unauthorized(stream); return; }
                        ServeResource(stream, req, pcLogical, MimeFor(rel));
                        return;
                    }

                    // 共用的客户端脚本/样式（两端一致）
                    var sharedLogical = "web/" + rel;
                    if (ResourceHelper.Read(sharedLogical) != null)
                    {
                        if (!Authorized(req)) { Unauthorized(stream); return; }
                        ServeResource(stream, req, sharedLogical, MimeFor(rel));
                        return;
                    }
                }
            }

            if (path.StartsWith("/web/", StringComparison.OrdinalIgnoreCase))
            {
                var rel = path.Substring("/web/".Length);
                ServeResource(stream, req, "web/" + rel.Replace("..", ""), MimeFor(rel));
                return;
            }

            WriteHttpResponse(stream, 404, "Not Found", "text/plain; charset=utf-8",
                Encoding.UTF8.GetBytes("404"));
        }
        catch (Exception ex)
        {
            Log.Error("HTTP 处理失败", ex);
        }
        finally
        {
            try { tcp.Close(); } catch { }
        }
    } }

    private void Unauthorized(Stream stream)
    { using (Watching.Common.Trace.Enter("NetServer.Unauthorized")) {
        var body = Encoding.UTF8.GetBytes("需要访问密码");
        var header = "HTTP/1.1 401 Unauthorized\r\n" +
                     "WWW-Authenticate: Basic realm=\"Watching\"\r\n" +
                     "Content-Type: text/plain; charset=utf-8\r\n" +
                     $"Content-Length: {body.Length}\r\n" +
                     "Connection: close\r\n\r\n";
        var hb = Encoding.ASCII.GetBytes(header);
        stream.Write(hb, 0, hb.Length);
        stream.Write(body, 0, body.Length);
    } }

    /// <summary>网页没会话 → 302 跳到专门输入密码的页面（不是浏览器自带的 Basic 弹窗）。</summary>
    private void RedirectToLogin(Stream stream, string path)
    {
        string next = Uri.EscapeDataString(string.IsNullOrEmpty(path) ? "/" : path);
        WriteHttpResponse(stream, 302, "Found", "text/plain; charset=utf-8", Array.Empty<byte>(),
            extraHeaders: new Dictionary<string, string> { { "Location", "/login.html?next=" + next } });
    }

    /// <summary>
    /// POST/GET /api/login：密码放在 X-Watching-Auth 头里（不进 URL、不进日志）。
    /// 校验完全在服务端：_config.CheckAccessPassword 走 PBKDF2-SHA256 + 固定时间比较，
    /// 前端拿不到任何哈希，也就无法离线爆破。
    /// 成功后签发 HttpOnly 会话 Cookie，站内跳转免重复输入；失败计入按 IP 的防爆破冷却。
    /// </summary>
    private void HandleLogin(Stream stream, HttpRequestInfo req)
    {
        string pwd = null;
        try { req.Headers.TryGetValue("X-Watching-Auth", out pwd); } catch { }

        // 没设置访问密码：直接放行（仍发会话，行为一致）
        if (!_config.AccessControlActive)
        {
            WriteHttpResponse(stream, 200, "OK", "application/json; charset=utf-8",
                Encoding.UTF8.GetBytes("{\"ok\":true}"),
                noCache: true, extraHeaders: SessionHeaders(IssueSession()));
            return;
        }

        if (AuthThrottled())
        {
            WriteHttpResponse(stream, 429, "Too Many Requests", "application/json; charset=utf-8",
                Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"尝试过于频繁，请稍后再试\"}"), noCache: true);
            return;
        }

        if (string.IsNullOrEmpty(pwd) || !_config.CheckAccessPassword(pwd))
        {
            NoteAuthFailure(req);
            WriteHttpResponse(stream, 401, "Unauthorized", "application/json; charset=utf-8",
                Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"访问密码错误\"}"), noCache: true);
            return;
        }

        ClearAuthFailure(req);
        Log.Write("[安全] 网页登录成功：" + _lastReqKey);
        WriteHttpResponse(stream, 200, "OK", "application/json; charset=utf-8",
            Encoding.UTF8.GetBytes("{\"ok\":true}"),
            noCache: true, extraHeaders: SessionHeaders(IssueSession()));
    }

    private AppInfo BuildInfo()
    { using (Watching.Common.Trace.Enter("NetServer.BuildInfo")) {
        return new AppInfo
        {
            MachineName = Environment.MachineName,
            UserName = Environment.UserName,
            OS = Environment.OSVersion.VersionString,
            Screen = $"{User32.GetSystemMetrics(User32.SM_CXVIRTUALSCREEN)}x{User32.GetSystemMetrics(User32.SM_CYVIRTUALSCREEN)}",
            RemoteControl = _host.RemoteControlEnabled,
            Clients = _host.ClientCount
        };
    } }

    private void ServeSnapshot(Stream stream)
    {
        var crop = Rectangle.Empty;
        int width = Math.Min(_config.MaxWidth <= 0 ? 1920 : _config.MaxWidth, 1920);
        var streamObj = _hub.Acquire(Compat.Clamp(_config.Quality, 40, 85), 1, width, crop);
        try
        {
            // 抓图接口不再依赖「每帧都编码」了：这里主动要一张刚抓下来的 JPEG
            byte[] jpeg = streamObj.Engine.WaitForSnapshot(1500);
            if (jpeg == null)
            {
                long start = Compat.NowMs;
                while (Compat.NowMs - start < 3000)
                {
                    if (streamObj.Engine.TryGetLatest(out jpeg, out _, out _, out _, out _) && jpeg != null) break;
                    jpeg = streamObj.Engine.WaitForSnapshot(500);
                }
            }

            if (jpeg == null)
            {
                WriteHttpResponse(stream, 503, "Service Unavailable", "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("暂无画面"));
                return;
            }

            WriteHttpResponse(stream, 200, "OK", "image/jpeg", jpeg, noCache: true);
        }
        finally
        {
            _hub.Release(streamObj);
        }
    }

    private void ServeResource(Stream stream, HttpRequestInfo req, string logicalPath, string contentType)
    { using (Watching.Common.Trace.Enter("NetServer.ServeResource")) {
        var bytes = ResourceHelper.Read(logicalPath);
        if (bytes == null)
        {
            WriteHttpResponse(stream, 404, "Not Found", "text/plain; charset=utf-8",
                Encoding.UTF8.GetBytes("找不到资源：" + logicalPath));
            return;
        }

        bool headOnly = req.Method == "HEAD";
        bool gzip = req.WantsGzip && IsText(contentType) && bytes.Length > 1024;
        byte[] body = bytes;
        if (gzip)
        {
            using var ms = new MemoryStream();
            using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, true))
                gz.Write(bytes, 0, bytes.Length);
            body = ms.ToArray();
        }

        var header = new StringBuilder();
        header.Append("HTTP/1.1 200 OK\r\n");
        header.Append("Content-Type: ").Append(contentType).Append("\r\n");
        header.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        if (gzip) header.Append("Content-Encoding: gzip\r\n");
        header.Append("Cache-Control: no-store\r\n");
        header.Append("Connection: close\r\n");
        header.Append("\r\n");

        var hb = Encoding.ASCII.GetBytes(header.ToString());
        stream.Write(hb, 0, hb.Length);
        if (!headOnly && body.Length > 0) stream.Write(body, 0, body.Length);
    } }

    private static bool IsText(string contentType)
        { using (Watching.Common.Trace.Enter("NetServer.IsText")) { return contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
           contentType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
           contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase) ||
           contentType.Contains("svg", StringComparison.OrdinalIgnoreCase); } }

    private static string MimeFor(string path)
    { using (Watching.Common.Trace.Enter("NetServer.MimeFor")) {
        var ext = Path.GetExtension(path ?? "").ToLowerInvariant();
        return ext switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".js" or ".mjs" => "application/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".svg" => "image/svg+xml",
            ".ico" => "image/x-icon",
            ".woff2" => "font/woff2",
            ".txt" => "text/plain; charset=utf-8",
            _ => "application/octet-stream",
        };
    } }

    private static void WriteHttpResponse(Stream stream, int code, string reason, string contentType,
        byte[] body, bool headOnly = false, bool noCache = false, Dictionary<string, string> extraHeaders = null)
    { using (Watching.Common.Trace.Enter("NetServer.WriteHttpResponse")) {
        body ??= Array.Empty<byte>();
        var header = new StringBuilder();
        header.Append("HTTP/1.1 ").Append(code).Append(' ').Append(reason).Append("\r\n");
        header.Append("Content-Type: ").Append(contentType).Append("\r\n");
        header.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        if (noCache) header.Append("Cache-Control: no-store\r\n");
        if (extraHeaders != null)
        {
            foreach (var pair in extraHeaders)
                header.Append(pair.Key).Append(": ").Append(pair.Value).Append("\r\n");
        }
        header.Append("Access-Control-Allow-Origin: *\r\n");
        header.Append("Connection: close\r\n");
        header.Append("\r\n");
        var hb = Encoding.ASCII.GetBytes(header.ToString());
        stream.Write(hb, 0, hb.Length);
        if (!headOnly && body.Length > 0) stream.Write(body, 0, body.Length);

        // #12：响应也记一行（状态码 / 类型 / 体积），配合 HTTP-REQ 能还原一次完整交互
        if (DebugMode.Enabled) DebugMode.Write("HTTP-RES", code + " " + reason + "  " + contentType + "  " + body.Length + "B");
    } }

    /// <summary>
    /// GET /api/audio —— 麦克风实时音频（16kHz 单声道 µ-law，chunked 流）。
    /// 一个连接 = 一个订阅者；断开自动退订，没人听且录屏也不需要声音时麦克风会被关掉。
    /// </summary>
    private void StreamAudio(Stream stream, int device)
    { using (Watching.Common.Trace.Enter("NetServer.StreamAudio")) {
        if (_host == null) return;

        if (!_host.EnsureMic(device))
        {
            WriteHttpResponse(stream, 503, "Service Unavailable", "text/plain; charset=utf-8",
                Encoding.UTF8.GetBytes("麦克风打不开（没有录音设备，或被别的程序占用）"));
            return;
        }

        var subscription = _host.Audio.Subscribe();
        try
        {
            var header = "HTTP/1.1 200 OK\r\n" +
                         "Content-Type: audio/basic\r\n" +
                         "Cache-Control: no-store\r\n" +
                         "Access-Control-Allow-Origin: *\r\n" +
                         "Connection: close\r\n" +
                         "Transfer-Encoding: chunked\r\n\r\n";
            var headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.Flush();

            var crlf = new byte[] { 13, 10 };
            while (_running)
            {
                if (!subscription.TryTake(out var chunk, 500)) continue;   // 静音时啥也不写

                var lengthLine = Encoding.ASCII.GetBytes(chunk.Length.ToString("X") + "\r\n");
                stream.Write(lengthLine, 0, lengthLine.Length);
                stream.Write(chunk, 0, chunk.Length);
                stream.Write(crlf, 0, 2);
                stream.Flush();
            }
        }
        catch
        {
            // 客户端断开：正常路径，不用记日志
        }
        finally
        {
            try { subscription.Dispose(); } catch { }
            try { _host.RefreshMicState(); } catch { }
        }
    } }

    // ==================== 对讲（#19 上行：客户端 → 服务端） ====================

    /// <summary>
    /// GET /api/talk —— 对讲状态（开没开、现在几个人在说、输出到哪儿）。
    /// 客户端先问一次再上传：服务端没开就别白开麦克风（隐私优先），界面也能给出准确提示。
    /// 输出只有「播放到本机扬声器」一种，所以 mode 恒为 "speaker"。
    /// </summary>
    private void WriteTalkInfo(Stream stream)
    { using (Watching.Common.Trace.Enter("NetServer.WriteTalkInfo")) {
        var talk = _host.Talk;
        var payload = new
        {
            enabled = talk.Enabled,
            mode = "speaker",
            talkers = talk.TalkerCount,
            output = talk.CurrentOutput,
            sampleRate = AudioCodec.SampleRate,
            blockBytes = AudioCodec.BlockBytes,
            blockMs = AudioCodec.BlockSamples * 1000 / AudioCodec.SampleRate,
            note = "上行声音播放到服务端扬声器"
        };
        WriteHttpResponse(stream, 200, "OK", "application/json; charset=utf-8",
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts)));
    } }

    /// <summary>
    /// POST /api/talk?dev=N&amp;name=xxx —— 上行音频流（请求体是连续的 µ-law 字节，20ms/320 字节）。
    ///
    /// 为什么用「独立的 HTTP POST 流」而不是塞进视频那条 WebSocket：
    ///  * 和 <see cref="StreamAudio"/>（下行 GET 流）完全对称，一条流一个会话，断开=退订，好排查；
    ///  * 视频 WebSocket 已经在跑 5fps 大帧，上行音频塞进去会互相拖累（帧一大就把音频堵住）；
    ///  * 请求体就是裸 µ-law，没有自定义封装，服务端只要按 320 字节切包，客户端只要写字节。
    ///
    /// 返回：结束时回一段 JSON 统计（收了多少包 / 丢了多少包 / 为什么结束）。
    /// 拒绝：403 + JSON（服务端没开对讲、扬声器打不开）。
    /// </summary>
    private void StreamTalk(TcpClient tcp, Stream stream, HttpRequestInfo req)
    { using (Watching.Common.Trace.Enter("NetServer.StreamTalk")) {
        var talk = _host.Talk;

        int device = -1;
        var devText = req.QueryValue("dev");
        if (!string.IsNullOrEmpty(devText) && int.TryParse(devText, out var parsedDevice)) device = parsedDevice;

        // 客户端名字（设备名），没有就用 IP
        string name = req.QueryValue("name");
        if (string.IsNullOrWhiteSpace(name))
        {
            try
            {
                var remote = tcp?.Client?.RemoteEndPoint as IPEndPoint;
                if (remote != null) name = remote.Address.ToString();
            }
            catch { }
        }
        name = (name ?? "客户端").Trim();
        if (name.Length > 48) name = name.Substring(0, 48);
        if (device >= 0) name += "（麦克风 #" + device + "）";

        if (!talk.TryBeginSession(name, out var session, out var error))
        {
            var refuse = JsonSerializer.Serialize(new { ok = false, error }, JsonOpts);
            Log.Write("[对讲] 拒绝：" + name + " —— " + error);
            WriteHttpResponse(stream, 403, "Forbidden", "application/json; charset=utf-8",
                Encoding.UTF8.GetBytes(refuse));
            return;
        }

        long blocks = 0;
        string reason = "客户端断开";
        try
        {
            // 对讲是长连接：客户端突然掉线（拔网线/掉 WiFi）时，15 秒收不到任何字节就自己收摊
            try { tcp.ReceiveTimeout = 15000; } catch { }
            try { stream.ReadTimeout = 15000; } catch { }

            blocks = ReadTalkBody(stream, req, session);

            if (session.Cancelled) reason = "服务端停止了这次对讲";
            else if (blocks <= 0) reason = "没有收到音频";
            else reason = "客户端正常结束";
        }
        catch (Exception ex)
        {
            reason = "连接异常：" + ex.Message;
        }
        finally
        {
            try { talk.EndSession(session); } catch { }

            try
            {
                var summary = JsonSerializer.Serialize(new
                {
                    ok = true,
                    blocks,
                    seconds = Math.Round(session.Seconds, 1),
                    dropped = session.Dropped,
                    reason
                }, JsonOpts);
                WriteHttpResponse(stream, 200, "OK", "application/json; charset=utf-8",
                    Encoding.UTF8.GetBytes(summary));
            }
            catch { }
        }
    } }

    /// <summary>
    /// 读上行音频的请求体（支持 chunked 和 Content-Length 两种），按 320 字节切包丢给会话队列。
    /// 每个包 push 进有界队列就立刻返回，**不在网络线程上做解码/播放**。
    /// </summary>
    private static long ReadTalkBody(Stream stream, HttpRequestInfo req, TalkSession session)
    { using (Watching.Common.Trace.Enter("NetServer.ReadTalkBody")) {
        var reader = new TalkBodyReader(stream, req.BodyPrefix);

        bool chunked = req.Headers.TryGetValue("Transfer-Encoding", out var te) &&
                       te != null && te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;

        long contentLength = -1;
        if (!chunked && req.Headers.TryGetValue("Content-Length", out var cl) && cl != null)
        {
            long.TryParse(cl.Trim(), out contentLength);
            if (contentLength < 0) contentLength = -1;
        }

        var block = new byte[AudioCodec.BlockBytes];
        int filled = 0;
        long blocks = 0;
        var buf = new byte[4096];

        void Feed(byte[] src, int count)
        {
            for (int i = 0; i < count; i++)
            {
                block[filled++] = src[i];
                if (filled < block.Length) continue;

                filled = 0;
                session.Push(block);          // 队列里存的是这个数组，所以要换新的
                block = new byte[AudioCodec.BlockBytes];
                blocks++;
            }
        }

        if (chunked)
        {
            while (!session.Cancelled)
            {
                string line = reader.ReadLine(128);
                if (line == null) break;

                int semi = line.IndexOf(';');           // chunk 扩展（一般没有）
                if (semi >= 0) line = line.Substring(0, semi);

                if (!TryParseHex(line.Trim(), out int size)) break;
                if (size <= 0)
                {
                    reader.SkipTrailers();
                    break;
                }

                int remaining = size;
                while (remaining > 0 && !session.Cancelled)
                {
                    int n = reader.Read(buf, 0, Math.Min(remaining, buf.Length));
                    if (n <= 0) return blocks;
                    remaining -= n;
                    Feed(buf, n);
                }
                reader.ReadCrlf();
            }
        }
        else
        {
            long total = 0;
            while (!session.Cancelled && (contentLength < 0 || total < contentLength))
            {
                int want = buf.Length;
                if (contentLength >= 0) want = (int)Math.Min(want, contentLength - total);

                int n = reader.Read(buf, 0, want);
                if (n <= 0) break;

                total += n;
                Feed(buf, n);
            }
        }

        return blocks;
    } }

    private static bool TryParseHex(string text, out int value)
    { using (Watching.Common.Trace.Enter("NetServer.TryParseHex")) {
        value = 0;
        if (string.IsNullOrEmpty(text)) return false;

        int v = 0;
        for (int i = 0; i < text.Length && i < 8; i++)
        {
            char c = text[i];
            int digit;
            if (c >= '0' && c <= '9') digit = c - '0';
            else if (c >= 'a' && c <= 'f') digit = c - 'a' + 10;
            else if (c >= 'A' && c <= 'F') digit = c - 'A' + 10;
            else return false;
            v = (v << 4) | digit;
        }
        value = v;
        return true;
    } }

    /// <summary>
    /// 请求体的极简读取器：先吐「读头部时多读进来的前缀字节」，再读 socket。
    /// （HttpClient 之类会把请求头和第一块 body 一起发出来，少了这个前缀第一包音频就丢了。）
    /// </summary>
    private sealed class TalkBodyReader
    {
        private readonly Stream _stream;
        private readonly byte[] _prefix;
        private readonly byte[] _one = new byte[1];
        private int _prefixPos;

        public TalkBodyReader(Stream stream, byte[] prefix)
        {
            _stream = stream;
            _prefix = prefix;
        }

        public int ReadByte()
        { using (Watching.Common.Trace.Enter("NetServer.ReadByte")) {
            if (_prefix != null && _prefixPos < _prefix.Length) return _prefix[_prefixPos++];
            try
            {
                int n = _stream.Read(_one, 0, 1);
                return n <= 0 ? -1 : _one[0];
            }
            catch { return -1; }
        } }

        public int Read(byte[] buffer, int offset, int count)
        { using (Watching.Common.Trace.Enter("NetServer.Read")) {
            if (count <= 0) return 0;

            if (_prefix != null && _prefixPos < _prefix.Length)
            {
                int take = Math.Min(_prefix.Length - _prefixPos, count);
                Array.Copy(_prefix, _prefixPos, buffer, offset, take);
                _prefixPos += take;
                return take;
            }

            try { return _stream.Read(buffer, offset, count); }
            catch { return 0; }
        } }

        /// <summary>读一行（chunk 长度行 / 尾部头）；超长或断开返回 null。</summary>
        public string ReadLine(int max)
        { using (Watching.Common.Trace.Enter("NetServer.ReadLine")) {
            var sb = new StringBuilder();
            while (sb.Length <= max)
            {
                int b = ReadByte();
                if (b < 0) return null;
                if (b == '\n')
                {
                    if (sb.Length > 0 && sb[sb.Length - 1] == '\r') sb.Length--;
                    return sb.ToString();
                }
                sb.Append((char)b);
            }
            return null;
        } }

        /// <summary>吃掉块尾的 CRLF。</summary>
        public void ReadCrlf()
        { using (Watching.Common.Trace.Enter("NetServer.ReadCrlf")) {
            int b = ReadByte();
            if (b == '\r') ReadByte();
        } }

        /// <summary>0 长度块之后可能还有「Trailer: value」行，读到空行为止（最多 32 行）。</summary>
        public void SkipTrailers()
        { using (Watching.Common.Trace.Enter("NetServer.SkipTrailers")) {
            for (int i = 0; i < 32; i++)
            {
                string line = ReadLine(256);
                if (string.IsNullOrEmpty(line)) break;
            }
        } }
    }

    // ==================== 文件浏览 / 下载 / 预览（#26 #27 #28 #29 #33） ====================

    /// <summary>
    /// /api/files 系列的总入口。子路由：
    ///   "" / "list"  → 目录列表（path 为空 = 「此电脑」盘符列表）
    ///   "drives"     → 盘符列表（卷标/格式/容量/已用百分比）
    ///   "detail"     → 文件/文件夹详情（图片尺寸、音视频时长码率、文本编码、PE 版本、目录统计）
    ///   "download"   → 文件流（Content-Disposition + Content-Length + Range；?inline=1 给在线播）
    ///   "preview"    → 文本片段（text/plain 或 ?json=1）／图片直接给字节
    ///
    /// 两道门：① 访问密码（Authorized）② 文件访问授权（#33，首次在本机弹窗确认一次）。
    /// </summary>
    private void HandleFiles(TcpClient tcp, Stream stream, HttpRequestInfo req, string path)
    { using (Watching.Common.Trace.Enter("NetServer.HandleFiles")) {
        if (_host == null)
        {
            WriteJsonError(stream, 503, "unavailable", "服务端未初始化");
            return;
        }

        // 文件访问默认是只读的（GET / HEAD）；唯一例外是 /api/files/run 的 POST 启动程序
        bool isRun = path.EndsWith("/api/files/run", StringComparison.OrdinalIgnoreCase);
        if (!isRun && req.Method != "GET" && req.Method != "HEAD")
        {
            WriteJsonError(stream, 405, "method", "文件访问是只读的，只支持 GET / HEAD");
            return;
        }

        var files = _host.Files;

        // #33 文件访问授权：总开关 + 按设备（IP）首次弹窗确认
        string remoteIp = RemoteIpOf(tcp);
        string name = (req.QueryValue("name") ?? "").Trim();
        string clientInfo = string.IsNullOrEmpty(name) ? remoteIp : name + "（" + remoteIp + "）";

        string reason;
        if (!_host.EnsureFileAccess(remoteIp, clientInfo, out reason))
        {
            WriteJsonError(stream, 403, "forbidden", reason);
            return;
        }

        string rest = path.Length > "/api/files".Length ? path.Substring("/api/files".Length) : "";
        rest = rest.Trim('/').ToLowerInvariant();

        // #超详细访问日志：文件管理器的每一次访问（接口 + 路径 + 方法）
        try
        {
            Watching.Common.AccessLog.Detail("files", rest, remoteIp,
                "method=" + req.Method + " path=" + (req.QueryValue("path") ?? "") +
                " inline=" + (req.QueryValue("inline") ?? "") + " max=" + (req.QueryValue("max") ?? ""));
        }
        catch { }

        switch (rest)
        {
            case "":
            case "list":
                ServeFileListing(stream, req, files);
                return;

            case "drives":
                ServeDriveList(stream, files);
                return;

            case "detail":
                ServeFileDetail(stream, req, files);
                return;

            case "download":
                ServeFileBytes(stream, req, files, req.QueryValue("path"), IsTrue(req.QueryValue("inline")));
                return;

            case "preview":
                ServeFilePreview(stream, req, files);
                return;

            case "run":
                ServeFileRun(stream, req);
                return;

            default:
                WriteJsonError(stream, 404, "notfound", "没有这个文件接口：/api/files/" + rest);
                return;
        }
    } }

    /// <summary>
    /// POST /api/files/run?path=…&amp;confirm=1 —— 在服务端启动一个程序（#新功能）。
    /// 两道门：访问密码（调用点统一 Authorized）+ 文件访问授权（HandleFiles 里已 EnsureFileAccess）。
    /// 还要求 confirm=1：客户端必须弹出「运行并永久信任」确认框后才带这个参数，
    /// 避免一个 GET 就把别人机器上的程序跑起来。
    /// 路径走 FileService.TryNormalizePath 的守卫（拒绝 ..、设备名、UNC、重解析点）。
    /// </summary>
    private void ServeFileRun(Stream stream, HttpRequestInfo req)
    { using (Watching.Common.Trace.Enter("NetServer.ServeFileRun")) {
        if (!string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
        {
            WriteJsonError(stream, 405, "method", "启动程序必须用 POST");
            return;
        }
        if (!IsTrue(req.QueryValue("confirm")))
        {
            WriteJsonError(stream, 400, "confirm", "启动程序是危险操作：必须带 confirm=1");
            return;
        }

        string path = req.QueryValue("path");
        string code, error, full;
        if (!Watching.Server.FileService.TryNormalizePath(path, out full, out code, out error))
        {
            WriteJsonError(stream, 400, code ?? "badpath", error ?? "路径不合法");
            return;
        }
        if (!File.Exists(full))
        {
            WriteJsonError(stream, 404, "notfound", "文件不存在：" + full);
            return;
        }

        string ext = Path.GetExtension(full).ToLowerInvariant();
        if (ext != ".exe" && ext != ".bat" && ext != ".cmd" && ext != ".lnk" &&
            ext != ".msi" && ext != ".com" && ext != ".scr" && ext != ".vbs" && ext != ".ps1")
        {
            WriteJsonError(stream, 400, "notprogram", "不是可启动的程序文件：" + ext);
            return;
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(full)
            {
                UseShellExecute = true,             // 交给 Shell，支持 .lnk / .msi / 关联程序
                WorkingDirectory = Path.GetDirectoryName(full) ?? ""
            };
            System.Diagnostics.Process.Start(psi);
            Log.Write("[文件] 客户端启动程序：" + full);
            WriteHttpResponse(stream, 200, "OK", "application/json; charset=utf-8",
                Encoding.UTF8.GetBytes("{\"ok\":true,\"path\":" +
                    System.Text.Json.JsonSerializer.Serialize(full) + "}"), noCache: true);
        }
        catch (Exception ex)
        {
            Log.Error("[文件] 启动程序失败：" + full, ex);
            WriteJsonError(stream, 500, "launch", "启动失败：" + ex.Message);
        }
    } }

    // ==================== 任务管理器 / 窗口管理器（#16） ====================
    //
    // 端点（全部要访问密码；另加一层「远程管理授权」= 总开关 + 按设备首次弹窗确认）：
    //   GET  /api/tasks?sort=cpu|mem|name|pid|started   进程列表
    //   POST /api/tasks/kill?pid=&confirm=1             结束进程（**必须 confirm=1**，否则默认拒绝）
    //   POST /api/tasks/activate?pid=                   把该进程主窗口切到前台
    //   POST /api/tasks/minimize?pid=                   最小化该进程主窗口
    //   GET  /api/windows[?all=1&title=&proc=]          顶层窗口列表
    //   POST /api/windows/topmost?hwnd=&on=1            置顶 / 取消置顶
    //   POST /api/windows/move?hwnd=&x=&y=&w=&h=        移动 / 缩放（x/y 不给=不动位置，w/h 不给=不改大小）
    //   POST /api/windows/show?hwnd=&show=1             显示 / 隐藏
    //   POST /api/windows/close?hwnd=&confirm=1         关闭窗口（**必须 confirm=1**）
    //   POST /api/windows/activate?hwnd=                切换到该窗口
    //
    // 返回值都是同一套 POCO（Common/TaskWindowProtocol.cs）：
    //   TaskListResponse / WindowListResponse / RemoteOpResult。
    // 句柄参数既接受十进制，也接受 "0x1A2B" 十六进制（JS 端用 WindowInfo.handle 直接回传即可）。

    /// <summary>/api/tasks 系列的总入口。</summary>
    private void HandleTasks(TcpClient tcp, Stream stream, HttpRequestInfo req, string path)
    { using (Watching.Common.Trace.Enter("NetServer.HandleTasks")) {
        try
        {
            Watching.Common.AccessLog.Detail("tasks", path, RemoteIpOf(tcp),
                "method=" + req.Method + " sort=" + (req.QueryValue("sort") ?? "") +
                " pid=" + (req.QueryValue("pid") ?? "") + " confirm=" + (req.QueryValue("confirm") ?? ""));
        }
        catch { }
        if (_host == null)
        {
            WriteJsonError(stream, 503, "unavailable", "服务端未初始化");
            return;
        }

        // #16 任务管理授权：总开关 + 按设备（IP）首次弹窗确认
        string remoteIp = RemoteIpOf(tcp);
        string clientInfo = ClientInfoOf(req, remoteIp);

        string reason;
        if (!_host.EnsureTaskAccess(remoteIp, clientInfo, out reason))
        {
            WriteJsonError(stream, 403, "forbidden", reason);
            return;
        }

        string rest = (path.Length > "/api/tasks".Length ? path.Substring("/api/tasks".Length) : "")
            .Trim('/').ToLowerInvariant();

        switch (rest)
        {
            case "":
            case "list":
                if (!RequireGet(stream, req)) return;
                ServeTaskList(stream, req);
                return;

            case "kill":
                if (!RequirePost(stream, req)) return;
                // 危险操作：**默认拒绝**没有 confirm=1 的请求（客户端确认后自己带上）
                if (!IsTrue(req.QueryValue("confirm")))
                {
                    WriteJsonError(stream, 400, "confirm",
                        "结束进程是危险操作：必须带 confirm=1（客户端要先让用户确认一次）");
                    return;
                }
                if (!TryQueryPid(stream, req)) return;
                WriteOp(stream, _host.Tasks.Kill(IntQuery(req, "pid")));
                return;

            case "activate":
                if (!RequirePost(stream, req)) return;
                if (!TryQueryPid(stream, req)) return;
                WriteOp(stream, _host.Tasks.Activate(IntQuery(req, "pid")));
                return;

            case "minimize":
                if (!RequirePost(stream, req)) return;
                if (!TryQueryPid(stream, req)) return;
                WriteOp(stream, _host.Tasks.Minimize(IntQuery(req, "pid")));
                return;

            default:
                WriteJsonError(stream, 404, "notfound", "没有这个任务接口：/api/tasks/" + rest);
                return;
        }
    } }

    /// <summary>/api/windows 系列的总入口。</summary>
    private void HandleWindows(TcpClient tcp, Stream stream, HttpRequestInfo req, string path)
    { using (Watching.Common.Trace.Enter("NetServer.HandleWindows")) {
        try
        {
            Watching.Common.AccessLog.Detail("windows", path, RemoteIpOf(tcp),
                "method=" + req.Method + " hwnd=" + (req.QueryValue("hwnd") ?? "") +
                " all=" + (req.QueryValue("all") ?? "") + " on=" + (req.QueryValue("on") ?? "") +
                " x=" + (req.QueryValue("x") ?? "") + " y=" + (req.QueryValue("y") ?? "") +
                " w=" + (req.QueryValue("w") ?? "") + " h=" + (req.QueryValue("h") ?? "") +
                " confirm=" + (req.QueryValue("confirm") ?? ""));
        }
        catch { }
        if (_host == null)
        {
            WriteJsonError(stream, 503, "unavailable", "服务端未初始化");
            return;
        }

        // #16 窗口管理授权：总开关 + 按设备（IP）首次弹窗确认
        string remoteIp = RemoteIpOf(tcp);
        string clientInfo = ClientInfoOf(req, remoteIp);

        string reason;
        if (!_host.EnsureWindowAccess(remoteIp, clientInfo, out reason))
        {
            WriteJsonError(stream, 403, "forbidden", reason);
            return;
        }

        string rest = (path.Length > "/api/windows".Length ? path.Substring("/api/windows".Length) : "")
            .Trim('/').ToLowerInvariant();

        switch (rest)
        {
            case "":
            case "list":
                if (!RequireGet(stream, req)) return;
                ServeWindowList(stream, req);
                return;

            case "topmost":
                if (!RequirePost(stream, req)) return;
                {
                    long hwnd;
                    if (!TryQueryHwnd(stream, req, out hwnd)) return;
                    WriteOp(stream, _host.Windows.SetTopmost(hwnd, IsTrue(req.QueryValue("on"))));
                }
                return;

            case "move":
                if (!RequirePost(stream, req)) return;
                {
                    long hwnd;
                    if (!TryQueryHwnd(stream, req, out hwnd)) return;
                    WriteOp(stream, _host.Windows.Move(hwnd,
                        NullableIntQuery(req, "x"), NullableIntQuery(req, "y"),
                        NullableIntQuery(req, "w"), NullableIntQuery(req, "h")));
                }
                return;

            case "show":
                if (!RequirePost(stream, req)) return;
                {
                    long hwnd;
                    if (!TryQueryHwnd(stream, req, out hwnd)) return;
                    WriteOp(stream, _host.Windows.Show(hwnd, IsTrue(req.QueryValue("show"))));
                }
                return;

            case "close":
                if (!RequirePost(stream, req)) return;
                // 危险操作：默认拒绝没有 confirm=1 的请求
                if (!IsTrue(req.QueryValue("confirm")))
                {
                    WriteJsonError(stream, 400, "confirm",
                        "关闭窗口是危险操作：必须带 confirm=1（客户端要先让用户确认一次）");
                    return;
                }
                {
                    long hwnd;
                    if (!TryQueryHwnd(stream, req, out hwnd)) return;
                    WriteOp(stream, _host.Windows.Close(hwnd));
                }
                return;

            case "activate":
                if (!RequirePost(stream, req)) return;
                {
                    long hwnd;
                    if (!TryQueryHwnd(stream, req, out hwnd)) return;
                    WriteOp(stream, _host.Windows.Activate(hwnd));
                }
                return;

            default:
                WriteJsonError(stream, 404, "notfound", "没有这个窗口接口：/api/windows/" + rest);
                return;
        }
    } }

    /// <summary>GET /api/tasks?sort=cpu —— 进程列表（JSON）。</summary>
    private void ServeTaskList(Stream stream, HttpRequestInfo req)
    { using (Watching.Common.Trace.Enter("NetServer.ServeTaskList")) {
        try
        {
            var list = _host.Tasks.List(req.QueryValue("sort"));
            WriteJson(stream, list.ok ? 200 : 500, JsonSerializer.Serialize(list, JsonOpts));
        }
        catch (Exception ex)
        {
            Log.Error("[任务] 枚举进程失败", ex);
            WriteJsonError(stream, 500, "error", ex.Message);
        }
    } }

    /// <summary>GET /api/windows —— 顶层窗口列表（JSON）。</summary>
    private void ServeWindowList(Stream stream, HttpRequestInfo req)
    { using (Watching.Common.Trace.Enter("NetServer.ServeWindowList")) {
        try
        {
            var list = _host.Windows.List(
                IsTrue(req.QueryValue("all")),
                req.QueryValue("title"),
                req.QueryValue("proc") ?? req.QueryValue("process"));
            WriteJson(stream, list.ok ? 200 : 500, JsonSerializer.Serialize(list, JsonOpts));
        }
        catch (Exception ex)
        {
            Log.Error("[窗口] 枚举窗口失败", ex);
            WriteJsonError(stream, 500, "error", ex.Message);
        }
    } }

    /// <summary>客户端名字（?name=）+ IP，弹窗确认时显示给人看。</summary>
    private static string ClientInfoOf(HttpRequestInfo req, string remoteIp)
    { using (Watching.Common.Trace.Enter("NetServer.ClientInfoOf")) {
        string name = (req.QueryValue("name") ?? "").Trim();
        if (name.Length > 40) name = name.Substring(0, 40);
        return string.IsNullOrEmpty(name) ? remoteIp : name + "（" + remoteIp + "）";
    } }

    /// <summary>只读接口（列表）不接受 POST。</summary>
    private static bool RequireGet(Stream stream, HttpRequestInfo req)
    { using (Watching.Common.Trace.Enter("NetServer.RequireGet")) {
        if (req.Method == "GET" || req.Method == "HEAD") return true;
        WriteJsonError(stream, 405, "method", "这个接口只接受 GET（" + req.Method + " 不允许）");
        return false;
    } }

    /// <summary>有副作用的接口只接受 POST（防止浏览器地址栏/爬虫顺手触发）。</summary>
    private static bool RequirePost(Stream stream, HttpRequestInfo req)
    { using (Watching.Common.Trace.Enter("NetServer.RequirePost")) {
        if (req.Method == "POST") return true;
        WriteJsonError(stream, 405, "method", "这个接口只接受 POST（" + req.Method + " 不允许）");
        return false;
    } }

    private static int IntQuery(HttpRequestInfo req, string key)
    { using (Watching.Common.Trace.Enter("NetServer.IntQuery")) {
        int value;
        var text = req.QueryValue(key);
        return !string.IsNullOrEmpty(text) && int.TryParse(text, out value) ? value : 0;
    } }

    private static int? NullableIntQuery(HttpRequestInfo req, string key)
    { using (Watching.Common.Trace.Enter("NetServer.NullableIntQuery")) {
        int value;
        var text = req.QueryValue(key);
        if (string.IsNullOrWhiteSpace(text)) return null;
        return int.TryParse(text, out value) ? value : (int?)null;
    } }

    /// <summary>pid 参数校验（缺失 / 不是数字直接回 400，不再往下走）。</summary>
    private static bool TryQueryPid(Stream stream, HttpRequestInfo req)
    { using (Watching.Common.Trace.Enter("NetServer.TryQueryPid")) {
        int pid;
        var text = req.QueryValue("pid");
        if (int.TryParse(text, out pid) && pid > 0) return true;
        WriteJsonError(stream, 400, "badpid", "pid 参数不合法（要一个正整数，例如 pid=1234）");
        return false;
    } }

    /// <summary>hwnd 参数校验（十进制或 0x 十六进制都行）。</summary>
    private static bool TryQueryHwnd(Stream stream, HttpRequestInfo req, out long hwnd)
    { using (Watching.Common.Trace.Enter("NetServer.TryQueryHwnd")) {
        if (RemoteToolsFormat.TryParseHandle(req.QueryValue("hwnd"), out hwnd) && hwnd != 0) return true;
        WriteJsonError(stream, 400, "badhwnd",
            "hwnd 参数不合法（要一个窗口句柄，十进制或 0x 十六进制，例如 hwnd=0x1A2B）");
        return false;
    } }

    /// <summary>把一次操作的结果写成 JSON（状态码按 code 映射，客户端读 body 就能拿到原因）。</summary>
    private static void WriteOp(Stream stream, RemoteOpResult result)
    { using (Watching.Common.Trace.Enter("NetServer.WriteOp")) {
        if (result == null) result = RemoteOpResult.Fail("error", "服务端没有返回结果");
        WriteJson(stream, result.ok ? 200 : StatusForOp(result.code), JsonSerializer.Serialize(result, JsonOpts));
    } }

    /// <summary>操作失败原因 → HTTP 状态码。</summary>
    private static int StatusForOp(string code)
    { using (Watching.Common.Trace.Enter("NetServer.StatusForOp")) {
        switch ((code ?? "").ToLowerInvariant())
        {
            case "badpid":
            case "badhwnd":
            case "confirm":
            case "method":
                return 400;
            case "denied":
            case "forbidden":
            case "protected":
            case "self":
            case "idle":
            case "nowindow":
                return 403;
            case "nosuchpid":
            case "nohwnd":
                return 404;
            default:
                return 500;
        }
    } }

    /// <summary>GET /api/files?path=… —— 目录列表（含父目录 / 是否还能往上 / 是否截断）。</summary>
    private static void ServeFileListing(Stream stream, HttpRequestInfo req, FileService files)
    { using (Watching.Common.Trace.Enter("NetServer.ServeFileListing")) {
        try
        {
            var listing = files.ListDirectoryCached(req.QueryValue("path"));
            WriteJson(stream, StatusFor(listing.ok, listing.code), JsonSerializer.Serialize(listing, JsonOpts));
        }
        catch (Exception ex)
        {
            Log.Error("[文件] 列目录失败", ex);
            WriteJsonError(stream, 500, "error", ex.Message);
        }
    } }

    /// <summary>GET /api/files/drives —— 盘符列表。</summary>
    private static void ServeDriveList(Stream stream, FileService files)
    { using (Watching.Common.Trace.Enter("NetServer.ServeDriveList")) {
        try
        {
            var drives = files.ListDrives();
            var payload = new
            {
                ok = true,
                count = drives.Count,
                drives
            };
            WriteHttpResponse(stream, 200, "OK", "application/json; charset=utf-8",
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts)), noCache: true);
        }
        catch (Exception ex)
        {
            Log.Error("[文件] 枚举盘符失败", ex);
            WriteJsonError(stream, 500, "error", ex.Message);
        }
    } }

    /// <summary>GET /api/files/detail?path=… —— 文件/文件夹详情（#28）。</summary>
    private static void ServeFileDetail(Stream stream, HttpRequestInfo req, FileService files)
    { using (Watching.Common.Trace.Enter("NetServer.ServeFileDetail")) {
        try
        {
            var detail = files.DescribeCached(req.QueryValue("path"));
            WriteJson(stream, StatusFor(detail.ok, detail.code), JsonSerializer.Serialize(detail, JsonOpts));
        }
        catch (Exception ex)
        {
            Log.Error("[文件] 读取详情失败", ex);
            WriteJsonError(stream, 500, "error", ex.Message);
        }
    } }

    /// <summary>
    /// GET /api/files/preview?path=…&amp;max=512 —— 文本片段预览（#29）。
    /// 默认返回 text/plain（浏览器直接能看），?json=1 返回带编码/截断信息的 JSON。
    /// 图片直接回原始字节（inline），网页端 &lt;img src&gt; 就能显示。
    /// </summary>
    private static void ServeFilePreview(Stream stream, HttpRequestInfo req, FileService files)
    { using (Watching.Common.Trace.Enter("NetServer.ServeFilePreview")) {
        string path = req.QueryValue("path");

        try
        {
            string full, code, error;
            bool isDir;
            if (!files.TryResolve(path, out full, out code, out error, out isDir))
            {
                WriteJsonError(stream, StatusFor(false, code), code ?? "error", error);
                return;
            }
            if (isDir)
            {
                WriteJsonError(stream, 400, "isdir", "这是一个目录，不能预览");
                return;
            }

            string kind = files.PreviewKind(full);

            if (kind == "image")
            {
                ServeFileBytes(stream, req, files, path, true);
                return;
            }

            if (kind != "text")
            {
                WriteJsonError(stream, 415, "unsupported",
                    "这类文件（" + kind + "）不能当文本预览；音视频用 /api/files/download?inline=1 在线播，其它只能下载");
                return;
            }

            int max = 512;
            var maxText = req.QueryValue("max");
            if (!string.IsNullOrEmpty(maxText) && int.TryParse(maxText, out var parsed)) max = parsed;

            var preview = files.ReadTextPreview(full, max);
            if (!preview.ok)
            {
                WriteJsonError(stream, StatusFor(false, preview.code), preview.code ?? "error", preview.error);
                return;
            }

            if (IsTrue(req.QueryValue("json")))
            {
                WriteJson(stream, 200, JsonSerializer.Serialize(preview, JsonOpts));
                return;
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            headers["X-Preview-Encoding"] = preview.encoding ?? "unknown";
            headers["X-Preview-Chars"] = preview.chars.ToString();
            headers["X-Preview-Truncated"] = preview.truncated ? "1" : "0";
            headers["X-Preview-Size"] = preview.size.ToString();

            var body = Encoding.UTF8.GetBytes(preview.text ?? "");
            WriteHttpResponse(stream, 200, "OK", "text/plain; charset=utf-8", body,
                headOnly: req.Method == "HEAD", noCache: true, extraHeaders: headers);
        }
        catch (Exception ex)
        {
            Log.Error("[文件] 预览失败：" + path, ex);
            WriteJsonError(stream, 500, "error", ex.Message);
        }
    } }

    /// <summary>
    /// GET /api/files/download?path=…[&amp;inline=1] —— 文件流（#27）。
    /// 带 <c>Content-Length</c>、<c>Content-Disposition: attachment; filename*=UTF-8''…</c>、
    /// <c>Accept-Ranges: bytes</c>，支持单段 Range（206），大文件按 64KB 分块发，不整个读进内存。
    /// </summary>
    private static void ServeFileBytes(Stream stream, HttpRequestInfo req, FileService files, string path, bool inline)
    { using (Watching.Common.Trace.Enter("NetServer.ServeFileBytes")) {
        try
        {
            string full, code, error;
            bool isDir;
            if (!files.TryResolve(path, out full, out code, out error, out isDir))
            {
                WriteJsonError(stream, StatusFor(false, code), code ?? "error", error);
                return;
            }
            if (isDir)
            {
                WriteJsonError(stream, 400, "isdir", "这是一个目录，不能下载");
                return;
            }

            using (var fs = files.OpenRead(full, out code, out error))
            {
                if (fs == null)
                {
                    WriteJsonError(stream, StatusFor(false, code), code ?? "error", error);
                    return;
                }

                long total;
                try { total = fs.Length; } catch { total = 0; }

                long start = 0;
                long end = total > 0 ? total - 1 : 0;
                int status = 200;
                string statusReason = "OK";
                bool partial = false;

                string rangeHeader;
                if (req.Headers.TryGetValue("Range", out rangeHeader) && !string.IsNullOrWhiteSpace(rangeHeader))
                {
                    if (!TryParseRange(rangeHeader, total, ref start, ref end))
                    {
                        var reject = "HTTP/1.1 416 Range Not Satisfiable\r\n" +
                                     "Content-Range: bytes */" + total.ToString() + "\r\n" +
                                     "Accept-Ranges: bytes\r\n" +
                                     "Content-Length: 0\r\n" +
                                     "Access-Control-Allow-Origin: *\r\n" +
                                     "Connection: close\r\n\r\n";
                        var rejectBytes = Encoding.ASCII.GetBytes(reject);
                        stream.Write(rejectBytes, 0, rejectBytes.Length);
                        return;
                    }
                    status = 206;
                    statusReason = "Partial Content";
                    partial = true;
                }

                long length = end - start + 1;
                if (length < 0) length = 0;

                string fileName = Path.GetFileName(full);
                if (string.IsNullOrEmpty(fileName)) fileName = "download";

                var header = new StringBuilder();
                header.Append("HTTP/1.1 ").Append(status).Append(' ').Append(statusReason).Append("\r\n");
                header.Append("Content-Type: ").Append(FileService.MimeForFile(full)).Append("\r\n");
                header.Append("Content-Length: ").Append(length).Append("\r\n");
                header.Append("Accept-Ranges: bytes\r\n");
                if (partial)
                {
                    header.Append("Content-Range: bytes ").Append(start).Append('-').Append(end)
                        .Append('/').Append(total).Append("\r\n");
                }
                header.Append("Content-Disposition: ").Append(ContentDisposition(fileName, !inline)).Append("\r\n");
                header.Append("Cache-Control: no-store\r\n");
                header.Append("Access-Control-Allow-Origin: *\r\n");
                header.Append("Connection: close\r\n");
                header.Append("\r\n");

                var headerBytes = Encoding.ASCII.GetBytes(header.ToString());
                stream.Write(headerBytes, 0, headerBytes.Length);

                if (req.Method == "HEAD" || length <= 0) return;

                try { fs.Seek(start, SeekOrigin.Begin); } catch { }

                var buffer = new byte[64 * 1024];
                long remaining = length;
                while (remaining > 0)
                {
                    int want = (int)Math.Min(buffer.Length, remaining);
                    int read = fs.Read(buffer, 0, want);
                    if (read <= 0) break;
                    stream.Write(buffer, 0, read);
                    remaining -= read;
                }
            }
        }
        catch (IOException)
        {
            // 客户端中途断开（换台/暂停下载）—— 正常路径，不记日志
        }
        catch (System.Net.Sockets.SocketException)
        {
        }
        catch (Exception ex)
        {
            Log.Error("[文件] 下载失败：" + path, ex);
        }
    } }

    /// <summary>解析 <c>Range: bytes=a-b</c> / <c>a-</c> / <c>-n</c>（只支持单段）。</summary>
    private static bool TryParseRange(string header, long total, ref long start, ref long end)
    { using (Watching.Common.Trace.Enter("NetServer.TryParseRange")) {
        try
        {
            if (total <= 0) return false;

            string value = (header ?? "").Trim();
            if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
            value = value.Substring("bytes=".Length).Trim();

            int comma = value.IndexOf(',');
            if (comma >= 0) value = value.Substring(0, comma).Trim();

            int dash = value.IndexOf('-');
            if (dash < 0) return false;

            string left = value.Substring(0, dash).Trim();
            string right = value.Substring(dash + 1).Trim();

            if (left.Length == 0)
            {
                long suffix;
                if (!long.TryParse(right, out suffix) || suffix <= 0) return false;
                if (suffix > total) suffix = total;
                start = total - suffix;
                end = total - 1;
            }
            else
            {
                long from;
                if (!long.TryParse(left, out from) || from < 0 || from >= total) return false;

                long to;
                if (right.Length == 0)
                {
                    to = total - 1;
                }
                else
                {
                    if (!long.TryParse(right, out to) || to < from) return false;
                    if (to >= total) to = total - 1;
                }

                start = from;
                end = to;
            }

            return start <= end;
        }
        catch { return false; }
    } }

    /// <summary>按 RFC 6266/5987 生成 Content-Disposition：ASCII 兜底名 + UTF-8''百分号编码的真名。</summary>
    private static string ContentDisposition(string fileName, bool attachment)
    { using (Watching.Common.Trace.Enter("NetServer.ContentDisposition")) {
        string type = attachment ? "attachment" : "inline";
        return type + "; filename=\"" + AsciiFallback(fileName) + "\"; filename*=UTF-8''" + PercentEncode(fileName);
    } }

    private static string AsciiFallback(string fileName)
    { using (Watching.Common.Trace.Enter("NetServer.AsciiFallback")) {
        if (string.IsNullOrEmpty(fileName)) return "download";

        var sb = new StringBuilder(fileName.Length);
        foreach (var c in fileName)
        {
            if (c == '"' || c == '\\' || c < 0x20 || c > 0x7E) sb.Append('_');
            else sb.Append(c);
        }
        return sb.Length == 0 ? "download" : sb.ToString();
    } }

    private static string PercentEncode(string text)
    { using (Watching.Common.Trace.Enter("NetServer.PercentEncode")) {
        if (string.IsNullOrEmpty(text)) return "";

        var bytes = Encoding.UTF8.GetBytes(text);
        var sb = new StringBuilder(bytes.Length * 3);

        foreach (var b in bytes)
        {
            char c = (char)b;
            bool safe = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                        c == '-' || c == '.' || c == '_' || c == '~';
            if (safe) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    } }

    /// <summary>把 FileService 的 code 映射成 HTTP 状态码。</summary>
    private static int StatusFor(bool ok, string code)
    { using (Watching.Common.Trace.Enter("NetServer.StatusFor")) {
        if (ok) return 200;

        switch ((code ?? "").ToLowerInvariant())
        {
            case "badpath":
            case "notdir":
            case "isdir":
            case "method":
                return 400;
            case "link":
            case "denied":
            case "forbidden":
                return 403;
            case "notfound":
                return 404;
            case "unsupported":
                return 415;
            case "unavailable":
                return 503;
            default:
                return 500;
        }
    } }

    private static string ReasonFor(int status)
    { using (Watching.Common.Trace.Enter("NetServer.ReasonFor")) {
        switch (status)
        {
            case 200: return "OK";
            case 206: return "Partial Content";
            case 400: return "Bad Request";
            case 403: return "Forbidden";
            case 404: return "Not Found";
            case 405: return "Method Not Allowed";
            case 415: return "Unsupported Media Type";
            case 416: return "Range Not Satisfiable";
            case 503: return "Service Unavailable";
            default: return "Internal Server Error";
        }
    } }

    private static void WriteJson(Stream stream, int status, string json)
    { using (Watching.Common.Trace.Enter("NetServer.WriteJson")) {
        WriteHttpResponse(stream, status, ReasonFor(status), "application/json; charset=utf-8",
            Encoding.UTF8.GetBytes(string.IsNullOrEmpty(json) ? "{}" : json), noCache: true);
    } }

    private static void WriteJsonError(Stream stream, int status, string code, string message)
    { using (Watching.Common.Trace.Enter("NetServer.WriteJsonError")) {
        var payload = new { ok = false, code = code ?? "error", error = message ?? "" };
        WriteJson(stream, status, JsonSerializer.Serialize(payload, JsonOpts));
    } }

    private static string RemoteIpOf(TcpClient tcp)
    { using (Watching.Common.Trace.Enter("NetServer.RemoteIpOf")) {
        try
        {
            var remote = tcp?.Client?.RemoteEndPoint as IPEndPoint;
            return remote != null ? remote.Address.ToString() : "?";
        }
        catch { return "?"; }
    } }

    private static bool IsTrue(string value)
    { using (Watching.Common.Trace.Enter("NetServer.IsTrue")) {
        if (string.IsNullOrWhiteSpace(value)) return false;
        value = value.Trim();

        return value == "1" ||
               string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("NetServer.Dispose")) {
        _running = false;
        try { _listener?.Stop(); } catch { }
        try { _httpsListener?.Stop(); } catch { }
    } }
}

// TracePatch:done
