using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// 把「麦克风」和「系统声音」两路 µ-law 混成一路，实时和录屏都从这里拿。
///
/// 为什么要有它：
///  * 实时监听（/api/audio）、录屏（.wav 边车 / MP4 混流）本来就只要一条 16k 单声道流；
///    混音只做一次，两处自动都带上系统声音，不用各改各的；
///  * 两路采集各自有硬件时钟，块不是严格对齐到达的。混音器按自己的 20ms 时间轴出块，
///    哪一路缺数据就当静音（**绝不阻塞采集线程**），这样混音/录制永远不断流。
///
/// 背压：每路一个有界队列（软上限 120ms、硬上限 1 秒），超了丢最旧的 ——
/// 宁可少听一小段，也不要越积越久变成延迟几秒的「回声」，或者让录屏音画不同步。
///
/// 输出契约和 <see cref="MicCapture"/> / <see cref="SystemAudioCapture"/> 一致：
/// 16 kHz 单声道 µ-law，每 20ms 一包 320 字节。
/// </summary>
public sealed class AudioMixer : IDisposable
{
    private const string Tag = "混音";

    /// <summary>硬上限：每路最多排 50 块（20ms × 50 = 1 秒）。</summary>
    private const int MaxQueued = 50;

    /// <summary>
    /// 软上限：每路最多留 6 块（120ms）。
    /// 麦克风和系统声音各走自己的硬件时钟，和系统时钟总有微小的速率差，
    /// 长时间运行队列会慢慢变长 —— 那意味着实时声音越来越晚、录屏的音画越来越不同步。
    /// 所以超过 120ms 就把最旧的丢掉：宁可丢 20ms，也不要积累成秒级的延迟。
    /// </summary>
    private const int SoftQueued = 6;

    private const int BlockMs = 20;
    private const int BlockBytes = AudioCodec.BlockBytes;

    /// <summary>一次最多补 25 块（500ms）：睡眠 / 挂起回来后别一口气吐几百块。</summary>
    private const int MaxCatchUp = 25;

    private readonly object _gate = new();
    private readonly Queue<byte[]> _micQueue = new(MaxQueued);
    private readonly Queue<byte[]> _sysQueue = new(MaxQueued);
    private readonly byte[] _silence = BuildSilence();

    private Thread _worker;
    private volatile bool _running;
    private volatile bool _recordMicEnabled;

    private long _droppedMic;
    private long _droppedSys;
    private bool _micDropLogged;
    private bool _sysDropLogged;
    private bool _skipLogged;

    /// <summary>
    /// 混好的实时音频（麦克风 + 系统声音）。由 <see cref="ServerHost"/> 订阅后推给
    /// <see cref="AudioHub"/>（/api/audio 的所有监听者）。
    /// 回调在混音线程上，订阅方要快进快出。
    /// </summary>
    public event Action<byte[]> Mixed;

    /// <summary>
    /// 录屏那一份：系统声音 + （<see cref="RecordMicEnabled"/> 为 true 时的）麦克风。
    /// 和 <see cref="Mixed"/> 分开是为了隐私：没勾「录屏同时录麦克风」时，
    /// 哪怕有客户端在听（麦克风正开着），落到磁盘的也只有系统声音。
    /// </summary>
    public event Action<byte[]> RecordMixed;

    /// <summary>
    /// 录屏这一路要不要混麦克风（对应设置里「录屏同时录麦克风声音」）。
    /// 只影响 <see cref="RecordMixed"/>，实时监听永远是「麦克风 + 系统声音」。
    /// </summary>
    public bool RecordMicEnabled
    {
        get => _recordMicEnabled;
        set => _recordMicEnabled = value;
    }

    public bool IsRunning => _running;

    /// <summary>累计丢了多少块（诊断用：不为 0 说明某一侧长期比混音快）。</summary>
    public long DroppedBlocks
    {
        get { lock (_gate) return _droppedMic + _droppedSys; }
    }

    /// <summary>麦克风一路当前排了多少块（诊断用）。</summary>
    public int MicQueueDepth
    {
        get { lock (_gate) return _micQueue.Count; }
    }

    /// <summary>系统声音一路当前排了多少块（诊断用）。</summary>
    public int SystemQueueDepth
    {
        get { lock (_gate) return _sysQueue.Count; }
    }

    // ==================== 输入（采集线程调用，绝不阻塞） ====================

    /// <summary>喂一块麦克风 µ-law（320 字节 / 20ms）。</summary>
    public void PushMic(byte[] ulaw)
    { using (Watching.Common.Trace.Enter("AudioMixer.PushMic")) {
        Push(_micQueue, ulaw, true);
    } }

    /// <summary>喂一块系统声音 µ-law（320 字节 / 20ms）。</summary>
    public void PushSystem(byte[] ulaw)
    { using (Watching.Common.Trace.Enter("AudioMixer.PushSystem")) {
        Push(_sysQueue, ulaw, false);
    } }

    private void Push(Queue<byte[]> queue, byte[] block, bool mic)
    { using (Watching.Common.Trace.Enter("AudioMixer.Push")) {
        if (block == null || block.Length == 0) return;

        lock (_gate)
        {
            while (queue.Count >= MaxQueued)
            {
                queue.Dequeue();
                CountDrop(mic);
            }

            queue.Enqueue(block);

            while (queue.Count > SoftQueued)
            {
                queue.Dequeue();
                CountDrop(mic);
            }
        }
    } }

    private void CountDrop(bool mic)
    { using (Watching.Common.Trace.Enter("AudioMixer.CountDrop")) {
        if (mic)
        {
            _droppedMic++;
            if (_micDropLogged) return;
            _micDropLogged = true;
            Log.Write($"[{Tag}] 麦克风一路积压超过 {SoftQueued * BlockMs}ms，开始丢最旧的块（保住实时性）");
        }
        else
        {
            _droppedSys++;
            if (_sysDropLogged) return;
            _sysDropLogged = true;
            Log.Write($"[{Tag}] 系统声音一路积压超过 {SoftQueued * BlockMs}ms，开始丢最旧的块（保住实时性）");
        }
    } }

    // ==================== 启停 ====================

    /// <summary>启动混音线程（常开：20ms 一拍，没有数据也出静音块）。</summary>
    public void Start()
    { using (Watching.Common.Trace.Enter("AudioMixer.Start")) {
        lock (_gate)
        {
            _running = true;
            if (_worker != null && _worker.IsAlive) return;

            _worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "watching-audiomix",
                Priority = ThreadPriority.AboveNormal
            };

            try { _worker.Start(); }
            catch (Exception ex)
            {
                Log.Write($"[{Tag}] 线程启动失败：{ex.Message}");
                _worker = null;
                _running = false;
            }
        }
    } }

    public void Stop()
    { using (Watching.Common.Trace.Enter("AudioMixer.Stop")) {
        Thread worker;
        lock (_gate)
        {
            _running = false;
            worker = _worker;
        }

        bool exited = true;
        if (worker != null)
        {
            try { exited = worker.Join(800); } catch { exited = false; }
        }

        lock (_gate)
        {
            // 线程可能正卡在写盘的 FileStream 里：没退出来就先留着引用，
            // 免得再 Start() 时并存两条混音线程（同一路声音会被发两遍）
            if (exited || worker == null || !worker.IsAlive) _worker = null;

            _micQueue.Clear();
            _sysQueue.Clear();
        }
    } }

    public void Dispose() { using (Watching.Common.Trace.Enter("AudioMixer.Dispose")) { Stop(); } }

    // ==================== 混音线程 ====================

    private void WorkerLoop()
    {
        // 用 Stopwatch 而不是系统时间：块节奏要稳，系统时间被改/睡眠过也不能乱
        var clock = Stopwatch.StartNew();
        long emitted = 0;          // 从启动到现在一共该发出去多少块（按时间算）
        long startMs = 0;

        while (_running)
        {
            try
            {
                long now = clock.ElapsedMilliseconds;
                long due = (now - startMs) / BlockMs;

                // 睡眠 / 挂起 / 长时间卡顿：时间轴直接追到当前，别补几百块（补了也是一串静音）
                if (due - emitted > MaxCatchUp)
                {
                    if (!_skipLogged)
                    {
                        _skipLogged = true;
                        Log.Write($"[{Tag}] 混音线程落后 {due - emitted} 块（>{(MaxCatchUp * BlockMs)}ms），时间轴直接追到当前");
                    }
                    emitted = due;
                    startMs = now - emitted * BlockMs;
                    due = (now - startMs) / BlockMs;
                }

                while (_running && emitted < due)
                {
                    EmitOne();
                    emitted++;
                }
            }
            catch (Exception ex)
            {
                Log.Write($"[{Tag}] 混音异常：" + ex.Message);
            }

            // 睡到下一块该发的时间点；最多睡一块，Stop() 也能及时退出
            long wait = startMs + (emitted + 1) * BlockMs - clock.ElapsedMilliseconds;
            if (wait < 1) wait = 1;
            if (wait > BlockMs) wait = BlockMs;

            try { Thread.Sleep((int)wait); } catch { }
        }
    }

    /// <summary>出 20ms 的一块：两路各取一块，缺的当静音；每块只解/编码一次。</summary>
    private void EmitOne()
    {
        byte[] mic;
        byte[] sys;
        lock (_gate)
        {
            mic = _micQueue.Count > 0 ? Normalize(_micQueue.Dequeue()) : null;
            sys = _sysQueue.Count > 0 ? Normalize(_sysQueue.Dequeue()) : null;
        }

        byte[] mixed;
        byte[] record;

        if (mic == null && sys == null)
        {
            mixed = _silence;
            record = _silence;
        }
        else if (mic == null)
        {
            // 只有系统声音：µ-law 原样转发，不重新编码（省 CPU、也没量化损失）
            mixed = sys;
            record = sys;
        }
        else if (sys == null)
        {
            mixed = mic;
            record = _recordMicEnabled ? mic : _silence;
        }
        else
        {
            mixed = Mix(mic, sys);
            // 录屏不要麦克风时，录的就是「纯系统声音」那一块，不用再算一遍
            record = _recordMicEnabled ? mixed : sys;
        }

        Raise(Mixed, mixed);
        Raise(RecordMixed, record);
    }

    /// <summary>PCM16 相加 + 限幅 [-32768, 32767] + 重新编码。</summary>
    private static byte[] Mix(byte[] mic, byte[] sys)
    { using (Watching.Common.Trace.Enter("AudioMixer.Mix")) {
        var result = new byte[BlockBytes];
        for (int i = 0; i < BlockBytes; i++)
        {
            int sum = AudioCodec.MuLawDecode(mic[i]) + AudioCodec.MuLawDecode(sys[i]);
            if (sum > 32767) sum = 32767;
            else if (sum < -32768) sum = -32768;
            result[i] = AudioCodec.MuLawEncode((short)sum);
        }
        return result;
    } }

    /// <summary>长度不对的块补齐/截断成 320 字节（尾巴补 µ-law 静音 0xFF），下游永远拿到 320。</summary>
    private static byte[] Normalize(byte[] block)
    { using (Watching.Common.Trace.Enter("AudioMixer.Normalize")) {
        if (block != null && block.Length == BlockBytes) return block;

        var fixedBlock = new byte[BlockBytes];
        for (int i = 0; i < BlockBytes; i++) fixedBlock[i] = 0xFF;

        if (block != null)
        {
            int copy = block.Length < BlockBytes ? block.Length : BlockBytes;
            Buffer.BlockCopy(block, 0, fixedBlock, 0, copy);
        }
        return fixedBlock;
    } }

    private static void Raise(Action<byte[]> handler, byte[] block)
    { using (Watching.Common.Trace.Enter("AudioMixer.Raise")) {
        if (handler == null) return;
        try { handler(block); } catch { }
    } }

    /// <summary>µ-law 的静音不是 0 而是 0xFF（解码出来是 0）。</summary>
    private static byte[] BuildSilence()
    { using (Watching.Common.Trace.Enter("AudioMixer.BuildSilence")) {
        var block = new byte[BlockBytes];
        for (int i = 0; i < BlockBytes; i++) block[i] = 0xFF;
        return block;
    } }
}

// TracePatch:done
