using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// 麦克风采集（winmm / waveIn，零第三方依赖，Win7 也能跑）。
///
/// 输出统一成 <see cref="AudioCodec"/> 的格式：16 kHz 单声道 µ-law，每 20ms 一包 320 字节。
/// 设备不支持 16k 时（虚拟声卡常见），按驱动给的原生采样率采集，再用线性插值降采样到 16k。
///
/// 用 CALLBACK_EVENT + 轮询线程，而不是 CALLBACK_FUNCTION：
/// 回调函数是「原生线程直接跳进托管代码」，在 .NET 5+ 上容易踩 GC/线程状态问题；
/// 事件 + 轮询多花 200ms 的唤醒延迟，但稳定得多。
/// </summary>
public sealed class MicCapture : IDisposable
{
    private const string Tag = "麦克风";
    private const int BlockMs = 20;
    private const int PcmBytesPerBlock = AudioCodec.BlockSamples * 2;   // 640
    private const int BufferCount = 6;
    private const uint CallbackEvent = 0x00050000;
    private const uint WhdrDone = 0x00000001;
    private const uint WhdrPrepared = 0x00000002;
    private const int WaveMapper = -1;

    private readonly object _gate = new();

    private IntPtr _hwi = IntPtr.Zero;
    private IntPtr _eventHandle = IntPtr.Zero;
    private IntPtr[] _headers;
    private IntPtr[] _buffers;
    private Thread _worker;
    private volatile bool _running;
    private int _device = -1;
    private int _srcRate = AudioCodec.SampleRate;
    private long _dbgBuffers;
    private long _dbgAddErrors;

    /// <summary>每 20ms 一包 µ-law（320 字节）。回调在采集线程上，订阅方要快进快出。</summary>
    public event Action<byte[]> Data;

    public bool IsRunning => _running;
    public int CurrentDevice => _device;

    // ==================== 设备枚举 ====================

    public static int DeviceCount => waveInGetNumDevs();

    public static string[] GetDeviceNames()
    { using (Watching.Common.Trace.Enter("MicCapture.GetDeviceNames")) {
        int n = waveInGetNumDevs();
        var list = new string[n];
        for (int i = 0; i < n; i++)
        {
            list[i] = GetDeviceName(i);
        }
        return list;
    } }

    public static string GetDeviceName(int index)
    { using (Watching.Common.Trace.Enter("MicCapture.GetDeviceName")) {
        try
        {
            if (index < 0) index = 0;
            var caps = new WAVEINCAPS();
            int rc = waveInGetDevCaps((UIntPtr)index, out caps, Marshal.SizeOf(typeof(WAVEINCAPS)));
            if (rc == 0 && !string.IsNullOrWhiteSpace(caps.szPname)) return caps.szPname.Trim();
        }
        catch { }
        return "麦克风 " + (index + 1);
    } }

    // ==================== 启停 ====================

    /// <summary>开始采集；deviceIndex &lt; 0 表示系统默认设备。已经在采同一个设备就直接返回 true。</summary>
    public bool Start(int deviceIndex)
    { using (Watching.Common.Trace.Enter("MicCapture.Start")) {
        lock (_gate)
        {
            if (_running && _device == deviceIndex) return true;
            StopLocked();

            if (deviceIndex >= waveInGetNumDevs()) deviceIndex = -1;

            // 优先 16k；不行就退到设备常见的 48k / 44.1k，之后软件降采样
            int[] rates = { AudioCodec.SampleRate, 48000, 44100 };
            int opened = -1;
            foreach (var rate in rates)
            {
                if (TryOpen(deviceIndex, rate)) { opened = rate; break; }
            }
            if (opened < 0)
            {
                Log.Write($"[{Tag}] 打开失败：{GetDeviceName(deviceIndex)}（设备不支持单声道 16 位采集）");
                return false;
            }

            _srcRate = opened;
            _device = deviceIndex;
            _running = true;

            int rc = waveInStart(_hwi);
            if (rc != 0)
            {
                Log.Write($"[{Tag}] waveInStart 失败：{rc}");
                StopLocked();
                return false;
            }

            _worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "watching-mic",
                Priority = ThreadPriority.AboveNormal
            };
            _worker.Start();

            Log.Write($"[{Tag}] 开始采集：{GetDeviceName(deviceIndex)}（{opened} Hz → {AudioCodec.SampleRate} Hz µ-law）");
            return true;
        }
    } }

    private bool TryOpen(int deviceIndex, int rate)
    { using (Watching.Common.Trace.Enter("MicCapture.TryOpen")) {
        var fmt = new WAVEFORMATEX
        {
            wFormatTag = 1,                 // PCM
            nChannels = 1,
            nSamplesPerSec = (uint)rate,
            nAvgBytesPerSec = (uint)(rate * 2),
            nBlockAlign = 2,
            wBitsPerSample = 16,
            cbSize = 0
        };

        _eventHandle = CreateEvent(IntPtr.Zero, false, false, null);
        if (_eventHandle == IntPtr.Zero) return false;

        int rc = waveInOpen(out _hwi, deviceIndex < 0 ? WaveMapper : deviceIndex, ref fmt,
            _eventHandle, IntPtr.Zero, CallbackEvent);
        if (rc != 0)
        {
            _hwi = IntPtr.Zero;
            CloseHandle(_eventHandle);
            _eventHandle = IntPtr.Zero;
            return false;
        }

        int hdrSize = Marshal.SizeOf(typeof(WAVEHDR));
        _headers = new IntPtr[BufferCount];
        _buffers = new IntPtr[BufferCount];

        for (int i = 0; i < BufferCount; i++)
        {
            _buffers[i] = Marshal.AllocHGlobal(PcmBytesPerBlock);
            var hdr = new WAVEHDR
            {
                lpData = _buffers[i],
                dwBufferLength = (uint)PcmBytesPerBlock,
                dwFlags = 0
            };
            _headers[i] = Marshal.AllocHGlobal(hdrSize);
            Marshal.StructureToPtr(hdr, _headers[i], false);

            waveInPrepareHeader(_hwi, _headers[i], (uint)hdrSize);
            waveInAddBuffer(_hwi, _headers[i], (uint)hdrSize);
        }
        return true;
    } }

    public void Stop()
    { using (Watching.Common.Trace.Enter("MicCapture.Stop")) {
        lock (_gate) StopLocked();
    } }

    private void StopLocked()
    { using (Watching.Common.Trace.Enter("MicCapture.StopLocked")) {
        if (!_running && _hwi == IntPtr.Zero) return;

        _running = false;

        try { _worker?.Join(600); } catch { }
        _worker = null;

        try
        {
            if (_hwi != IntPtr.Zero)
            {
                waveInStop(_hwi);
                waveInReset(_hwi);
            }
        }
        catch { }

        int hdrSize = Marshal.SizeOf(typeof(WAVEHDR));
        if (_headers != null)
        {
            foreach (var h in _headers)
            {
                try
                {
                    if (_hwi != IntPtr.Zero) waveInUnprepareHeader(_hwi, h, (uint)hdrSize);
                }
                catch { }
                try { Marshal.FreeHGlobal(h); } catch { }
            }
            _headers = null;
        }
        if (_buffers != null)
        {
            foreach (var b in _buffers)
            {
                try { Marshal.FreeHGlobal(b); } catch { }
            }
            _buffers = null;
        }

        if (_hwi != IntPtr.Zero)
        {
            try { waveInClose(_hwi); } catch { }
            _hwi = IntPtr.Zero;
        }
        if (_eventHandle != IntPtr.Zero)
        {
            try { CloseHandle(_eventHandle); } catch { }
            _eventHandle = IntPtr.Zero;
        }

        if (_device >= 0) Log.Write($"[{Tag}] 已停止采集：{GetDeviceName(_device)}");
        _device = -1;
        ResetResampler();
    } }

    public void Dispose() { using (Watching.Common.Trace.Enter("MicCapture.Dispose")) { Stop(); } }

    // ==================== 采集线程 ====================

    private void WorkerLoop()
    {
        int hdrSize = Marshal.SizeOf(typeof(WAVEHDR));

        while (_running)
        {
            try { WaitForSingleObject(_eventHandle, 200); } catch { }
            if (!_running) break;

            for (int i = 0; i < _headers.Length; i++)
            {
                if (!_running) break;

                WAVEHDR hdr;
                try { hdr = Marshal.PtrToStructure<WAVEHDR>(_headers[i]); }
                catch { continue; }

                if ((hdr.dwFlags & WhdrDone) == 0) continue;

                uint bytes = hdr.dwBytesRecorded > 0 ? hdr.dwBytesRecorded : hdr.dwBufferLength;
                if (bytes >= 2 && bytes <= PcmBytesPerBlock)
                {
                    var pcm = new byte[bytes];
                    try { Marshal.Copy(hdr.lpData, pcm, 0, (int)bytes); } catch { pcm = null; }
                    if (pcm != null) Process(pcm, (int)bytes);
                }

                if (!_running) break;

                // 把缓冲重新丢回驱动
                try
                {
                    // 只清 WHDR_DONE，别动驱动标记的 WHDR_PREPARED —— 清成 0 之后再 AddBuffer
                    // 会一直返回 34（WAVERR_UNPREPARED），表现为「只录到最开始 6 个缓冲」
                    hdr.dwFlags = hdr.dwFlags & ~WhdrDone;
                    hdr.dwBytesRecorded = 0;
                    Marshal.StructureToPtr(hdr, _headers[i], false);
                    int addRc = waveInAddBuffer(_hwi, _headers[i], (uint)hdrSize);
                    if (addRc != 0)
                    {
                        _dbgAddErrors++;
                        if (_dbgAddErrors < 5) Log.Write($"[麦克风][诊断] waveInAddBuffer 返回 {addRc}");
                    }
                    _dbgBuffers++;
                }
                catch (Exception ex)
                {
                    Log.Write("[麦克风][诊断] 异常：" + ex.Message);
                }
            }
        }
    }

    private void Process(byte[] pcm, int bytes)
    { using (Watching.Common.Trace.Enter("MicCapture.Process")) {
        int samples = bytes / 2;
        if (samples <= 0) return;

        var shorts = new short[samples];
        for (int i = 0; i < samples; i++) shorts[i] = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));

        if (_srcRate != AudioCodec.SampleRate)
        {
            shorts = Resample(shorts);
            if (shorts.Length == 0) return;
        }

        // 切成 20ms 一包；不足一包的尾巴丢掉（下一包会补上，最多损失 19ms）
        for (int off = 0; off + AudioCodec.BlockSamples <= shorts.Length; off += AudioCodec.BlockSamples)
        {
            var ulaw = new byte[AudioCodec.BlockSamples];
            for (int i = 0; i < AudioCodec.BlockSamples; i++)
                ulaw[i] = AudioCodec.MuLawEncode(shorts[off + i]);

            try { Data?.Invoke(ulaw); } catch { }
        }
    } }

    // ==================== 简单线性降采样 ====================

    private readonly List<short> _resampleBuf = new();
    private double _resamplePos;

    private void ResetResampler()
    {
        _resampleBuf.Clear();
        _resamplePos = 0;
    }

    private short[] Resample(short[] input)
    {
        for (int i = 0; i < input.Length; i++) _resampleBuf.Add(input[i]);

        double step = (double)_srcRate / AudioCodec.SampleRate;
        var output = new List<short>((int)(input.Length / step) + 2);

        while (true)
        {
            int i0 = (int)_resamplePos;
            if (i0 + 1 >= _resampleBuf.Count) break;

            double t = _resamplePos - i0;
            output.Add((short)(_resampleBuf[i0] * (1 - t) + _resampleBuf[i0 + 1] * t));
            _resamplePos += step;
        }

        int consumed = (int)_resamplePos;
        if (consumed > 0)
        {
            _resampleBuf.RemoveRange(0, consumed);
            _resamplePos -= consumed;
        }
        return output.ToArray();
    }

    // ==================== winmm ====================

    [StructLayout(LayoutKind.Sequential)]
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WAVEINCAPS
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")] private static extern int waveInGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int waveInGetDevCaps(UIntPtr uDeviceId, out WAVEINCAPS caps, int cbCaps);

    [DllImport("winmm.dll")]
    private static extern int waveInOpen(out IntPtr hwi, int uDeviceId, ref WAVEFORMATEX format,
        IntPtr callback, IntPtr instance, uint flags);

    [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(IntPtr hwi, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern int waveInAddBuffer(IntPtr hwi, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern int waveInStart(IntPtr hwi);
    [DllImport("winmm.dll")] private static extern int waveInStop(IntPtr hwi);
    [DllImport("winmm.dll")] private static extern int waveInReset(IntPtr hwi);
    [DllImport("winmm.dll")] private static extern int waveInClose(IntPtr hwi);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateEvent(IntPtr attributes, bool manualReset, bool initialState, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
}

// TracePatch:done
