using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// 服务端自动录屏（MJPEG，每小时一个文件）。
///
/// 设计要点（见 docs/PLAN-1.1.md）：
///  * **有客户端在看时**：由发送链路把「已经编码好的整帧 JPEG」通过 <see cref="Submit"/> 丢进来，
///    这里只做拼接 + 写盘 —— 额外抓屏开销 **0**。
///  * **没人在看时**：由 <see cref="IdleTick"/> 驱动的 5fps 低频抓屏把帧丢进来（抓屏成本 ≈30% 单核）。
///  * 客户端查看录屏期间**照常录制**：查看只读文件，与这里完全独立。
///
/// 写盘在独立线程 + 有界队列：队列满了丢最旧的帧，绝不阻塞抓屏/发送线程。
/// </summary>
public sealed class ScreenRecorder : IDisposable
{
    private const int QueueCapacity = 8;

    private readonly object _gate = new();
    private readonly Queue<byte[]> _queue = new(QueueCapacity);
    private readonly AutoResetEvent _hasWork = new(false);
    private readonly Thread _writer;
    private string _dir;

    /// <summary>多文件夹（#1）：主 + 多个备用，各自上限。空 = 只用 _dir。</summary>
    private readonly object _foldersGate = new();
    private List<(string path, double maxGB)> _folders = new List<(string, double)>();
    private readonly int _maxFps;

    private volatile bool _running = true;
    private FileStream _file;
    private volatile string _currentName;
    private DateTime _currentSegmentStart = DateTime.MinValue;
    private long _currentBytes;
    private int _currentFrames;
    private DateTime _currentStart = DateTime.UtcNow;
    private DateTime _lastWrite = DateTime.UtcNow;
    private long _droppedFrames;

    // 分段与容量：每 _segmentSeconds 秒换一段，总大小不超过 _maxGB
    private int _segmentSeconds = 300;      // 默认 5 分钟一段（可改）
    private double _maxGB = 2;
    private int _keepMinutes;
    private int _keepDays;

    // 画面没变化就不重复写
    private long _lastFrameHash;

    // ==================== #11 录屏体积优化：写帧速率上限 ====================
    // 有人看的时候，发送链路每 200ms 会把「已编码整帧」丢进 Submit，之前这里**无条件**收，
    // 于是「客户端在看着一块会动的画面」= 5fps 满帧写盘，而且用的是客户端画质
    // （默认 75，比录制画质 50 高），这是 200~400MB/5min 的主要来源之一。
    //
    // 现在按「录制帧率」钳一下 Submit（= 有人在看那条路）：没人看的那条路（IdleTick）
    // 本来就按 RecordIdleFps 采样、自己就是节流器，所以**不受**这个上限约束
    // （否则录制帧率调到 10fps 也会被削成 5fps）。
    // 200ms 是下限：发送链路最快也就 200ms 产出一张整帧（CaptureEngine.RecordKeyIntervalMs），
    // 再快也没有新画面，所以绝不允许把上限调到比它还快。
    private const int MinWriteIntervalMs = 200;

    /// <summary>
    /// 节流的容差：发送链路的节奏正好是 200ms，抖动几毫秒不该算「超速」，
    /// 否则正常的 5fps 会被误判成一帧丢一帧（变成 ~2.5fps）。
    /// </summary>
    private const int WriteCapToleranceMs = 20;

    private int _submitCapMs = MinWriteIntervalMs;
    private long _nextAcceptMs;

    // ==================== MP4 / MKV（ffmpeg 实时编码） ====================
    private SegmentVideoEncoder _encoder;
    private string _encoderTemp;
    private readonly Queue<(string temp, string segment)> _muxQueue = new();
    private readonly Thread _muxThread;
    private readonly AutoResetEvent _muxWork = new(false);

    /// <summary>补帧喂给编码器的帧率（跟录制帧率一致）。</summary>
    public int VideoFps { get; set; } = 5;

    private volatile byte[] _lastFrame;
    private readonly Thread _feedThread;

    /// <summary>是否同时录 MP4（由 ServerHost 从设置里同步过来）。</summary>
    public bool Mp4Enabled { get; set; }
    public int Mp4Crf { get; set; } = 23;

    // 麦克风音频边车：<分段>.wav（µ-law）
    private readonly object _audioGate = new();
    private FileStream _wav;
    private string _wavPath;
    private long _wavBytes;

    /// <summary>每写一帧后回调（用于界面/日志统计），参数：累计帧数。</summary>
    public event Action<long> FrameWritten;

    /// <summary>
    /// 是否真的在录。服务端没勾「自动录屏」时这个对象照样存在（历史录屏还能看/删），
    /// 但一律不接收新帧 —— 否则「没开录制却在偷偷写盘」是最坏的隐私事故。
    /// </summary>
    public bool CaptureEnabled { get; set; }

    /// <summary>每段录多久（分钟）。到点自动开新段，老段按容量/时间清掉。</summary>
    public int SegmentMinutes
    {
        get { return Math.Max(1, _segmentSeconds / 60); }
        set { _segmentSeconds = Compat.Clamp(value, 1, 60) * 60; }
    }

    /// <summary>容量上限（GB）、按分钟保留（0 = 不按时间清理）、保留天数。</summary>
    public void Configure(double maxGB, int keepMinutes, int keepDays)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.Configure")) {
        _maxGB = maxGB < 0.2 ? 0.2 : maxGB;
        _keepMinutes = keepMinutes < 0 ? 0 : keepMinutes;
        _keepDays = keepDays < 0 ? 0 : keepDays;
    } }

    public ScreenRecorder(string directory = null, int maxFps = 30)
    {
        _dir = directory ?? RecordingDirectory;
        _maxFps = Compat.Clamp(maxFps, 1, 60);
        Directory.CreateDirectory(_dir);
        CleanupStaleTempFiles();

        _writer = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "watching-recorder",
            Priority = ThreadPriority.BelowNormal    // 不跟抓屏/发送抢 CPU
        };
        _writer.Start();

        _muxThread = new Thread(MuxLoop)
        {
            IsBackground = true,
            Name = "watching-mux",
            Priority = ThreadPriority.BelowNormal
        };
        _muxThread.Start();

        // 固定帧率补帧：画面静止也按时钟喂帧，保证 MP4/MKV 时长 = 真实录制时长
        _feedThread = new Thread(FeedLoop)
        {
            IsBackground = true,
            Name = "watching-encode-feed",
            Priority = ThreadPriority.BelowNormal
        };
        _feedThread.Start();
    }

    private void FeedLoop()
    {
        while (_running)
        {
            try
            {
                var encoder = _encoder;
                var frame = _lastFrame;
                if (encoder != null && frame != null) encoder.Write(frame);

                int fps = Compat.Clamp(VideoFps, 1, 30);
                Thread.Sleep(Math.Max(20, 1000 / fps));
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>
    /// 清理上次没跑完的编码临时文件（.h264.tmp.mkv）：
    /// 进程被强杀/断电时混流任务会丢，这些临时文件就没用了。
    /// </summary>
    private void CleanupStaleTempFiles()
    { using (Watching.Common.Trace.Enter("ScreenRecorder.CleanupStaleTempFiles")) {
        try
        {
            foreach (var temp in Directory.EnumerateFiles(_dir, "*.h264.tmp.mp4"))
                TryDeleteTemp(temp);
            foreach (var temp in Directory.EnumerateFiles(_dir, "*.h264.tmp.mkv"))
                TryDeleteTemp(temp);
        }
        catch { }
    } }

    private static void TryDeleteTemp(string path)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.TryDeleteTemp")) {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && (DateTime.UtcNow - info.LastWriteTimeUtc).TotalMinutes > 1)
            {
                info.Delete();
                Log.Write("[录屏] 清理残留下载临时文件：" + info.Name);
            }
        }
        catch { }
    } }

    /// <summary>录屏目录（默认）：程序同目录下的 recordings —— 不再使用 %AppData%。
    /// 注意：旧版本默认是 %AppData%\Watching\recordings，1.0.22 起彻底移除该行为。</summary>
    public static string RecordingDirectory =>
        Path.Combine(AppContext.BaseDirectory, "recordings");

    /// <summary>录屏目录（不要叫 Directory，会把 System.IO.Directory 遮住）。</summary>
    public string Folder => _dir;

    /// <summary>
    /// 投入一帧 JPEG（必须是完整一张图：以 FFD8 开头、FFD9 结尾）。
    /// 有客户端在看时，发送链路把整帧丢进来，这里不产生任何额外抓屏。
    /// **受「录制帧率」节流**（#11）：见 <see cref="Accept"/> 的 applyRateCap。
    /// </summary>
    public void Submit(byte[] jpeg)
    {
        // #12 函数级日志（仅 --debug；未启用时 Enter 返回 null）
        using (Watching.Common.Trace.Enter("ScreenRecorder.Submit", "jpeg=" + (jpeg == null ? 0 : jpeg.Length)))
        {
            Accept(jpeg, applyRateCap: true);
        }
    }


    /// <summary>
    /// 「没人在看」时由低频抓屏循环调用：那条路本身就是按 RecordIdleFps 采样的，
    /// 它自己就是节流器，不要再叠一层（否则录制帧率设成 10fps 也只能写 5fps）。
    /// </summary>
    public void IdleTick(byte[] jpeg) => Accept(jpeg, applyRateCap: false);

    private void Accept(byte[] jpeg, bool applyRateCap)
    {
        if (!_running || !CaptureEnabled || jpeg == null || jpeg.Length < 4) return;
        // 只接受完整 JPEG：delta 分块（小图）也是完整 JPEG，但整帧才有意义；
        // 这里不做尺寸判断（客户端画质/分辨率随时会变），只保证是 SOI..EOI。
        if (jpeg[0] != 0xFF || jpeg[1] != 0xD8) return;

        // (#11) 写帧速率上限（见 _submitCapMs）：有人看的时候也按录制帧率写，不跟着 5fps 满写。
        // 放在哈希之前是为了让被节流掉的帧连哈希都省了（一帧 200KB 的 FNV 约 0.2ms，虽小但白算）。
        if (applyRateCap && _submitCapMs > 0 &&
            Compat.NowMs + WriteCapToleranceMs < Interlocked.Read(ref _nextAcceptMs)) return;

        // 画面没变化就不写：同一张图连写一小时，除了占磁盘没有任何意义
        long hash = HashBytes(jpeg);
        if (hash == _lastFrameHash) return;

        lock (_gate)
        {
            // 双重检查：并发的另一个客户端线程可能刚刚接受过一帧（同一毫秒内）
            long now = Compat.NowMs;
            if (applyRateCap && _submitCapMs > 0 &&
                now + WriteCapToleranceMs < Interlocked.Read(ref _nextAcceptMs)) return;
            if (applyRateCap) Interlocked.Exchange(ref _nextAcceptMs, now + _submitCapMs);

            if (_queue.Count >= QueueCapacity)
            {
                _queue.Dequeue();          // 丢最旧的一帧，宁可少录也不要卡住发送线程
                Interlocked.Increment(ref _droppedFrames);
            }
            _queue.Enqueue(jpeg);
            _lastFrameHash = hash;
        }
        _hasWork.Set();
    }

    /// <summary>FNV-1a 64：只用来判断「这两帧是不是同一张图」，不做安全用途。</summary>
    private static long HashBytes(byte[] data)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.HashBytes")) {
        unchecked
        {
            long h = 1469598103934665603L;
            for (int i = 0; i < data.Length; i++)
            {
                h ^= data[i];
                h *= 1099511628211L;
            }
            return h == 0 ? 1 : h;
        }
    } }

    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    /// <summary>当前文件信息（给客户端接口用）。</summary>
    public (string file, int frames, long bytes, DateTime start) Current
    {
        get
        {
            lock (_gate) return (_currentName, _currentFrames, _currentBytes, _currentStart);
        }
    }

    private void WriterLoop()
    {
        while (_running)
        {
            if (!_hasWork.WaitOne(500))
            {
                // 空闲时也要检查「这段是不是到点了」：画面静止时不会有新帧来触发切段，
                // 不检查的话麦克风音频会一直往上一段的 .wav 里堆，越堆越离谱。
                TickSegment();

                // 空闲时也把「当前这段」的索引信息刷新一次，方便客户端看到时长在长。
                // 没在录（没有当前文件）就别写盘：否则一个不录屏的服务端也在每 0.5 秒改 index.json。
                if (_currentName != null) FlushIndexQuiet();
                continue;
            }

            byte[] frame = null;
            lock (_gate)
            {
                if (_queue.Count > 0) frame = _queue.Dequeue();
            }
            if (frame == null) continue;

            try
            {
                EnsureFileOpen();
                _file.Write(frame, 0, frame.Length);
                _file.Flush();
                _currentBytes += frame.Length;
                _currentFrames++;
                _lastWrite = DateTime.UtcNow;
                _lastWriteMs = Watching.Common.Compat.NowMs;      // 供「有人在看但没帧」时兜底抓屏
                FrameWritten?.Invoke(Interlocked.Read(ref _totalFrames) + 1);
                Interlocked.Increment(ref _totalFrames);

                // 记住最新一帧：H.264 那条路按时钟补帧用它（画面没变就重复同一帧）
                _lastFrame = frame;
            }
            catch (Exception ex)
            {
                Log.Write("[录屏] 写盘失败：" + ex.Message);
                CloseFileQuietly();
            }
        }
        CloseFileQuietly();
        FlushIndexQuiet();
    }

    private long _totalFrames;

    /// <summary>
    /// 设置录屏文件夹列表（#1）：第一个是主文件夹，后面是备用。
    /// 传空表示只用当前目录。
    /// </summary>
    public void SetFolders(IEnumerable<(string path, double maxGB)> folders)
    {
        using (Watching.Common.Trace.Enter("ScreenRecorder.SetFolders"))
        {
        var list = new List<(string, double)>();
        if (folders != null)
        {
            foreach (var item in folders)
            {
                if (string.IsNullOrWhiteSpace(item.path)) continue;
                list.Add((item.path, item.maxGB <= 0 ? 2 : item.maxGB));
            }
        }

        bool dirChanged;
        lock (_foldersGate)
        {
            _folders = list;
            if (list.Count > 0)
            {
                dirChanged = !string.Equals(_dir, list[0].Item1, StringComparison.OrdinalIgnoreCase);
                _dir = list[0].Item1;
            }
            else dirChanged = false;
        }

        // 改文件夹要**立刻生效**：正在写的那一段是在旧文件夹里开好的 FileStream，
        // 不把它收尾的话，后面所有帧还会继续写进旧目录（用户看到的就是「改了位置没生效」）。
        // 这里直接收尾当前段（文件是完整的，索引/音频边车一起收），下一帧到新文件夹开新段。
        if (dirChanged)
        {
            try
            {
                lock (_audioGate)
                {
                    if (_currentName != null)
                    {
                        Log.Write("[录屏] 录屏文件夹已更改，收尾当前段并立即在新目录开新段：" + _dir);
                        CloseFileQuietly();
                        _currentName = null;
                        try { EnsureFileOpen(); }
                        catch (Exception ex) { Log.Write("[录屏] 切换文件夹后新建文件失败：" + ex.Message); }
                    }
                }
                try { FlushIndexQuiet(); } catch { }
            }
            catch (Exception ex) { Log.Error("[录屏] 切换文件夹时收尾旧段失败", ex); }
        }

        try { Directory.CreateDirectory(_dir); } catch { }
        Log.Write("[录屏] 录屏文件夹：" + string.Join(" → ", list.ConvertAll(f => f.Item1 + "（" + f.Item2 + "GB）")));
        }
    }

    /// <summary>当前所有文件夹（没配置就是一个）。</summary>
    private List<(string path, double maxGB)> SnapshotFolders()
    {
        lock (_foldersGate)
        {
            if (_folders.Count > 0) return new List<(string, double)>(_folders);
            return new List<(string, double)> { (_dir, _maxGB) };
        }
    }

    /// <summary>
    /// 开新段前选文件夹：主文件夹还有空间就用主；否则按顺序找第一个有空间的备用；
    /// 全都没空间了，就把「最旧一段」所在的文件夹清出位置来（#1 的覆盖策略）。
    /// </summary>
    /// <summary>覆盖轮转游标：全满时按「主 → 备用1 → 备用2 → 回主」的顺序覆盖最旧的段。</summary>
    private int _overwriteCursor;

    /// <summary>文件夹里录屏相关文件的总占用（mjpg + mp4 + wav + idx 全算）。
    /// 只数 mjpg 会导致「主文件夹其实早满了却不切备用」——这就是用户报的 bug。</summary>
    private static long FolderUsedBytes(string folder)
    {
        long used = 0;
        try
        {
            if (!Directory.Exists(folder)) return 0;
            foreach (var f in new DirectoryInfo(folder).GetFiles())
            {
                string ext = f.Extension.ToLowerInvariant();
                if (ext == ".mjpg" || ext == ".mp4" || ext == ".wav" || ext == ".idx")
                {
                    try { used += f.Length; } catch { }
                }
            }
        }
        catch { }
        return used;
    }

    private string PickFolderForNewSegment(out bool overwrote)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.PickFolderForNewSegment")) {
        overwrote = false;

        var folders = SnapshotFolders();
        var candidates = new List<(string path, double maxGB, long used, long free, long oldest)>();
        var now = DateTime.UtcNow;

        foreach (var folder in folders)
        {
            long used = 0, oldestTicks = long.MinValue;

            try
            {
                if (!Directory.Exists(folder.path)) Directory.CreateDirectory(folder.path);
                foreach (var file in Directory.EnumerateFiles(folder.path, "*.mjpg"))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        used += info.Length;
                        long ticks = info.LastWriteTimeUtc.Ticks;
                        if (oldestTicks == long.MinValue || ticks < oldestTicks) oldestTicks = ticks;
                    }
                    catch { }
                }
            }
            catch { }

            long free = 0;
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder.path)));
                if (drive.IsReady) free = drive.AvailableFreeSpace;
            }
            catch { }

            candidates.Add((folder.path, folder.maxGB,
                used,
                free,
                oldestTicks == long.MinValue ? DateTime.MinValue.Ticks : oldestTicks));
        }

        // 1) 按顺序找「还没到上限、磁盘也还有空间」的
        foreach (var c in candidates)
        {
            double capBytes = Math.Max(0.1, c.maxGB) * 1024 * 1024 * 1024;   // 最小 100MB
            // 用「整个文件夹的真实占用」判断，而不是只数 .mjpg（mp4/wav 占的更多）
            if (FolderUsedBytes(c.path) < capBytes && c.free > 200L * 1024 * 1024) return c.path;
        }

        // 2) 全满了：按「主 → 备用1 → 备用2 → 回主」的顺序，从游标位置开始
        //    找第一个还有旧段可覆盖的文件夹，删掉它最旧的一段（正在写的段不动）。
        if (candidates.Count == 0) return _dir;

        for (int k = 0; k < candidates.Count; k++)
        {
            int idx = (_overwriteCursor + k) % candidates.Count;
            var c = candidates[idx];

            try
            {
                var files = new DirectoryInfo(c.path).GetFiles("*.mjpg");
                if (files.Length == 0) continue;
                Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));

                foreach (var file in files)
                {
                    if (string.Equals(file.Name, _currentName, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        file.Delete();
                        DeleteCompanions(file.FullName);
                        overwrote = true;
                        _overwriteCursor = idx;      // 下次还从这个文件夹继续覆盖，直到它的段都变新
                        Log.Write("[录屏] 所有文件夹都满了，按顺序覆盖最旧的一段：" + c.path + " \\ " + file.Name);
                        return c.path;
                    }
                    catch { }
                }
            }
            catch { }
        }

        // 3) 实在没有可覆盖的（比如全被正在写的段占着）：仍返回主文件夹
        return candidates[0].path;
    } }

    private void EnsureFileOpen()
    { using (Watching.Common.Trace.Enter("ScreenRecorder.EnsureFileOpen")) {
        // 按「每段 N 分钟」切分：用 Unix 时间 / 段长取整，跨段就换文件。
        // 这样文件名就是段的起始本地时间，排序 = 时间顺序，清理最旧段只看文件名就行。
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long segmentIndex = nowUnix / _segmentSeconds;
        var segmentStart = DateTimeOffset.FromUnixTimeSeconds(segmentIndex * _segmentSeconds).LocalDateTime;

        if (_file != null && segmentStart == _currentSegmentStart) return;

        // 切段要和 WriteAudio 互斥：否则麦克风线程会在「关掉旧 wav、还没换新名字」的空档里
        // 用旧名字重新建文件，把刚收尾的 .wav 截断成 0 字节（踩过这个坑）。
        lock (_audioGate)
        {
            // 到点了：收尾上一段，开新文件
            if (_file != null) CloseFileQuietly();

            _currentSegmentStart = segmentStart;
            _currentStart = DateTime.UtcNow;
            _currentFrames = 0;
            _currentBytes = 0;
            _currentName = segmentStart.ToString("yyyy-MM-dd_HH-mm") + ".mjpg";

            // 多文件夹：主满了用备用，全满了覆盖最旧（#1）
            _dir = PickFolderForNewSegment(out _);
            var path = Path.Combine(_dir, _currentName);
            _file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 64 * 1024);
            Log.Write("[录屏] 开始写入 " + path);

            StartEncoderLocked(segmentStart.ToString("yyyy-MM-dd_HH-mm"));
        }

        // 新文件也要立刻出现在索引里
        FlushIndexQuiet();
        EnforceRetention(_maxGB, _keepMinutes, _keepDays);
    } }

    /// <summary>
    /// 到点就收尾当前段。画面静止时不会有新帧来触发切段，所以由写盘线程的空闲轮询来兜底。
    /// 收尾后 <see cref="_currentName"/> 置空：不建空文件，等下一帧真的来了再开新段；
    /// 这期间的麦克风音频直接丢掉（没有画面的录音没有意义）。
    /// </summary>
    private void TickSegment()
    {
        if (_currentName == null) return;

        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var segmentStart = DateTimeOffset.FromUnixTimeSeconds(nowUnix / _segmentSeconds * _segmentSeconds).LocalDateTime;
        if (segmentStart == _currentSegmentStart) return;

        lock (_audioGate)
        {
            if (_currentName == null || segmentStart == _currentSegmentStart) return;

            Log.Write("[录屏] 到点切段（立刻在新文件继续录）");
            CloseFileQuietly();
            _currentName = null;

            // 用户要求「一直一直录屏」：收尾后**立即**建下一个文件，
            // 不再等"下一帧来了再建"（那会导致画面静止时长时间没有新文件，看起来像停录）。
            try { EnsureFileOpen(); }
            catch (Exception ex) { Log.Write("[录屏] 切段后新建文件失败：" + ex.Message); }
        }
        FlushIndexQuiet();
    }

    private void CloseFileQuietly()
    { using (Watching.Common.Trace.Enter("ScreenRecorder.CloseFileQuietly")) {
        // 顺序很重要：编码器收尾 → 补 wav 头 → 才把混流任务入队。
        // 之前是先入队再补 wav 头，混流线程抢在前面读到一个「data 长度还是 0」的 wav，
        // 结果音频为空、文件生成失败（带麦克风时才复现）。
        var pending = StopEncoderLocked();
        CloseWavQuietly();
        if (pending.HasValue) EnqueueMux(pending.Value);
        try { _file?.Flush(); } catch { }
        try { _file?.Dispose(); } catch { }
        _file = null;
        FlushIndexQuiet();
    } }

    // ==================== MP4 / MKV 编码与混流 ====================

    /// <summary>开新段时启动编码器（在 _audioGate 里调用）。</summary>
    private void StartEncoderLocked(string segmentName)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.StartEncoderLocked")) {
        if (!Mp4Enabled) return;

        FfmpegTool.LogMissingOnce();
        if (!FfmpegTool.Available) return;

        _encoderTemp = Path.Combine(_dir, segmentName + ".h264.tmp.mkv");
        try { if (File.Exists(_encoderTemp)) File.Delete(_encoderTemp); } catch { }

        _encoder = SegmentVideoEncoder.Start(_encoderTemp, Mp4Crf, VideoFps);
        if (_encoder != null)
            Log.Write("[录屏] H.264 实时编码已启动（CRF " + Mp4Crf + "）");
    } }

    /// <summary>
    /// 关段时收尾编码器。返回待混流的任务（调用方在补完 wav 头之后再 EnqueueMux）。
    /// </summary>
    private (string temp, string segment)? StopEncoderLocked()
    { using (Watching.Common.Trace.Enter("ScreenRecorder.StopEncoderLocked")) {
        var encoder = _encoder;
        string temp = _encoderTemp;
        string segment = _currentName;
        _encoder = null;
        _encoderTemp = null;
        if (encoder == null) return null;

        bool ok = encoder.Finish();
        encoder.Dispose();

        if (!ok || string.IsNullOrEmpty(temp) || !File.Exists(temp))
        {
            try { if (!string.IsNullOrEmpty(temp) && File.Exists(temp)) File.Delete(temp); } catch { }
            return null;
        }

        return (temp, segment);
    } }

    private void EnqueueMux((string temp, string segment) job)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.EnqueueMux")) {
        lock (_muxQueue) _muxQueue.Enqueue(job);
        _muxWork.Set();
    } }

    /// <summary>后台混流：临时视频 + wav → .mp4 / .mkv（视频流直接 copy，很快）。</summary>
    private void MuxLoop()
    {
        while (true)
        {
            (string temp, string segment) job = (null, null);
            lock (_muxQueue)
            {
                if (_muxQueue.Count > 0) job = _muxQueue.Dequeue();
            }

            if (job.temp == null)
            {
                if (!_running) return;
                _muxWork.WaitOne(1000);
                continue;
            }

            try
            {
                if (string.IsNullOrEmpty(job.segment)) { try { File.Delete(job.temp); } catch { } continue; }

                string baseName = Path.GetFileNameWithoutExtension(job.segment);
                string wav = Path.Combine(_dir, baseName + ".wav");

                bool made = false;
                if (Mp4Enabled) made |= SegmentVideoEncoder.Mux(job.temp, wav, Path.Combine(_dir, baseName + ".mp4"), "mp4");

                try { File.Delete(job.temp); } catch { }
                if (made) Log.Write("[录屏] 已生成 MP4：" + baseName);
                EnforceRetention(_maxGB, _keepMinutes, _keepDays);
            }
            catch (Exception ex)
            {
                Log.Write("[录屏] 混流失败：" + ex.Message);
                try { File.Delete(job.temp); } catch { }
            }
        }
    }

    // ==================== 麦克风音频（.wav 边车） ====================

    /// <summary>
    /// 录屏过程中喂进来的麦克风音频（µ-law，320 字节 / 20ms）。
    /// 每个分段配一个同名 .wav，边录边可读（读的时候会按实际长度重算头）。
    /// </summary>
    public void WriteAudio(byte[] ulaw)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.WriteAudio")) {
        if (!_running || !CaptureEnabled || ulaw == null || ulaw.Length == 0) return;

        lock (_audioGate)
        {
            try
            {
                if (_wav == null)
                {
                    if (_currentName == null) return;     // 当前段还没开（第一帧还没写）

                    _wavPath = Path.Combine(_dir, Path.GetFileNameWithoutExtension(_currentName) + ".wav");
                    _wav = new FileStream(_wavPath, FileMode.Create, FileAccess.Write, FileShare.Read, 32 * 1024);
                    var header = AudioCodec.BuildWavHeader(0);
                    _wav.Write(header, 0, header.Length);
                    _wavBytes = 0;
                    Log.Write($"[录屏][诊断] 音频边车开始：{Path.GetFileName(_wavPath)}");
                }

                _wav.Write(ulaw, 0, ulaw.Length);
                _wavBytes += ulaw.Length;
            }
            catch (Exception ex)
            {
                Log.Write("[录屏] 写音频失败：" + ex.Message);
                CloseWavQuietly();
            }
        }
    } }

    /// <summary>关闭当前音频边车，并把 WAV 头里的两个长度字段改成实际大小。</summary>
    private void CloseWavQuietly()
    { using (Watching.Common.Trace.Enter("ScreenRecorder.CloseWavQuietly")) {
        lock (_audioGate)
        {
            try
            {
                if (_wav != null)
                {
                    int dataBytes = (int)Math.Min(int.MaxValue - 44, _wavBytes);
                    var header = AudioCodec.BuildWavHeader(dataBytes);
                    _wav.Seek(0, SeekOrigin.Begin);
                    _wav.Write(header, 0, header.Length);
                    _wav.Flush();
                }
            }
            catch { }

            if (_wavBytes > 0) Log.Write($"[录屏][诊断] 音频边车结束：{_wavBytes} 字节");
            try { _wav?.Dispose(); } catch { }
            _wav = null;
            _wavPath = null;
            _wavBytes = 0;
        }
    } }

    /// <summary>取某一段的音频（.wav / µ-law）；没有音频就返回 null。边录边读也能用。</summary>
    public byte[] ReadAudioWav(string name)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.ReadAudioWav")) {
        var full = ResolveSafe(name);
        if (full == null) return null;

        var wavPath = Path.ChangeExtension(full, ".wav");
        try
        {
            if (!File.Exists(wavPath)) return null;
            var bytes = File.ReadAllBytes(wavPath);
            return AudioCodec.RebuildWav(bytes);
        }
        catch (Exception ex)
        {
            Log.Write("[录屏] 读音频失败：" + ex.Message);
            return null;
        }
    } }

    // 写盘线程和「开新段」都会调 FlushIndexQuiet，两个线程同时写同一个 .tmp 会打架
    private readonly object _indexWriteGate = new();

    /// <summary>写 index.json（客户端用它列录屏）。</summary>
    private void FlushIndexQuiet()
    { using (Watching.Common.Trace.Enter("ScreenRecorder.FlushIndexQuiet")) {
        lock (_indexWriteGate)
        {
            FlushIndexQuietLocked();
        }
    } }

    private void FlushIndexQuietLocked()
    { using (Watching.Common.Trace.Enter("ScreenRecorder.FlushIndexQuietLocked")) {
        try
        {
            var entries = ScanIndex();
            var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
            var tmp = Path.Combine(_dir, "index.json.tmp");
            var target = Path.Combine(_dir, "index.json");
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            try
            {
                Compat.MoveReplace(tmp, target);
            }
            catch
            {
                // 移动失败（被占用等）就退回「直接覆盖写」，别留下 .tmp 垃圾
                try { File.Copy(tmp, target, true); } catch { }
                try { File.Delete(tmp); } catch { }
            }
        }
        catch (Exception ex)
        {
            Log.Write("[录屏] 写索引失败：" + ex.Message);
        }
    } }

    public sealed class IndexEntry
    {
        public string file { get; set; }
        public int frames { get; set; }
        public double fps { get; set; }
        public string start { get; set; }
        public string end { get; set; }
        public long bytes { get; set; }

        /// <summary>同名的 MP4 是否存在（H.264 + AAC）。</summary>
        public bool mp4 { get; set; }


    }

    /// <summary>
    /// 一个 .mjpg 里每帧的字节区间 [Starts[i], Ends[i])。
    /// 有它之后客户端按 i 取帧只要 seek 一次；没它就是从头扫整个文件 ——
    /// 8000 帧的段拖一下进度条要等十几秒，等于不可用。
    /// </summary>
    private sealed class FrameIndex
    {
        /// <summary>已经归入索引的字节数，一定停在一整帧的结尾（不会停在半帧中间）。</summary>
        public long ScannedTo;

        public readonly List<long> Starts = new();
        public readonly List<long> Ends = new();

        public int Count => Starts.Count;
    }

    private readonly Dictionary<string, FrameIndex> _frameIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _indexLock = new();

    // 帧索引边车文件（<录屏>.idx）：服务端重启后不用把几 GB 旧录屏重扫一遍。
    // 4 字节魔数 + 已扫描到的字节数 + 帧数 + 每帧起点 + 每帧终点。
    private static readonly byte[] IndexMagic = { (byte)'W', (byte)'M', (byte)'J', (byte)'1' };

    private static string SidecarPath(string full) { using (Watching.Common.Trace.Enter("ScreenRecorder.SidecarPath")) { return full + ".idx"; } }

    private static void SaveIndexSidecar(string full, FrameIndex idx)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.SaveIndexSidecar")) {
        var tmp = SidecarPath(full) + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(IndexMagic);
                bw.Write(idx.ScannedTo);
                bw.Write(idx.Count);
                foreach (var v in idx.Starts) bw.Write(v);
                foreach (var v in idx.Ends) bw.Write(v);
            }
            Compat.MoveReplace(tmp, SidecarPath(full));
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
        }
    } }

    private static FrameIndex TryLoadIndexSidecar(string full, long fileLength)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.TryLoadIndexSidecar")) {
        try
        {
            var path = SidecarPath(full);
            if (!File.Exists(path)) return null;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs);

            var magic = br.ReadBytes(4);
            if (magic.Length != 4 || magic[0] != IndexMagic[0] || magic[1] != IndexMagic[1] ||
                magic[2] != IndexMagic[2] || magic[3] != IndexMagic[3]) return null;

            long scannedTo = br.ReadInt64();
            int count = br.ReadInt32();
            if (count < 0 || count > 5_000_000 || scannedTo < 0 || scannedTo > fileLength) return null;

            var idx = new FrameIndex { ScannedTo = scannedTo };
            for (int i = 0; i < count; i++) idx.Starts.Add(br.ReadInt64());
            for (int i = 0; i < count; i++) idx.Ends.Add(br.ReadInt64());
            return idx;
        }
        catch { return null; }
    } }

    /// <summary>
    /// 取（必要时增量补建）某个文件的帧索引。
    /// 顺序：内存 → 边车文件（秒开历史录屏）→ 实在没有才扫文件。
    /// 正在写的那个文件不落边车（它随时在长，落地就是垃圾）。
    /// </summary>
    private FrameIndex GetFrameIndex(string path)
    {
        var info = new FileInfo(path);
        var name = info.Name;

        lock (_indexLock)
        {
            if (!_frameIndex.TryGetValue(name, out var idx))
            {
                idx = TryLoadIndexSidecar(path, info.Length) ?? new FrameIndex();
                _frameIndex[name] = idx;
            }

            // 同名文件被截断/换掉（服务端重启、手工删过）：旧索引作废，重建
            if (info.Length < idx.ScannedTo)
            {
                idx = new FrameIndex();
                _frameIndex[name] = idx;
            }

            bool scanned = false;
            if (info.Length > idx.ScannedTo)
            {
                ScanAppend(path, idx, info.Length);
                scanned = true;
            }

            if (scanned && !string.Equals(name, _currentName, StringComparison.OrdinalIgnoreCase))
            {
                SaveIndexSidecar(path, idx);
            }

            return idx;
        }
    }

    /// <summary>
    /// 从 idx.ScannedTo（一定是帧边界）往后扫，把完整的 JPEG 区间追加进索引。
    /// 只认 SOI..EOI 配对；尾部没写完的半帧不计数，留给下一次补扫。
    /// 用 IndexOf 跳过非 0xFF 字节（SIMD），1.5GB 的旧录屏从十几秒降到 1~2 秒。
    /// </summary>
    private static void ScanAppend(string path, FrameIndex idx, long length)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.ScanAppend")) {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 256 * 1024);
        long fileLength = Math.Min(length, fs.Length);
        if (fileLength <= idx.ScannedTo) return;

        fs.Position = idx.ScannedTo;

        var buf = new byte[256 * 1024];
        long abs = idx.ScannedTo;                 // buf[0] 在文件里的绝对偏移
        long remaining = fileLength - idx.ScannedTo;
        long scannedTo = idx.ScannedTo;
        bool inFrame = false;
        long frameStart = 0;
        int carry = -1;                           // 上一块最后一个字节（可能是 SOI/EOI 的 0xFF）

        while (remaining > 0)
        {
            int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, remaining));
            if (n <= 0) break;
            remaining -= n;

            // 跨块的两个字节配对：上一块末尾的 0xFF + 这一块第一个字节
            if (carry == 0xFF)
            {
                if (!inFrame && buf[0] == 0xD8)
                {
                    inFrame = true;
                    frameStart = abs - 1;
                }
                else if (inFrame && buf[0] == 0xD9)
                {
                    inFrame = false;
                    idx.Starts.Add(frameStart);
                    idx.Ends.Add(abs + 1);
                    scannedTo = abs + 1;
                }
            }

            int i = 0;
            while (i + 1 < n)
            {
                if (buf[i] != 0xFF)
                {
                    int k = Compat.IndexOfByte(buf, i + 1, n - i - 1, 0xFF);
                    if (k < 0) { i = n - 1; break; }
                    i += 1 + k;
                    if (i + 1 >= n) break;
                }

                if (!inFrame)
                {
                    if (buf[i + 1] == 0xD8) { inFrame = true; frameStart = abs + i; }
                }
                else if (buf[i + 1] == 0xD9)
                {
                    inFrame = false;
                    idx.Starts.Add(frameStart);
                    idx.Ends.Add(abs + i + 2);
                    scannedTo = abs + i + 2;
                }
                i++;
            }

            carry = buf[n - 1];
            abs += n;
        }

        idx.ScannedTo = scannedTo;
    } }

    /// <summary>
    /// 扫描目录生成索引。只有「长度变化了」的文件（正在写的那个）才重新数帧，
    /// 关闭的旧文件直接走缓存。
    /// </summary>
    public List<IndexEntry> ScanIndex()
    { using (Watching.Common.Trace.Enter("ScreenRecorder.ScanIndex")) {
        var list = new List<IndexEntry>();
        try
        {
            var allFiles = new List<string>();
            foreach (var folder in SnapshotFolders())
            {
                try
                {
                    if (Directory.Exists(folder.Item1))
                        allFiles.AddRange(Directory.GetFiles(folder.Item1, "*.mjpg"));
                }
                catch { }
            }

            // 所有文件夹（主 + 各备用）的段合并成一个列表，按「段起始时间」从新到旧排。
            // 文件名就是 yyyy-MM-dd_HH-mm，所以按文件名倒序 = 按时间倒序；
            // 用文件名而不是完整路径排序，多个文件夹的段才会真正交错按时间排。
            foreach (var path in allFiles.OrderByDescending(p => Path.GetFileName(p)))
            {
                try
                {
                    var info = new FileInfo(path);
                    var idx = GetFrameIndex(path);      // 写完的走缓存，正在写的只补扫尾巴

                    list.Add(new IndexEntry
                    {
                        file = info.Name,
                        frames = idx.Count,
                        fps = 5,
                        start = info.CreationTime.ToString("o"),
                        end = info.LastWriteTime.ToString("o"),
                        bytes = info.Length,
                        mp4 = File.Exists(Path.ChangeExtension(path, ".mp4"))
                    });
                }
                catch (IOException)
                {
                    // 正被占用/刚被删掉的文件跳过，不要让它把整份索引拖垮
                }
            }

            // 清掉已经不存在的文件，避免索引无限增长
            lock (_indexLock)
            {
                foreach (var stale in _frameIndex.Keys.Where(k => !list.Any(e => e.file == k)).ToList())
                {
                    _frameIndex.Remove(stale);
                }
            }
        }
        catch { }
        return list;
    } }

    /// <summary>
    /// 循环录屏的清理规则：按文件名（= 分段起始时间）从旧到新删，直到
    /// 总大小 ≤ <paramref name="maxGB"/>，并且（可选）不超过 <paramref name="keepMinutes"/> 分钟 / <paramref name="keepDays"/> 天。
    /// 正在写的那一段永远不删。
    /// </summary>
    public void EnforceRetention(double maxGB = 2, int keepMinutes = 0, int keepDays = 0)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.EnforceRetention")) {
        try
        {
            // 多文件夹（#1）：每个文件夹各自按自己的上限裁剪。
            // 文件名是 yyyy-MM-dd_HH-mm.mjpg，按名字倒序就是按时间倒序。
            foreach (var folder in SnapshotFolders())
            {
                EnforceRetentionInFolder(folder.Item1, folder.Item2, maxGB, keepMinutes, keepDays);
            }
        }
        catch { }
    } }

    /// <summary>在单个文件夹内按上限/保留时间删最旧的段。</summary>
    private void EnforceRetentionInFolder(string folder, double folderMaxGB, double fallbackMaxGB, int keepMinutes, int keepDays)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.EnforceRetentionInFolder")) {
        try
        {
            if (!Directory.Exists(folder)) return;

            var files = new DirectoryInfo(folder).GetFiles("*.mjpg")
                .OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            double gb = folderMaxGB > 0 ? folderMaxGB : fallbackMaxGB;
            double limit = Math.Max(0.1, gb) * 1024 * 1024 * 1024;   // 最小 100MB
            long total = files.Sum(f => f.Length);
            // MP4 和 wav/idx 也占盘：一起算进上限，否则「2GB 上限」形同虚设
            total += CompanionSize(files);
            var now = DateTime.Now;

            for (int i = files.Count - 1; i >= 0; i--)
            {
                var f = files[i];
                if (string.Equals(f.Name, _currentName, StringComparison.OrdinalIgnoreCase)) continue;

                bool tooOld = (keepDays > 0 && (now - f.LastWriteTime).TotalDays > keepDays) ||
                              (keepMinutes > 0 && (now - f.LastWriteTime).TotalMinutes > keepMinutes);
                if (total <= limit && !tooOld) continue;

                try
                {
                    total -= f.Length;
                    f.Delete();
                    DeleteCompanions(f.FullName);
                    Log.Write("[录屏] 已删除 " + f.Name + "（" + (tooOld ? "超过保留时间" : "超过容量上限") + "）");
                }
                catch { }
            }
        }
        catch { }
    } }

    /// <summary>删一段时把它的帧索引边车和音频边车一起删掉，别留垃圾。</summary>
    private static void DeleteCompanions(string mjpgFullPath)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.DeleteCompanions")) {
        try { File.Delete(SidecarPath(mjpgFullPath)); } catch { }
        try { File.Delete(Path.ChangeExtension(mjpgFullPath, ".wav")); } catch { }
        try { File.Delete(Path.ChangeExtension(mjpgFullPath, ".mp4")); } catch { }

    } }

    /// <summary>这些 .mjpg 的伴生文件（wav/idx/mp4/mkv）一共多大。</summary>
    private static long CompanionSize(IEnumerable<FileInfo> segments)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.CompanionSize")) {
        long total = 0;
        foreach (var segment in segments)
        {
            string basePath = Path.Combine(segment.DirectoryName ?? "", Path.GetFileNameWithoutExtension(segment.Name));
            foreach (var ext in new[] { ".wav", ".mjpg.idx", ".mp4" })
            {
                try
                {
                    var info = new FileInfo(basePath + ext);
                    if (info.Exists) total += info.Length;
                }
                catch { }
            }
        }
        return total;
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("ScreenRecorder.Dispose")) {
        _running = false;
        try { _hasWork.Set(); } catch { }
        try { _muxWork.Set(); } catch { }
        try { if (_writer.Join(2000)) { _hasWork.Dispose(); } } catch { }
        CloseFileQuietly();
    } }

    // ==================== 无人观看时的低频录制抓屏（默认 5fps） ====================

    private Thread _idle;
    private Func<bool> _idleShouldCapture;

    // ---------- #11 录屏体积优化：下面这组参数都能在设置里改，改完即时生效（ApplyIdleSettings） ----------

    /// <summary>采样帧率（没人看时自己抓屏的频率）。</summary>
    private int _idleFps = 5;

    /// <summary>正常帧的 JPEG 画质。</summary>
    private int _idleQuality = 50;

    /// <summary>
    /// 录制宽度上限（0 = 不缩放）。这是体积的**第一大因素**：MJPEG 每帧都是完整 JPEG，
    /// 体积几乎跟像素数成正比（实测 1920→1600 宽省 30%，1920→1280 宽省 45~55%）。
    /// </summary>
    private int _idleMaxWidth;

    /// <summary>小改动时是否降到 <see cref="_idleQuality"/>-10（自适应画质）。</summary>
    private bool _idleAdaptive = true;

    /// <summary>连续静止一段时间后是否把采样降到 1fps。</summary>
    private bool _idleDownshift = true;

    /// <summary>是否启用动态判定（关掉 = 每拍都写帧，不做变化比较）。</summary>
    private bool _idleMotionDetect = true;

    /// <summary>缩略图里变了多少字节才算「画面真的变了」（原来写死 24）。</summary>
    private int _idleThreshold = DefaultIdleChangeThreshold;

    /// <summary>
    /// 默认变化阈值：缩略图 64×36×3 = 6912 字节，32 字节 ≈ 0.46% 画面（约 100×100 屏幕像素）。
    /// 原来是写死的 24（0.35%）。实测「实际写帧速率」经常接近 5fps 满值（见报告），
    /// 说明大部分帧的变化都远大于阈值，所以抬到 32 主要筛掉的是「一秒才动一两个像素块」的噪声，
    /// 不会影响真正的内容变化；要更灵敏/更省空间可以在设置里调（16~96）。
    /// </summary>
    private const int DefaultIdleChangeThreshold = 32;

    /// <summary>自适应质量的触发条件：缩略图变化 ≤ 2%（≈138 字节）算「只有一小块在动」。</summary>
    private const int AdaptiveSmallChangePercent = 2;

    /// <summary>静止多久之后把采样降到 1fps（#11-C）。</summary>
    private const int IdleDownshiftAfterMs = 20000;

    /// <summary>降频后降到多少 fps。别低于 1：客户端回放按「帧数/时长」算帧率并夹在 1~15，太慢会快放。</summary>
    private const int IdleDownshiftFps = 1;

    /// <summary>上一次的 64×36 缩略图（每个像素 3 字节）。</summary>
    private byte[] _lastIdleSample;

    /// <summary>上次真正写进文件的时刻（ms）：用于判断「客户端连着但一直没帧」。</summary>
    private long _lastWriteMs = Watching.Common.Compat.NowMs;

    /// <summary>距离上次写帧过了多少毫秒。</summary>
    public long MsSinceLastWrite
    {
        get
        {
            long last = _lastWriteMs;
            if (last <= 0) return long.MaxValue;
            long d = Watching.Common.Compat.NowMs - last;
            return d < 0 ? 0 : d;
        }
    }

    /// <summary>
    /// 设置低频录制参数（#11）：设置窗口保存后调用，**立刻生效、不用重启**
    /// （以前画质/帧率只在启动时读一次，改了设置得重启服务端才生效）。
    /// </summary>
    /// <param name="fps">采样帧率。</param>
    /// <param name="quality">正常帧画质（20~95）。</param>
    /// <param name="maxWidth">录制宽度上限：0 = 不缩放（「跟随发送宽度」由调用方算好再传进来）。</param>
    /// <param name="adaptiveQuality">小改动时是否降画质。</param>
    /// <param name="idleDownshift">静止后是否降到 1fps。</param>
    /// <param name="changeThreshold">缩略图变化多少字节才算真的变了。</param>
    public void ApplyIdleSettings(int fps, int quality, int maxWidth,
        bool adaptiveQuality, bool idleDownshift, int changeThreshold)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.ApplyIdleSettings")) {
        ApplyIdleSettings(fps, quality, maxWidth, adaptiveQuality, idleDownshift, changeThreshold, true);
    } }

    /// <summary>同上，多一个「是否启用动态判定」开关。</summary>
    public void ApplyIdleSettings(int fps, int quality, int maxWidth,
        bool adaptiveQuality, bool idleDownshift, int changeThreshold, bool motionDetect)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.ApplyIdleSettings")) {
        _idleMotionDetect = motionDetect;
        fps = Compat.Clamp(fps, 1, 30);
        _idleFps = fps;
        _idleQuality = Compat.Clamp(quality, 20, 95);
        _idleMaxWidth = maxWidth <= 0 ? 0 : Compat.Clamp(maxWidth, 200, 7680);
        _idleAdaptive = adaptiveQuality;
        _idleDownshift = idleDownshift;
        _idleThreshold = Compat.Clamp(changeThreshold, 8, 1728);

        // 写帧速率上限跟着一起改（见 Submit / _submitCapMs）：
        //  - 没人看那条路本来就按这个帧率采样；
        //  - 有人看那条路（发送链路每 200ms 丢一帧整帧进来）以前是无条件收的，现在也受它约束。
        _submitCapMs = Math.Max(MinWriteIntervalMs, 1000 / fps);
    } }

    /// <summary>当前录制宽度上限的文本形式（写日志用）。</summary>
    private string RecordWidthText => _idleMaxWidth > 0 ? _idleMaxWidth + "px" : "原始分辨率";

    /// <summary>自适应质量用的低画质（比正常画质低 10，最低 20）。</summary>
    private int IdleQualityLow => Compat.Clamp(_idleQuality - 10, 20, 95);

    /// <summary>造一组 JPEG 编码参数。调用方负责 Dispose（GDI+ 会直接持有它去编码）。</summary>
    private static EncoderParameters MakeJpegParams(int quality)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.MakeJpegParams")) {
        var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(
            System.Drawing.Imaging.Encoder.Quality, (long)Compat.Clamp(quality, 20, 95));
        return parameters;
    } }

    /// <summary>
    /// 这一轮该等多久。默认 1000/帧率；连续 <see cref="IdleDownshiftAfterMs"/> 没有写出任何一帧
    /// 就降到 <see cref="IdleDownshiftFps"/>（#11-C：省 CPU，顺带减少缩略图噪声造成的误判帧）。
    /// 一旦检测到变化，调用方会把 sinceLastChangeMs 归零，立刻回到正常帧率。
    /// </summary>
    private int IdleIntervalMs(long sinceLastChangeMs)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.IdleIntervalMs")) {
        int interval = Math.Max(20, 1000 / Compat.Clamp(_idleFps, 1, 30));
        if (_idleDownshift && sinceLastChangeMs >= IdleDownshiftAfterMs)
        {
            int slow = Math.Max(interval, 1000 / IdleDownshiftFps);
            if (slow > interval) return slow;
        }
        return interval;
    } }

    /// <summary>
    /// 把整屏缩到 64×36 取一份缩略图（约 6.9KB）。
    /// 用「有多少字节变了」来判断画面是否真的变化，而不是一比就变 ——
    /// 否则控制台光标每闪一下都会录一帧。
    /// </summary>
    private static byte[] SampleScreen(Bitmap source)
    {
        const int w = 64, h = 36;
        using var small = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImage(source, 0, 0, w, h);
        }

        var rect = new Rectangle(0, 0, w, h);
        var data = small.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            int stride = data.Stride;
            int rowBytes = w * 3;
            var sample = new byte[rowBytes * h];
            var line = new byte[stride];
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * stride), line, 0, stride);
                Buffer.BlockCopy(line, 0, sample, y * rowBytes, rowBytes);
            }
            return sample;
        }
        finally
        {
            small.UnlockBits(data);
        }
    }

    private static int CountChanged(byte[] previous, byte[] current)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.CountChanged")) {
        if (previous == null || previous.Length != current.Length) return int.MaxValue;
        int changed = 0;
        for (int i = 0; i < current.Length; i++)
        {
            if (previous[i] != current[i]) changed++;
        }
        return changed;
    } }

    public void StartIdleCapture(int fps, int quality, Func<bool> shouldCapture)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.StartIdleCapture")) {
        if (_idle != null) return;

        _idleShouldCapture = shouldCapture;
        // 兼容老的调用方式：先按传进来的帧率/画质设一次，其它项保留当前值
        // （ServerHost 启动时会再调一次 ApplyIdleSettings 把 #11 的新参数一起设进来）
        ApplyIdleSettings(fps, quality, _idleMaxWidth, _idleAdaptive, _idleDownshift, _idleThreshold);

        _idle = new Thread(IdleCaptureLoop)
        {
            IsBackground = true,
            Name = "watching-recorder-idle",
            Priority = ThreadPriority.BelowNormal
        };
        _idle.Start();
    } }

    /// <summary>
    /// 低频录制循环：没人看的时候自己抓屏 → 比缩略图 → 有变化才编码 + 写盘。
    /// 有人看的时候整轮跳过（那一路由发送链路把已编码整帧交给 <see cref="Submit"/>）。
    ///
    /// #11 体积优化都落在这里：
    ///  * 分辨率上限：**别按屏幕原始分辨率录**（缩到 _idleMaxWidth 再编码，体积几乎和像素数成正比）；
    ///  * 自适应画质：只有一小块在动时用低一档画质编码；
    ///  * 静止降帧率：连续 20 秒没写出帧就降到 1fps（省 CPU）；
    ///  * 阈值可调：见 _idleThreshold。
    /// </summary>
    private void IdleCaptureLoop()
    {
        var codec = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
        if (codec == null) return;

        var clock = Stopwatch.StartNew();
        long lastChangeMs = 0;          // 上一次真的写出帧的时刻（静止降帧率用）
        long lastDiagMs = 0;            // 上一次体积诊断日志的时刻
        int diagFrames = 0, diagLowFrames = 0;
        long diagBytes = 0;

        // 复用缓冲：以前每个采样周期都 new 一张虚拟屏幕大小的位图（1080p 8MB，5fps 就是 40MB/s 垃圾），
        // 缩放后的位图同理。屏幕尺寸/缩放宽度变了才重建。
        Bitmap full = null, scaled = null;
        Graphics scaledGfx = null;
        int fullW = 0, fullH = 0, scaledW = 0, scaledH = 0;

        // JPEG 编码参数也按画质缓存：画质没变就不要每秒重建（设置里改了画质才重建）
        EncoderParameters normalParams = null, lowParams = null;
        int normalQ = -1, lowQ = -1;

        Log.Write($"[录屏] 低频录制已启动：{_idleFps}fps，画质 {_idleQuality}（固定，不降画质），" +
                  $"宽度上限 {RecordWidthText}，变化阈值 {_idleThreshold}（一直录，不降画质）");

        try
        {
            // 先把第一个段文件建出来：这样「能抓屏但写不出文件」这类问题
            // 会在启动瞬间就暴露在日志里，而不是等有帧了才知道。
            try { EnsureFileOpen(); }
            catch (Exception ex) { Log.Write("[录屏] 预建录制文件失败：" + ex); }

            while (_running)
            {
                long now = clock.ElapsedMilliseconds;
                int interval = IdleIntervalMs(now - lastChangeMs);
                var sw = Stopwatch.StartNew();

                try
                {
                    // 用户要求「一直一直录屏」：不再因为"有人在看"就跳过自己抓屏。
                    // 之前这条跳过会导致「客户端连着 + 增量传输」时录制器收不到整帧，
                    // .mjpg 变 0 字节、MP4 也生成不出来。现在无论如何都自己抓。
                    bool watching = false;
                    if (watching)
                    {
                        // 有人在看：这一路完全跳过（不重复抓屏）。但要把它当成「有活动」，
                        // 否则客户端看一眼再断开，这里会立刻被误判成「静止 20 秒」而降频。
                        lastChangeMs = now;
                    }
                    else
                    {
                        var vs = SystemInformation.VirtualScreen;
                        int vw = Math.Max(1, vs.Width);
                        int vh = Math.Max(1, vs.Height);

                        // 虚拟屏幕尺寸变了（改分辨率 / 插拔显示器）：位图重建
                        if (full == null || fullW != vw || fullH != vh)
                        {
                            try { scaledGfx?.Dispose(); } catch { }
                            try { scaled?.Dispose(); } catch { }
                            scaledGfx = null; scaled = null; scaledW = 0; scaledH = 0;

                            try { full?.Dispose(); } catch { }
                            full = new Bitmap(vw, vh, PixelFormat.Format24bppRgb);
                            fullW = vw; fullH = vh;
                        }

                        using (var g = Graphics.FromImage(full))
                        {
                            g.CopyFromScreen(vs.Left, vs.Top, 0, 0, vs.Size, CopyPixelOperation.SourceCopy);
                        }

                        // 有变化才编码 + 写盘：静止桌面连 JPEG 都不编，一帧都不多写。
                        // 只认「改动超过阈值」的变化，光标闪烁/时钟跳秒不算。
                        var sample = SampleScreen(full);

                        // 用户要求「一直一直录屏」：**不再因为画面没变化就丢帧**。
                        // changed 仍然算出来，但只用来决定"要不要降画质"，不再决定"写不写"。
                        int changed = CountChanged(_lastIdleSample, sample);
                        _lastIdleSample = sample;
                        lastChangeMs = now;
                        {

                            // 自适应画质（#11-B）：只有一小块在动（时钟/光标/进度条）时用低一档画质。
                            // MJPEG 每帧必须是完整 JPEG，没法只写变化区域，所以「只有一小块变」只能靠降整帧画质省钱。
                            // 用户明确要求「都不降画质」：不再因为"只有一小块在动"就把整帧降到低画质。
                            // 所有帧一律用正常画质（_idleQuality）编码。
                            bool smallChange = false;

                            if (normalParams == null || normalQ != _idleQuality)
                            {
                                try { normalParams?.Dispose(); } catch { }
                                normalParams = MakeJpegParams(_idleQuality);
                                normalQ = _idleQuality;
                            }
                            if (lowParams == null || lowQ != IdleQualityLow)
                            {
                                try { lowParams?.Dispose(); } catch { }
                                lowParams = MakeJpegParams(IdleQualityLow);
                                lowQ = IdleQualityLow;
                            }

                            // 分辨率上限（#11 的第一大因素）：等比缩到 _idleMaxWidth 再编码。
                            // 只缩不放；缩放位图也复用，避免每帧 new 一张。
                            Bitmap toEncode = full;
                            if (_idleMaxWidth > 0 && _idleMaxWidth < fullW)
                            {
                                int targetW = _idleMaxWidth;
                                int targetH = Math.Max(1, (int)Math.Round(fullH * (double)targetW / fullW));
                                if (scaled == null || scaledGfx == null || scaledW != targetW || scaledH != targetH)
                                {
                                    try { scaledGfx?.Dispose(); } catch { }
                                    try { scaled?.Dispose(); } catch { }
                                    scaled = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
                                    scaledGfx = Graphics.FromImage(scaled);
                                    scaledGfx.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                                    // 缩小时 HighQualityBilinear 比默认双线性锐利一些（约 5~10ms/帧）；
                                    // PixelOffsetMode 用 Half，跟 SampleScreen 里验证过的组合一致，避免缩放错半个像素。
                                    scaledGfx.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                                    scaledGfx.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                                    scaledW = targetW; scaledH = targetH;
                                }
                                scaledGfx.DrawImage(full,
                                    new Rectangle(0, 0, targetW, targetH),
                                    new Rectangle(0, 0, fullW, fullH),
                                    GraphicsUnit.Pixel);
                                toEncode = scaled;
                            }

                            using (var ms = new MemoryStream(Math.Max(65536, toEncode.Width * toEncode.Height / 8)))
                            {
                                toEncode.Save(ms, codec, smallChange ? lowParams : normalParams);
                                // 走 IdleTick：这条路自己已经按帧率采样，不要再被「写帧节流」削一刀
                                IdleTick(ms.ToArray());

                                diagFrames++;
                                diagBytes += ms.Length;
                                if (smallChange) diagLowFrames++;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Write("[录屏] 低频抓屏失败：" + ex.Message);
                }

                // 体积诊断（#11）：每分钟一行，用来确认优化到底省了多少 ——
                // 「本段多大 / 平均每帧多大 / 每秒写几帧」是判断体积的唯一依据。
                if (now - lastDiagMs >= 60000)
                {
                    if (diagFrames > 0)
                    {
                        var current = Current;
                        double avgKb = diagBytes / 1024.0 / diagFrames;
                        double writeFps = diagFrames * 1000.0 / Math.Max(1, now - lastDiagMs);
                        Log.Write($"[录屏][诊断] 本段 {current.frames} 帧 / {current.bytes / 1048576.0:0.0} MB；" +
                                  $"最近 {diagFrames} 帧平均 {avgKb:0} KB（其中低画质 {diagLowFrames} 帧），" +
                                  $"写帧 {writeFps:0.0}/秒，宽度 {RecordWidthText}，画质 {_idleQuality}");
                    }
                    lastDiagMs = now;
                    diagFrames = 0; diagLowFrames = 0; diagBytes = 0;
                }

                int wait = interval - (int)sw.ElapsedMilliseconds;
                if (wait > 0) Thread.Sleep(wait);
            }
        }
        finally
        {
            Log.Write("[录屏] 低频录制已停止");
            try { normalParams?.Dispose(); } catch { }
            try { lowParams?.Dispose(); } catch { }
            try { scaledGfx?.Dispose(); } catch { }
            try { scaled?.Dispose(); } catch { }
            try { full?.Dispose(); } catch { }
        }
    }

    // ==================== 给客户端的只读接口（NetServer 直接调用这几行） ====================

    /// <summary>GET /api/recordings —— 索引 JSON（客户端列表就靠它）。</summary>
    public byte[] BuildIndexJson()
    { using (Watching.Common.Trace.Enter("ScreenRecorder.BuildIndexJson")) {
        var entries = ScanIndex();
        var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = false });
        return new UTF8Encoding(false).GetBytes(json);
    } }

    /// <summary>
    /// 打开同名 MP4（客户端「打开 MP4」用）。
    /// 只允许录屏目录下的文件，且扩展名必须是 .mp4。
    /// </summary>
    public FileStream OpenVideo(string name, string extension)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.OpenVideo")) {
        if (string.IsNullOrWhiteSpace(name)) return null;
        extension = (extension ?? "").TrimStart('.').ToLowerInvariant();
        if (extension != "mp4") return null;

        string baseName = Path.GetFileNameWithoutExtension(Path.GetFileName(name));
        if (string.IsNullOrEmpty(baseName)) return null;

        string full = FindFile(baseName + "." + extension);
        if (full == null) return null;

        try { return new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024); }
        catch { return null; }
    } }

    /// <summary>在所有录屏文件夹里找这个文件名（多文件夹时文件可能在备用目录）。</summary>
    private string FindFile(string name)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.FindFile")) {
        name = Path.GetFileName(name);
        if (string.IsNullOrEmpty(name)) return null;

        foreach (var folder in SnapshotFolders())
        {
            try
            {
                string full = Path.Combine(folder.Item1, name);
                if (File.Exists(full)) return full;
            }
            catch { }
        }

        return null;
    } }

    /// <summary>把客户端传的文件名限制在录屏目录内（防 ../ 穿越）。</summary>
    public string ResolveSafe(string name)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.ResolveSafe")) {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = Path.GetFileName(name);                      // 去掉任何目录部分
        if (!name.EndsWith(".mjpg", StringComparison.OrdinalIgnoreCase)) return null;
        return FindFile(name);
    } }

    /// <summary>GET /api/recordings/{file} —— 打开整段 mjpg（支持 Range 由调用方处理）。</summary>
    public FileStream OpenFile(string name)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.OpenFile")) {
        var full = ResolveSafe(name);
        if (full == null) return null;
        return new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
    } }

    /// <summary>
    /// GET /api/recordings/{file}/frame?i=N —— 取第 N 帧的 JPEG 字节。
    /// 拖动进度条时客户端按需取单帧，不必把整段下完。
    /// 帧偏移由 <see cref="FrameIndex"/> 缓存，取帧只需一次 seek，不再从头扫文件。
    /// </summary>
    public byte[] ReadFrame(string name, int index)
    {
        var full = ResolveSafe(name);
        if (full == null || index < 0) return null;

        try
        {
            var idx = GetFrameIndex(full);          // 首次访问这个文件会扫一遍（之后只补尾巴）
            long start, end;
            lock (_indexLock)
            {
                if (index >= idx.Count) return null;
                start = idx.Starts[index];
                end = idx.Ends[index];
            }

            long size = end - start;
            if (size <= 0 || size > 32L * 1024 * 1024) return null;

            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
            fs.Position = start;
            var frame = new byte[size];
            int off = 0;
            while (off < frame.Length)
            {
                int r = fs.Read(frame, off, frame.Length - off);
                if (r <= 0) break;
                off += r;
            }
            return off == frame.Length ? frame : null;
        }
        catch { }
        return null;
    }

    /// <summary>DELETE /api/recordings/{file}</summary>
    public bool DeleteFile(string name)
    { using (Watching.Common.Trace.Enter("ScreenRecorder.DeleteFile")) {
        var full = ResolveSafe(name);
        if (full == null) return false;
        try
        {
            File.Delete(full);
            lock (_indexLock) _frameIndex.Remove(Path.GetFileName(full));
            DeleteCompanions(full);
            Log.Write("[录屏] 客户端删除了 " + Path.GetFileName(full));
            FlushIndexQuiet();
            return true;
        }
        catch { return false; }
    } }
}

// TracePatch:done
