using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// 抓屏循环：持续把最新一帧放进 Latest 槽位，客户端各自取用（天然丢帧，永不积压）。
/// 只在这条流有客户端时才会抓屏 —— 没人看的时候服务端不做任何事。
/// </summary>
public sealed class CaptureEngine : IDisposable
{
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _signal = new(false);
    private readonly ScreenEncoder _encoder;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private Thread _thread;
    private volatile bool _running;
    private volatile int _subscribers;

    private int _fps = 20;
    private int _maxWidth = 1600;
    private int _quality = 70;
    private Rectangle _crop = Rectangle.Empty;

    private byte[] _latest;
    private DeltaResult _latestDelta;
    private long _seq;
    private volatile bool _forceKeyFrame = true;

    /// <summary>
    /// 是否启用增量（只发变化的 128×128 分块）。关掉后每帧都发整帧。
    /// 用静态字段是为了「所有抓屏流（包括之后新建的）都跟着设置走」——
    /// 之前只设在 CaptureHub 的属性上，新建的流拿不到，开关等于没生效。
    /// </summary>
    public static volatile bool GlobalDeltaEnabled = true;

    /// <summary>
    /// 自动录屏是否开启。开启时每 <see cref="RecordKeyIntervalMs"/> 毫秒强制一张整帧，
    /// 这样发送链路能持续把整帧交给录制器 —— 有人看时录制也是 5fps。
    /// </summary>
    public static volatile bool GlobalRecordWanted;

    /// <summary>录制整帧间隔（200ms = 5fps）。</summary>
    public const int RecordKeyIntervalMs = 200;

    private long _lastRecordKeyMs;
    private readonly DeltaEncoder _delta = new();
    private int _frameW, _frameH, _screenW, _screenH;
    private double _fpsMeasured;
    private long _lastFpsTick;
    private int _framesSinceTick;
    private double _lastCaptureMs;

    public CaptureEngine(int quality, int fps, int maxWidth)
    {
        _fps = fps;
        _maxWidth = maxWidth;
        _quality = quality;
        _encoder = new ScreenEncoder(quality);
        DeltaEncoder.ApplyEnvOverrides(_delta);
    }

    public long Sequence => Interlocked.Read(ref _seq);
    public int FrameWidth => _frameW;
    public int FrameHeight => _frameH;
    public int ScreenWidth => _screenW;
    public int ScreenHeight => _screenH;
    public double MeasuredFps => _fpsMeasured;
    public double LastCaptureMs => _lastCaptureMs;
    public Rectangle Crop => _crop;
    public bool Cropped => !_crop.IsEmpty;
    public int Fps => _fps;
    public int MaxWidth => _maxWidth;
    public bool Active => _subscribers > 0;

    public void Start()
    { using (Watching.Common.Trace.Enter("CaptureEngine.Start")) {
        if (_running) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "watching-capture" };
        try { _thread.Priority = ThreadPriority.AboveNormal; } catch { }
        _thread.Start();
    } }

    public void Subscribe()
    { using (Watching.Common.Trace.Enter("CaptureEngine.Subscribe")) {
        Interlocked.Increment(ref _subscribers);
        _signal.Set();
    } }

    public void Unsubscribe()
    { using (Watching.Common.Trace.Enter("CaptureEngine.Unsubscribe")) {
        if (Interlocked.Decrement(ref _subscribers) < 0) Interlocked.Exchange(ref _subscribers, 0);
    } }

    public void SetQuality(int q)
    { using (Watching.Common.Trace.Enter("CaptureEngine.SetQuality")) {
        _quality = Compat.Clamp(q, 20, 95);
        lock (_gate) _encoder.SetQuality(_quality);
        _forceKeyFrame = true;   // 画质变了必须重发整帧
    } }

    public void SetFps(int f)
    { using (Watching.Common.Trace.Enter("CaptureEngine.SetFps")) {
        _fps = Compat.Clamp(f, 1, 60);
        _signal.Set();
    } }

    public void SetMaxWidth(int w)
    { using (Watching.Common.Trace.Enter("CaptureEngine.SetMaxWidth")) {
        _maxWidth = w <= 0 ? 0 : Compat.Clamp(w, 200, 7680);
        _signal.Set();
    } }

    public void SetCrop(Rectangle crop)
    { using (Watching.Common.Trace.Enter("CaptureEngine.SetCrop")) {
        _crop = crop;
        _signal.Set();
    } }

    /// <summary>是否把鼠标光标画进画面。</summary>
    public void SetDrawCursor(bool enabled)
    { using (Watching.Common.Trace.Enter("CaptureEngine.SetDrawCursor")) {
        lock (_gate) _encoder.DrawCursorEnabled = enabled;
        _forceKeyFrame = true;
    } }

    public bool TryGetLatest(out byte[] jpeg, out long seq, out int w, out int h, out bool cropped)
    { using (Watching.Common.Trace.Enter("CaptureEngine.TryGetLatest")) {
        // 必须和 Publish 用同一把锁读：否则可能拿到「第 N 帧的图 + 第 N+1 帧的宽高」，
        // 改分辨率 / 改画质那一瞬间客户端就会按错误的尺寸去贴画面
        lock (_gate)
        {
            jpeg = _latest;
            seq = _seq;
            w = _frameW;
            h = _frameH;
            cropped = !_crop.IsEmpty;
            return jpeg != null;
        }
    } }

    /// <summary>
    /// 等待比 sinceSeq 更新的一帧，最多等 timeoutMs 毫秒。
    ///
    /// 这里**不能再共用抓屏线程的 _signal**：抓屏线程节流时每轮都会 Reset 它，
    /// 会把发给客户端的唤醒吃掉 —— 结果是发送循环每帧白等满 400ms，
    /// 实测「有动画也只发 0.7fps」。改成短间隔轮询：4ms 一次，代价可以忽略，
    /// 但不再依赖那个被两边争用的事件。
    /// </summary>
    public bool WaitForFrame(long sinceSeq, int timeoutMs)
    {
        if (Interlocked.Read(ref _seq) > sinceSeq) return true;
        if (!Active) return false;

        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (Interlocked.Read(ref _seq) > sinceSeq) return true;
            if (!Active) return false;
            Thread.Sleep(4);
        }
        return Interlocked.Read(ref _seq) > sinceSeq;
    }

    private void Loop()
    {
        Log.Write($"抓屏线程启动 [{_fps}fps 宽度上限={(_maxWidth <= 0 ? "原始" : _maxWidth.ToString())}]");
        while (_running)
        {
            if (_subscribers <= 0)
            {
                // 先清再等：订阅时 Set 才能立刻把这条线程叫醒
                _signal.Reset();
                _signal.Wait(1000);
                _framesSinceTick = 0;
                continue;
            }

            long start = _clock.ElapsedMilliseconds;
            try
            {
                Publish();
            }
            catch (Exception ex)
            {
                Log.Error("抓屏失败", ex);
                _signal.Reset();
                _signal.Wait(500);
                continue;
            }
            long elapsed = _clock.ElapsedMilliseconds - start;
            int target = (int)(1000.0 / Math.Max(1, _fps));
            int wait = target - (int)elapsed;

            // 画面一直没变的时候主动降频轮询：BitBlt 一帧在这个虚拟机上要 60ms，
            // 20fps 空转就是白烧一个多核。改成 5fps 轮询，一旦有变化立刻恢复满帧率。
            // 鼠标光标是画进画面里的，所以动一下鼠标也算「有变化」，不会被拖慢。
            if (_idleStreak >= 3 && wait < IdlePollMs) wait = IdlePollMs;

            _framesSinceTick++;
            long now = _clock.ElapsedMilliseconds;
            if (now - _lastFpsTick >= 1000)
            {
                _fpsMeasured = _framesSinceTick * 1000.0 / Math.Max(1, now - _lastFpsTick);
                _framesSinceTick = 0;
                _lastFpsTick = now;
            }

            // 节流等待：先清再等，保证「订阅 / 请求关键帧 / 改设置」的 Set 能立刻生效。
            // 注意别在没等待的时候 Reset（那会把别人刚发的唤醒吃掉）。
            if (wait > 1)
            {
                _signal.Reset();
                _signal.Wait(wait);
            }
        }
        Log.Write("抓屏线程退出");
    }

    private void Publish()
    { using (Watching.Common.Trace.Enter("CaptureEngine.Publish")) {
        // 先取再清！以前是「用 _forceKeyFrame 处理完这一帧、最后再置 false」，
        // 于是在抓屏 + 编码这段时间里别人请求的关键帧会被这一句覆盖掉，
        // 新接入的客户端就永远等不到基准整帧（桌面不动时干脆一直黑屏）。
        bool forceKeyFrame = _forceKeyFrame;
        _forceKeyFrame = false;

        // 关闭增量时每帧都发整帧（流量大但画面绝对干净，也不用做分块比对）
        if (!GlobalDeltaEnabled) forceKeyFrame = true;

        // 自动录屏要求「有人看也 5fps」：每 200ms 强制产出一张整帧，
        // 发送链路会把这张已编码的整帧交给录制器。代价是每 200ms 多一次整帧编码
        // （约 15ms → 5×15=75ms/s ≈ 7% 单核），换来录制稳定 5fps，客户端也能更快恢复画面。
        if (GlobalRecordWanted && !forceKeyFrame)
        {
            long nowMs = _clock.ElapsedMilliseconds;
            if (nowMs - _lastRecordKeyMs >= RecordKeyIntervalMs)
            {
                forceKeyFrame = true;
                _lastRecordKeyMs = nowMs;
            }
        }

        Rectangle crop;
        int maxWidth;
        lock (_gate)
        {
            crop = _crop;
            maxWidth = _maxWidth;
        }

        var sw = Stopwatch.StartNew();
        int w, h;
        byte[] data;
        bool wantSnapshot = _snapshotWanted > 0;
        if (wantSnapshot) _snapshotWanted = 0;
        try
        {
            // 只有抓图接口真的要图时才顺便编码一次 JPEG；
            // 客户端看到的画面由 DeltaEncoder 自己编码（整帧或变化分块）。
            // 以前这里每帧都白编一张全帧 JPEG，实测占掉整帧耗时的大头。
            data = _encoder.Capture(crop, maxWidth, out w, out h, encodeJpeg: wantSnapshot);
        }
        catch (Exception ex)
        {
            Log.Error("编码失败", ex);
            throw;
        }
        sw.Stop();

        // 分块增量：标出哪些块变了（真正发什么由每个客户端决定）
        DeltaResult delta = null;
        var deltaWatch = Stopwatch.StartNew();
        try
        {
            delta = _delta.Process(_encoder.LastFrameBitmap, _quality, forceKeyFrame,
                _encoder.JpegCodec, _encoder.JpegParams);
        }
        catch (Exception ex)
        {
            Log.Error("增量编码失败（本帧将退化为整帧）", ex);
        }
        deltaWatch.Stop();
        _lastDeltaMs = deltaWatch.Elapsed.TotalMilliseconds;

        var vs = ScreenEncoder.VirtualScreenBounds();

        if (ClientConnection.DebugSend)
            Log.Write($"[ENGDBG] force={forceKeyFrame} full={delta?.IsFullFrame} tiles={delta?.Tiles?.Count} seq={Interlocked.Read(ref _seq)} sinceKey={_delta.FramesSinceKeyFrame}");

        // 画面完全没变化（增量帧且零个块变了）时既不递增序号也不通知客户端，
        // 客户端因此不会收到空帧、也不会误以为有新内容 —— 这就是静态桌面几乎零流量的关键。
        if (delta != null && !delta.IsFullFrame && delta.Tiles.Count == 0)
        {
            lock (_gate)
            {
                // 画面没变化也要把抓图接口要的那张 JPEG 交出去（静止桌面正是最常见的情况）
                if (data != null)
                {
                    _latest = data;
                    Interlocked.Increment(ref _snapVersion);
                }
                _frameW = w;
                _frameH = h;
                _screenW = vs.Width;
                _screenH = vs.Height;
                _lastCaptureMs = sw.Elapsed.TotalMilliseconds;
            }
            _idleStreak++;      // 连续几帧都没变化，就进入降频轮询
            return;
        }

        lock (_gate)
        {
            // 抓图接口要的 JPEG：优先用这次真的编出来的，其次用整帧路径编出来的，
            // 都没有就留着上一次的（抓图接口自己会先要一帧新的）
            if (data != null) _latest = data;
            else if (delta != null && delta.IsFullFrame) _latest = delta.FullJpeg;
            if (wantSnapshot) Interlocked.Increment(ref _snapVersion);

            _idleStreak = 0;    // 有画面变化：立刻回到满帧率

            _latestDelta = delta;
            _frameW = w;
            _frameH = h;
            _screenW = vs.Width;
            _screenH = vs.Height;
            _lastCaptureMs = sw.Elapsed.TotalMilliseconds;
            Interlocked.Increment(ref _seq);

            // 单独留一份「最近一次整帧」。
            // 客户端只看最新一帧，而整帧随时可能被紧接着发布的增量顶掉 ——
            // 新客户端就会不停请求整帧、不停错过，连上后长时间黑屏。
            if (delta != null && delta.IsFullFrame)
            {
                _latestFull = delta;
                _latestFullSeq = _seq;
                _latestFullW = w;
                _latestFullH = h;
            }
        }
        // 这里不再 _signal.Set()：那个事件现在只用来唤醒抓屏线程自己（订阅/请求关键帧），
        // 客户端等新帧改用 WaitForFrame 的短轮询，免得两边的语义互相打架。
    } }

    /// <summary>最近一次整帧（关键帧）的快照，供「还没有基准画面」的客户端直接取用。</summary>
    public bool TryGetLatestFull(out DeltaResult delta, out long seq, out int w, out int h)
    { using (Watching.Common.Trace.Enter("CaptureEngine.TryGetLatestFull")) {
        lock (_gate)
        {
            delta = _latestFull;
            seq = _latestFullSeq;
            w = _latestFullW;
            h = _latestFullH;
            return delta != null;
        }
    } }

    private DeltaResult _latestFull;
    private long _latestFullSeq = -1;
    private int _latestFullW, _latestFullH;

    /// <summary>请求下一次抓屏输出整帧（新客户端接入、改过画质、布局变化等）。</summary>
    public void RequestKeyFrame()
    {
        _forceKeyFrame = true;
        _signal.Set();      // 顺手唤醒抓屏线程：降频轮询期间也要马上响应新客户端
    }

    /// <summary>连续多少帧没有变化（用于降频轮询）。</summary>
    private int _idleStreak;

    /// <summary>空闲时的轮询间隔：5fps。有变化立刻恢复用户设的帧率。</summary>
    private const int IdlePollMs = 200;

    /// <summary>增量编码的累计统计（用于对比省了多少流量）。</summary>
    public DeltaEncoder DeltaStats => _delta;

    /// <summary>最近一次分块比对耗时（毫秒）。</summary>
    public double LastDeltaMs => _lastDeltaMs;

    private double _lastDeltaMs;

    /// <summary>取最新一帧的「可发送内容」（整帧或若干变化分块）。</summary>
    public bool TryGetLatestDelta(out DeltaResult delta, out long seq, out int w, out int h)
    { using (Watching.Common.Trace.Enter("CaptureEngine.TryGetLatestDelta")) {
        // 同样必须在锁里读全，保证 delta / seq / 宽高 是同一帧的
        lock (_gate)
        {
            delta = _latestDelta;
            seq = _seq;
            w = _frameW;
            h = _frameH;
            return delta != null;
        }
    } }

    /// <summary>请求下一次抓屏顺便编码一张 JPEG（HTTP 抓图接口用）。</summary>
    public void RequestSnapshot() => Interlocked.Exchange(ref _snapshotWanted, 1);

    private int _snapshotWanted;

    /// <summary>
    /// 等一张「刚刚抓下来的」JPEG（最多等 timeoutMs）。抓图接口用它，
    /// 这样就不用每帧都白编一张图了。
    /// </summary>
    public byte[] WaitForSnapshot(int timeoutMs = 800)
    {
        long before = Interlocked.Read(ref _snapVersion);
        RequestSnapshot();
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (Interlocked.Read(ref _snapVersion) > before)
            {
                lock (_gate) { return _latest; }
            }
            Thread.Sleep(20);
        }
        lock (_gate) { return _latest; }   // 超时：退回上一张（可能稍旧）
    }

    private long _snapVersion;

    /// <summary>当前订阅数（客户端数）。自适应画质只在只有一个客户端时才敢动，
    /// 否则一个慢客户端会把共享同一条流的其它客户端一起降画质。</summary>
    public int SubscriberCount => _subscribers;

    public void Dispose()
    { using (Watching.Common.Trace.Enter("CaptureEngine.Dispose")) {
        _running = false;
        _signal.Set();

        bool stopped = false;
        try { stopped = _thread == null || _thread.Join(1500); } catch { }

        // 抓屏线程还活着的时候绝不能销毁 _signal / 编码器：
        // 那个线程下一句就是 _signal.Wait/Set，会抛 ObjectDisposedException 把整个进程带走
        try { _delta.Dispose(); } catch { }
        if (stopped)
        {
            try { _encoder.Dispose(); } catch { }
            try { _signal.Dispose(); } catch { }
        }
        else
        {
            Log.Write("抓屏线程 1.5 秒内没退出来，保留资源等它自己结束（避免释放后仍在使用）");
        }
    } }
}

// TracePatch:done
