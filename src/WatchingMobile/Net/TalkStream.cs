using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Android.Media;
using Encoding = System.Text.Encoding;

namespace Watching.Mobile;

/// <summary>服务端 /api/talk 的返回（GET 状态）。</summary>
public sealed class TalkInfoResponse
{
    public bool enabled { get; set; }
    public string mode { get; set; }
    public int talkers { get; set; }
    public string output { get; set; }
    public string note { get; set; }
}

/// <summary>
/// 对讲上行（#19）：手机麦克风 → 服务端。16 kHz 单声道，PCM16 采集后编成 µ-law，
/// 20ms 一包（320 字节）走 **独立的 HTTP POST 流**（`POST /api/talk`），
/// 和「听服务端麦克风」的 `GET /api/audio` 正好对称。
///
/// 采集用 <see cref="AudioRecord"/>（不像下行用 MediaRecorder，是因为要边采边发、要原始 PCM），
/// 编码复用 <see cref="ULaw"/>，服务端那套不用改。
///
/// 背压：上传队列只留 0.5 秒（25 包），满了丢最旧 —— 手机网络抖的时候宁可少半句话，
/// 也不要越说延迟越大。采集线程只负责入队，绝不会被网络卡住。
/// </summary>
public sealed class TalkStream : IDisposable
{
    private const string Tag = "talk";

    /// <summary>上传队列上限：25 包 = 0.5 秒。</summary>
    private const int MaxQueuedBlocks = 25;

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly object _gate = new();
    private readonly Queue<byte[]> _queue = new();

    private AudioRecord _record;
    private Thread _capture;
    private Thread _pump;
    private TcpClient _tcp;
    private CancellationTokenSource _cts;
    private volatile bool _running;

    private long _sent;
    private long _dropped;

    /// <summary>状态文字（Toast / HUD 显示用）。</summary>
    public event Action<string> StatusChanged;

    /// <summary>上传进度：已发包数、丢掉包数。</summary>
    public event Action<long, long> StatsChanged;

    public bool IsRunning => _running;
    public long SentBlocks => Interlocked.Read(ref _sent);
    public long DroppedBlocks => Interlocked.Read(ref _dropped);

    // ==================== 服务端状态 ====================

    private static HttpClient CreateHttp(string host, int port, string password, TimeSpan timeout)
    {
        var http = new HttpClient
        {
            BaseAddress = new Uri("http://" + host + ":" + port + "/"),
            Timeout = timeout
        };
        if (!string.IsNullOrEmpty(password))
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(":" + password)));
        }
        return http;
    }

    /// <summary>先问服务端「允许对讲吗」：没开就别白开麦克风（也省得用户以为坏了）。</summary>
    public static async Task<TalkInfoResponse> GetServerInfoAsync(string host, int port, string password,
        CancellationToken ct = default)
    {
        using var http = CreateHttp(host, port, password, TimeSpan.FromSeconds(15));
        using var response = await http.GetAsync("api/talk", ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("服务端返回 HTTP " + (int)response.StatusCode);

        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return JsonSerializer.Deserialize<TalkInfoResponse>(json, JsonOpts) ?? new TalkInfoResponse();
    }

    // ==================== 启停 ====================

    /// <summary>开始对讲。麦克风打不开（没权限 / 被别的 App 占着）就返回 false。</summary>
    public bool Start(string host, int port, string password, string deviceName)
    {
        Stop();

        if (string.IsNullOrWhiteSpace(host))
        {
            StatusChanged?.Invoke("请先连接一台服务端");
            return false;
        }

        try
        {
            int minBuffer = AudioRecord.GetMinBufferSize(ULaw.SampleRate, ChannelIn.Mono,
                Android.Media.Encoding.Pcm16bit);
            int bufferBytes = Math.Max(minBuffer * 2, ULaw.BlockBytes * 8);

            _record = new AudioRecord(AudioSource.Mic, ULaw.SampleRate, ChannelIn.Mono,
                Android.Media.Encoding.Pcm16bit, bufferBytes);

            if (_record.State != State.Initialized)
                throw new InvalidOperationException("AudioRecord 初始化失败（多半是没有录音权限）");

            _record.StartRecording();
        }
        catch (Exception ex)
        {
            StopCapture();
            DebugMode.Write(Tag, "打开麦克风失败：" + ex.Message);
            StatusChanged?.Invoke("打不开手机麦克风：" + ex.Message);
            return false;
        }

        _cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _sent, 0);
        Interlocked.Exchange(ref _dropped, 0);
        _running = true;

        var token = _cts.Token;
        _capture = new Thread(CaptureLoop) { IsBackground = true, Name = "watching-talk-mic" };
        _pump = new Thread(() => PumpLoop(host, port, password, deviceName, token))
        {
            IsBackground = true,
            Name = "watching-talk-up"
        };
        _capture.Start();
        _pump.Start();

        DebugMode.Write(Tag, "开始对讲上行：" + host + ":" + port);
        return true;
    }

    public void Stop()
    {
        bool wasRunning = _running;
        _running = false;

        // 1) 先停采集（隐私：任何情况下都不许后台偷录）
        StopCapture();

        // 2) 上传线程收摊（正常路径会补 0 长度块，让服务端正常结束请求体）
        try { _cts?.Cancel(); } catch { }
        lock (_gate) Monitor.PulseAll(_gate);
        try { _pump?.Join(1200); } catch { }
        _pump = null;

        try { _tcp?.Close(); } catch { }
        _tcp = null;

        try { _cts?.Dispose(); } catch { }
        _cts = null;

        lock (_gate) _queue.Clear();

        if (wasRunning)
        {
            DebugMode.Write(Tag, $"停止对讲：发送 {SentBlocks} 包，丢 {DroppedBlocks} 包");
            StatusChanged?.Invoke("已停止");
        }
    }

    public void Dispose() => Stop();

    /// <summary>
    /// 只停采集（不 join 上传线程）：<see cref="Stop"/> 用它，上传线程自己收摊时也用它 ——
    /// 服务端拒绝 / 网络断了之后，麦克风必须马上关掉。
    /// </summary>
    private void StopCapture()
    {
        var record = Interlocked.Exchange(ref _record, null);
        if (record == null) return;

        try { record.Stop(); } catch { }          // 把阻塞在 Read 上的采集线程放出来
        try { _capture?.Join(600); } catch { }    // 从上传线程调用时 join 的是采集线程，不会 join 自己
        _capture = null;

        try { record.Release(); } catch { }
        try { record.Dispose(); } catch { }
        DebugMode.Write(Tag, "已停止手机麦克风采集");
    }

    // ==================== 采集 → 队列 ====================

    private void CaptureLoop()
    {
        // 20ms 一块：640 字节 PCM16 = 320 个采样 → 320 字节 µ-law
        var pcm = new byte[ULaw.BlockBytes * 2];

        while (_running)
        {
            int n;
            try { n = _record?.Read(pcm, 0, pcm.Length) ?? 0; }
            catch { break; }

            if (n <= 0)
            {
                Thread.Sleep(5);
                continue;
            }

            var ulaw = ULaw.Encode(pcm, n);
            if (ulaw.Length > 0) Enqueue(ulaw);
        }
    }

    private void Enqueue(byte[] block)
    {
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
    }

    private bool TryDequeue(int waitMs, out byte[] block)
    {
        long deadline = NowMs + waitMs;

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

                long remain = deadline - NowMs;
                if (remain <= 0) break;
                Monitor.Wait(_gate, (int)Math.Min(remain, 100));
            }
        }

        block = null;
        return false;
    }

    private static long NowMs => (long)(System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 /
                                        System.Diagnostics.Stopwatch.Frequency);

    // ==================== 上传线程 ====================

    private void PumpLoop(string host, int port, string password, string name, CancellationToken ct)
    {
        string reason = "已停止";
        NetworkStream stream = null;

        try
        {
            var tcp = new TcpClient();
            tcp.NoDelay = true;
            tcp.ReceiveTimeout = 8000;
            _tcp = tcp;
            tcp.Connect(host, port);

            stream = tcp.GetStream();
            WriteHead(stream, host, port, password, name);
            StatusChanged?.Invoke("正在对讲…");

            var chunk = new byte[16 + ULaw.BlockBytes + 2];
            long lastStatMs = NowMs;

            while (!ct.IsCancellationRequested)
            {
                byte[] block;
                if (TryDequeue(100, out block)) WriteChunk(stream, chunk, block);

                long now = NowMs;
                if (now - lastStatMs >= 500)
                {
                    lastStatMs = now;
                    StatsChanged?.Invoke(SentBlocks, DroppedBlocks);
                }
            }

            // 正常收尾：0 长度块 = 请求体结束
            try
            {
                var end = Encoding.ASCII.GetBytes("0\r\n\r\n");
                stream.Write(end, 0, end.Length);
                stream.Flush();
            }
            catch { }
        }
        catch (Exception ex)
        {
            reason = "对讲中断：" + ex.Message;
            DebugMode.Write(Tag, "上行失败：" + ex.Message);

            // 服务端可能已经回了 403（没开对讲 / 播放设备打不开）：把它的说明读出来
            try
            {
                string detail = stream != null ? ReadResponse(stream) : null;
                string serverText = ExtractError(detail);
                if (!string.IsNullOrEmpty(serverText)) reason = "服务端拒绝了这次对讲：" + serverText;
            }
            catch { }
        }
        finally
        {
            _running = false;
            StopCapture();      // 上传线程结束了，麦克风也必须跟着停
            lock (_gate) Monitor.PulseAll(_gate);
            StatusChanged?.Invoke(reason);
        }
    }

    /// <summary>写请求头（请求体是裸 µ-law，chunked 上传）。</summary>
    private static void WriteHead(NetworkStream stream, string host, int port, string password, string name)
    {
        var sb = new StringBuilder();
        sb.Append("POST /api/talk?dev=-1&name=").Append(Uri.EscapeDataString(name ?? "")).Append(" HTTP/1.1\r\n");
        sb.Append("Host: ").Append(host).Append(':').Append(port).Append("\r\n");
        sb.Append("User-Agent: Watching-Mobile\r\n");
        sb.Append("Content-Type: audio/basic\r\n");
        sb.Append("Transfer-Encoding: chunked\r\n");
        sb.Append("Connection: close\r\n");
        if (!string.IsNullOrEmpty(password))
        {
            var token = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(":" + password));
            sb.Append("Authorization: Basic ").Append(token).Append("\r\n");
        }
        sb.Append("\r\n");

        var head = Encoding.ASCII.GetBytes(sb.ToString());
        stream.Write(head, 0, head.Length);
        stream.Flush();
    }

    private static void WriteChunk(NetworkStream stream, byte[] chunk, byte[] block)
    {
        var head = Encoding.ASCII.GetBytes(block.Length.ToString("X") + "\r\n");
        Buffer.BlockCopy(head, 0, chunk, 0, head.Length);
        Buffer.BlockCopy(block, 0, chunk, head.Length, block.Length);
        chunk[head.Length + block.Length] = 13;
        chunk[head.Length + block.Length + 1] = 10;

        stream.Write(chunk, 0, head.Length + block.Length + 2);
        stream.Flush();
    }

    /// <summary>读服务端返回的那一小段响应（JSON 统计或 403 原因）。</summary>
    private static string ReadResponse(NetworkStream stream)
    {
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
    }

    /// <summary>从服务端的 JSON 里抠出 error 字段（只是给人看的提示）。</summary>
    private static string ExtractError(string json)
    {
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
    }
}
