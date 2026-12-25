using System;

namespace Watching.Common;

/// <summary>
/// 麦克风音频的公共格式：16 kHz / 单声道 / G.711 µ-law（1 字节 = 1 个采样，16 KB/s）。
///
/// 为什么用 µ-law 而不是直接传 PCM：
///  * 带宽减半（PCM16 是 32 KB/s，µ-law 只要 16 KB/s），手机上听足够清楚；
///  * 编解码就两行位运算，不引任何第三方库；
///  * WAV 里可以直接用 format tag 7（µ-law）存，VLC / Windows 播放器都能直接放。
/// </summary>
public static class AudioCodec
{
    public const int SampleRate = 16000;

    /// <summary>一包 20ms：320 个采样。</summary>
    public const int BlockSamples = 320;

    /// <summary>µ-law 一包 320 字节；PCM16 一包 640 字节。</summary>
    public const int BlockBytes = 320;

    private const int Bias = 0x84;
    private const int Clip = 32635;

    /// <summary>PCM16 → µ-law。</summary>
    public static byte MuLawEncode(short sample)
    { using (Watching.Common.Trace.Enter("AudioCodec.MuLawEncode")) {
        int sign = (sample >> 8) & 0x80;
        if (sign != 0) sample = (short)-sample;
        if (sample > Clip) sample = Clip;
        sample = (short)(sample + Bias);

        int exponent = 7;
        for (int mask = 0x4000; (sample & mask) == 0 && exponent > 0; exponent--, mask >>= 1) { }

        int mantissa = (sample >> (exponent + 3)) & 0x0F;
        return (byte)~(sign | (exponent << 4) | mantissa);
    } }

    /// <summary>µ-law → PCM16。</summary>
    public static short MuLawDecode(byte ulaw)
    { using (Watching.Common.Trace.Enter("AudioCodec.MuLawDecode")) {
        ulaw = (byte)~ulaw;
        int sign = ulaw & 0x80;
        int exponent = (ulaw >> 4) & 0x07;
        int mantissa = ulaw & 0x0F;

        int sample = ((mantissa << 3) + Bias) << exponent;
        sample -= Bias;
        return (short)(sign != 0 ? -sample : sample);
    } }

    /// <summary>PCM16 字节（小端）→ µ-law。</summary>
    public static byte[] Encode(byte[] pcm16, int count)
    { using (Watching.Common.Trace.Enter("AudioCodec.Encode")) {
        if (pcm16 == null) return Array.Empty<byte>();
        if (count > pcm16.Length) count = pcm16.Length;

        int samples = count / 2;
        var result = new byte[samples];
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            result[i] = MuLawEncode(s);
        }
        return result;
    } }

    /// <summary>µ-law → PCM16 字节（小端）。</summary>
    public static byte[] Decode(byte[] ulaw, int offset, int count)
    { using (Watching.Common.Trace.Enter("AudioCodec.Decode")) {
        if (ulaw == null) return Array.Empty<byte>();
        if (offset < 0) offset = 0;
        if (offset + count > ulaw.Length) count = ulaw.Length - offset;
        if (count <= 0) return Array.Empty<byte>();

        var result = new byte[count * 2];
        for (int i = 0; i < count; i++)
        {
            short s = MuLawDecode(ulaw[offset + i]);
            result[i * 2] = (byte)(s & 0xFF);
            result[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return result;
    } }

    /// <summary>
    /// 生成 44 字节的 WAV 头（µ-law，format tag = 7）。
    /// <paramref name="dataBytes"/> 先随便填，写完后用 <see cref="FixWavHeader"/> 修正即可。
    /// </summary>
    public static byte[] BuildWavHeader(int dataBytes)
    { using (Watching.Common.Trace.Enter("AudioCodec.BuildWavHeader")) {
        var h = new byte[44];
        void Ascii(int offset, string s)
        {
            for (int i = 0; i < s.Length; i++) h[offset + i] = (byte)s[i];
        }
        void I32(int offset, int value)
        {
            h[offset] = (byte)(value & 0xFF);
            h[offset + 1] = (byte)((value >> 8) & 0xFF);
            h[offset + 2] = (byte)((value >> 16) & 0xFF);
            h[offset + 3] = (byte)((value >> 24) & 0xFF);
        }
        void I16(int offset, int value)
        {
            h[offset] = (byte)(value & 0xFF);
            h[offset + 1] = (byte)((value >> 8) & 0xFF);
        }

        Ascii(0, "RIFF");
        I32(4, 36 + dataBytes);      // RIFF chunk size
        Ascii(8, "WAVE");

        Ascii(12, "fmt ");
        I32(16, 16);                 // fmt chunk size（16 = 不带 cbSize 的标准头，兼容性最好）
        I16(20, 7);                  // WAVE_FORMAT_MULAW
        I16(22, 1);                  // 单声道
        I32(24, SampleRate);
        I32(28, SampleRate);         // 每秒字节数（8 bit 单声道）
        I16(32, 1);                  // block align
        I16(34, 8);                  // bits per sample

        Ascii(36, "data");
        I32(40, dataBytes);
        return h;
    } }

    /// <summary>把已经写好的 WAV 头里的两个长度字段按实际数据大小修正。</summary>
    public static void FixWavHeader(byte[] header, int dataBytes)
    { using (Watching.Common.Trace.Enter("AudioCodec.FixWavHeader")) {
        if (header == null || header.Length < 44) return;
        void I32(int offset, int value)
        {
            header[offset] = (byte)(value & 0xFF);
            header[offset + 1] = (byte)((value >> 8) & 0xFF);
            header[offset + 2] = (byte)((value >> 16) & 0xFF);
            header[offset + 3] = (byte)((value >> 24) & 0xFF);
        }
        I32(4, 36 + dataBytes);
        I32(40, dataBytes);
    } }

    /// <summary>把 WAV 文件内容重建成「长度字段正确」的字节数组（边录边播时很有用）。</summary>
    public static byte[] RebuildWav(byte[] fileBytes)
    { using (Watching.Common.Trace.Enter("AudioCodec.RebuildWav")) {
        if (fileBytes == null || fileBytes.Length <= 44) return fileBytes;

        int dataBytes = fileBytes.Length - 44;
        var result = new byte[fileBytes.Length];
        Buffer.BlockCopy(fileBytes, 0, result, 0, fileBytes.Length);
        FixWavHeader(result, dataBytes);
        return result;
    } }
}

// TracePatch:done
