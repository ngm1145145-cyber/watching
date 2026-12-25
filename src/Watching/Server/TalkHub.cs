using System;
using System.Collections.Generic;
using System.Threading;
using Watching.Common;
using Watching.Desktop;

namespace Watching.Server;

/// <summary>
/// 对讲（#19）的服务端中枢：收客户端上行 µ-law → 解码成 PCM16 → 混音 → 播放到本机扬声器。
///
/// 和 <see cref="AudioHub"/> 正好相反：那是「一路采集、分发给多个人听」，这里是
/// 「多个人说、一路播出去」。两端都遵守同一个格式：16 kHz 单声道 µ-law，20ms 一包 320 字节。
///
/// 三条硬规则：
///  * <b>绝不阻塞网络线程</b>：每个会话一个 1 秒有界队列，满了丢最旧的包（和 AudioHub 同款策略）；
///  * <b>关掉就立刻断</b>：<see cref="ApplyOptions"/> 把开关关掉时，现有会话全部置取消位，
///    网络线程读到下一包就收摊、客户端那边写 socket 失败后自己停采集（不会后台偷录）；
///  * <b>播放设备只在有人说话时占着</b>：第一个会话进来才打开，最后一个会话走了就关掉。
///
/// 输出只有一种：<b>播放到服务端本机扬声器</b>。真正的虚拟麦克风需要内核音频驱动，
/// 普通进程造不出来，不做（详见 docs/PLAN-1.1.md）。
/// </summary>
public sealed class TalkHub : IDisposable
{
    private const string Tag = "对讲";

    /// <summary>每个会话最多攒 50 包（1 秒）；再多就丢最旧的。</summary>
    internal const int MaxQueuedBlocks = 50;

    /// <summary>攒满 5 包（100ms）送一次播放器：和 AudioPlayer 的 100ms 缓冲粒度对齐，抖动余量最大。</summary>
    private const int PcmFlushBytes = AudioCodec.BlockSamples * 2 * 5;

    /// <summary>不足 100ms 的尾巴最多再等这么久就送出去，别让声音卡在缓冲里。</summary>
    private const long IdleFlushMs = 120;

    private readonly object _gate = new();

    /// <summary>输出目标（本机扬声器）单独一把锁：混音线程写它的时候，关掉的人要等这一下。</summary>
    private readonly object _sinkGate = new();

    private readonly List<TalkSession> _sessions = new();

    /// <summary>给混音线程看的会话快照（不加锁，避免「join 时持锁」的死角）。</summary>
    private volatile TalkSession[] _snapshot = new TalkSession[0];

    private bool _enabled;

    private SpeakerSink _sink;
    private Thread _worker;
    private volatile bool _running;
    private string _output = "（未开启）";

    private long _totalBlocks;
    private long _totalDropped;

    /// <summary>服务端是否允许客户端对讲（设置里那个开关，默认关）。</summary>
    public bool Enabled { get { lock (_gate) return _enabled; } }

    /// <summary>当前有几个客户端在对讲。</summary>
    public int TalkerCount { get { lock (_gate) return _sessions.Count; } }

    /// <summary>现在到底在往哪儿送（扬声器 / 空闲 / 未开启），给界面显示。</summary>
    public string CurrentOutput { get { lock (_sinkGate) return _output; } }

    /// <summary>累计收到的包数 / 因播不过来丢掉的包数（设置窗口和日志用）。</summary>
    public long TotalBlocks { get { lock (_gate) return _totalBlocks; } }
    public long TotalDropped { get { lock (_gate) return _totalDropped; } }

    // ==================== 设置 ====================

    /// <summary>
    /// 应用设置。关掉开关 → 现有会话立刻作废（播放器句柄必须关掉，硬切会出爆音）。
    /// 输出方式只有「播放到本机扬声器」一种，没有别的可选。
    /// </summary>
    public void ApplyOptions(bool enabled)
    { using (Watching.Common.Trace.Enter("TalkHub.ApplyOptions")) {
        bool needDrop = false;
        string reason = null;

        lock (_gate)
        {
            bool wasEnabled = _enabled;

            _enabled = enabled;

            if (!enabled && wasEnabled)
            {
                needDrop = true;
                reason = "服务端关闭了对讲";
            }

            if (!enabled) CloseSinkLocked("关闭对讲");
            else if (_sink == null)
            {
                lock (_sinkGate) _output = "（空闲，等客户端说话）";
            }
        }

        if (needDrop) DropAllSessions(reason);

        Log.Write($"[{Tag}] 设置已应用：允许={enabled}，输出=本机扬声器");
    } }

    /// <summary>把当前所有会话作废（会话对象上置取消位，网络线程读到下一包就退出）。</summary>
    private void DropAllSessions(string reason)
    { using (Watching.Common.Trace.Enter("TalkHub.DropAllSessions")) {
        TalkSession[] snapshot;
        lock (_gate) snapshot = _snapshot;

        foreach (var s in snapshot)
        {
            try { s.Cancel(); } catch { }
        }

        if (snapshot.Length > 0) Log.Write($"[{Tag}] {reason}：断开 {snapshot.Length} 个正在对讲的客户端");
    } }

    // ==================== 会话 ====================

    /// <summary>
    /// 开一个对讲会话。返回 false 时 <paramref name="error"/> 是给客户端看的拒绝原因
    /// （HTTP 403 + JSON）。第一个会话进来时顺便把扬声器打开。
    /// </summary>
    public bool TryBeginSession(string name, out TalkSession session, out string error)
    { using (Watching.Common.Trace.Enter("TalkHub.TryBeginSession")) {
        session = null;
        error = null;

        lock (_gate)
        {
            if (!_enabled)
            {
                error = "服务端没有开启「允许客户端对讲」（设置 → 对讲）";
                return false;
            }

            if (_sink == null && !OpenSinkLocked(out error)) return false;

            session = new TalkSession(name);
            _sessions.Add(session);
            _snapshot = _sessions.ToArray();
            EnsureWorkerLocked();

            Log.Write($"[{Tag}] 开始对讲：{session.Name}（当前 {_sessions.Count} 个客户端）→ {CurrentOutput}");
        }

        return true;
    } }

    internal void EndSession(TalkSession session)
    { using (Watching.Common.Trace.Enter("TalkHub.EndSession")) {
        if (session == null) return;

        bool last;
        lock (_gate)
        {
            _sessions.Remove(session);
            _snapshot = _sessions.ToArray();
            _totalBlocks += session.Received;
            _totalDropped += session.Dropped;
            last = _sessions.Count == 0;
        }

        double seconds = session.Seconds;
        long inbox = session.Received + session.Dropped;
        double dropRate = inbox <= 0 ? 0 : session.Dropped * 100.0 / inbox;

        Log.Write($"[{Tag}] 结束对讲：{session.Name} 时长 {seconds:0.0} 秒，" +
                  $"收 {session.Received} 包，播放丢 {session.Dropped} 包（{dropRate:0.0}%）");

        if (last)
        {
            lock (_gate)
            {
                StopWorkerLocked();
                CloseSinkLocked("所有人都说完了");
            }
        }
    } }

    private bool OpenSinkLocked(out string error)
    { using (Watching.Common.Trace.Enter("TalkHub.OpenSinkLocked")) {
        error = null;
        lock (_sinkGate)
        {
            try
            {
                // -1 = 系统默认播放设备；打不开会抛异常，由这里转成 403 拒绝
                _sink = new SpeakerSink();
                _output = "本机扬声器（默认播放设备）";
                Log.Write($"[{Tag}] 上行音频播放到本机扬声器（默认播放设备）");
                return true;
            }
            catch (Exception ex)
            {
                _sink = null;
                _output = "（打不开输出设备）";
                error = "服务端打不开播放设备：" + ex.Message;
                Log.Write($"[{Tag}] 打开输出失败：{ex.Message}");
                return false;
            }
        }
    } }

    private void CloseSinkLocked(string why)
    { using (Watching.Common.Trace.Enter("TalkHub.CloseSinkLocked")) {
        lock (_sinkGate)
        {
            var sink = _sink;
            _sink = null;

            if (sink != null)
            {
                try { sink.Close(); } catch { }
                Log.Write($"[{Tag}] 已关闭输出（{why}）：{_output}");
            }

            // 开着的对讲只是「这会儿没人说话」，别显示成「未开启」把人吓一跳
            _output = _enabled ? "（空闲，等客户端说话）" : "（未开启）";
        }
    } }

    private void EnsureWorkerLocked()
    { using (Watching.Common.Trace.Enter("TalkHub.EnsureWorkerLocked")) {
        if (_worker != null) return;

        _running = true;
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "watching-talk",
            Priority = ThreadPriority.AboveNormal
        };
        _worker.Start();
    } }

    private void StopWorkerLocked()
    { using (Watching.Common.Trace.Enter("TalkHub.StopWorkerLocked")) {
        _running = false;
        var worker = _worker;
        _worker = null;
        if (worker == null) return;
        try { worker.Join(800); } catch { }
    } }

    // ==================== 混音 / 播放线程 ====================

    private void WorkerLoop()
    {
        var mix = new int[AudioCodec.BlockSamples];
        var pcm = new byte[PcmFlushBytes];
        int pending = 0;
        long lastDataMs = Compat.NowMs;
        byte[] block;

        while (_running)
        {
            var snapshot = _snapshot;

            bool got = false;
            if (snapshot.Length > 0)
            {
                Array.Clear(mix, 0, mix.Length);

                foreach (var session in snapshot)
                {
                    // 每个会话这一轮只取 1 包：mix 是「同一时刻」的 320 个采样，
                    // 取两包就会把两段不同时间的声音加到一起（时间被压缩 + 削波）。
                    // 追不上就让它排队、满了丢最旧 —— 这也是我们要的背压行为。
                    if (!session.TryTake(out block)) continue;

                    got = true;
                    var pcmBlock = AudioCodec.Decode(block, 0, block.Length);
                    int samples = pcmBlock.Length / 2;
                    if (samples > mix.Length) samples = mix.Length;
                    for (int i = 0; i < samples; i++)
                    {
                        short s = (short)(pcmBlock[i * 2] | (pcmBlock[i * 2 + 1] << 8));
                        mix[i] += s;      // 多人同时说话直接相加（int 不会溢出），送出去前再限幅
                    }
                }
            }

            if (got)
            {
                lastDataMs = Compat.NowMs;

                for (int i = 0; i < AudioCodec.BlockSamples && pending + 2 <= pcm.Length; i++)
                {
                    int v = mix[i];
                    if (v > short.MaxValue) v = short.MaxValue;
                    else if (v < short.MinValue) v = short.MinValue;
                    pcm[pending++] = (byte)(v & 0xFF);
                    pcm[pending++] = (byte)((v >> 8) & 0xFF);
                }

                if (pending >= PcmFlushBytes) pending = Flush(pcm, pending);
                continue;
            }

            // 没数据：把攒了一半的尾巴送出去（延迟优先），然后小睡等下一包
            if (pending > 0 && Compat.NowMs - lastDataMs >= IdleFlushMs) pending = Flush(pcm, pending);

            Thread.Sleep(5);
        }

        if (pending > 0) Flush(pcm, pending);
    }

    /// <summary>把攒好的 PCM 送给输出（阻塞到播放器有空位 = 天然限流）。返回新的 pending（总是 0）。</summary>
    private int Flush(byte[] pcm, int count)
    { using (Watching.Common.Trace.Enter("TalkHub.Flush")) {
        if (count <= 0) return 0;

        bool failed = false;
        string message = null;

        lock (_sinkGate)
        {
            var sink = _sink;
            if (sink == null) return 0;

            try { sink.Write(pcm, count); }
            catch (Exception ex)
            {
                failed = true;
                message = ex.Message;
            }
        }

        if (failed)
        {
            Log.Write($"[{Tag}] 输出失败，停止对讲：" + message);
            // 输出坏了：把所有会话踢掉，别让客户端一直白发
            DropAllSessions("服务端输出故障");
            lock (_gate) CloseSinkLocked("输出故障");
        }
        return 0;
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("TalkHub.Dispose")) {
        DropAllSessions("服务端退出");
        lock (_gate)
        {
            StopWorkerLocked();
            CloseSinkLocked("服务端退出");
            _sessions.Clear();
            _snapshot = new TalkSession[0];
            _enabled = false;
        }
    } }

    // ==================== 输出 ====================

    /// <summary>播放到服务端扬声器：直接复用客户端那套 <see cref="AudioPlayer"/>（服务端工程也编译 Desktop 目录）。</summary>
    private sealed class SpeakerSink
    {
        private readonly AudioPlayer _player;

        public SpeakerSink()
        {
            _player = new AudioPlayer(-1);
        }

        public void Write(byte[] pcm16, int count) { using (Watching.Common.Trace.Enter("TalkHub.Write")) { _player.Write(pcm16, 0, count); } }

        public void Close()
        { using (Watching.Common.Trace.Enter("TalkHub.Close")) {
            try { _player.Stop(); } catch { }
            try { _player.Dispose(); } catch { }
        } }
    }
}

/// <summary>
/// 一个对讲会话的收件箱（有界队列 + 丢最旧），和 <see cref="AudioSubscription"/> 同款策略：
/// 服务端播不过来就丢声音，绝不反过来阻塞网络线程。
/// </summary>
public sealed class TalkSession
{
    private readonly object _gate = new();
    private readonly Queue<byte[]> _queue = new(TalkHub.MaxQueuedBlocks);
    private readonly long _startMs;

    private bool _cancelled;

    internal TalkSession(string name)
    {
        Name = string.IsNullOrWhiteSpace(name) ? "?" : name;
        _startMs = Compat.NowMs;
    }

    /// <summary>谁在说话（客户端给的名字或 IP）。</summary>
    public string Name { get; }

    /// <summary>收到的包数（20ms 一包）。</summary>
    public long Received { get; private set; }

    /// <summary>因为播不过来丢掉的包数。</summary>
    public long Dropped { get; private set; }

    /// <summary>说了多久（秒）。</summary>
    public double Seconds
    {
        get
        {
            long ms = Compat.NowMs - _startMs;
            return ms <= 0 ? 0 : ms / 1000.0;
        }
    }

    /// <summary>true = 服务端已经把这个会话踢掉了（读循环看到它就退出）。</summary>
    public bool Cancelled { get { lock (_gate) return _cancelled; } }

    /// <summary>网络线程每收到一包就丢进来（O(1)，不阻塞）。</summary>
    internal void Push(byte[] block)
    { using (Watching.Common.Trace.Enter("TalkHub.Push")) {
        if (block == null || block.Length == 0) return;

        lock (_gate)
        {
            if (_cancelled) return;
            while (_queue.Count >= TalkHub.MaxQueuedBlocks)
            {
                _queue.Dequeue();
                Dropped++;
            }
            _queue.Enqueue(block);
            Received++;
        }
    } }

    internal bool TryTake(out byte[] block)
    { using (Watching.Common.Trace.Enter("TalkHub.TryTake")) {
        lock (_gate)
        {
            if (_queue.Count > 0)
            {
                block = _queue.Dequeue();
                return true;
            }
        }
        block = null;
        return false;
    } }

    public void Cancel()
    { using (Watching.Common.Trace.Enter("TalkHub.Cancel")) {
        lock (_gate)
        {
            _cancelled = true;
            _queue.Clear();
        }
    } }
}

// TracePatch:done
