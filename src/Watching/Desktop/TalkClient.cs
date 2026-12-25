using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Watching.Common;
using Watching.Server;

namespace Watching.Desktop;

/// <summary>服务端 /api/talk 的返回（GET 状态）。</summary>
public sealed class TalkInfoResponse
{
    public bool enabled { get; set; }
    public string mode { get; set; }
    public int talkers { get; set; }
    public string output { get; set; }
    public int sampleRate { get; set; }
    public int blockBytes { get; set; }
    public int blockMs { get; set; }
    public string note { get; set; }
}

/// <summary>上行状态（给界面显示）。</summary>
public sealed class TalkStats
{
    /// <summary>已经发出去的包数（20ms 一包）。</summary>
    public long Sent { get; set; }

    /// <summary>本机因为发不出去丢掉的包数。</summary>
    public long Dropped { get; set; }

    /// <summary>已上传的音频时长（秒）。</summary>
    public double Seconds => Sent * (double)AudioCodec.BlockSamples / AudioCodec.SampleRate;
}

/// <summary>
/// 对讲上行（#19）：本机麦克风 → 服务端。格式和下行完全一致：16 kHz 单声道 µ-law，20ms/320 字节。
///
/// 传输用 **独立的 HTTP POST 流**（`POST /api/talk?dev=N`，请求体是裸 µ-law，chunked 上传），
/// 和「听服务端麦克风」的 `GET /api/audio` 正好对称，理由见 NetServer.StreamTalk 的注释。
///
/// 采集直接复用服务端那套 <see cref="MicCapture"/>（winmm waveIn，自动重采样到 16k、编码成 µ-law），
/// 所以这里只负责「把包搬上网络」，不再碰任何音频格式细节。
///
/// 背压：上传队列只留 0.5 秒（25 包），满了丢最旧的 —— 网络卡住时宁可少半句话，
/// 也不要越积越久（对讲最忌讳延迟越说越大）。绝不阻塞采集线程。
/// </summary>
public sealed class TalkClient : IDisposable
{
    private const string Tag = "对讲";

    /// <summary>上传队列上限：25 包 = 0.5 秒。</summary>
    private const int MaxQueuedBlocks = 25;

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly object _gate = new();
    private readonly Queue<byte[]> _queue = new();

    private MicCapture _mic;
    private TcpClient _tcp;
    private Thread _pump;
    private CancellationTokenSource _cts;
    private volatile bool _running;

    private long _sent;
    private long _dropped;

    /// <summary>状态文字（给界面显示）。</summary>
    public event Action<string> StatusChanged;

    /// <summary>发送统计（界面显示「已传 x 秒 / 丢包 y」）。</summary>
    public event Action<TalkStats> StatsChanged;

    public bool IsRunning => _running;

    /// <summary>已经发出去的包数 / 丢掉的包数。</summary>
    public long SentBlocks => Interlocked.Read(ref _sent);
    public long DroppedBlocks => Interlocked.Read(ref _dropped);

    // ==================== 服务端状态 ====================

    private static HttpClient CreateHttp(string host, int port, string password, TimeSpan timeout)
    { using (Watching.Common.Trace.Enter("TalkClient.CreateHttp")) {
        var http = new HttpClient
        {
            BaseAddress = new Uri($"http://{host}:{port}/"),
            Timeout = timeout
        };
        if (!string.IsNullOrEmpty(password))
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + password)));
        }
        return http;
    } }

    /// <summary>先问服务端「允许对讲吗」：没开就别白开麦克风（隐私优先）。</summary>
    public static async Task<TalkInfoResponse> GetServerInfoAsync(string host, int port, string password,
        CancellationToken ct = default)
    { using (Watching.Common.Trace.Enter("TalkClient.GetServerInfoAsync")) {
        using var http = CreateHttp(host, port, password, TimeSpan.FromSeconds(15));
        using var response = await http.GetAsync("api/talk", ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("服务端返回 HTTP " + (int)response.StatusCode);
        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return JsonSerializer.Deserialize<TalkInfoResponse>(json, JsonOpts) ?? new TalkInfoResponse();
    } }

    // ==================== 启停 ====================

    /// <summary>
    /// 开始对讲：<paramref name="deviceIndex"/> = 本机录音设备（-1 = 系统默认）。
    /// 采集打不开就直接返回 false（不连服务端，免得服务端以为有人在说）。
    /// </summary>
    public bool Start(string host, int port, string password, int deviceIndex, string displayName)
    { using (Watching.Common.Trace.Enter("TalkClient.Start")) {
        Stop();

        if (string.IsNullOrWhiteSpace(host))
        {
            StatusChanged?.Invoke("请先连接到服务端");
            return false;
        }

        _cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _sent, 0);
        Interlocked.Exchange(ref _dropped, 0);
        _running = true;

        // 1) 先开采集
        var mic = new MicCapture();
        mic.Data += OnMicData;
        _mic = mic;

        if (!mic.Start(deviceIndex))
        {
            _mic = null;
            _running = false;
            try { mic.Data -= OnMicData; } catch { }
            try { mic.Dispose(); } catch { }
            StatusChanged?.Invoke("打不开本机麦克风（可能被别的程序占用）");
            return false;
        }

        Log.Write($"[{Tag}] 开始上行：{host}:{port}，本机麦克风 #{deviceIndex}（设备打不开就会在这里中止，不会偷录）");
        StatusChanged?.Invoke("正在连接服务端…");

        // 2) 上传线程
        var token = _cts.Token;
        string name = string.IsNullOrWhiteSpace(displayName) ? Environment.MachineName : displayName.Trim();
        _pump = new Thread(() => PumpLoop(host, port, password, name, deviceIndex, token))
        {
            IsBackground = true,
            Name = "watching-talk-up",
            Priority = ThreadPriority.AboveNormal
        };
        _pump.Start();
        return true;
    } }

    public void Stop()
    { using (Watching.Common.Trace.Enter("TalkClient.Stop")) {
        bool wasRunning = _running;
        _running = false;

        // 1) 先停采集 —— 隐私第一，任何时候都不许后台偷录
        StopCapture();

        // 2) 让上传线程收摊（正常路径会补一个 0 长度块，让服务端把请求体正常结束）
        try { _cts?.Cancel(); } catch { }
        lock (_gate) Monitor.PulseAll(_gate);
        try { _pump?.Join(1500); } catch { }
        _pump = null;

        // 3) 兜底掐连接（上传线程卡在 Write / Connect 上时靠它解锁）
        try { _tcp?.Close(); } catch { }
        _tcp = null;

        try { _cts?.Dispose(); } catch { }
        _cts = null;

        lock (_gate) _queue.Clear();

        if (wasRunning)
        {
            double seconds = SentBlocks * (double)AudioCodec.BlockSamples / AudioCodec.SampleRate;
            Log.Write($"[{Tag}] 停止上行：发送 {SentBlocks} 包（{seconds:0.0} 秒），本机丢 {DroppedBlocks} 包");
            StatusChanged?.Invoke("已停止");
        }
    } }

    /// <summary>
    /// 只停采集（不 join 上传线程）：<see cref="Stop"/> 用它，上传线程自己收摊时也用它 ——
    /// 服务端拒绝 / 网络断了之后，麦克风必须马上关掉，绝不能留在后台录。
    /// </summary>
    private void StopCapture()
    { using (Watching.Common.Trace.Enter("TalkClient.StopCapture")) {
        // Exchange 一下：UI 线程和上传线程可能同时走到这里，只许一个人 Dispose
        var mic = Interlocked.Exchange(ref _mic, null);
        if (mic == null) return;

        try { mic.Data -= OnMicData; } catch { }
        try { mic.Dispose(); } catch { }
        Log.Write($"[{Tag}] 已停止本机麦克风采集");
    } }

    public void Dispose() { using (Watching.Common.Trace.Enter("TalkClient.Dispose")) { Stop(); } }

    // ==================== 采集 → 队列 ====================

    private void OnMicData(byte[] block)
    { using (Watching.Common.Trace.Enter("TalkClient.OnMicData")) {
        if (block == null || block.Length == 0) return;

        lock (_gate)
        {
            if (!_running) return;
            while (_queue.Count >= MaxQueuedBlocks)
            {
                _queue.Dequeue();
                Interlocked.Increment(ref _dropped);
            }
            _queue.Enqueue(block);
            Monitor.PulseAll(_gate);
        }
    } }

    private bool TryDequeue(int waitMs, out byte[] block)
    { using (Watching.Common.Trace.Enter("TalkClient.TryDequeue")) {
        long deadline = Compat.NowMs + waitMs;

        lock (_gate)
        {
            while (true)
            {
                if (_queue.Count > 0)
                {
                    block = _queue.Dequeue();
                    return true;
                }
                if (!_running) break;

                long remain = deadline - Compat.NowMs;
                if (remain <= 0) break;
                Monitor.Wait(_gate, (int)Math.Min(remain, 100));
            }
        }

        block = null;
        return false;
    } }

    // ==================== 上传线程 ====================

    private void PumpLoop(string host, int port, string password, string name, int device, CancellationToken ct)
    {
        string reason = "已停止";
        NetworkStream stream = null;

        try
        {
            var tcp = new TcpClient();
            tcp.NoDelay = true;
            tcp.ReceiveTimeout = 8000;
            _tcp = tcp;                 // 先挂上：Stop() 能靠 Close() 把卡住的 Connect 解开
            tcp.Connect(host, port);

            stream = tcp.GetStream();

            WriteHead(stream, host, port, password, name, device);
            StatusChanged?.Invoke("正在对讲…");

            var chunk = new byte[16 + AudioCodec.BlockBytes + 2];
            long lastStatMs = Compat.NowMs;
            long lastLogMs = Compat.NowMs;

            while (!ct.IsCancellationRequested)
            {
                byte[] block;
                if (TryDequeue(100, out block))
                {
                    WriteChunk(stream, chunk, block);
                    Interlocked.Increment(ref _sent);
                }

                long now = Compat.NowMs;
                if (now - lastStatMs >= 400)
                {
                    lastStatMs = now;
                    RaiseStats();
                }
                if (now - lastLogMs >= 5000)
                {
                    lastLogMs = now;
                    Log.Write($"[{Tag}] 上行中：发送 {SentBlocks} 包，本机丢 {DroppedBlocks} 包");
                }
            }

            // 正常收尾：0 长度块 = 请求体结束，服务端回一段 JSON 统计
            try
            {
                var end = Encoding.ASCII.GetBytes("0\r\n\r\n");
                stream.Write(end, 0, end.Length);
                stream.Flush();
            }
            catch { }

            reason = "已停止";
            string summary = ReadResponseSummary(stream);
            if (!string.IsNullOrEmpty(summary)) Log.Write("[对讲] 服务端回执：" + summary);
        }
        catch (Exception ex)
        {
            reason = "对讲中断：" + ex.Message;
            Log.Write($"[{Tag}] 上行失败：{ex.Message}");

            // 服务端可能已经回了 403（没开对讲 / 播放设备打不开）：把它的说明读出来给用户看
            try
            {
                string detail = stream != null ? ReadResponseSummary(stream) : null;
                string serverText = ExtractError(detail);
                if (!string.IsNullOrEmpty(serverText)) reason = "服务端拒绝了这次对讲：" + serverText;
            }
            catch { }
        }
        finally
        {
            _running = false;
            StopCapture();      // 上传线程结束了，麦克风也必须跟着停（不 join 自己）
            lock (_gate) Monitor.PulseAll(_gate);
            StatusChanged?.Invoke(reason);
        }
    }

    private void RaiseStats()
    { using (Watching.Common.Trace.Enter("TalkClient.RaiseStats")) {
        var handler = StatsChanged;
        if (handler == null) return;

        try
        {
            handler(new TalkStats { Sent = SentBlocks, Dropped = DroppedBlocks });
        }
        catch { }
    } }

    /// <summary>写请求头。请求体是裸 µ-law，用 chunked 上传（长度事先不知道）。</summary>
    private static void WriteHead(NetworkStream stream, string host, int port, string password, string name, int device)
    { using (Watching.Common.Trace.Enter("TalkClient.WriteHead")) {
        var sb = new StringBuilder();
        sb.Append("POST /api/talk?dev=").Append(device)
          .Append("&name=").Append(Uri.EscapeDataString(name ?? "")).Append(" HTTP/1.1\r\n");
        sb.Append("Host: ").Append(host).Append(':').Append(port).Append("\r\n");
        sb.Append("User-Agent: Watching-Client\r\n");
        sb.Append("Content-Type: audio/basic\r\n");
        sb.Append("Transfer-Encoding: chunked\r\n");
        sb.Append("Connection: close\r\n");
        if (!string.IsNullOrEmpty(password))
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + password));
            sb.Append("Authorization: Basic ").Append(token).Append("\r\n");
        }
        sb.Append("\r\n");

        var head = Encoding.ASCII.GetBytes(sb.ToString());
        stream.Write(head, 0, head.Length);
        stream.Flush();
    } }

    /// <summary>写一块音频：chunk 长度行 + 数据 + CRLF，拼在同一个缓冲里一次写完。</summary>
    private static void WriteChunk(NetworkStream stream, byte[] chunk, byte[] block)
    { using (Watching.Common.Trace.Enter("TalkClient.WriteChunk")) {
        var head = Encoding.ASCII.GetBytes(block.Length.ToString("X") + "\r\n");
        Buffer.BlockCopy(head, 0, chunk, 0, head.Length);
        Buffer.BlockCopy(block, 0, chunk, head.Length, block.Length);
        chunk[head.Length + block.Length] = 13;
        chunk[head.Length + block.Length + 1] = 10;

        stream.Write(chunk, 0, head.Length + block.Length + 2);
        stream.Flush();
    } }

    /// <summary>从服务端的 JSON 里抠出 error 字段（只是给人看的提示，不解析完整 JSON）。</summary>
    private static string ExtractError(string json)
    { using (Watching.Common.Trace.Enter("TalkClient.ExtractError")) {
        if (string.IsNullOrEmpty(json)) return null;

        int i = json.IndexOf("\"error\"", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;

        int colon = json.IndexOf(':', i);
        if (colon < 0) return null;

        int q1 = json.IndexOf('"', colon + 1);
        if (q1 < 0) return null;

        int q2 = json.IndexOf('"', q1 + 1);
        if (q2 < 0) return null;

        return json.Substring(q1 + 1, q2 - q1 - 1).Trim();
    } }

    /// <summary>读服务端最后那段 JSON 统计（读不到就算了，不影响功能）。</summary>
    private static string ReadResponseSummary(NetworkStream stream)
    { using (Watching.Common.Trace.Enter("TalkClient.ReadResponseSummary")) {
        try
        {
            stream.ReadTimeout = 2500;
            var buffer = new byte[4096];
            var sb = new StringBuilder();

            for (int i = 0; i < 4; i++)
            {
                int n = stream.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;
                sb.Append(Encoding.UTF8.GetString(buffer, 0, n));
            }

            var text = sb.ToString();
            int idx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            return (idx >= 0 ? text.Substring(idx + 4) : text).Trim();
        }
        catch { return null; }
    } }
}

// TracePatch:done
