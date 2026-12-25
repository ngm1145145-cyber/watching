using System;

namespace Watching.Mobile;

/// <summary>
/// 安卓端用的 µ-law（G.711）编解码。格式和服务端一致：16 kHz 单声道 µ-law。
/// 共享库 Watching.Common 没有链接进安卓工程，所以这里放一份最小实现。
///
/// 下行（听服务端麦克风）只需要 Decode；上行（#19 对讲）需要 Encode —— 两份算法和
/// 服务端 <c>AudioCodec</c> 里的一模一样，保证两边互相听得懂。
/// </summary>
public static class ULaw
{
    public const int SampleRate = 16000;
    public const int BlockBytes = 320;      // 20ms 一包

    private const int Bias = 0x84;
    private const int Clip = 32635;

    public static short Decode(byte ulaw)
    {
        ulaw = (byte)~ulaw;
        int sign = ulaw & 0x80;
        int exponent = (ulaw >> 4) & 0x07;
        int mantissa = ulaw & 0x0F;

        int sample = ((mantissa << 3) + Bias) << exponent;
        sample -= Bias;
        return (short)(sign != 0 ? -sample : sample);
    }

    /// <summary>µ-law → PCM16 小端字节（AudioTrack 要的就是这个）。</summary>
    public static byte[] Decode(byte[] ulaw, int offset, int count)
    {
        if (ulaw == null) return Array.Empty<byte>();
        if (offset < 0) offset = 0;
        if (offset + count > ulaw.Length) count = ulaw.Length - offset;
        if (count <= 0) return Array.Empty<byte>();

        var result = new byte[count * 2];
        for (int i = 0; i < count; i++)
        {
            short s = Decode(ulaw[offset + i]);
            result[i * 2] = (byte)(s & 0xFF);
            result[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return result;
    }

    /// <summary>PCM16 → µ-law（对讲上行用；和服务端 AudioCodec.MuLawEncode 同一套算法）。</summary>
    public static byte Encode(short sample)
    {
        int sign = (sample >> 8) & 0x80;
        if (sign != 0) sample = (short)-sample;
        if (sample > Clip) sample = Clip;
        sample = (short)(sample + Bias);

        int exponent = 7;
        for (int mask = 0x4000; (sample & mask) == 0 && exponent > 0; exponent--, mask >>= 1) { }

        int mantissa = (sample >> (exponent + 3)) & 0x0F;
        return (byte)~(sign | (exponent << 4) | mantissa);
    }

    /// <summary>PCM16 小端字节 → µ-law（count 是字节数，奇数尾巴丢掉）。</summary>
    public static byte[] Encode(byte[] pcm16, int count)
    {
        if (pcm16 == null) return Array.Empty<byte>();
        if (count > pcm16.Length) count = pcm16.Length;

        int samples = count / 2;
        var result = new byte[samples];
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            result[i] = Encode(s);
        }
        return result;
    }
}
