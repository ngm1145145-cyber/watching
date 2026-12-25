using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Watching.Common;
using Watching.Server;

namespace Watching.Desktop;

/// <summary>
/// 一场本地录制结束后的结果（给界面提示、给 ffmpeg 转 MP4 用）。
/// </summary>
public sealed class RecordingResult
{
    /// <summary>本场产生的分段文件（按时间先后，完整路径）。</summary>
    public IReadOnlyList<string> Files { get; init; } = Array.Empty<string>();

    /// <summary>最后一段的完整路径。「已保存到 …」提示用它。</summary>
    public string LastFile { get; init; }

    /// <summary>本场一共写了多少字节（跨分段累加）。</summary>
    public long Bytes { get; init; }

    /// <summary>本场一共写了多少帧（都是完整整帧）。</summary>
    public long Frames { get; init; }

    /// <summary>本场实际录制时长（从点「录屏」到点「停止」）。</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>本场平均帧率（帧数 ÷ 实际时长），ffmpeg 转 MP4 时当输入帧率用。</summary>
    public double Fps => Elapsed.TotalSeconds > 0.01 ? Frames / Elapsed.TotalSeconds : 0;
}

/// <summary>
/// 一张「像素快照」（本地补帧用）：UI 线程把当前画面 <c>CopyPixels</c> 进来，
/// 写盘线程把它编码成完整 JPEG 再落盘。缓冲由 <see cref="LocalRecorder"/> 借用/归还，别自己 new。
/// </summary>
public sealed class PixelFrame
{
    /// <summary>裸像素缓冲（归还后会被置 null，别留引用）。</summary>
    public byte[] Buffer { get; set; }

    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>每行字节数（按 <see cref="Format"/> 算出来，CopyPixels 和编码都用它）。</summary>
    public int Stride { get; init; }

    /// <summary>像素格式（直接传 <c>BitmapSource.Format</c>）。</summary>
    public System.Windows.Media.PixelFormat Format { get; init; }
}

/// <summary>
/// #25 客户端本地录屏：把「正在看的画面」录成本地 MJPEG 文件，放在 <c>下载\Watching</c>。
///
/// 思路照服务端 <see cref="Watching.Server.ScreenRecorder"/>，但只保留客户端需要的那一小半：
///  * **不新增服务端逻辑**：所有东西都在客户端做完（服务端一个字节都不用改）；
///  * **每一帧都必须是「能独立播放的完整 JPEG」**（SOI..EOI）：增量帧里装的是「变化分块」的
///    小 JPEG 碎片，直接写进 .mjpg 会把这门格式彻底搞坏，所以分块绝对不落盘。
///  * **两条投帧通道**（这是「录出来不能是幻灯片」的关键）：
///      1. <see cref="Submit"/> —— 服务端发整帧时，原始 JPEG 直接入队写盘：**零成本、零画质损失**；
///      2. <see cref="TryBeginPixels"/> / <see cref="SubmitPixels"/> —— 服务端只发增量分块时，
///         把**已经合成好的完整画面**在 UI 线程抄一份像素进来，由写盘线程编码成完整 JPEG 再写。
///         为什么要这条：服务端默认开增量，整帧只在「首帧 / 跳号 / 变化面积 &gt;45% / 每 150 帧」
///         时才发，静静看文档时十几秒才一张 —— 只写整帧的话录出来就是幻灯片。补帧上限
///         <see cref="MaxEncodeFps"/> fps、画质 <see cref="EncodeQuality"/>，
///         并且**只在上次写帧之后的空隙里补**，服务端整帧够密时几乎不花 CPU。
///  * **分段**：每段 10 分钟或 500MB，谁先到就切新段，文件名 = 段起始本地时间；
///  * **容量**：<c>下载\Watching</c> 里本功能产生的 .mjpg（含同名 .mp4）总量超过 2GB 就删最旧的，
///    只认本功能的文件名格式 —— 用户的截图（.png）和别的文件一根手指都不碰；
///  * **线程安全**：两条投帧通道都只入队（O(1)，有界队列，满了丢最旧），
///    JPEG 编码和写盘都在同一个独立后台线程 + 1 秒刷盘节奏，绝不阻塞 UI 线程和解码线程。
///
/// 写盘队列只有 <see cref="QueueCapacity"/> 帧：录不过来的时候宁可直接丢帧，
/// 也不能让「看画面」这件事跟着卡。
/// </summary>
public sealed class LocalRecorder : IDisposable
{
    // ==================== 参数（#25 定死的几个数） ====================

    /// <summary>每段最多录多久（分钟）。到点切新段。</summary>
    private const int SegmentMinutes = 10;

    /// <summary>每段最大字节数：500MB。和 <see cref="SegmentMinutes"/> 谁先到就先切谁。</summary>
    private const long SegmentMaxBytes = 500L * 1024 * 1024;

    /// <summary><c>下载\Watching</c> 里本功能文件的容量上限：2GB（超了删最旧的段）。</summary>
    private const long TotalMaxBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// 写盘队列长度：满了丢最旧的帧。
    /// 12 帧 ≈ 0.4 秒（30fps）/ 2.4MB，够抹平磁盘抖动，又不至于卡住内存。
    /// </summary>
    private const int QueueCapacity = 12;

    /// <summary>
    /// 服务端整帧的写帧速率上限（#25 允许的上限）：服务端推 60fps 时也最多写 30fps。
    /// 一帧 200KB 的话 60fps = 12MB/s，长时间写盘没必要，30fps 已经足够顺。
    /// （本地补帧那条通道有自己更严的上限，见 <see cref="MaxEncodeFps"/> —— 它要花 CPU 编码。）
    /// </summary>
    private const int MaxWriteFps = 30;

    /// <summary>两次写盘之间的最小间隔（毫秒）。</summary>
    private const int MinWriteIntervalMs = 1000 / MaxWriteFps;

    /// <summary>多久把文件缓冲刷一次（不每帧刷：少一点系统调用，断电最多丢 1 秒）。</summary>
    private const int FlushIntervalMs = 1000;

    /// <summary>停止时等写盘线程收尾的上限（毫秒）。正常情况下队列只有几帧，几毫秒就返回来。</summary>
    private const int StopJoinMs = 4000;

    /// <summary>分段文件名的严格格式（也用它来认「哪些文件是本功能生成的」）。</summary>
    private const string FileNameFormat = "yyyy-MM-dd_HH-mm-ss";

    private const string FileExtension = ".mjpg";

    // ==================== 本地补帧（关键参数，见类注释的「为什么要补」） ====================

    /// <summary>
    /// 本地补帧的 JPEG 画质。服务端整帧用的是客户端画质（默认 75），
    /// 这里低一点：补帧量可能很大，体积优先。60 在文字/图表上仍然清楚。
    /// </summary>
    private const int EncodeQuality = 60;

    /// <summary>
    /// 本地补帧的上限帧率。编码是实打实吃 CPU 的（实测 1600×900 一张约 20~45ms，看机器），
    /// 5fps 和服务端自己录屏用的帧率一档，已经能把「打字 / 滚动」录成正常视频而不是幻灯片；
    /// 画面大幅变化时服务端会直接推整帧（不花 CPU），所以真正用满补帧的都是小改动场景。
    /// </summary>
    private const int MaxEncodeFps = 5;

    /// <summary>两张补帧之间的最小间隔（毫秒）。</summary>
    private const int MinEncodeIntervalMs = 1000 / MaxEncodeFps;

    /// <summary>
    /// 最多几张像素快照同时在「排队 + 编码」（限内存：1600×900×4B ≈ 5.7MB/张）。
    /// 编码跟不上时宁可跳过补帧，也不能把内存堆起来。
    /// </summary>
    private const int MaxPixelFrames = 2;

    /// <summary>空闲缓冲最多留几张，回收给下一场录制用。</summary>
    private const int MaxPooledBuffers = 4;

    // ==================== 状态 ====================

    private readonly object _gate = new();
    private readonly object _fileGate = new();
    private readonly object _poolGate = new();
    private readonly Queue<FrameChunk> _queue = new(QueueCapacity);
    private readonly AutoResetEvent _hasWork = new(false);
    private readonly Stopwatch _clock = new();            // 整场录制（帧率/时长）
    private readonly Stopwatch _segmentClock = new();     // 当前这一段的时长（切段判断）
    private readonly List<string> _segments = new();      // 本场的所有分段
    private readonly List<byte[]> _pixelPool = new();     // 像素快照缓冲池（避免每帧 new 5.7MB）

    private Thread _writer;
    private volatile bool _running;

    private FileStream _file;
    private string _currentPath;
    private long _segmentBytes;
    private long _segmentFrames;
    private long _lastFlushMs;
    private int _segmentWidth;        // 当前分段的画面尺寸（变了要换段，否则同一个 .mjpg 里混两种尺寸）
    private int _segmentHeight;

    private long _totalBytes;
    private long _frames;
    private long _droppedFrames;
    private long _skippedFrames;
    private long _encodedFrames;      // 其中「本地补帧」写出多少张（诊断/日志）
    private long _nextAcceptMs;       // 服务端整帧 30fps 节流的「下一帧最早什么时候能收」
    private long _nextEncodeMs;       // 本地补帧节流（MaxEncodeFps）
    private long _lastWriteMs;        // 上一次真正写出帧的时刻（补帧只填这个之后的时间空隙）
    private long _openBlockedUntilMs; // 写盘连续失败时的冷却：别每帧都去建一个空文件
    private int _pixelBusy;           // 已借出的像素缓冲数（排队中 + 编码中）

    /// <summary>本功能文件所在的文件夹（默认 <c>下载\Watching</c>）。</summary>
    public string Folder { get; }

    /// <summary>是否正在录。</summary>
    public bool IsRecording => _running;

    /// <summary>本场已写出的字节数（界面「已录 12.3 MB」用）。</summary>
    public long TotalBytes => Interlocked.Read(ref _totalBytes);

    /// <summary>本场已写出的帧数。</summary>
    public long Frames => Interlocked.Read(ref _frames);

    /// <summary>本场其中「本地补帧」（服务端只发增量时客户端自己编码）的帧数。</summary>
    public long EncodedFrames => Interlocked.Read(ref _encodedFrames);

    /// <summary>本场实际时长。</summary>
    public TimeSpan Elapsed => _clock.Elapsed;

    /// <summary>当前正在写的文件名（还没开始写第一帧时是 null）。</summary>
    public string CurrentFileName
    {
        get
        {
            string path = _currentPath;
            return string.IsNullOrEmpty(path) ? null : Path.GetFileName(path);
        }
    }

    /// <summary>正在写的那一段已经写了多少字节。</summary>
    public long CurrentSegmentBytes => Interlocked.Read(ref _segmentBytes);

    /// <summary>排队/节流丢掉的帧数（诊断用）。</summary>
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    /// <summary>因为不是完整整帧而被跳过的帧数（delta 帧，诊断用）。</summary>
    public long SkippedFrames => Interlocked.Read(ref _skippedFrames);

    /// <param name="folder">输出目录；不传就是 <c>下载\Watching</c>（见 <see cref="DefaultFolder"/>）。</param>
    public LocalRecorder(string folder = null)
    {
        Folder = string.IsNullOrWhiteSpace(folder) ? DefaultFolder : folder.Trim();
    }

    /// <summary>
    /// 默认输出目录：<c>%UserProfile%\Downloads\Watching</c>（截图也在这个目录里）。
    /// 「下载」不存在时退回「图片」，和服务端/客户端截图那边的规则保持一致。
    /// </summary>
    public static string DefaultFolder
    {
        get
        {
            string root = null;
            try
            {
                string downloads = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                if (Directory.Exists(downloads)) root = downloads;
            }
            catch { }

            if (string.IsNullOrEmpty(root))
            {
                try { root = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures); }
                catch { }
            }

            if (string.IsNullOrEmpty(root)) root = ".";
            return Path.Combine(root, "Watching");
        }
    }

    // ==================== 开始 / 停止 ====================

    /// <summary>开始一场录制。已经在录就直接返回。目录建不出来会抛异常（由界面提示）。</summary>
    public void Start()
    { using (Watching.Common.Trace.Enter("LocalRecorder.Start")) {
        lock (_gate)
        {
            if (_running) return;

            Directory.CreateDirectory(Folder);   // 失败就抛给调用方，不要静默地录一个空

            _segments.Clear();
            _totalBytes = 0;
            _frames = 0;
            _droppedFrames = 0;
            _skippedFrames = 0;
            _encodedFrames = 0;
            Interlocked.Exchange(ref _segmentBytes, 0);
            _segmentFrames = 0;
            _segmentWidth = 0;
            _segmentHeight = 0;
            _currentPath = null;
            Interlocked.Exchange(ref _nextAcceptMs, 0);
            Interlocked.Exchange(ref _nextEncodeMs, 0);
            Interlocked.Exchange(ref _lastWriteMs, 0);
            Interlocked.Exchange(ref _openBlockedUntilMs, 0);

            _clock.Reset();
            _segmentClock.Reset();
            _clock.Start();

            _running = true;
            _writer = new Thread(WriterLoop)
            {
                IsBackground = true,
                Name = "watching-local-recorder",
                Priority = ThreadPriority.BelowNormal      // 不跟解码/渲染抢 CPU
            };
            _writer.Start();
        }

        Log.Write($"[本地录屏] 开始 → {Folder}（每段 {SegmentMinutes} 分钟 / " +
                  $"{SegmentMaxBytes / (1024 * 1024)}MB，总量上限 {TotalMaxBytes / (1024 * 1024 * 1024)}GB；" +
                  $"服务端整帧直写，增量帧本地补帧 ≤{MaxEncodeFps}fps / 画质 {EncodeQuality}）");

        EnforceRetention();
    } }

    /// <summary>
    /// 停止录制并收尾：把队列里剩下的几帧写完、刷盘、关闭文件。
    /// 返回 null 表示本来就没在录。**会在调用线程上等写盘线程最多 <see cref="StopJoinMs"/> 毫秒**
    /// （正常情况是几毫秒），所以退出程序时也能安全地同步调一下。
    /// </summary>
    public RecordingResult Stop()
    { using (Watching.Common.Trace.Enter("LocalRecorder.Stop")) {
        lock (_gate)
        {
            if (!_running) return null;
            _running = false;
        }

        try { _hasWork.Set(); } catch { }

        var writer = _writer;
        _writer = null;
        try { if (writer != null) writer.Join(StopJoinMs); } catch { }

        // 正常情况上一步已经把文件关好了；写盘线程卡在磁盘上（join 超时）时这里兜底再关一次。
        try { CloseSegment("停止录制"); } catch { }

        _clock.Stop();

        var files = SnapshotSegments();
        var result = new RecordingResult
        {
            Files = files,
            LastFile = files.Count > 0 ? files[files.Count - 1] : null,
            Bytes = Interlocked.Read(ref _totalBytes),
            Frames = Interlocked.Read(ref _frames),
            Elapsed = _clock.Elapsed
        };

        EnforceRetention();

        // 停下来了：把像素缓冲池清空（最多 4 张 × 几 MB，不录的时候留着白占内存）。
        try { lock (_poolGate) { _pixelPool.Clear(); } } catch { }

        Log.Write($"[本地录屏] 停止：{files.Count} 段 / {result.Frames} 帧（服务端整帧 {result.Frames - EncodedFrames} + " +
                  $"本地补帧 {EncodedFrames}）/ {FormatMb(result.Bytes)} MB / {FormatClock(result.Elapsed)} / " +
                  $"平均 {result.Fps:F2}fps / 丢帧 {DroppedFrames} / 跳过非整帧 {SkippedFrames}");
        if (result.LastFile != null) Log.Write("[本地录屏] 最后一段：" + result.LastFile);

        return result;
    } }

    /// <summary>退出程序时用：只收尾文件，不做别的（异常吞掉，关窗口过程中不能抛）。</summary>
    public void Dispose()
    { using (Watching.Common.Trace.Enter("LocalRecorder.Dispose")) {
        try { Stop(); } catch (Exception ex) { Log.Write("[本地录屏] 收尾失败（忽略）：" + ex.Message); }
        try { _hasWork.Dispose(); } catch { }
    } }

    // ==================== 收帧（UI 线程调用） ====================

    /// <summary>
    /// 投入一整帧 JPEG（<paramref name="buffer"/> 里从 <paramref name="offset"/> 开始的
    /// <paramref name="length"/> 字节）。**只做入队**，绝不在这里碰磁盘。
    ///
    /// 调用方要保证 buffer 在本帧写盘前不被复用/改写（客户端每帧都是一个新数组，满足）；
    /// delta 分块帧不要传进来（见 <see cref="FrameEventArgs.IsDelta"/>），那是碎片，走
    /// <see cref="TryBeginPixels"/> + <see cref="SubmitPixels"/> 那条路。
    /// </summary>
    public void Submit(byte[] buffer, int offset, int length)
    { using (Watching.Common.Trace.Enter("LocalRecorder.Submit")) {
        if (!_running || buffer == null || length <= 4) return;
        if (offset < 0 || offset + length > buffer.Length) return;

        // 只认完整 JPEG：SOI(FFD8) … EOI(FFD9)。碎片写进 .mjpg 会让整个文件播不出来。
        if (buffer[offset] != 0xFF || buffer[offset + 1] != 0xD8 ||
            buffer[offset + length - 2] != 0xFF || buffer[offset + length - 1] != 0xD9)
        {
            Interlocked.Increment(ref _skippedFrames);
            return;
        }

        // 最多 30fps：超了直接丢（不做抽帧算法，就是简单地把快的那部分丢掉）
        long now = Compat.NowMs;
        if (now < Interlocked.Read(ref _nextAcceptMs))
        {
            Interlocked.Increment(ref _droppedFrames);
            return;
        }
        Interlocked.Exchange(ref _nextAcceptMs, now + MinWriteIntervalMs);

        Enqueue(new FrameChunk { Buffer = buffer, Offset = offset, Length = length });
    } }

    // ==================== 收帧 · 本地补帧通道（UI 线程调用） ====================
    //
    // 服务端只发增量分块时，画面在 FrameClient 里已经合成好了（一整张 BitmapSource）。
    // 这里把它抄成一块裸像素交给写盘线程编码 —— 只在 UI 线程做一次 memcpy，编码在后台。

    /// <summary>
    /// 申请一张像素快照缓冲。返回 null 表示**这一帧不用补**：没在录、补帧已到
    /// <see cref="MaxEncodeFps"/> 上限、上一张还在编码、或者刚写过帧（不重复补）。
    ///
    /// 拿到之后请立刻把画面像素 <c>CopyPixels</c> 进去，然后调 <see cref="SubmitPixels"/>；
    /// 中途失败就调 <see cref="ReleasePixels"/> 还回来（否则缓冲会一直被占着）。
    /// </summary>
    /// <param name="format">像素格式（直接用 <c>BitmapSource.Format</c>，别自己猜）。</param>
    public PixelFrame TryBeginPixels(int width, int height, System.Windows.Media.PixelFormat format)
    { using (Watching.Common.Trace.Enter("LocalRecorder.TryBeginPixels")) {
        if (!_running || width <= 0 || height <= 0) return null;

        int bits = format.BitsPerPixel;
        if (bits <= 0) return null;

        int stride = (width * bits + 7) / 8;
        int need = stride * height;
        if (stride <= 0 || need <= 0) return null;

        long now = Compat.NowMs;

        // 补帧节流：① MaxEncodeFps 上限 ② 只有「上次写帧之后有空隙」才补 ——
        // 服务端整帧来得够密时，这里一次都不会触发，等于不花 CPU。
        if (now < Interlocked.Read(ref _nextEncodeMs)) return null;
        if (now - Interlocked.Read(ref _lastWriteMs) < MinEncodeIntervalMs) return null;

        lock (_poolGate)
        {
            if (_pixelBusy >= MaxPixelFrames) return null;   // 编码跟不上：这一帧就不补了
            _pixelBusy++;
            Interlocked.Exchange(ref _nextEncodeMs, now + MinEncodeIntervalMs);

            // 优先复用池子里够大的那块（录制过程中分辨率不变，基本总是命中）
            for (int i = _pixelPool.Count - 1; i >= 0; i--)
            {
                var pooled = _pixelPool[i];
                if (pooled == null || pooled.Length < need) continue;
                _pixelPool.RemoveAt(i);
                return new PixelFrame
                {
                    Buffer = pooled, Width = width, Height = height, Stride = stride, Format = format
                };
            }
        }

        return new PixelFrame
        {
            Buffer = new byte[need], Width = width, Height = height, Stride = stride, Format = format
        };
    } }

    /// <summary>像素已经抄进 <paramref name="frame"/> 了：交给写盘线程编码 + 写盘（只入队）。</summary>
    public void SubmitPixels(PixelFrame frame)
    { using (Watching.Common.Trace.Enter("LocalRecorder.SubmitPixels")) {
        if (frame == null) return;
        if (!_running)
        {
            ReleasePixels(frame);
            return;
        }
        Enqueue(new FrameChunk { Pixels = frame });
    } }

    /// <summary>把缓冲还给池子（抄像素失败、停止过程中没来得及入队时用）。</summary>
    public void ReleasePixels(PixelFrame frame)
    { using (Watching.Common.Trace.Enter("LocalRecorder.ReleasePixels")) {
        if (frame == null) return;

        // 先取出来再置 null：置 null 是为了「同一个 frame 不重复归还」，
        // 但归还给池子的必须是那块缓冲本身（这里踩过一次，pool 里塞进了 null）。
        var buffer = frame.Buffer;
        if (buffer == null) return;
        frame.Buffer = null;

        lock (_poolGate)
        {
            if (_pixelBusy > 0) _pixelBusy--;
            if (_pixelPool.Count < MaxPooledBuffers) _pixelPool.Add(buffer);
        }
    } }

    /// <summary>入队一帧；队列满了丢最旧（如果丢的是补帧，顺手把它的缓冲收回池子）。</summary>
    private void Enqueue(FrameChunk chunk)
    { using (Watching.Common.Trace.Enter("LocalRecorder.Enqueue")) {
        bool accepted;
        bool hasDropped = false;
        FrameChunk dropped = default;

        lock (_gate)
        {
            accepted = _running;
            if (accepted)
            {
                if (_queue.Count >= QueueCapacity)
                {
                    dropped = _queue.Dequeue();     // 丢最旧的：宁可少录，也不能让队列越积越久
                    hasDropped = true;
                }
                _queue.Enqueue(chunk);
            }
        }

        if (!accepted)
        {
            // 停止过程中到的帧：把借出去的像素缓冲还回去，别漏
            if (chunk.Pixels != null) ReleasePixels(chunk.Pixels);
            return;
        }

        if (hasDropped)
        {
            Interlocked.Increment(ref _droppedFrames);
            if (dropped.Pixels != null) ReleasePixels(dropped.Pixels);
        }

        try { _hasWork.Set(); } catch { }
    } }

    // ==================== 写盘线程 ====================

    private void WriterLoop()
    {
        // 整个循环套一层 try/catch：后台线程上抛出去没人接的异常会直接把进程干掉，
        // 一个「磁盘写不进去」不值得让用户正在看的画面跟着崩掉。
        try
        {
            while (_running)
            {
                if (!_hasWork.WaitOne(200))
                {
                    // 空转兜底：画面静止时不会有新帧来触发切段/刷盘，这里补一刀。
                    try { RotateIfIdle(); } catch { }
                    continue;
                }

                DrainQueue();
            }

            DrainQueue();       // 停止：把队列里剩下的几帧写完
        }
        catch (Exception ex)
        {
            Log.Error("本地录屏：写盘线程异常退出", ex);
        }
        finally
        {
            try { CloseSegment("写盘线程退出"); } catch { }
        }
    }

    private void DrainQueue()
    { using (Watching.Common.Trace.Enter("LocalRecorder.DrainQueue")) {
        FrameChunk chunk;
        while (TryDequeue(out chunk)) WriteFrame(chunk);
    } }

    private bool TryDequeue(out FrameChunk chunk)
    { using (Watching.Common.Trace.Enter("LocalRecorder.TryDequeue")) {
        lock (_gate)
        {
            if (_queue.Count > 0) { chunk = _queue.Dequeue(); return true; }
        }
        chunk = default;
        return false;
    } }

    /// <summary>
    /// 写一帧。两种来源：
    ///  * 服务端整帧（<see cref="FrameChunk.Buffer"/>）：原始 JPEG 直接落盘；
    ///  * 本地补帧（<see cref="FrameChunk.Pixels"/>）：先在这条线程上编码成完整 JPEG 再落盘。
    /// </summary>
    private void WriteFrame(FrameChunk chunk)
    {
        var pixels = chunk.Pixels;

        // 刚刚写盘失败过：冷却几秒再说，否则磁盘满的时候会疯狂往用户目录里建空文件。
        if (Compat.NowMs < Interlocked.Read(ref _openBlockedUntilMs))
        {
            Interlocked.Increment(ref _droppedFrames);
            if (pixels != null) ReleasePixels(pixels);
            return;
        }

        byte[] buffer = chunk.Buffer;
        int offset = chunk.Offset;
        int length = chunk.Length;

        if (pixels != null)
        {
            // 本地补帧：编码成完整 JPEG（JpegBitmapEncoder 对冻结的 BitmapSource 可以在后台线程用）。
            try
            {
                buffer = EncodeJpeg(pixels);
                offset = 0;
                length = buffer?.Length ?? 0;
            }
            finally
            {
                ReleasePixels(pixels);      // 编码完就把缓冲收回池子（不管成不成）
            }

            if (buffer == null || length <= 0) return;
            Interlocked.Increment(ref _encodedFrames);
        }

        if (buffer == null || length <= 0) return;

        // 画面尺寸变了（用户切了「画质」、服务端换了分辨率）：换一个新段。
        // 同一个 .mjpg 里混着两种尺寸的帧，VLC 后半段会花，ffmpeg 转 MP4 直接失败。
        int frameWidth = 0, frameHeight = 0;
        if (pixels != null)
        {
            frameWidth = pixels.Width;
            frameHeight = pixels.Height;
        }
        else
        {
            TryGetJpegSize(buffer, offset, length, out frameWidth, out frameHeight);
        }

        if (_file != null && frameWidth > 0 && frameHeight > 0 &&
            _segmentWidth > 0 && _segmentHeight > 0 &&
            (frameWidth != _segmentWidth || frameHeight != _segmentHeight))
        {
            CloseSegment($"画面尺寸变化（{_segmentWidth}×{_segmentHeight} → {frameWidth}×{frameHeight}）");
        }

        try
        {
            if (_file == null) OpenSegment();
            else if (NeedsRotate(length))
            {
                CloseSegment("到达分段上限（10 分钟 / 500MB）");
                OpenSegment();
            }

            FileStream fs;
            lock (_fileGate) fs = _file;
            if (fs == null) return;

            fs.Write(buffer, offset, length);
            Interlocked.Add(ref _segmentBytes, length);
            Interlocked.Add(ref _totalBytes, length);
            _segmentFrames++;
            Interlocked.Increment(ref _frames);

            // 记住这一段的画面尺寸（第一帧写成功时定下来）
            if (_segmentFrames == 1 && frameWidth > 0 && frameHeight > 0)
            {
                _segmentWidth = frameWidth;
                _segmentHeight = frameHeight;
            }

            long now = Compat.NowMs;
            Interlocked.Exchange(ref _lastWriteMs, now);
            if (now - _lastFlushMs >= FlushIntervalMs)
            {
                _lastFlushMs = now;
                fs.Flush();
            }
        }
        catch (Exception ex)
        {
            // 磁盘满 / 文件被别的程序锁住：记一条，关掉这个坏文件，冷却几秒再重试。
            Log.Write("[本地录屏] 写盘失败：" + ex.Message);
            Interlocked.Exchange(ref _openBlockedUntilMs, Compat.NowMs + 5000);
            try { CloseSegment("写盘异常"); } catch { }
            Interlocked.Increment(ref _droppedFrames);
        }
    }

    /// <summary>
    /// 把一张像素快照编码成完整 JPEG（在写盘线程上跑，不占 UI 线程）。
    /// 用 WPF 自带的 <c>JpegBitmapEncoder</c>：零 NuGet，net48 也有。
    /// </summary>
    private static byte[] EncodeJpeg(PixelFrame frame)
    { using (Watching.Common.Trace.Enter("LocalRecorder.EncodeJpeg")) {
        if (frame == null || frame.Buffer == null || frame.Width <= 0 || frame.Height <= 0) return null;

        try
        {
            var source = System.Windows.Media.Imaging.BitmapSource.Create(
                frame.Width, frame.Height, 96, 96, frame.Format, null, frame.Buffer, frame.Stride);
            source.Freeze();      // 冻结后编码器可以随便用（跨线程也只读不写）

            var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = EncodeQuality };
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));

            using var ms = new MemoryStream(256 * 1024);
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch (Exception ex)
        {
            Log.Write("[本地录屏] 本地补帧编码失败（跳过这一帧）：" + ex.Message);
            return null;
        }
    } }

    /// <summary>
    /// 从 JPEG 头里读出宽高（找到 SOF 标记就够了，一般在前 200 字节内）。
    /// 只用于「画面尺寸变了要不要换段」这一个判断：**解析不出来就返回 false，调用方不要因此做任何事**。
    /// </summary>
    private static bool TryGetJpegSize(byte[] buffer, int offset, int length, out int width, out int height)
    { using (Watching.Common.Trace.Enter("LocalRecorder.TryGetJpegSize")) {
        width = 0;
        height = 0;

        if (buffer == null || length < 24 || offset < 0) return false;

        int limit = offset + length;
        if (limit > buffer.Length) return false;

        int p = offset + 2;                       // 跳过 SOI(FFD8)
        while (p + 8 < limit)
        {
            if (buffer[p] != 0xFF) return false;

            byte marker = buffer[p + 1];
            if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                p += 2;                           // 这些标记没有长度字段
                continue;
            }

            if (marker == 0xD9 || marker == 0xDA) return false;   // EOI / 扫描数据：没见到 SOF

            int segmentLength = (buffer[p + 2] << 8) | buffer[p + 3];
            if (segmentLength < 2) return false;

            // SOF0..SOF15，去掉 C4(DHT) / C8(JPG) / CC(DAC) 三个不是 SOF 的
            bool isSof = marker >= 0xC0 && marker <= 0xCF &&
                         marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
            if (isSof)
            {
                if (p + 9 >= limit) return false;
                height = (buffer[p + 5] << 8) | buffer[p + 6];
                width = (buffer[p + 7] << 8) | buffer[p + 8];
                return width > 0 && height > 0;
            }

            p += 2 + segmentLength;
        }

        return false;
    } }

    /// <summary>这一段是不是该换了（字节到 500MB 或时长到 10 分钟）。</summary>
    private bool NeedsRotate(int nextLength)
    { using (Watching.Common.Trace.Enter("LocalRecorder.NeedsRotate")) {
        if (_segmentFrames > 0 && Interlocked.Read(ref _segmentBytes) + nextLength > SegmentMaxBytes) return true;
        return _segmentClock.Elapsed.TotalMinutes >= SegmentMinutes;
    } }

    /// <summary>空闲轮询里的切段兜底（静止画面不会有新帧来触发）。</summary>
    private void RotateIfIdle()
    { using (Watching.Common.Trace.Enter("LocalRecorder.RotateIfIdle")) {
        if (_file == null || _segmentFrames <= 0) return;
        if (_segmentClock.Elapsed.TotalMinutes < SegmentMinutes) return;
        CloseSegment("到达分段时长（10 分钟）");
    } }

    /// <summary>开一个新分段（文件名 = 段起始本地时间，重名自动加序号）。</summary>
    private void OpenSegment()
    { using (Watching.Common.Trace.Enter("LocalRecorder.OpenSegment")) {
        string path = null;
        FileStream fs = null;
        try
        {
            Directory.CreateDirectory(Folder);
            path = BuildUniquePath();
            fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 256 * 1024);

            lock (_fileGate) { _file = fs; _currentPath = path; }
            fs = null;                                  // 所有权已经交给 _file，这里别再 Dispose 一遍
            Interlocked.Exchange(ref _segmentBytes, 0);
            _segmentFrames = 0;
            _segmentWidth = 0;
            _segmentHeight = 0;
            _lastFlushMs = Compat.NowMs;
            _segmentClock.Reset();
            _segmentClock.Start();

            lock (_gate) _segments.Add(path);
            Log.Write("[本地录屏] 开始写入 " + path);

            // 开新段前先按 2GB 上限腾地方（正在写的这一段不会被删）。
            EnforceRetention();
        }
        catch (Exception ex)
        {
            Log.Error("本地录屏：创建分段文件失败（这一段先不录）", ex);
            Interlocked.Exchange(ref _openBlockedUntilMs, Compat.NowMs + 5000);

            try { fs?.Dispose(); } catch { }

            FileStream opened;
            lock (_fileGate) { opened = _file; _file = null; _currentPath = null; }
            try { opened?.Dispose(); } catch { }

            // 刚建出来还没写进去的空文件不留垃圾
            if (!string.IsNullOrEmpty(path))
            {
                try { File.Delete(path); } catch { }
                lock (_gate) _segments.Remove(path);
            }
        }
    } }

    /// <summary>收尾当前分段：刷盘 + 关闭（等下一帧真的来了再开新段，不建空文件）。</summary>
    private void CloseSegment(string reason)
    { using (Watching.Common.Trace.Enter("LocalRecorder.CloseSegment")) {
        FileStream fs;
        string path;
        lock (_fileGate)
        {
            fs = _file;
            path = _currentPath;
            _file = null;
            _currentPath = null;
        }

        long bytes = Interlocked.Read(ref _segmentBytes);
        long frames = _segmentFrames;
        Interlocked.Exchange(ref _segmentBytes, 0);
        _segmentFrames = 0;
        _segmentWidth = 0;      // 下一段重新按第一帧定尺寸
        _segmentHeight = 0;
        _segmentClock.Reset();

        if (fs == null) return;

        try { fs.Flush(); } catch { }
        try { fs.Dispose(); } catch { }

        if (string.IsNullOrEmpty(path)) return;

        if (bytes <= 0)
        {
            // 一帧都没写成功（磁盘满/没权限）：别在用户的「下载」里留 0 字节垃圾
            try { File.Delete(path); } catch { }
            lock (_gate) _segments.Remove(path);
            return;
        }

        Log.Write($"[本地录屏] 收尾 {Path.GetFileName(path)}（{FormatMb(bytes)} MB / {frames} 帧 / {reason}）");
    } }

    private List<string> SnapshotSegments()
    {
        lock (_gate) return new List<string>(_segments);
    }

    // ==================== 文件名 / 容量 ====================

    /// <summary>段文件名：<c>yyyy-MM-dd_HH-mm-ss.mjpg</c>；已经存在就加 <c>-2</c>、<c>-3</c>…（绝不覆盖）。</summary>
    private string BuildUniquePath()
    { using (Watching.Common.Trace.Enter("LocalRecorder.BuildUniquePath")) {
        string stamp = DateTime.Now.ToString(FileNameFormat, CultureInfo.InvariantCulture);
        string path = Path.Combine(Folder, stamp + FileExtension);

        for (int i = 2; i <= 99 && File.Exists(path); i++)
            path = Path.Combine(Folder, stamp + "-" + i.ToString(CultureInfo.InvariantCulture) + FileExtension);

        return path;
    } }

    /// <summary>
    /// 这个文件名是不是本功能产生的分段（<c>yyyy-MM-dd_HH-mm-ss.mjpg</c>，允许 <c>-N</c> 重名后缀）。
    /// 只删认得出的文件 —— 用户的截图/别的 .mjpg 一律不碰。
    /// </summary>
    private static bool TryParseSegmentStamp(string fileName, out DateTime stamp)
    { using (Watching.Common.Trace.Enter("LocalRecorder.TryParseSegmentStamp")) {
        stamp = default;

        string name = Path.GetFileName(fileName);
        if (string.IsNullOrEmpty(name)) return false;
        if (!name.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase)) return false;

        string core = name.Substring(0, name.Length - FileExtension.Length);
        if (core.Length < FileNameFormat.Length) return false;

        if (!DateTime.TryParseExact(core.Substring(0, FileNameFormat.Length), FileNameFormat,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out stamp))
            return false;

        // 后缀只允许是「-数字」
        if (core.Length == FileNameFormat.Length) return true;
        if (core[FileNameFormat.Length] != '-') return false;
        for (int i = FileNameFormat.Length + 1; i < core.Length; i++)
            if (core[i] < '0' || core[i] > '9') return false;
        return core.Length > FileNameFormat.Length + 1;
    } }

    /// <summary>
    /// 容量控制：<see cref="Folder"/> 里本功能产生的 .mjpg（连同同名 .mp4）总量超过 2GB 就删最旧的段。
    /// 正在写的那一段永远不删。
    /// </summary>
    public void EnforceRetention()
    { using (Watching.Common.Trace.Enter("LocalRecorder.EnforceRetention")) {
        try
        {
            var dir = new DirectoryInfo(Folder);
            if (!dir.Exists) return;

            var entries = new List<SegmentFile>();
            long total = 0;

            foreach (var mjpg in dir.GetFiles("*" + FileExtension))
            {
                if (!TryParseSegmentStamp(mjpg.Name, out var stamp)) continue;   // 不是本功能的文件：跳过

                long size = SafeLength(mjpg.FullName);
                size += SafeLength(Path.ChangeExtension(mjpg.FullName, ".mp4"));

                entries.Add(new SegmentFile { Mjpg = mjpg, Stamp = stamp, Size = size });
                total += size;
            }

            if (total <= TotalMaxBytes) return;

            entries.Sort((a, b) => a.Stamp.CompareTo(b.Stamp));   // 最旧的在前面

            foreach (var entry in entries)
            {
                if (total <= TotalMaxBytes) break;
                if (IsCurrent(entry.Mjpg.FullName)) continue;      // 正在写的这一段不删

                try
                {
                    entry.Mjpg.Delete();
                    total -= entry.Size;

                    string mp4 = Path.ChangeExtension(entry.Mjpg.FullName, ".mp4");
                    try { if (File.Exists(mp4)) File.Delete(mp4); } catch { }

                    Log.Write($"[本地录屏] 超过 {TotalMaxBytes / (1024 * 1024 * 1024)}GB 上限，删除最旧的段：{entry.Mjpg.Name}");
                }
                catch (Exception ex)
                {
                    // 被别的程序占用（比如正在被 ffmpeg 转/被播放器打开）：跳过，下次再试
                    Log.Write("[本地录屏] 删旧段失败（忽略）：" + entry.Mjpg.Name + " · " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write("[本地录屏] 清理旧文件失败（忽略）：" + ex.Message);
        }
    } }

    private bool IsCurrent(string fullPath)
    { using (Watching.Common.Trace.Enter("LocalRecorder.IsCurrent")) {
        string current = _currentPath;
        return !string.IsNullOrEmpty(current) &&
               string.Equals(current, fullPath, StringComparison.OrdinalIgnoreCase);
    } }

    private static long SafeLength(string path)
    { using (Watching.Common.Trace.Enter("LocalRecorder.SafeLength")) {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch { return 0; }
    } }

    // ==================== 可选的 ffmpeg → MP4 ====================

    private static bool _ffmpegLogged;

    /// <summary>
    /// 停止录制后，用**后台线程**把 .mjpg 转成同名 .mp4（H.264 / yuv420p / CRF 23）。
    /// 转完 **保留 .mjpg**（用户可能要原始帧）。
    ///
    /// 程序目录里没有 ffmpeg.exe（或 <c>ffmpeg\x64\ffmpeg.exe</c>）时**什么都不做、不报错**，
    /// 只在日志里记一次。查找逻辑直接复用服务端的 <see cref="FfmpegTool"/>，不重复写一份。
    /// </summary>
    /// <param name="mjpgFiles">要转的分段（一般是 <see cref="RecordingResult.Files"/>）。</param>
    /// <param name="fps">平均帧率（用实际时长算出来的，见 <see cref="RecordingResult.Fps"/>）。</param>
    /// <param name="onFinished">转完后在后台线程上回调一句结果；没转（没 ffmpeg）时传 null。</param>
    public static void ConvertToMp4InBackground(IReadOnlyList<string> mjpgFiles, double fps, Action<string> onFinished)
    { using (Watching.Common.Trace.Enter("LocalRecorder.ConvertToMp4InBackground")) {
        if (mjpgFiles == null || mjpgFiles.Count == 0)
        {
            onFinished?.Invoke(null);
            return;
        }

        // 复制一份参数，避免调用方的列表在后台线程里被改
        var files = new List<string>(mjpgFiles);

        Task.Run(() =>
        {
            string summary = null;
            try
            {
                if (!FfmpegTool.Available)
                {
                    if (!_ffmpegLogged)
                    {
                        _ffmpegLogged = true;
                        Log.Write("[本地录屏] 没找到 ffmpeg.exe，跳过 MP4 转换（只保留 .mjpg）。" +
                                  "把 ffmpeg.exe 放到程序目录或 ffmpeg\\x64 子目录即可开启。");
                    }
                    onFinished?.Invoke(null);
                    return;
                }

                int made = 0, failed = 0;
                foreach (var mjpg in files)
                {
                    if (string.IsNullOrEmpty(mjpg) || !File.Exists(mjpg)) continue;
                    if (ConvertOne(mjpg, fps, out string error)) made++;
                    else
                    {
                        failed++;
                        Log.Write("[本地录屏] MP4 转换失败：" + Path.GetFileName(mjpg) +
                                  (string.IsNullOrEmpty(error) ? "" : " :: " + error));
                    }
                }

                if (made > 0) summary = $"已生成 MP4（{made} 个），原始 .mjpg 也保留着";
                else if (failed > 0) summary = "MP4 转换失败，已保留 .mjpg";
            }
            catch (Exception ex)
            {
                Log.Error("本地录屏：MP4 转换异常（已保留 .mjpg）", ex);
            }

            try { onFinished?.Invoke(summary); } catch { }
        });
    } }

    /// <summary>转一个分段。返回是否真的生成了 .mp4。</summary>
    private static bool ConvertOne(string mjpgPath, double fps, out string error)
    { using (Watching.Common.Trace.Enter("LocalRecorder.ConvertOne")) {
        error = "";
        string mp4Path = Path.ChangeExtension(mjpgPath, ".mp4");

        long size = SafeLength(mjpgPath);
        if (size <= 0) { error = "空文件"; return false; }

        // 帧率按实际录到的算（录制期间可能被 30fps 上限/网络丢帧影响），夹在 0.1~60 之间。
        double rate = Compat.Clamp(fps, 0.1, 60.0);
        string rateText = rate.ToString("0.###", CultureInfo.InvariantCulture);

        // 500MB 的段在慢机器上可能转几分钟，超时按体积估：1MB ≈ 3 秒，最少 2 分钟，最多 30 分钟。
        int timeoutMs = Compat.Clamp((int)(size / (1024 * 1024) * 3000), 120000, 30 * 60 * 1000);

        string args = "-y -hide_banner -loglevel error -nostdin " +
                      "-framerate " + rateText + " -i \"" + mjpgPath + "\" " +
                      "-an -c:v libx264 -preset veryfast -crf 23 -pix_fmt yuv420p " +
                      "\"" + mp4Path + "\"";

        int code = FfmpegTool.Run(args, timeoutMs, out error);
        if (code == 0 && File.Exists(mp4Path))
        {
            Log.Write("[本地录屏] 已生成 MP4：" + mp4Path + $"（{rateText}fps，CRF 23）");
            return true;
        }

        // 失败时别把半截 .mp4 留在目录里（用户会以为转换成功了）
        try { if (File.Exists(mp4Path)) File.Delete(mp4Path); } catch { }

        if (string.IsNullOrEmpty(error)) error = "ffmpeg 退出码 " + code;
        return false;
    } }

    // ==================== 格式化（界面也用） ====================

    /// <summary>字节 → 「12.3」（MB，一位小数）。</summary>
    public static string FormatMb(long bytes)
        { using (Watching.Common.Trace.Enter("LocalRecorder.FormatMb")) { return (bytes / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture); } }

    /// <summary>时长 → 「00:01:32」。</summary>
    public static string FormatClock(TimeSpan elapsed)
    { using (Watching.Common.Trace.Enter("LocalRecorder.FormatClock")) {
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}",
            (int)elapsed.TotalHours, elapsed.Minutes, elapsed.Seconds);
    } }

    // ==================== 内部类型 ====================

    /// <summary>
    /// 队列里的一帧。两种形态二选一：
    ///  * <see cref="Buffer"/> != null：服务端给的完整 JPEG，从 <see cref="Offset"/> 开始的 <see cref="Length"/> 字节；
    ///  * <see cref="Pixels"/> != null：本地补帧的像素快照，等写盘线程编码。
    /// </summary>
    private struct FrameChunk
    {
        public byte[] Buffer;
        public int Offset;
        public int Length;
        public PixelFrame Pixels;
    }

    /// <summary>容量控制用的一个分段（.mjpg + 同名 .mp4）。</summary>
    private sealed class SegmentFile
    {
        public FileInfo Mjpg;
        public DateTime Stamp;
        public long Size;
    }
}

// TracePatch:done
