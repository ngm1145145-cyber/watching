using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// 系统声音采集（WASAPI Loopback）：录「这台电脑正在播放的声音」= 默认播放设备（扬声器/耳机）的输出。
///
/// 为什么用 WASAPI 回环，而不是「立体声混音」：
///  * 立体声混音要在声卡驱动/录音设备里手动启用，很多机器根本没有；WASAPI 的
///    <c>AUDCLNT_STREAMFLAGS_LOOPBACK</c> 是系统自带能力（Win7 起就有），零第三方依赖；
///  * 采集的是混音器的最终输出，浏览器/游戏/音乐播放器放什么都能录到。
///
/// 输出契约和 <see cref="MicCapture"/> 完全一致：16 kHz 单声道 µ-law，每 20ms 一包 320 字节，
/// 事件 <see cref="Data"/>。混音交给 <see cref="AudioMixer"/>。
///
/// 必须处理的几个坑（都在这一个文件里解决）：
///  * **没有声音播放时回环不给数据**：按 20ms 时间轴补静音块，否则混音 / 录屏会断流、音画会不同步；
///  * **格式协商**：默认混音器格式通常是 48 kHz / 立体声 / 32 位浮点。先请求
///    「16 kHz / 16 bit / 单声道 + AUTOCONVERTPCM」让音频引擎替我们转换；
///    失败（驱动不支持）就按混音格式拿原始数据，自己混单声道 + 线性插值重采样到 16k；
///  * **默认播放设备会变**（插拔耳机、切 HDMI、装驱动）：每 30 秒比一次默认设备 ID，变了就重开；
///  * **设备被拔掉**：GetBuffer 返回 AUDCLNT_E_DEVICE_INVALIDATED → 立刻关掉重开；
///  * **没有播放设备**（无音频设备的服务器 / 远程桌面 / 安全模式）：只写日志、每 5 秒重试，
///    服务端照常启动，绝不抛异常；
///  * **Win7 的回环不保证有事件回调**：事件句柄只当「唤醒提示」，真正的数据靠 10ms 轮询取，
///    所以就算事件永远不 signaling 也能正常采集。
///
/// COM 全部手写声明（[ComImport] + 准确的 vtable 顺序），不引任何 NuGet 包；
/// 所有 COM 对象都用 Marshal.ReleaseComObject 释放，非托管内存用 FreeHGlobal / FreeCoTaskMem 释放。
/// </summary>
public sealed class SystemAudioCapture : IDisposable
{
    private const string Tag = "系统声音";

    private const int TargetRate = AudioCodec.SampleRate;       // 16000
    private const int BlockSamples = AudioCodec.BlockSamples;   // 320 = 20ms
    private const int BlockMs = 20;
    private const int PollMs = 10;
    private const int DeviceCheckMs = 30000;

    /// <summary>100 ms，100 纳秒单位（共享模式下缓冲时长；0 在某些驱动上会初始化失败）。</summary>
    private const long BufferDurationHns = 1000000;

    /// <summary>防御：待输出样本最多攒 2 秒，超过就丢最旧的（正常永远不会到）。</summary>
    private const int MaxPendingSamples = TargetRate * 2;

    private const int WaveFormatPcm = 1;
    private const int WaveFormatIeeeFloat = 3;
    private const int WaveFormatExtensible = 0xFFFE;

    private const int DataFlowRender = 0;          // EDataFlow.eRender
    private const int RoleConsole = 0;             // ERole.eConsole
    private const int ShareModeShared = 0;         // AUDCLNT_SHAREMODE_SHARED
    private const uint StreamFlagsLoopback = 0x00020000;
    private const uint StreamFlagsEventCallback = 0x00040000;
    private const uint StreamFlagsSrcDefaultQuality = 0x08000000;
    private const uint StreamFlagsAutoConvertPcm = 0x80000000;
    private const uint BufferFlagsSilent = 0x00000002;
    private const uint ClsCtxAll = 0x17;           // CLSCTX_ALL
    private const uint StgmRead = 0;
    private const int VtLpwstr = 31;
    private const int HrNotFound = unchecked((int)0x80070490);   // ERROR_NOT_FOUND：没有默认播放设备

    private readonly object _gate = new();
    private readonly byte[] _silence = BuildSilence();
    private readonly Guid _captureIid = typeof(IAudioCaptureClient).GUID;

    private Thread _worker;
    private volatile bool _stop;
    private volatile bool _disposed;
    private volatile bool _running;
    private volatile string _status = "未启动";
    /// <summary>连续静音累计（毫秒）：用于发现「初始化成功但一直静音」的老驱动（#11）。</summary>
    private long _silentRunMs;
    private bool _silentWarned;
    private const long SilentWarnMs = 15000;
    private volatile string _deviceName;
    private string _lastFailure;
    private long _blocks;
    private long _silenceBlocks;

    /// <summary>每 20ms 一包 µ-law（320 字节）。回调在采集线程上，订阅方要快进快出。</summary>
    public event Action<byte[]> Data;

    public bool IsRunning => _running;

    /// <summary>给设置窗口 / 托盘显示的一句话状态。</summary>
    public string StatusText
    {
        get
        {
            try { return _status ?? "未知"; } catch { return "未知"; }
        }
    }

    /// <summary>当前采集的播放设备名（拿不到友好名时是「默认播放设备」）。</summary>
    public string DeviceName
    {
        get
        {
            try { return _deviceName; } catch { return null; }
        }
    }

    /// <summary>
    /// 现在能不能给客户端提供声音：正在采集中，或者正在打开/切换设备。
    /// <see cref="ServerHost.EnsureMic"/> 用它来判断「麦克风打不开但系统声音能听」。
    /// </summary>
    public bool CanProvideAudio
    {
        get
        {
            if (_running) return true;
            string status = _status;
            return status != null && status.StartsWith("正在", StringComparison.Ordinal);
        }
    }

    /// <summary>累计发出多少块（诊断用）。</summary>
    public long TotalBlocks => _blocks;

    /// <summary>其中多少块是按时间补的静音（诊断用）。</summary>
    public long SilenceBlocks => _silenceBlocks;

    // ==================== 启停 ====================

    /// <summary>
    /// 开始采集。只负责起线程（真正的设备打开在后台线程上），所以永远不会因为
    /// 没有播放设备 / COM 失败而抛异常；返回 false 只表示线程没起来。
    /// </summary>
    public bool Start()
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.Start")) {
        lock (_gate)
        {
            if (_disposed) return false;
            if (_worker != null && _worker.IsAlive)
            {
                _stop = false;
                return true;
            }

            _stop = false;
            _status = "正在打开默认播放设备…";

            var worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "watching-sysaudio",
                Priority = ThreadPriority.AboveNormal
            };

            // 采集线程全程用 COM：放 MTA，避免 STA 里没有消息泵时某些 COM 调用卡住
            try { worker.SetApartmentState(ApartmentState.MTA); } catch { }

            try { worker.Start(); }
            catch (Exception ex)
            {
                Log.Write($"[{Tag}] 线程启动失败：{ex.Message}");
                _status = "不可用（线程启动失败）";
                return false;
            }

            _worker = worker;
            return true;
        }
    } }

    public void Stop()
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.Stop")) {
        Thread worker;
        lock (_gate)
        {
            _stop = true;
            worker = _worker;
        }

        bool exited = true;
        if (worker != null)
        {
            try { exited = worker.Join(2500); } catch { exited = false; }
        }

        lock (_gate)
        {
            // 线程要是卡在 COM 调用里没退出来，就先留着它的引用：再 Start() 时不能另起一条，
            // 否则会有两条采集线程同时往混音器里塞数据（声音会重复、还可能重复占设备）。
            if (exited || worker == null || !worker.IsAlive) _worker = null;
        }

        _running = false;
        if (!_disposed) _status = "已停止";
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.Dispose")) {
        _disposed = true;
        Stop();
    } }

    // ==================== 采集线程 ====================

    private void WorkerLoop()
    {
        var clock = Stopwatch.StartNew();
        Session session = null;
        long nextDeviceCheck = 0;
        int failures = 0;

        try
        {
            while (!_stop)
            {
                if (session == null)
                {
                    session = TryOpen(clock);
                    if (session == null)
                    {
                        failures++;
                        _running = false;
                        // 没有播放设备：2 秒重试两次，之后 5 秒一次（插上耳机/装回驱动就能自动开始）
                        SleepInterruptible(failures <= 2 ? 2000 : 5000);
                        continue;
                    }

                    failures = 0;
                    _running = true;
                    nextDeviceCheck = clock.ElapsedMilliseconds + DeviceCheckMs;
                    Log.Write($"[{Tag}] 开始采集：{session.DeviceName}（{session.Describe()}）");
                }

                string problem;
                try { problem = Pump(session, clock); }
                catch (Exception ex) { problem = ex.GetType().Name + "：" + ex.Message; }

                if (problem != null)
                {
                    if (!_stop) Log.Write($"[{Tag}] 采集中断：{problem}；1 秒后重开");
                    CloseSession(ref session);
                    _running = false;
                    _status = "不可用（" + Shorten(problem, 60) + "）";
                    SleepInterruptible(1000);
                    continue;
                }

                if (!_stop && clock.ElapsedMilliseconds >= nextDeviceCheck)
                {
                    nextDeviceCheck = clock.ElapsedMilliseconds + DeviceCheckMs;
                    CheckDefaultDevice(ref session);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"[{Tag}] 采集线程异常退出：{ex.GetType().Name}：{ex.Message}");
        }
        finally
        {
            CloseSession(ref session);
            _running = false;
            if (!_disposed) _status = "已停止";
        }
    }

    /// <summary>取数据 + 按时间轴出块。返回 null 表示正常，非 null 是致命错误描述（要重开设备）。</summary>
    private string Pump(Session session, Stopwatch clock)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.Pump")) {
        WaitForData(session);

        // 把引擎里已经攒下的包全部取出来（一次可能有多包）
        for (int guard = 0; guard < 128; guard++)
        {
            uint framesInPacket;
            int hr = session.Capture.GetNextPacketSize(out framesInPacket);
            if (hr < 0) return "GetNextPacketSize 失败 0x" + hr.ToString("X8");
            if (framesInPacket == 0) break;

            if (!ReadPacket(session))
                return "GetBuffer 失败（设备可能已被拔掉）";
        }

        EmitDueBlocks(session, clock);
        return null;
    } }

    private static void WaitForData(Session session)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.WaitForData")) {
        // 有事件句柄就等它（有数据时会立刻醒）；但最多等 10ms —— Win7 的回环不保证有事件，
        // 纯靠事件会永远收不到数据，所以这里当成「最多睡 10ms」的轮询用。
        if (session.EventUsable && session.EventHandle != IntPtr.Zero)
        {
            try
            {
                WaitForSingleObject(session.EventHandle, (uint)PollMs);
                return;
            }
            catch { }
        }

        try { Thread.Sleep(PollMs); } catch { }
    } }

    /// <summary>读一包回环数据（GetBuffer → 转换 → ReleaseBuffer）。</summary>
    private static bool ReadPacket(Session session)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.ReadPacket")) {
        IntPtr data;
        uint frames;
        uint flags;
        ulong devicePosition;
        ulong qpcPosition;

        int hr = session.Capture.GetBuffer(out data, out frames, out flags, out devicePosition, out qpcPosition);
        if (hr < 0) return false;

        try
        {
            if (frames == 0) return true;

            if ((flags & BufferFlagsSilent) != 0 || data == IntPtr.Zero)
            {
                // 引擎明确说是静音：按同样的帧数补 0，时间轴不能少
                var zeros = session.GetZeros((int)frames);
                AppendMono(session, zeros, (int)frames);
            }
            else
            {
                var mono = ReadMono(session, data, (int)frames);
                AppendMono(session, mono, mono.Length);
            }
        }
        finally
        {
            try { session.Capture.ReleaseBuffer(frames); } catch { }
        }

        return true;
    } }

    /// <summary>
    /// 按 20ms 时间轴出块：有样本就发样本，没有就发静音块。
    /// 这是「回环没声音时不产出数据」的补偿 —— 不补的话混音器会一直等麦克风/系统声音，
    /// 录出来的 WAV 会比画面短，MP4 也会音画不同步。
    /// </summary>
    private void EmitDueBlocks(Session session, Stopwatch clock)
    {
        long now = clock.ElapsedMilliseconds;
        int guard = 0;

        while (guard++ < 200)
        {
            // 略超前于墙钟 200ms 以内就直接发（起播时引擎缓冲里可能已经有一小段积压）
            if (session.Pending.Count >= BlockSamples && session.NextBlockDueMs <= now + 200)
            {
                var ulaw = new byte[BlockSamples];
                int loudest = 0;
                for (int i = 0; i < BlockSamples; i++)
                {
                    short s = session.Pending[i];
                    int a = s < 0 ? -s : s;
                    if (a > loudest) loudest = a;
                    ulaw[i] = AudioCodec.MuLawEncode(s);
                }

                // 静音检测（#11）：拿到数据但一直是 0，说明驱动"初始化成功却不回环"，
                // 这种情况在 Win7 老声卡上很常见：不检测的话录出来全是静音，用户完全不知道为什么没声音。
                if (loudest > 8)
                {
                    _silentRunMs = 0;
                    if (_silentWarned)
                    {
                        _silentWarned = false;
                        _status = "采集中（" + _deviceName + "）";
                        Log.Write($"[{Tag}] 检测到有效声音，采集恢复正常：{_deviceName}");
                    }
                }
                else
                {
                    _silentRunMs += BlockMs;
                    if (!_silentWarned && _silentRunMs >= SilentWarnMs)
                    {
                        _silentWarned = true;
                        _status = "疑似静音（" + _deviceName + "）：驱动可能不支持回环，检查系统音量或换一个播放设备";
                        Log.Write($"[{Tag}] 已连续 {_silentRunMs / 1000} 秒全是静音 —— 可能是声卡驱动不支持 WASAPI 回环" +
                                  "（Win7 老驱动常见）。可尝试：① 把默认播放设备换成真实扬声器而非虚拟声卡；" +
                                  "② 播放一点声音再试；③ 本机确实没有可采集输出时，录屏将只有画面没有系统声音。");
                    }
                }

                session.Pending.RemoveRange(0, BlockSamples);
                session.NextBlockDueMs += BlockMs;
                _blocks++;
                Raise(ulaw);
            }
            else if (now >= session.NextBlockDueMs + BlockMs)
            {
                session.NextBlockDueMs += BlockMs;
                _blocks++;
                _silenceBlocks++;
                Raise(_silence);
            }
            else
            {
                break;
            }
        }

        // 睡眠 / 挂起 / 设备卡了很久：别一次补几百块静音，时间轴直接追到当前
        if (session.NextBlockDueMs < now - 1000) session.NextBlockDueMs = now;
    }

    private void Raise(byte[] block)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.Raise")) {
        var handler = Data;
        if (handler == null) return;
        try { handler(block); } catch { }
    } }

    // ==================== 设备变化 ====================

    /// <summary>每 30 秒查一次：默认播放设备变了就重开（插耳机、切 HDMI、换默认设备都走这里）。</summary>
    private void CheckDefaultDevice(ref Session session)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.CheckDefaultDevice")) {
        try
        {
            string current = GetDefaultDeviceId();

            if (string.IsNullOrEmpty(current)) return;                       // 取不到就别乱动
            if (session == null || string.IsNullOrEmpty(session.DeviceId)) return;
            if (string.Equals(current, session.DeviceId, StringComparison.OrdinalIgnoreCase)) return;

            Log.Write($"[{Tag}] 默认播放设备变了，重新打开采集（原来是：{session.DeviceName}）");
            CloseSession(ref session);
            _running = false;
            _status = "正在切换播放设备…";
        }
        catch (Exception ex)
        {
            Log.Write($"[{Tag}] 检查默认播放设备失败：{ex.Message}");
        }
    } }

    private static string GetDefaultDeviceId()
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.GetDefaultDeviceId")) {
        IMMDeviceEnumerator enumerator = null;
        IMMDevice device = null;
        try
        {
            enumerator = CreateDeviceEnumerator();
            if (enumerator == null) return null;

            if (enumerator.GetDefaultAudioEndpoint(DataFlowRender, RoleConsole, out device) < 0 || device == null)
                return null;

            return ReadDeviceId(device);
        }
        catch
        {
            return null;
        }
        finally
        {
            Release(device);
            Release(enumerator);
        }
    } }

    private static IMMDeviceEnumerator CreateDeviceEnumerator()
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.CreateDeviceEnumerator")) {
        // 直接 CoCreateInstance，不依赖 [ComImport] 类（net48 / net10 都一样能用）
        var type = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
        if (type == null) return null;
        return Activator.CreateInstance(type) as IMMDeviceEnumerator;
    } }

    // ==================== 打开 / 关闭设备 ====================

    private Session TryOpen(Stopwatch clock)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.TryOpen")) {
        Session session = null;
        try
        {
            session = new Session();

            // ---- 1. 默认播放设备 ----
            session.Enumerator = CreateDeviceEnumerator();
            if (session.Enumerator == null)
            {
                Fail("不可用（WASAPI 不可用）", $"[{Tag}] 创建 IMMDeviceEnumerator 失败（系统没有音频服务？）");
                CloseSession(ref session);
                return null;
            }

            int hr = session.Enumerator.GetDefaultAudioEndpoint(DataFlowRender, RoleConsole, out session.Device);
            if (hr < 0 || session.Device == null)
            {
                session.Device = null;
                CloseSession(ref session);

                if (hr == HrNotFound)
                {
                    Fail("不可用（没有播放设备）",
                        $"[{Tag}] 没有播放设备（扬声器 / 耳机都没插），先不采集；插上后会自动开始");
                }
                else
                {
                    Fail("不可用（取默认播放设备失败 0x" + hr.ToString("X8") + "）",
                        $"[{Tag}] GetDefaultAudioEndpoint 失败：0x{hr:X8}");
                }
                return null;
            }

            session.DeviceId = ReadDeviceId(session.Device);
            session.DeviceName = ReadFriendlyName(session.Device) ?? "默认播放设备";
            _deviceName = session.DeviceName;

            // ---- 2. IAudioClient ----
            var clientIid = typeof(IAudioClient).GUID;
            hr = session.Device.Activate(ref clientIid, ClsCtxAll, IntPtr.Zero, out session.Client);
            if (hr < 0 || session.Client == null)
            {
                Fail("不可用（激活音频客户端失败 0x" + hr.ToString("X8") + "）",
                    $"[{Tag}] IMMDevice.Activate(IAudioClient) 失败：0x{hr:X8}");
                CloseSession(ref session);
                return null;
            }

            // ---- 3. 混音器格式（回退路径要用；顺便记日志）----
            hr = session.Client.GetMixFormat(out session.MixFormatPtr);
            if (hr < 0 || session.MixFormatPtr == IntPtr.Zero)
            {
                Fail("不可用（取设备格式失败 0x" + hr.ToString("X8") + "）",
                    $"[{Tag}] GetMixFormat 失败：0x{hr:X8}");
                CloseSession(ref session);
                return null;
            }
            session.ParseMixFormat();

            // ---- 4. 我们想要的 16k / 16bit / 单声道 格式（非托管内存，Initialize 直接传指针）----
            session.TargetFormatPtr = BuildTargetFormat();

            // ---- 5. 事件句柄（拿不到也能纯轮询）----
            session.EventHandle = CreateEvent(IntPtr.Zero, false, false, null);
            session.EventUsable = session.EventHandle != IntPtr.Zero;

            // ---- 6. 格式协商 ----
            // 先请引擎替我们转成 16k 单声道（AUTOCONVERTPCM）；
            // 驱动/系统不支持就退回混音格式，自己混单声道 + 重采样。
            hr = OpenStream(session, true);
            if (hr >= 0)
            {
                session.Convert = false;      // 引擎已经转好，收到就是 16k/16bit/单声道
            }
            else
            {
                int targetHr = hr;
                hr = OpenStream(session, false);
                if (hr < 0)
                {
                    Fail("不可用（初始化失败 0x" + hr.ToString("X8") + "）",
                        $"[{Tag}] Initialize 失败：16k 直采=0x{targetHr:X8}，混音格式=0x{hr:X8}（设备：{session.DeviceName}）");
                    CloseSession(ref session);
                    return null;
                }
                session.Convert = true;
            }

            if (!session.Convert)
            {
                session.Channels = 1;
                session.SrcRate = TargetRate;
                session.BitsPerSample = 16;
                session.IsFloat = false;
            }

            // ---- 7. 回环采集客户端 ----
            var captureIid = _captureIid;
            hr = session.Client.GetService(ref captureIid, out object captureObject);
            if (hr < 0 || captureObject == null)
            {
                Fail("不可用（取采集客户端失败 0x" + hr.ToString("X8") + "）",
                    $"[{Tag}] GetService(IAudioCaptureClient) 失败：0x{hr:X8}");
                CloseSession(ref session);
                return null;
            }

            session.Capture = captureObject as IAudioCaptureClient;
            if (session.Capture == null)
            {
                Fail("不可用（采集客户端类型不对）", $"[{Tag}] IAudioCaptureClient 转换失败");
                CloseSession(ref session);
                return null;
            }

            // ---- 8. 开跑 ----
            hr = session.Client.Start();
            if (hr < 0)
            {
                Fail("不可用（启动采集失败 0x" + hr.ToString("X8") + "）",
                    $"[{Tag}] IAudioClient.Start 失败：0x{hr:X8}");
                CloseSession(ref session);
                return null;
            }

            session.NextBlockDueMs = clock.ElapsedMilliseconds;
            _lastFailure = null;      // 打开成功：下次再失败要重新记一条日志
            _status = "采集中（" + session.DeviceName + "）";
            return session;
        }
        catch (Exception ex)
        {
            Fail("不可用（" + Shorten(ex.Message, 50) + "）",
                $"[{Tag}] 打开默认播放设备失败：{ex.GetType().Name}：{ex.Message}");
            CloseSession(ref session);
            return null;
        }
    } }

    /// <summary>
    /// 初始化一条回环流。优先「事件驱动」，不行就退回纯轮询（Win7 的回环事件不可靠）。
    /// 返回 HRESULT；&gt;= 0 表示成功（此时 <see cref="Session.EventUsable"/> 表示事件能不能用）。
    /// </summary>
    private static int OpenStream(Session session, bool useTargetFormat)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.OpenStream")) {
        IntPtr format = useTargetFormat ? session.TargetFormatPtr : session.MixFormatPtr;
        if (format == IntPtr.Zero) return unchecked((int)0x80070057);   // E_INVALIDARG

        // 只有「让引擎把混音格式转成 16k」那次才要这两个标志；按混音格式采时它们没意义
        uint convertFlags = useTargetFormat
            ? StreamFlagsAutoConvertPcm | StreamFlagsSrcDefaultQuality
            : 0;

        bool wantEvent = session.EventHandle != IntPtr.Zero;

        int hr = session.Client.Initialize(
            ShareModeShared,
            StreamFlagsLoopback | convertFlags | (wantEvent ? StreamFlagsEventCallback : 0),
            BufferDurationHns, 0,
            format, IntPtr.Zero);

        if (hr < 0 && wantEvent)
        {
            int eventHr = hr;
            hr = session.Client.Initialize(ShareModeShared, StreamFlagsLoopback | convertFlags, BufferDurationHns, 0,
                format, IntPtr.Zero);
            if (hr >= 0)
            {
                session.EventUsable = false;
                Log.Write($"[{Tag}] 事件驱动回环不可用（0x{eventHr:X8}），改用 10ms 轮询采集");
            }
        }

        if (hr < 0) return hr;

        if (wantEvent && session.EventUsable)
        {
            int eventHr = session.Client.SetEventHandle(session.EventHandle);
            if (eventHr < 0)
            {
                // 带 EVENTCALLBACK 的流 Start 会因为没有事件句柄而失败：重开成纯轮询流
                Log.Write($"[{Tag}] SetEventHandle 失败 0x{eventHr:X8}，改用 10ms 轮询采集");
                session.EventUsable = false;
                hr = session.Client.Initialize(ShareModeShared, StreamFlagsLoopback | convertFlags, BufferDurationHns, 0,
                    format, IntPtr.Zero);
            }
        }

        return hr;
    } }

    private static void CloseSession(ref Session session)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.CloseSession")) {
        var closing = session;
        session = null;
        if (closing == null) return;

        try
        {
            if (closing.Client != null) closing.Client.Stop();
        }
        catch { }

        Release(closing.Capture);
        closing.Capture = null;
        Release(closing.Client);
        closing.Client = null;
        Release(closing.Device);
        closing.Device = null;
        Release(closing.Enumerator);
        closing.Enumerator = null;

        try
        {
            if (closing.MixFormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(closing.MixFormatPtr);
        }
        catch { }
        closing.MixFormatPtr = IntPtr.Zero;

        try
        {
            if (closing.TargetFormatPtr != IntPtr.Zero) Marshal.FreeHGlobal(closing.TargetFormatPtr);
        }
        catch { }
        closing.TargetFormatPtr = IntPtr.Zero;

        try
        {
            if (closing.EventHandle != IntPtr.Zero) CloseHandle(closing.EventHandle);
        }
        catch { }
        closing.EventHandle = IntPtr.Zero;
        closing.EventUsable = false;
        closing.Pending.Clear();
        closing.ResampleBuf.Clear();
        closing.ResamplePos = 0;
        closing.Zeros = null;
    } }

    private static void Release(object comObject)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.Release")) {
        if (comObject == null) return;
        try { Marshal.ReleaseComObject(comObject); } catch { }
    } }

    private void SleepInterruptible(int milliseconds)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.SleepInterruptible")) {
        int left = milliseconds;
        while (left > 0 && !_stop)
        {
            int chunk = left > 200 ? 200 : left;
            try { Thread.Sleep(chunk); } catch { }
            left -= chunk;
        }
    } }

    /// <summary>
    /// 记一条失败（状态文字 + 日志）。同样的错误只写一次日志 ——
    /// 没有播放设备时会每 5 秒重试一次，不能每次都刷一行。
    /// </summary>
    private void Fail(string status, string logMessage)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.Fail")) {
        _status = status;
        if (logMessage == null || logMessage == _lastFailure) return;
        _lastFailure = logMessage;
        Log.Write(logMessage);
    } }

    private static string Shorten(string text, int max)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.Shorten")) {
        if (string.IsNullOrEmpty(text)) return "";
        text = text.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
        return text.Length <= max ? text : text.Substring(0, max - 1) + "…";
    } }

    private static byte[] BuildSilence()
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.BuildSilence")) {
        // µ-law 的「0」不是 0x00 而是 0xFF
        var block = new byte[BlockSamples];
        for (int i = 0; i < BlockSamples; i++) block[i] = 0xFF;
        return block;
    } }

    // ==================== 采样格式转换 ====================

    private static IntPtr BuildTargetFormat()
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.BuildTargetFormat")) {
        var format = new WAVEFORMATEX
        {
            wFormatTag = WaveFormatPcm,
            nChannels = 1,
            nSamplesPerSec = TargetRate,
            nAvgBytesPerSec = TargetRate * 2,
            nBlockAlign = 2,
            wBitsPerSample = 16,
            cbSize = 0
        };

        int size = Marshal.SizeOf(typeof(WAVEFORMATEX));
        IntPtr pointer = Marshal.AllocHGlobal(size);
        Marshal.StructureToPtr(format, pointer, false);
        return pointer;
    } }

    /// <summary>把一包原始数据转成「源采样率的单声道 16 位样本」。</summary>
    private static short[] ReadMono(Session session, IntPtr data, int frames)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.ReadMono")) {
        if (frames <= 0) return Array.Empty<short>();

        int channels = session.Channels < 1 ? 1 : session.Channels;
        var mono = new short[frames];

        // ---- 32 位浮点（绝大多数机器上的混音器格式）----
        if (session.IsFloat && session.BitsPerSample == 32)
        {
            int total = frames * channels;
            var raw = new float[total];
            Marshal.Copy(data, raw, 0, total);

            for (int f = 0; f < frames; f++)
            {
                float sum = 0f;
                int offset = f * channels;
                for (int c = 0; c < channels; c++) sum += raw[offset + c];

                float value = sum / channels;
                if (value > 1f) value = 1f;
                else if (value < -1f) value = -1f;
                mono[f] = (short)(value * 32767f);
            }
            return mono;
        }

        // ---- 16 位整数（PCM / 自己请求的 16k 格式）----
        if (!session.IsFloat && session.BitsPerSample == 16)
        {
            int total = frames * channels;
            var raw = new short[total];
            Marshal.Copy(data, raw, 0, total);

            for (int f = 0; f < frames; f++)
            {
                int sum = 0;
                int offset = f * channels;
                for (int c = 0; c < channels; c++) sum += raw[offset + c];
                mono[f] = (short)(sum / channels);
            }
            return mono;
        }

        int bytesPerSample = session.BitsPerSample / 8;
        if (bytesPerSample == 3)
        {
            // 24 位整数
            for (int f = 0; f < frames; f++)
            {
                int sum = 0;
                for (int c = 0; c < channels; c++)
                {
                    int index = (f * channels + c) * 3;
                    int value = Marshal.ReadByte(data, index)
                                | (Marshal.ReadByte(data, index + 1) << 8)
                                | (Marshal.ReadByte(data, index + 2) << 16);
                    if ((value & 0x800000) != 0) value |= unchecked((int)0xFF000000);
                    sum += value >> 8;
                }
                mono[f] = (short)(sum / channels);
            }
            return mono;
        }

        if (bytesPerSample == 4)
        {
            // 32 位整数
            for (int f = 0; f < frames; f++)
            {
                int sum = 0;
                for (int c = 0; c < channels; c++)
                    sum += Marshal.ReadInt32(data, (f * channels + c) * 4) >> 16;
                mono[f] = (short)(sum / channels);
            }
            return mono;
        }

        if (bytesPerSample == 1)
        {
            // 8 位无符号
            for (int f = 0; f < frames; f++)
            {
                int sum = 0;
                for (int c = 0; c < channels; c++)
                    sum += (Marshal.ReadByte(data, f * channels + c) - 128) << 8;
                mono[f] = (short)(sum / channels);
            }
            return mono;
        }

        // 不认识的位深：当静音（至少时间轴是对的）
        return mono;
    } }

    /// <summary>把源采样率的单声道样本追加到待输出队列；不是 16k 就线性插值重采样。</summary>
    private static void AppendMono(Session session, short[] samples, int count)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.AppendMono")) {
        if (count <= 0) return;

        if (session.SrcRate == TargetRate)
        {
            for (int i = 0; i < count; i++) session.Pending.Add(samples[i]);
        }
        else
        {
            for (int i = 0; i < count; i++) session.ResampleBuf.Add(samples[i]);

            double step = (double)session.SrcRate / TargetRate;
            while (true)
            {
                int index = (int)session.ResamplePos;
                if (index + 1 >= session.ResampleBuf.Count) break;

                double fraction = session.ResamplePos - index;
                double value = session.ResampleBuf[index] * (1 - fraction) + session.ResampleBuf[index + 1] * fraction;
                session.Pending.Add((short)value);
                session.ResamplePos += step;
            }

            int consumed = (int)session.ResamplePos;
            if (consumed > 0)
            {
                session.ResampleBuf.RemoveRange(0, consumed);
                session.ResamplePos -= consumed;
            }
        }

        if (session.Pending.Count > MaxPendingSamples)
        {
            int drop = session.Pending.Count - TargetRate;      // 只留 1 秒
            session.Pending.RemoveRange(0, drop);
            if (!session.TrimLogged)
            {
                session.TrimLogged = true;
                Log.Write($"[{Tag}] 待输出样本积压，丢掉最旧的 {drop} 个（消费端跟不上）");
            }
        }
    } }

    // ==================== 属性读取（设备名 / 设备 ID） ====================

    private static string ReadDeviceId(IMMDevice device)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.ReadDeviceId")) {
        try
        {
            if (device.GetId(out IntPtr idPointer) < 0 || idPointer == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(idPointer); }
            finally
            {
                try { Marshal.FreeCoTaskMem(idPointer); } catch { }
            }
        }
        catch { return null; }
    } }

    /// <summary>读设备友好名（「扬声器 (Realtek(R) Audio)」）。读不到就返回 null，不影响采集。</summary>
    private static string ReadFriendlyName(IMMDevice device)
    { using (Watching.Common.Trace.Enter("SystemAudioCapture.ReadFriendlyName")) {
        IPropertyStore store = null;
        try
        {
            if (device.OpenPropertyStore(StgmRead, out store) < 0 || store == null) return null;

            var key = PkeyDeviceFriendlyName;
            if (store.GetValue(ref key, out PROPVARIANT value) < 0) return null;

            try
            {
                if (value.vt != VtLpwstr || value.pointerValue == IntPtr.Zero) return null;
                return Marshal.PtrToStringUni(value.pointerValue);
            }
            finally
            {
                try { PropVariantClear(ref value); } catch { }
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            Release(store);
        }
    } }

    // ==================== 会话状态 ====================

    private sealed class Session
    {
        public IMMDeviceEnumerator Enumerator;
        public IMMDevice Device;
        public IAudioClient Client;
        public IAudioCaptureClient Capture;

        public IntPtr MixFormatPtr;
        public IntPtr TargetFormatPtr;
        public IntPtr EventHandle;
        public bool EventUsable;

        public string DeviceId;
        public string DeviceName = "默认播放设备";

        /// <summary>true = 需要自己把「混音格式」转成 16k 单声道；false = 引擎已经按我们要求的 16k 给了。</summary>
        public bool Convert;
        public int Channels = 2;
        public int SrcRate = 48000;
        public int BitsPerSample = 32;
        public bool IsFloat = true;

        public readonly List<short> Pending = new();
        public readonly List<short> ResampleBuf = new();
        public double ResamplePos;
        public short[] Zeros;
        public long NextBlockDueMs;
        public bool TrimLogged;

        public void ParseMixFormat()
        { using (Watching.Common.Trace.Enter("SystemAudioCapture.ParseMixFormat")) {
            if (MixFormatPtr == IntPtr.Zero) return;

            var format = Marshal.PtrToStructure<WAVEFORMATEX>(MixFormatPtr);

            Channels = format.nChannels < 1 ? 1 : format.nChannels;
            SrcRate = format.nSamplesPerSec > 0 ? (int)format.nSamplesPerSec : 48000;
            BitsPerSample = format.wBitsPerSample;
            IsFloat = format.wFormatTag == WaveFormatIeeeFloat;

            if (format.wFormatTag == WaveFormatExtensible)
            {
                var extensible = Marshal.PtrToStructure<WAVEFORMATEXTENSIBLE>(MixFormatPtr);
                IsFloat = extensible.SubFormat == KsDataFormatSubtypeIeeeFloat;
            }

            if (BitsPerSample <= 0) BitsPerSample = 16;
        } }

        public short[] GetZeros(int count)
        { using (Watching.Common.Trace.Enter("SystemAudioCapture.GetZeros")) {
            if (Zeros == null || Zeros.Length < count) Zeros = new short[count > 4096 ? count : 4096];
            return Zeros;
        } }

        public string Describe()
        { using (Watching.Common.Trace.Enter("SystemAudioCapture.Describe")) {
            if (!Convert)
                return "16 kHz / 16 bit / 单声道（音频引擎自动转换）→ µ-law";

            return SrcRate + " Hz / " + Channels + " ch / " + BitsPerSample + " bit" +
                   (IsFloat ? " 浮点" : "") + " → 软件重采样到 " + TargetRate + " Hz 单声道";
        } }
    }

    // ==================== WASAPI / COM 声明 ====================
    // vtable 顺序严格按头文件写：IUnknown 的 3 个槽之后才是接口方法，
    // 顺序错一个后面全错（会直接 AccessViolation）。用不到的方法也要按顺序占位。

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WAVEFORMATEXTENSIBLE
    {
        public WAVEFORMATEX Format;
        public ushort wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    /// <summary>
    /// PROPVARIANT。只用来读 VT_LPWSTR 的 friendly name：
    /// x64 上是 24 字节（vt 在 0、字符串指针在 8），多留一点空间不影响。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr pointerValue;
        public long padding;
    }

    private static readonly PROPERTYKEY PkeyDeviceFriendlyName = new PROPERTYKEY
    {
        // PKEY_Device_FriendlyName = {A45C254E-DF1C-4EFD-8020-67D146A850E0}, 14
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 14
    };

    private static readonly Guid KsDataFormatSubtypeIeeeFloat =
        new Guid("00000003-0000-0010-8000-00AA00389B71");

    // ---- IMMDeviceEnumerator ----
    // EnumAudioEndpoints, GetDefaultAudioEndpoint, GetDevice, Register..., Unregister...
    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    // ---- IMMDevice ----
    // Activate, OpenPropertyStore, GetId, GetState
    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, out IAudioClient audioClient);

        [PreserveSig]
        int OpenPropertyStore(uint stgmAccess, out IPropertyStore properties);

        [PreserveSig]
        int GetId(out IntPtr id);

        [PreserveSig]
        int GetState(out uint state);
    }

    // ---- IAudioClient ----
    // Initialize, GetBufferSize, GetStreamLatency, GetCurrentPadding, IsFormatSupported,
    // GetMixFormat, GetDevicePeriod, Start, Stop, Reset, SetEventHandle, GetService
    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity,
            IntPtr format, IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint bufferFrames);

        [PreserveSig]
        int GetStreamLatency(out long latency);

        [PreserveSig]
        int GetCurrentPadding(out uint paddingFrames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr deviceFormat);

        [PreserveSig]
        int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    // ---- IAudioCaptureClient ----
    // GetBuffer, ReleaseBuffer, GetNextPacketSize
    [ComImport]
    [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(out IntPtr data, out uint framesToRead, out uint flags,
            out ulong devicePosition, out ulong qpcPosition);

        [PreserveSig]
        int ReleaseBuffer(uint framesRead);

        [PreserveSig]
        int GetNextPacketSize(out uint framesInNextPacket);
    }

    // ---- IPropertyStore ----
    // GetCount, GetAt, GetValue, SetValue, Commit
    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint propertyCount);

        [PreserveSig]
        int GetAt(uint propertyIndex, out PROPERTYKEY key);

        [PreserveSig]
        int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);

        [PreserveSig]
        int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);

        [PreserveSig]
        int Commit();
    }

    // ---- kernel32 / ole32 ----

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateEvent(IntPtr attributes, bool manualReset, bool initialState, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT value);
}

// TracePatch:done
