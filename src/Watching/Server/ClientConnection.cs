using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Watching.Common;

namespace Watching.Server;

/// <summary>一个已连接的观看端（电脑客户端 / 手机客户端 / 网页客户端）。</summary>
public sealed class ClientConnection : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly CaptureHub _hub;
    private readonly AppConfig _config;
    private readonly ServerHost _host;

    private Task _sendTask;
    private Task _recvTask;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<byte[]> _textQueue = new();

    private int _quality;
    private int _fps;
    private int _maxWidth;
    private Rectangle _crop = Rectangle.Empty;
    private CaptureStream _streamRef;
    private bool _closed;
    private bool _remoteSent;

    private int _bytesInWindow;
    private long _statTick;
    private double _kbps;
    private long _framesSent;
    private long _framesDropped;
    private long _lastSentSeq = -1;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public string Id { get; } = Guid.NewGuid().ToString("N").Substring(0, 8);
    public string RemoteAddress { get; }
    public string Kind { get; private set; } = "unknown";
    public string ClientName { get; private set; } = "";
    public DateTime ConnectedAt { get; } = DateTime.Now;
    public double Kbps => _kbps;
    public int Quality => _quality;
    public int TargetFps => _fps;
    public Rectangle Crop => _crop;

    public ClientConnection(TcpClient tcp, NetworkStream stream, CaptureHub hub, AppConfig config, ServerHost host)
    {
        _tcp = tcp;
        _stream = stream;
        _hub = hub;
        _config = config;
        _host = host;
        _quality = config.Quality;
        _fps = config.Fps;
        _maxWidth = config.MaxWidth;
        RemoteAddress = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
    }

    public void Start()
    {
        AttachStream();
        _sendTask = Task.Run(SendLoopAsync);
        _recvTask = Task.Run(ReceiveLoopAsync);
    }

    // ---------------- 抓屏流绑定 ----------------

    private void AttachStream()
    {
        var stream = _hub.Acquire(_quality, _fps, _maxWidth, _crop);
        var old = Interlocked.Exchange(ref _streamRef, stream);
        if (old != null)
        {
            _hub.Release(old);
            _lastSentSeq = -1;
        }
        _sentKeyFrame = false;   // 换了流 / 重连：客户端手上的基准不作数了
        if (DebugSend)
            Log.Write($"[SENDDBG] {Id} ATTACH key={stream.Key} eng={stream.Engine.Sequence} " +
                      $"subs={stream.Engine.SubscriberCount} sent={_lastSentSeq}");
    }

    /// <summary>置 WATCHING_DEBUG_SEND=1 可以打印发送循环的每次判断，排查「连上没画面」用。</summary>
    internal static readonly bool DebugSend =
        Environment.GetEnvironmentVariable("WATCHING_DEBUG_SEND") == "1";

    private void DetachStream()
    {
        var old = Interlocked.Exchange(ref _streamRef, null);
        if (old != null) _hub.Release(old);
    }

    // ---------------- 发送 ----------------

    /// <summary>把一条文本消息排进发送队列（线程安全，可从任意线程调用）。</summary>
    public void QueueText(ServerMessage msg)
    {
        try
        {
            var json = JsonSerializer.Serialize(msg, JsonOpts);
            _textQueue.Enqueue(Encoding.UTF8.GetBytes(json));
        }
        catch (Exception ex)
        {
            Log.Error("序列化服务端消息失败", ex);
        }
    }

    /// <summary>
    /// 发送循环。做了几处传输层优化：
    ///   1. 复用同一个 268 字节头缓冲 + 直接把 JPEG 写给 socket，不再每帧拼接一个大数组
    ///   2. 完全没变化的画面跳过不发（静止桌面几乎不占带宽）
    ///   3. 统计单帧发送耗时，超过预算就自适应降画质/降帧，避免越堆越卡
    /// </summary>
    private async Task SendLoopAsync()
    {
        var pingClock = Stopwatch.StartNew();
        var attachWatch = Stopwatch.StartNew();
        bool adaptive = _config.AdaptiveQuality;
        int effectiveQuality = _quality;
        int effectiveFps = _fps;

        // 刚接入：要求下一次抓屏给整帧，否则客户端没有基准画面可拼
        Volatile.Read(ref _streamRef)?.Engine.RequestKeyFrame();

        try
        {
            while (!_cts.IsCancellationRequested)
            {
                // 1) 先把控制消息发完
                while (_textQueue.TryDequeue(out var text))
                    await WebSocketProtocol.WriteFrameAsync(_stream, text, WebSocketProtocol.OpText, _cts.Token)
                        .ConfigureAwait(false);

                // 2) 心跳，顺带探测死连接
                if (pingClock.ElapsedMilliseconds >= 20000)
                {
                    pingClock.Restart();
                    await WebSocketProtocol.WriteFrameAsync(_stream, Array.Empty<byte>(),
                        WebSocketProtocol.OpPing, _cts.Token).ConfigureAwait(false);
                }

                // 3) 服务端远程控制状态变化时通知客户端
                bool remote = _host.RemoteControlEnabled;
                if (remote != _remoteSent)
                {
                    _remoteSent = remote;
                    QueueText(new ServerMessage { Type = "state", RemoteControl = remote });
                    continue;
                }

                var stream = Volatile.Read(ref _streamRef);
                if (stream == null)
                {
                    if (DebugSend) Log.Write($"[SENDDBG] {Id} NOSTREAM");
                    await Task.Delay(50, _cts.Token).ConfigureAwait(false);
                    continue;
                }

                // 还没有基准画面（刚接入 / 刚改过画质）：直接取引擎「最近一次整帧」，
                // 而不是只看最新一帧再请求整帧。
                // 原因：请求出来的整帧只要被随后发布的增量顶掉，客户端就永远读不到它，
                // 于是不停请求、不停错过 —— 实测这就是「连上了长时间黑屏」的根因。
                if (!_sentKeyFrame)
                {
                    if (stream.Engine.TryGetLatestFull(out var fullDelta, out long fullSeq, out int fw, out int fh) &&
                        fullDelta != null)
                    {
                        var fullPacket = BuildFullFramePacket(fullSeq, fullDelta, effectiveQuality, stream, fw, fh);
                        if (fullPacket != null)
                        {
                            await WebSocketProtocol.WriteFrameAsync(_stream, fullPacket, WebSocketProtocol.OpBinary, _cts.Token)
                                .ConfigureAwait(false);

                            _sentKeyFrame = true;
                            _lastSentSeq = fullSeq;
                            _lastFrameLength = fullDelta.FullJpeg.Length;
                            if (_config.SkipUnchangedFrames) _lastFrameHash = Hash64(fullDelta.FullJpeg);
                            _framesSent++;
                            _fullFramesSent++;
                            _bytesInWindow += fullPacket.Length;

                            if (DebugSend) Log.Write($"[SENDDBG] {Id} SENTKEY seq={fullSeq} {fullPacket.Length >> 10}KB");
                            continue;
                        }
                    }

                    // 引擎还没产出过整帧（刚建流）：要一个，下一轮再来取
                    stream.Engine.RequestKeyFrame();
                    await Task.Delay(30, _cts.Token).ConfigureAwait(false);
                    continue;
                }

                // 兜底看门狗：接入 1.5 秒还一帧都没发出去，就再要一次整帧。
                if (_framesSent == 0 && attachWatch.ElapsedMilliseconds >= 1500)
                {
                    attachWatch.Restart();
                    stream.Engine.RequestKeyFrame();
                    if (DebugSend) Log.Write($"[SENDDBG] {Id} WATCHDOG no frame sent yet -> request keyframe eng={stream.Engine.Sequence}");
                }

                // 4) 取最新一帧的可发送内容（整帧 或 只含变化分块的增量）
                long seq = stream.Engine.Sequence;
                if (seq == _lastSentSeq || !stream.Engine.Active)
                {
                    if (DebugSend) Log.Write($"[SENDDBG] {Id} WAIT eng={seq} sent={_lastSentSeq} subs={stream.Engine.SubscriberCount}");
                    stream.Engine.WaitForFrame(seq, 400);
                    continue;
                }

                if (!stream.Engine.TryGetLatestDelta(out var delta, out seq, out int w, out int h)
                    || delta == null)
                {
                    await Task.Delay(20, _cts.Token).ConfigureAwait(false);
                    continue;
                }

                if (seq == _lastSentSeq) continue;
                if (_lastSentSeq >= 0 && seq - _lastSentSeq > Math.Max(3, _fps)) _framesDropped++;

                // 增量帧是「相对上一帧」的差量。中间只要有一帧没发出去（拥塞丢帧、
                // 或者刚才那条 continue），客户端手里的基准就不是这一帧的前一帧，
                // 贴上去以后「只在被跳过那一帧变化」的地方会一直保留旧像素（花屏/残影），
                // 一直撑到下一个整帧（默认 150 帧 ≈ 7 秒）才恢复。
                // 所以发现跳号就主动要一个整帧，这一帧的增量直接丢弃。
                //
                // !_sentKeyFrame 这一条更硬：客户端还没拿到过整帧（手里没有基准画面）时，
                // 任何增量都不能发。以前只判断了「跳号」，而关键帧请求生效之前引擎可能
                // 又发布了一帧增量（seq 正好 +1），于是新客户端的第一帧就是个增量 ——
                // 它画不出来，就是「连上了却黑屏」，实测 20 轮里能碰到 1 次。
                if (!delta.IsFullFrame && (!_sentKeyFrame || _lastSentSeq < 0 || seq != _lastSentSeq + 1))
                {
                    _resyncKeyFrames++;
                    if (DebugSend) Log.Write($"[SENDDBG] {Id} GAP eng={seq} sent={_lastSentSeq} key={_sentKeyFrame} -> request keyframe");
                    stream.Engine.RequestKeyFrame();
                    _lastSentSeq = seq;
                    continue;
                }

                byte[] packet;

                if (delta.IsFullFrame)
                {
                    // 5a) 关键帧：整帧字节没变就不发（静止桌面省流量）
                    var jpeg = delta.FullJpeg;
                    if (_config.SkipUnchangedFrames && jpeg.Length == _lastFrameLength && jpeg.Length > 0 &&
                        Hash64(jpeg) == _lastFrameHash)
                    {
                        _framesSkipped++;
                        _lastSentSeq = seq;
                        continue;
                    }
                    _lastFrameLength = jpeg.Length;
                    if (_config.SkipUnchangedFrames) _lastFrameHash = Hash64(jpeg);

                    packet = BuildFullFramePacket(seq, delta, effectiveQuality, stream, w, h);
                    _fullFramesSent++;
                    _sentKeyFrame = true;      // 客户端这下有基准画面了，之后才能发增量
                }
                else
                {
                    // 5b) 增量帧：只带变化的分块
                    packet = BuildDeltaPacket(seq, delta, effectiveQuality, stream, w, h);
                    if (packet != null)
                    {
                        _deltaFramesSent++;
                        _tilesSent += delta.Tiles.Count;
                    }
                }

                if (packet == null)
                {
                    if (DebugSend) Log.Write($"[SENDDBG] {Id} NULLPACKET seq={seq} delta={!delta.IsFullFrame}");
                    await Task.Delay(20, _cts.Token).ConfigureAwait(false);
                    continue;
                }

                _lastSentSeq = seq;

                var sendWatch = Stopwatch.StartNew();
                await WebSocketProtocol.WriteFrameAsync(_stream, packet, WebSocketProtocol.OpBinary, _cts.Token)
                    .ConfigureAwait(false);
                sendWatch.Stop();

                _framesSent++;
                _bytesInWindow += packet.Length;

                long now = Environment.TickCount64;
                if (_statTick == 0) _statTick = now;
                long window = now - _statTick;
                if (window >= 1000)
                {
                    _kbps = _bytesInWindow / 1024.0 * 1000.0 / Math.Max(1, window);
                    _bytesInWindow = 0;
                    _statTick = now;

                    // 每 30 秒记一条传输统计，方便确认优化是否生效
                    long watch = now - _lastLogTick;
                    if (watch >= 30000)
                    {
                        _lastLogTick = now;
                        Log.Write($"[传输] {Id} 已发 {_framesSent} 帧（整帧 {_fullFramesSent} / 增量 {_deltaFramesSent}，" +
                                  $"分块 {_tilesSent} 个）/ 跳过 {_framesSkipped} 帧 · 丢掉重复帧 {_framesDropped}" +
                                  $" · 当前 {_kbps:F0} KB/s · 单帧发送 {_sendMs:F0}ms · 抓屏 {stream.Engine.LastCaptureMs:F0}ms" +
                                  $" · 分块比对 {stream.Engine.LastDeltaMs:F0}ms · 画质 {effectiveQuality}" +
                                  ReportDeltaSaving(stream));
                    }
                }

                // 6) 自适应：发送明显变慢说明链路拥塞，降低画质与帧率，慢慢再恢复
                _sendMs = _sendMs <= 0 ? sendWatch.Elapsed.TotalMilliseconds
                                       : _sendMs * 0.7 + sendWatch.Elapsed.TotalMilliseconds * 0.3;

                if (adaptive && stream.Engine is CaptureEngine engine && _framesSent % 8 == 0 &&
                    engine.SubscriberCount <= 1)
                {
                    // 只有一个客户端才自适应：多个客户端共用同一条抓屏流时，
                    // 给一个慢客户端降画质会连带把别人也降了。
                    // 下限 55：宁可掉帧也别把画面糊掉（以前会一路降到 40，清晰度和体验双输）
                    int targetFrameMs = (int)(1000.0 / Math.Max(1, _fps));
                    if (_sendMs > targetFrameMs * 0.8 && effectiveQuality > 55)
                    {
                        effectiveQuality = Math.Max(55, effectiveQuality - 8);
                        engine.SetQuality(effectiveQuality);
                        engine.RequestKeyFrame();   // 画质变了要重发整帧，否则拼出来的画面是花的
                        Log.Write($"链路拥塞（发送 {_sendMs:F0}ms）→ 自动降画质到 {effectiveQuality}");
                    }
                    else if (_sendMs < targetFrameMs * 0.35 && effectiveQuality < _quality)
                    {
                        effectiveQuality = Math.Min(_quality, effectiveQuality + 4);
                        engine.SetQuality(effectiveQuality);
                        engine.RequestKeyFrame();
                    }
                }
            }
        }
        catch (Exception)
        {
            // 断开 / 取消
        }
        finally
        {
            Close();
        }
    }

    /// <summary>把「增量 vs 全发整帧」的对比写进统计日志，方便确认优化效果。</summary>
    private static string ReportDeltaSaving(CaptureStream stream)
    {
        try
        {
            var d = stream.Engine.DeltaStats;
            if (d == null || d.BaselineBytes <= 0) return "";

            double saved = 1.0 - d.SentBytes / (double)d.BaselineBytes;
            return $" · 增量省流量 {saved:P0}（实际 {(d.SentBytes / 1024.0):F0}KB / 若全发整帧 {(d.BaselineBytes / 1024.0):F0}KB）";
        }
        catch
        {
            return "";
        }
    }

    private long _lastFrameLength = -1;
    private ulong _lastFrameHash;
    private long _framesSkipped;
    private long _resyncKeyFrames;
    /// <summary>这条连接是否已经成功发出过整帧（客户端是否已经有基准画面）。</summary>
    private bool _sentKeyFrame;
    private long _fullFramesSent;
    private long _deltaFramesSent;
    private long _tilesSent;
    private double _sendMs;
    private long _lastLogTick = Environment.TickCount64;

    /// <summary>FNV-1a：比 SHA256 快得多，用来判断两帧 JPEG 是否完全相同足够。</summary>
    private static ulong Hash64(byte[] data)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < data.Length; i++)
        {
            h ^= data[i];
            h *= 1099511628211UL;
        }
        return h;
    }

    /// <summary>整帧包：WF01 头 + JPEG（mode = "full"）。</summary>
    private static byte[] BuildFullFramePacket(long seq, DeltaResult delta, int quality,
        CaptureStream stream, int w, int h)
    {
        var jpeg = delta.FullJpeg;
        var meta = new FramePacket.Meta
        {
            w = w, h = h,
            sw = stream.Engine.ScreenWidth, sh = stream.Engine.ScreenHeight,
            q = quality,
            crop = !stream.Engine.Crop.IsEmpty,
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            mode = "full",
            capMs = Math.Round(stream.Engine.LastCaptureMs, 1),
            tile = delta.TileSize,
            tx = delta.TilesX,
            ty = delta.TilesY
        };

        var header = new byte[FramePacket.HeaderSize];
        if (!FramePacket.WriteMetaHeader(header, seq, meta)) return null;

        var packet = new byte[FramePacket.HeaderSize + jpeg.Length];
        Buffer.BlockCopy(header, 0, packet, 0, FramePacket.HeaderSize);
        Buffer.BlockCopy(jpeg, 0, packet, FramePacket.HeaderSize, jpeg.Length);
        return packet;
    }

    /// <summary>增量包：WF01 头 + 分块表 + 各分块 JPEG（mode = "delta"）。</summary>
    private static byte[] BuildDeltaPacket(long seq, DeltaResult delta, int quality,
        CaptureStream stream, int w, int h)
    {
        var meta = new FramePacket.Meta
        {
            w = w, h = h,
            sw = stream.Engine.ScreenWidth, sh = stream.Engine.ScreenHeight,
            q = quality,
            crop = !stream.Engine.Crop.IsEmpty,
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            mode = "delta",
            capMs = Math.Round(stream.Engine.LastCaptureMs, 1),
            tile = delta.TileSize,
            tx = delta.TilesX,
            ty = delta.TilesY
        };

        var header = new byte[FramePacket.HeaderSize];
        if (!FramePacket.WriteMetaHeader(header, seq, meta)) return null;

        int tileHeader = FramePacket.TileTableHeader + delta.Tiles.Count * FramePacket.TileEntrySize;
        int total = FramePacket.HeaderSize + tileHeader;
        foreach (var t in delta.Tiles) total += t.Jpeg.Length;

        var packet = new byte[total];
        Buffer.BlockCopy(header, 0, packet, 0, FramePacket.HeaderSize);

        int p = FramePacket.HeaderSize;
        packet[p] = (byte)'D'; packet[p + 1] = (byte)'T';
        packet[p + 2] = (byte)'0'; packet[p + 3] = (byte)'1';
        p += 4;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(p, 4), delta.Tiles.Count);
        p += 4;

        foreach (var t in delta.Tiles)
        {
            packet[p] = (byte)(t.X >> 8);
            packet[p + 1] = (byte)(t.X & 0xFF);
            packet[p + 2] = (byte)(t.Y >> 8);
            packet[p + 3] = (byte)(t.Y & 0xFF);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(p + 4, 4), (uint)t.Jpeg.Length);
            p += FramePacket.TileEntrySize;
        }

        // 分块表写完必须正好落在数据区起点（这里曾经漏加表项长度，导致后面的拷贝越界）
        if (p != FramePacket.HeaderSize + tileHeader) return null;

        foreach (var t in delta.Tiles)
        {
            Buffer.BlockCopy(t.Jpeg, 0, packet, p, t.Jpeg.Length);
            p += t.Jpeg.Length;
        }

        return packet;
    }

    // ---------------- 接收 ----------------

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var (op, payload) = await WebSocketProtocol.ReadFrameAsync(_stream, _cts.Token).ConfigureAwait(false);

                switch (op)
                {
                    case WebSocketProtocol.OpClose:
                        return;
                    case WebSocketProtocol.OpPing:
                        await WebSocketProtocol.WriteFrameAsync(_stream, payload, WebSocketProtocol.OpPong, _cts.Token)
                            .ConfigureAwait(false);
                        break;
                    case WebSocketProtocol.OpPong:
                        break;
                    case WebSocketProtocol.OpText:
                        HandleText(Encoding.UTF8.GetString(payload));
                        break;
                }
            }
        }
        catch (Exception)
        {
            // 断开
        }
        finally
        {
            Close();
        }
    }

    private void HandleText(string text)
    {
        ClientMessage msg;
        try { msg = JsonSerializer.Deserialize<ClientMessage>(text, JsonOpts); }
        catch { return; }
        if (msg == null) return;

        switch ((msg.Type ?? "").ToLowerInvariant())
        {
            case "hello":
                Kind = (msg.Kind ?? "unknown").ToLowerInvariant();
                ClientName = msg.Name ?? "";
                if (!string.IsNullOrEmpty(ClientName) && ClientName.Length > 40)
                    ClientName = ClientName.Substring(0, 40);
                Log.Write($"客户端接入 [{Kind}] {RemoteAddress} {ClientName}");
                NetworkActivity.Record("已连接", RemoteAddress, $"{Kind} {ClientName}".Trim());
                QueueText(new ServerMessage
                {
                    Type = "welcome",
                    ScreenWidth = User32.GetSystemMetrics(User32.SM_CXVIRTUALSCREEN),
                    ScreenHeight = User32.GetSystemMetrics(User32.SM_CYVIRTUALSCREEN),
                    Quality = _quality,
                    Fps = _fps,
                    MaxWidth = _maxWidth,
                    RemoteControl = _host.RemoteControlEnabled,
                    MachineName = Environment.MachineName,
                    Version = AppConfig.AppVersion
                });
                _host.OnClientSettingsChanged(this);
                break;

            case "quality":
                if (msg.Quality.HasValue)
                {
                    _quality = Math.Clamp(msg.Quality.Value, 20, 95);
                    _config.Quality = _quality;
                }
                if (msg.Fps.HasValue) _fps = Math.Clamp(msg.Fps.Value, 1, 60);
                if (msg.MaxWidth.HasValue) _maxWidth = Math.Clamp(msg.MaxWidth.Value, 200, 7680);
                AttachStream();
                Volatile.Read(ref _streamRef)?.Engine.RequestKeyFrame();
                _host.OnClientSettingsChanged(this);
                break;

            case "crop":
                _crop = (msg.X0 == null && msg.X1 == null) ? Rectangle.Empty : NormalizeCrop(msg);
                AttachStream();
                Volatile.Read(ref _streamRef)?.Engine.RequestKeyFrame();
                QueueText(new ServerMessage { Type = "crop", Cropped = !_crop.IsEmpty });
                _host.OnClientSettingsChanged(this);
                break;

            case "input":
                HandleInput(msg);
                break;

            case "ping":
                QueueText(new ServerMessage
                {
                    Type = "pong",
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
                break;
        }
    }

    private static Rectangle NormalizeCrop(ClientMessage msg)
    {
        double x0 = msg.X0 ?? 0, y0 = msg.Y0 ?? 0, x1 = msg.X1 ?? 0, y1 = msg.Y1 ?? 0;
        if (x1 < x0) (x0, x1) = (x1, x0);
        if (y1 < y0) (y0, y1) = (y1, y0);

        var vs = ScreenEncoder.VirtualScreenBounds();
        int px = (int)Math.Round(vs.X + x0 * vs.Width);
        int py = (int)Math.Round(vs.Y + y0 * vs.Height);
        int pw = (int)Math.Round((x1 - x0) * vs.Width);
        int ph = (int)Math.Round((y1 - y0) * vs.Height);

        pw = Math.Clamp(pw, 32, vs.Width);
        ph = Math.Clamp(ph, 32, vs.Height);

        var r = new Rectangle(px, py, pw, ph);
        r.Intersect(vs);
        if (r.Width >= vs.Width - 4 && r.Height >= vs.Height - 4) return Rectangle.Empty;
        return r;
    }

    private void HandleInput(ClientMessage msg)
    {
        if (!_host.RemoteControlEnabled)
        {
            QueueText(new ServerMessage { Type = "error", Message = "服务端未开启远程控制" });
            return;
        }

        try
        {
            switch ((msg.Kind ?? "").ToLowerInvariant())
            {
                case "move":
                    if (msg.X.HasValue && msg.Y.HasValue)
                        InputInjector.MouseMove(ScreenX(msg.X.Value), ScreenY(msg.Y.Value));
                    break;
                case "down":
                    // 客户端每次都带了坐标：不先移动的话，两次操作之间本机用户（或另一个
                    // 客户端）动过鼠标，这一下就会点到别的窗口上
                    if (msg.X.HasValue && msg.Y.HasValue)
                        InputInjector.MouseMove(ScreenX(msg.X.Value), ScreenY(msg.Y.Value));
                    InputInjector.MouseButton(msg.Button, true);
                    _pressedButtons.Add(string.IsNullOrEmpty(msg.Button) ? "left" : msg.Button);
                    break;
                case "up":
                    if (msg.X.HasValue && msg.Y.HasValue)
                        InputInjector.MouseMove(ScreenX(msg.X.Value), ScreenY(msg.Y.Value));
                    InputInjector.MouseButton(msg.Button, false);
                    _pressedButtons.Remove(string.IsNullOrEmpty(msg.Button) ? "left" : msg.Button);
                    break;
                case "click":
                    InputInjector.MouseMove(ScreenX(msg.X ?? 0), ScreenY(msg.Y ?? 0));
                    InputInjector.MouseButton(msg.Button, true);
                    InputInjector.MouseButton(msg.Button, false);
                    break;
                case "wheel":
                    // 滚轮事件本来是发给「鼠标底下那个窗口」的，所以也要先把光标挪过去
                    if (msg.X.HasValue && msg.Y.HasValue)
                        InputInjector.MouseMove(ScreenX(msg.X.Value), ScreenY(msg.Y.Value));
                    InputInjector.MouseWheel(msg.Delta ?? 0);
                    break;
                case "key":
                    InputInjector.Key(msg.Key, msg.Ctrl == true, msg.Alt == true, msg.Shift == true, msg.Win == true);
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error("处理远程输入失败", ex);
        }
    }

    /// <summary>归一化坐标（0..1，相对当前裁剪画面）→ 屏幕绝对像素坐标。</summary>
    private double ScreenX(double nx)
    {
        var vs = ScreenEncoder.VirtualScreenBounds();
        if (!_crop.IsEmpty) return _crop.X + Math.Clamp(nx, 0, 1) * _crop.Width;
        return vs.X + Math.Clamp(nx, 0, 1) * vs.Width;
    }

    private double ScreenY(double ny)
    {
        var vs = ScreenEncoder.VirtualScreenBounds();
        if (!_crop.IsEmpty) return _crop.Y + Math.Clamp(ny, 0, 1) * _crop.Height;
        return vs.Y + Math.Clamp(ny, 0, 1) * vs.Height;
    }

    public string Describe()
    {
        string who = string.IsNullOrEmpty(ClientName) ? RemoteAddress : $"{ClientName} ({RemoteAddress})";
        string kind = Kind switch
        {
            "pc" => "电脑客户端",
            "mobile" => "手机客户端",
            "web" => "网页客户端",
            _ => "客户端"
        };
        return $"{kind} {who} {_kbps:F0}KB/s";
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        try { _cts.Cancel(); } catch { }
        try { _stream?.Close(); } catch { }
        try { _tcp?.Close(); } catch { }
        DetachStream();
        ReleaseHeldButtons();
        _host.OnClientClosed(this);
    }

    /// <summary>
    /// 客户端断开（正常断开、手机切后台被系统杀掉、Wi-Fi 掉线）时，
    /// 把它按着没松开的鼠标键补一个「松开」。
    /// 不然对方电脑会一直停在「按住左键拖动」的状态：拖窗口、框选停不下来，
    /// 桌面上点一下也变成拖拽。
    /// </summary>
    private void ReleaseHeldButtons()
    {
        if (_pressedButtons.Count == 0) return;
        try
        {
            foreach (var b in _pressedButtons.ToArray())
            {
                try { InputInjector.MouseButton(b, false); } catch { }
            }
            Log.Write($"客户端断开，已释放它按住的鼠标键：{string.Join("、", _pressedButtons)}");
        }
        catch { }
        finally { _pressedButtons.Clear(); }
    }

    private readonly HashSet<string> _pressedButtons = new(StringComparer.OrdinalIgnoreCase);

    public void Dispose()
    {
        Close();
        try { _cts.Dispose(); } catch { }
    }
}
