using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Watching.Common;
using Watching.Server;

namespace Watching.Desktop;

public enum ClientState { Idle, Connecting, Connected, Closed, Failed }

public sealed class FrameEventArgs : EventArgs
{
    public System.Windows.Media.Imaging.BitmapSource Image { get; init; }
    public FramePacket.Meta Meta { get; init; }
    public long Sequence { get; init; }
    public int ByteLength { get; init; }
    /// <summary>本帧是否是增量帧（只含变化分块）。</summary>
    public bool IsDelta { get; init; }

    /// <summary>
    /// #25 本地录屏：完整整帧 JPEG 所在的原始缓冲（**不拷贝**，就是本帧收到的那份数据）。
    /// 整帧 JPEG = <c>JpegData[JpegOffset .. JpegOffset+JpegLength)</c>；增量帧这里是 null。
    ///
    /// 可以直接拿在手里延迟写盘：每帧的包数据都是一次性新数组（见 ReceiveLoopAsync 里的 ToArray），
    /// 解析完不会有人再改写它。
    /// </summary>
    public byte[] JpegData { get; init; }

    /// <summary>整帧 JPEG 在 <see cref="JpegData"/> 里的起始偏移（增量帧为 0）。</summary>
    public int JpegOffset { get; init; }

    /// <summary>整帧 JPEG 的字节数（增量帧为 0）。</summary>
    public int JpegLength { get; init; }
}

public sealed class ClientStats
{
    public double Fps { get; set; }
    public double Kbps { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public long Frames { get; set; }
    public long Dropped { get; set; }
    public int Quality { get; set; }
    public bool Remote { get; set; }
    public string ServerName { get; set; }
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }
    /// <summary>单帧解码+渲染消耗（毫秒），用于判断是网络还是本机解码跟不上。</summary>
    public double SendMs { get; set; }
    /// <summary>增量帧占比（0~1），越高说明省流量效果越好。</summary>
    public double DeltaRatio { get; set; }
}

/// <summary>WebSocket 画面接收端（自动重连、自动丢帧、可发送远程输入）。</summary>
public sealed class FrameClient : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private ClientWebSocket _ws;
    private bool _httpsDisabled;   // wss 失败过一次就不再重试，直接走明文 HTTP
    private CancellationTokenSource _cts;
    private Task _task;

    private int _bytesWindow;
    private long _framesWindow;
    private long _lastStatTick;
    private double _sendMsTotal;
    private int _sendMsCount;
    private long _dropped;
    private long _deltaFrames;
    private long _fullFrames;
    private long _frames;
    private int _pendingFrames;
    private long _lastSeq = -1;

    private string _host;
    private int _port;
    private string _password;

    public string DisplayName { get; set; } = Environment.MachineName;
    public string Kind { get; set; } = "pc";

    /// <summary>
    /// 当前连接的服务端地址（#16：HUD 上的「任务 / 窗口」要用它另开 HTTP 客户端）。
    /// 没连上时是空字符串 / 0。
    /// </summary>
    public string Host => _host ?? "";

    /// <summary>当前连接的服务端端口。</summary>
    public int Port => _port;

    /// <summary>
    /// 当前连接用的访问密码（给 /api/* 的 Basic 鉴权用）。
    /// **绝对不要写进日志**（Debug 日志也不行），只在内存里传给新的 HttpClient。
    /// </summary>
    public string Password => _password ?? "";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public event EventHandler<ClientState> StateChanged;
    public event EventHandler<FrameEventArgs> FrameReceived;
    public event EventHandler<ServerMessage> MessageReceived;
    public event EventHandler<ClientStats> StatsUpdated;

    public ClientState State { get; private set; } = ClientState.Idle;
    public ClientStats Stats { get; } = new();

    /// <summary>对端（写 Debug 网络日志用）。</summary>
    private string Peer => string.IsNullOrEmpty(_host) ? "?" : _host + ":" + _port;

    /// <summary>
    /// #20 网络收发日志。Debug 模式没开时第一行就 return，
    /// 连字符串都不拼（这条路径每帧都会走）。
    /// </summary>
    private void NetLog(string direction, int bytes, string detail)
    { using (Watching.Common.Trace.Enter("FrameClient.NetLog")) {
        if (!DebugMode.Enabled) return;
        DebugMode.Net(direction, Peer, bytes, detail);
    } }

    public FrameClient(Dispatcher dispatcher) => _dispatcher = dispatcher;

    public void Connect(string host, int port, string password)
    { using (Watching.Common.Trace.Enter("FrameClient.Connect")) {
        Close();
        _host = host;
        _port = port;
        _password = password;
        Common.Log.Write($"客户端开始连接 ws://{host}:{port}/ws（密码={(string.IsNullOrEmpty(password) ? "无" : "有")}）");
        _cts = new CancellationTokenSource();
        _task = Task.Run(() => RunAsync(_cts.Token));
    } }

    public void Close()
    { using (Watching.Common.Trace.Enter("FrameClient.Close")) {
        try { _pumpCts?.Cancel(); } catch { }
        try { _cts?.Cancel(); } catch { }

        // 不要在 UI 线程上等 WebSocket 关闭握手：连接卡住时这里会白等 500ms，
        // 界面就跟着假死。取消令牌之后让 RunAsync 自己去收尾。
        try
        {
            if (_ws != null && _ws.State == WebSocketState.Open)
            {
                var ws = _ws;
                Task.Run(() =>
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token).Wait(2000);
                    }
                    catch { }
                });
            }
        }
        catch { }
        SetState(ClientState.Closed);
    } }

    private void SetState(ClientState state)
    { using (Watching.Common.Trace.Enter("FrameClient.SetState")) {
        State = state;
        _dispatcher.BeginInvoke(new Action(() => StateChanged?.Invoke(this, state)));
    } }

    public void SetQuality(int quality, int fps, int maxWidth)
    { using (Watching.Common.Trace.Enter("FrameClient.SetQuality")) {
        Stats.Quality = quality;
        Send(new ClientMessage { Type = "quality", Quality = quality, Fps = fps, MaxWidth = maxWidth });
    } }

    // ---------------- 输入/控制消息发送 ----------------
    //
    // 以前这里是「UI 线程上同步 SendAsync(...).Wait(1000)」：
    // 鼠标每移动一次就阻塞一次 UI 线程，开启远程控制后客户端立刻卡成幻灯片。
    // 现在改成后台发送泵 + 合并队列：
    //   - 鼠标移动只保留最新一个位置（合并），永不让积压
    //   - 按键/点击这类不能丢的按顺序排在最前面
    //   - 整个发送过程不再碰 UI 线程

    private readonly ConcurrentQueue<byte[]> _outQueue = new();
    private byte[] _pendingMove;
    private readonly object _queueGate = new();
    private Task _pumpTask;
    private CancellationTokenSource _pumpCts;

    public void Send(ClientMessage msg)
    { using (Watching.Common.Trace.Enter("FrameClient.Send")) {
        try
        {
            if (_ws == null || _ws.State != WebSocketState.Open) return;

            var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, JsonOpts);

            // 鼠标移动：只保留最新的，丢中间帧
            if (string.Equals(msg.Type, "input", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(msg.Kind, "move", StringComparison.OrdinalIgnoreCase))
            {
                lock (_queueGate) _pendingMove = bytes;
                return;
            }

            _outQueue.Enqueue(bytes);
        }
        catch { }
    } }

    private void StartInputPump(CancellationToken ct)
    { using (Watching.Common.Trace.Enter("FrameClient.StartInputPump")) {
        try { _pumpCts?.Cancel(); } catch { }
        _pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _pumpCts.Token;

        _pumpTask = Task.Run(async () =>
        {
            var batch = new List<byte[]>(16);
            while (!token.IsCancellationRequested)
            {
                try
                {
                    byte[] move;
                    lock (_queueGate)
                    {
                        move = _pendingMove;
                        _pendingMove = null;
                    }

                    batch.Clear();
                    while (_outQueue.TryDequeue(out var b)) batch.Add(b);

                    var ws = _ws;
                    if (ws == null || ws.State != WebSocketState.Open)
                    {
                        if (batch.Count == 0 && move == null)
                        {
                            await Task.Delay(50, token).ConfigureAwait(false);
                            continue;
                        }
                        break;
                    }

                    foreach (var b in batch)
                    {
                        await ws.SendAsync(new ArraySegment<byte>(b), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
                        NetLog("OUT", b.Length, "text");
                    }

                    if (move != null)
                    {
                        await ws.SendAsync(new ArraySegment<byte>(move), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
                        NetLog("OUT", move.Length, "text");
                    }

                    // 有活干就几乎不等待；空闲时降到 100Hz 轮询，避免空转
                    if (batch.Count == 0 && move == null)
                        await Task.Delay(10, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(50, token).ConfigureAwait(false); } catch { break; }
                }
            }
        }, token);
    } }

    private async Task RunAsync(CancellationToken ct)
    { using (Watching.Common.Trace.Enter("FrameClient.RunAsync")) {
        int attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            SetState(ClientState.Connecting);

            try
            {
                // #HTTPS：优先走服务端的 HTTPS 端口（Port+1）的 wss://，
                // 失败（老服务端 / 证书不可用 / 端口没开）就自动降级回明文 ws://。
                // 安卓端不启用 HTTPS，保持 ws。
                bool httpsOk = false;
                if (!_httpsDisabled)
                {
                    try
                    {
                        _ws = new ClientWebSocket();
                        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
#if WIN7
                        // net48 的 ClientWebSocketOptions 没有这个属性，走全局 ServicePointManager
                        System.Net.ServicePointManager.ServerCertificateValidationCallback =
                            (_, __, ___, ____) => true;
#else
                        _ws.Options.RemoteCertificateValidationCallback = (_, __, ___, ____) => true;  // 自签 CA
#endif
                        var secureUri = new Uri($"wss://{_host}:{_port + 1}/ws");
                        if (!string.IsNullOrEmpty(_password))
                            _ws.Options.SetRequestHeader("Authorization",
                                "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("watching:" + _password)));
                        using (var st = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            st.CancelAfter(TimeSpan.FromSeconds(4));
                            await _ws.ConnectAsync(secureUri, st.Token).ConfigureAwait(false);
                        }
                        httpsOk = true;
                    }
                    catch
                    {
                        try { _ws?.Dispose(); } catch { }
                        _ws = null;
                        _httpsDisabled = true;      // 记一次，避免每次重连都白等 4 秒
                        Common.Log.Write("HTTPS 连接不可用，已自动降级为 HTTP");
                    }
                }

                if (!httpsOk)
                {
                    _ws = new ClientWebSocket();
                    _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                }

                var scheme = httpsOk ? "wss" : "ws";
                var uri = new Uri($"{scheme}://{_host}:{(httpsOk ? _port + 1 : _port)}/ws");
                if (!httpsOk && !string.IsNullOrEmpty(_password))
                    _ws.Options.SetRequestHeader("Authorization",
                        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("watching:" + _password)));

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(6));
                if (!httpsOk) await _ws.ConnectAsync(uri, timeout.Token).ConfigureAwait(false);

                attempt = 0;
                SetState(ClientState.Connected);
                Common.Log.Write($"客户端已连接 {_host}:{_port}");

                // 启动后台发送泵（输入与画质设置都走它，不再阻塞 UI 线程）
                StartInputPump(ct);

                Send(new ClientMessage
                {
                    Type = "hello",
                    Kind = Kind,
                    Name = DisplayName,
                    Version = "1.0.3"
                });

                _lastStatTick = Compat.NowMs;
                await ReceiveLoopAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) break;
            }
            catch (Exception ex)
            {
                // 连接失败，进入重试
                Common.Log.Write($"客户端连接 {_host}:{_port} 失败：{ex.GetType().Name} {ex.Message}");
            }

            try { _ws?.Dispose(); } catch { }
            _ws = null;

            if (ct.IsCancellationRequested) break;

            SetState(ClientState.Failed);
            attempt++;
            int delay = Math.Min(1000 * attempt, 5000);
            try { await Task.Delay(delay, ct).ConfigureAwait(false); } catch { break; }
        }

        SetState(ClientState.Closed);
    } }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[1024 * 1024];
        using var ms = new MemoryStream(1024 * 1024);

        while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buffer, 0, result.Count);
                if (ms.Length > 32 * 1024 * 1024) return;
            } while (!result.EndOfMessage);

            var data = ms.ToArray();
            NetLog("IN", data.Length, result.MessageType == WebSocketMessageType.Text ? "text" : "video");

            if (result.MessageType == WebSocketMessageType.Text)
            {
                HandleText(data);
            }
            else if (result.MessageType == WebSocketMessageType.Binary)
            {
                // 顺带统计本机处理一帧的耗时，方便区分「网络慢」还是「解码慢」
                var sw = System.Diagnostics.Stopwatch.StartNew();
                HandleFrame(data);
                sw.Stop();
                _sendMsTotal += sw.Elapsed.TotalMilliseconds;
                _sendMsCount++;
            }
        }
    }

    private void HandleText(byte[] data)
    { using (Watching.Common.Trace.Enter("FrameClient.HandleText")) {
        ServerMessage msg;
        try { msg = JsonSerializer.Deserialize<ServerMessage>(Encoding.UTF8.GetString(data), JsonOpts); }
        catch { return; }
        if (msg == null) return;

        if (msg.RemoteControl && msg.Type == "state") Stats.Remote = msg.RemoteControl;
        if (msg.Type == "welcome")
        {
            Stats.ServerName = msg.MachineName;
            Stats.ScreenWidth = msg.ScreenWidth;
            Stats.ScreenHeight = msg.ScreenHeight;
            Stats.Remote = msg.RemoteControl;
            if (msg.Quality > 0) Stats.Quality = msg.Quality;
            if (msg.Version != null) { }
        }

        _dispatcher.BeginInvoke(new Action(() => MessageReceived?.Invoke(this, msg)));
    } }

    private void HandleFrame(byte[] data)
    {
        // 解码来不及时直接丢弃旧帧，永远只显示最新的
        if (Interlocked.Increment(ref _pendingFrames) > 3)
        {
            Interlocked.Decrement(ref _pendingFrames);
            Interlocked.Increment(ref _dropped);
            return;
        }

        try
        {
            if (!FramePacket.TryParsePacket(data, out var parsed)) return;

            long seq = parsed.Sequence;
            var meta = parsed.Meta;

            _frames++;
            _framesWindow++;
            _bytesWindow += data.Length;
            _lastSeq = seq;
            if (parsed.IsDelta) _deltaFrames++; else _fullFrames++;

            long now = Compat.NowMs;
            if (now - _lastStatTick >= 1000)
            {
                double seconds = Math.Max(1, now - _lastStatTick) / 1000.0;
                Stats.Fps = _framesWindow / seconds;
                Stats.Kbps = _bytesWindow / 1024.0 / seconds;
                Stats.Width = meta.w;
                Stats.Height = meta.h;
                Stats.Frames = _frames;
                Stats.Dropped = _dropped;
                Stats.SendMs = _sendMsCount > 0 ? Math.Round(_sendMsTotal / _sendMsCount, 1) : 0;
                Stats.DeltaRatio = _frames > 0 ? _deltaFrames / (double)_frames : 0;

                _framesWindow = 0;
                _bytesWindow = 0;
                _sendMsTotal = 0;
                _sendMsCount = 0;
                _lastStatTick = now;

                var snapshot = new ClientStats
                {
                    Fps = Stats.Fps,
                    Kbps = Stats.Kbps,
                    Width = Stats.Width,
                    Height = Stats.Height,
                    Frames = Stats.Frames,
                    Dropped = Stats.Dropped,
                    Quality = Stats.Quality,
                    Remote = Stats.Remote,
                    ServerName = Stats.ServerName,
                    ScreenWidth = Stats.ScreenWidth,
                    ScreenHeight = Stats.ScreenHeight,
                    SendMs = Stats.SendMs,
                    DeltaRatio = Stats.DeltaRatio
                };
                _dispatcher.BeginInvoke(new Action(() => StatsUpdated?.Invoke(this, snapshot)));
            }

            // 合成（WriteableBitmap 写入）必须在 UI 线程做。
            // _pendingFrames 表示「已排进 UI 队列、还没画完」的帧数，
            // 减一必须放在 UI 线程的委托里：以前在 finally 里立刻减，
            // 计数永远回到 0，上面那个 >3 的丢帧判断等于永远不成立，
            // UI 卡住时排队的帧（每帧几十上百 KB）会一直堆着。
            _dispatcher.BeginInvoke(new Action(() =>
            {
                try { ApplyAndRaise(parsed); }
                finally { Interlocked.Decrement(ref _pendingFrames); }
            }), DispatcherPriority.Render);
        }
        catch
        {
            Interlocked.Decrement(ref _pendingFrames);   // 坏帧：自己把计数还回去
        }
    }

    /// <summary>在 UI 线程上把分块合成为完整画面并抛给界面。</summary>
    private void ApplyAndRaise(FramePacket.Parsed parsed)
    { using (Watching.Common.Trace.Enter("FrameClient.ApplyAndRaise")) {
        try
        {
            var image = Apply(parsed);
            if (image == null) return;

            bool delta = parsed.IsDelta;
            var args = new FrameEventArgs
            {
                Image = image,
                Meta = parsed.Meta,
                Sequence = parsed.Sequence,
                ByteLength = _lastPacketLength,
                IsDelta = delta,
                // #25 本地录屏：只有整帧才有「可以独立播放的完整 JPEG」。
                // 增量帧里装的是变化分块的小 JPEG 碎片，写进 .mjpg 会把文件搞坏，所以不往外给。
                JpegData = delta ? null : parsed.PacketData,
                JpegOffset = delta ? 0 : parsed.FullJpegOffset,
                JpegLength = delta ? 0 : parsed.FullJpegLength
            };

            FrameReceived?.Invoke(this, args);
        }
        catch
        {
            // 忽略合成失败（下一帧是整帧时会自动恢复）
        }
    } }

    private System.Windows.Media.Imaging.WriteableBitmap _composite;
    private byte[] _lastPacketData;
    private int _lastPacketLength;

    /// <summary>
    /// 把收到的内容合成成完整画面：
    /// 整帧 → 直接作为新基准；增量帧 → 把变化分块贴到基准对应位置。
    /// </summary>
    private System.Windows.Media.Imaging.BitmapSource Apply(FramePacket.Parsed parsed)
    { using (Watching.Common.Trace.Enter("FrameClient.Apply")) {
        // 把整包数据留着给解码用（分块 JPEG 是包内的切片）
        _lastPacketData = parsed.PacketData;
        _lastPacketLength = parsed.PacketData?.Length ?? 0;

        if (!parsed.IsDelta)
        {
            var bmp = DecodeClip(parsed.FullJpegOffset, parsed.FullJpegLength);
            if (bmp == null) return null;

            // 这张图是「增量帧往上贴分块」的工作台，**绝对不能 Freeze**：
            // 对冻结的 WriteableBitmap 调 WritePixels 会抛
            // 「must have IsFrozen set to false to modify」，异常被下面按块 catch 吞掉，
            // 结果就是增量帧一块也贴不上去 —— 画面只在整帧（关键帧）那一刻跳一下。
            // （#25 定位：本地录屏「只有关键帧」的根因之一就在这。）
            var wb = new WriteableBitmap(bmp);
            _composite = wb;
            return wb;
        }

        var baseBmp = _composite;
        if (baseBmp == null) return null;   // 还没有基准，等关键帧

        foreach (var tile in parsed.Tiles)
        {
            var bmp = DecodeClip(tile.JpegOffset, tile.Length);
            if (bmp == null) continue;

            try
            {
                int w = bmp.PixelWidth, h = bmp.PixelHeight;
                int stride = w * 4;
                var pixels = new byte[stride * h];
                bmp.CopyPixels(pixels, stride, 0);
                baseBmp.WritePixels(new System.Windows.Int32Rect(tile.X, tile.Y, w, h), pixels, stride, 0);
            }
            catch
            {
                // 单块失败不影响其它块
            }
        }

        return baseBmp;
    } }

    private BitmapSource DecodeClip(int offset, int length)
    { using (Watching.Common.Trace.Enter("FrameClient.DecodeClip")) {
        var data = _lastPacketData;
        if (data == null || length <= 0 || offset + length > data.Length) return null;
        return Decode(data, offset, length);
    } }

    private static BitmapImage Decode(byte[] buffer, int offset, int count)
    { using (Watching.Common.Trace.Enter("FrameClient.Decode")) {
        try
        {
            using var ms = new MemoryStream(buffer, offset, count, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            image.StreamSource = ms;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("FrameClient.Dispose")) {
        Close();
        try { _cts?.Dispose(); } catch { }
        try { _ws?.Dispose(); } catch { }
    } }
}

// TracePatch:done
