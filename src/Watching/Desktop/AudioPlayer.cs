using System;
using System.Runtime.InteropServices;
using System.Threading;
using Watching.Common;

namespace Watching.Desktop;

/// <summary>
/// 本机播放：枚举播放设备 + 播放 16 kHz 单声道 16-bit PCM（winmm / waveOut，零第三方依赖）。
///
/// 用法：构造时指定设备 → <see cref="Write"/> 喂 PCM（阻塞到有空闲缓冲，天然限流）→ Dispose。
/// 6 个 100ms 缓冲 ≈ 600ms 抖动余量，手机上抖一抖也不会断音。
/// </summary>
public sealed class AudioPlayer : IDisposable
{
    private const int BufferCount = 6;
    private const int BlockMs = 100;
    private const uint WhdrDone = 0x00000001;
    private const int WaveMapper = -1;

    private readonly object _gate = new();
    private readonly int _bufferBytes;

    private IntPtr _handle = IntPtr.Zero;
    private IntPtr[] _headerPtrs;
    private IntPtr[] _bufferPtrs;
    private bool[] _used;
    private bool _disposed;

    public int SampleRate { get; }

    public static string[] GetDeviceNames()
    { using (Watching.Common.Trace.Enter("AudioPlayer.GetDeviceNames")) {
        int n = waveOutGetNumDevs();
        var names = new string[n];
        for (int i = 0; i < n; i++)
        {
            try
            {
                WAVEOUTCAPS caps;
                names[i] = waveOutGetDevCaps((UIntPtr)i, out caps, Marshal.SizeOf(typeof(WAVEOUTCAPS))) == 0
                    ? caps.szPname.Trim()
                    : "播放设备 " + (i + 1);
            }
            catch { names[i] = "播放设备 " + (i + 1); }
        }
        return names;
    } }

    public AudioPlayer(int deviceIndex, int sampleRate = AudioCodec.SampleRate)
    {
        SampleRate = sampleRate;
        _bufferBytes = sampleRate * 2 * BlockMs / 1000;

        var format = new WAVEFORMATEX
        {
            wFormatTag = 1,
            nChannels = 1,
            nSamplesPerSec = (uint)sampleRate,
            nAvgBytesPerSec = (uint)(sampleRate * 2),
            nBlockAlign = 2,
            wBitsPerSample = 16,
            cbSize = 0
        };

        int rc = waveOutOpen(out _handle, deviceIndex < 0 ? WaveMapper : deviceIndex, ref format,
            IntPtr.Zero, IntPtr.Zero, 0);
        if (rc != 0)
        {
            _handle = IntPtr.Zero;
            throw new InvalidOperationException("打开播放设备失败（winmm 错误码 " + rc + "）");
        }

        int headerSize = Marshal.SizeOf(typeof(WAVEHDR));
        _headerPtrs = new IntPtr[BufferCount];
        _bufferPtrs = new IntPtr[BufferCount];
        _used = new bool[BufferCount];

        for (int i = 0; i < BufferCount; i++)
        {
            _bufferPtrs[i] = Marshal.AllocHGlobal(_bufferBytes);
            var header = new WAVEHDR { lpData = _bufferPtrs[i], dwBufferLength = (uint)_bufferBytes };
            _headerPtrs[i] = Marshal.AllocHGlobal(headerSize);
            Marshal.StructureToPtr(header, _headerPtrs[i], false);
            waveOutPrepareHeader(_handle, _headerPtrs[i], (uint)headerSize);
        }
    }

    /// <summary>写入一段 PCM16（小端）数据；会阻塞到有缓冲空出来（等于按实时速率播放）。</summary>
    public void Write(byte[] pcm, int offset, int count)
    { using (Watching.Common.Trace.Enter("AudioPlayer.Write")) {
        if (pcm == null || count <= 0) return;

        int headerSize = Marshal.SizeOf(typeof(WAVEHDR));
        while (count > 0 && !_disposed)
        {
            int index = WaitFreeBuffer(3000);
            if (index < 0) return;      // 设备卡死：丢掉这段，别把读取线程堵死

            int chunk = Math.Min(count, _bufferBytes);
            lock (_gate)
            {
                try
                {
                    Marshal.Copy(pcm, offset, _bufferPtrs[index], chunk);

                    var header = Marshal.PtrToStructure<WAVEHDR>(_headerPtrs[index]);
                    header.dwBufferLength = (uint)chunk;
                    header.dwBytesRecorded = 0;
                    // 只清 WHDR_DONE，保留驱动标记的 WHDR_PREPARED（清成 0 会写失败）
                    header.dwFlags = header.dwFlags & ~WhdrDone;
                    Marshal.StructureToPtr(header, _headerPtrs[index], false);

                    waveOutWrite(_handle, _headerPtrs[index], (uint)headerSize);
                    _used[index] = true;
                }
                catch { return; }
            }

            offset += chunk;
            count -= chunk;
        }
    } }

    private int WaitFreeBuffer(int timeoutMs)
    { using (Watching.Common.Trace.Enter("AudioPlayer.WaitFreeBuffer")) {
        long deadline = Compat.NowMs + timeoutMs;
        while (Compat.NowMs < deadline && !_disposed)
        {
            for (int i = 0; i < _headerPtrs.Length; i++)
            {
                if (!_used[i]) return i;
                try
                {
                    var header = Marshal.PtrToStructure<WAVEHDR>(_headerPtrs[i]);
                    if ((header.dwFlags & WhdrDone) != 0) return i;
                }
                catch { return i; }
            }
            Thread.Sleep(5);
        }
        return -1;
    } }

    public void Stop()
    { using (Watching.Common.Trace.Enter("AudioPlayer.Stop")) {
        if (_handle == IntPtr.Zero) return;

        int headerSize = Marshal.SizeOf(typeof(WAVEHDR));
        try { waveOutReset(_handle); } catch { }

        if (_headerPtrs != null)
        {
            foreach (var h in _headerPtrs)
            {
                try { waveOutUnprepareHeader(_handle, h, (uint)headerSize); } catch { }
                try { Marshal.FreeHGlobal(h); } catch { }
            }
            _headerPtrs = null;
        }
        if (_bufferPtrs != null)
        {
            foreach (var b in _bufferPtrs)
            {
                try { Marshal.FreeHGlobal(b); } catch { }
            }
            _bufferPtrs = null;
        }

        try { waveOutClose(_handle); } catch { }
        _handle = IntPtr.Zero;
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("AudioPlayer.Dispose")) {
        if (_disposed) return;
        _disposed = true;
        Stop();
    } }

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
    private struct WAVEOUTCAPS
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
        public uint dwSupport;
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

    [DllImport("winmm.dll")] private static extern int waveOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int waveOutGetDevCaps(UIntPtr id, out WAVEOUTCAPS caps, int size);
    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out IntPtr handle, int deviceId, ref WAVEFORMATEX format,
        IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr handle);
    [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr handle);
}

// TracePatch:done
