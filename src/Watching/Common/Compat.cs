using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Watching.Common;

/// <summary>
/// 现代 .NET 和 .NET Framework 4.8（Win7 版）的公共小工具。
///
/// 共享源码里凡是 net48 没有的 API（<c>Math.Clamp</c>、<c>Environment.TickCount64</c>、
/// <c>Rfc2898DeriveBytes.Pbkdf2</c>、<c>File.Move(...,true)</c>、<c>ReadAsync(Memory)</c> ...）
/// 都收敛到这一个文件：现代构建走 #else（原 API），Win7 构建走 #if WIN7（等价实现），
/// 调用方只写 Compat.Xxx(...)，两边不用各写一套。
/// </summary>
public static class Compat
{
    // ---------------- 数值 ----------------

    public static int Clamp(int value, int min, int max) { using (Watching.Common.Trace.Enter("Compat.Clamp")) { return value < min ? min : (value > max ? max : value); } }

    public static long Clamp(long value, long min, long max) { using (Watching.Common.Trace.Enter("Compat.Clamp")) { return value < min ? min : (value > max ? max : value); } }

    public static float Clamp(float value, float min, float max) { using (Watching.Common.Trace.Enter("Compat.Clamp")) { return value < min ? min : (value > max ? max : value); } }

    public static double Clamp(double value, double min, double max) { using (Watching.Common.Trace.Enter("Compat.Clamp")) { return value < min ? min : (value > max ? max : value); } }

    // ---------------- 时间 ----------------

    /// <summary>单调递增的毫秒数（只用来算间隔，不表示绝对时间）。</summary>
    public static long NowMs
    {
        get
        {
#if WIN7
            return (long)(System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 /
                          System.Diagnostics.Stopwatch.Frequency);
#else
            return Environment.TickCount64;
#endif
        }
    }

    // ---------------- 随机数 / 密码学 ----------------

    public static byte[] RandomBytes(int count)
    { using (Watching.Common.Trace.Enter("Compat.RandomBytes")) {
#if WIN7
        var buffer = new byte[count];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(buffer);
        return buffer;
#else
        return RandomNumberGenerator.GetBytes(count);
#endif
    } }

    /// <summary>等长比较，耗时与内容无关（避免密码校验的时序侧信道）。</summary>
    public static bool FixedTimeEquals(byte[] a, byte[] b)
    { using (Watching.Common.Trace.Enter("Compat.FixedTimeEquals")) {
        if (a == null || b == null) return ReferenceEquals(a, b);
        if (a.Length != b.Length) return false;
#if WIN7
        int diff = 0;
        for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
#else
        return CryptographicOperations.FixedTimeEquals(a, b);
#endif
    } }

    /// <summary>PBKDF2-SHA256，输出 <paramref name="length"/> 字节。</summary>
    public static byte[] Pbkdf2(string password, byte[] salt, int iterations, int length)
    { using (Watching.Common.Trace.Enter("Compat.Pbkdf2")) {
#if WIN7
        using (var kdf = new Rfc2898DeriveBytes(password, salt, iterations, HashAlgorithmName.SHA256))
        {
            return kdf.GetBytes(length);
        }
#else
        return Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, length);
#endif
    } }

    // ---------------- 文件 / 进程 ----------------

    /// <summary>移动文件并覆盖目标（net48 没有 File.Move(src,dst,overwrite)）。</summary>
    public static void MoveReplace(string source, string destination)
    { using (Watching.Common.Trace.Enter("Compat.MoveReplace")) {
#if WIN7
        if (File.Exists(destination)) File.Delete(destination);
        File.Move(source, destination);
#else
        File.Move(source, destination, true);
#endif
    } }

    /// <summary>当前 exe 的完整路径（写注册表自启动用）。</summary>
    public static string ExecutablePath
    {
        get
        {
            try
            {
#if WIN7
                return System.Reflection.Assembly.GetEntryAssembly()?.Location;
#else
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe))
                    return System.Reflection.Assembly.GetEntryAssembly()?.Location;
                return exe;
#endif
            }
            catch { return null; }
        }
    }

    // ---------------- 解析 / 字节 ----------------

    public static bool TryParseInt(ReadOnlySpan<char> text, out int value)
    { using (Watching.Common.Trace.Enter("Compat.TryParseInt")) {
#if WIN7
        return int.TryParse(text.ToString(), out value);
#else
        return int.TryParse(text, out value);
#endif
    } }

    public static bool TryParseUShortHex(ReadOnlySpan<char> text, out ushort value)
    { using (Watching.Common.Trace.Enter("Compat.TryParseUShortHex")) {
#if WIN7
        return ushort.TryParse(text.ToString(), System.Globalization.NumberStyles.HexNumber, null, out value);
#else
        return ushort.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out value);
#endif
    } }

    /// <summary>在 buffer[start, start+count) 里找第一个 value，返回相对下标；找不到返回 -1。</summary>
    public static int IndexOfByte(byte[] buffer, int start, int count, byte value)
    { using (Watching.Common.Trace.Enter("Compat.IndexOfByte")) {
        if (buffer == null || count <= 0) return -1;
#if WIN7
        int end = start + count;
        for (int i = start; i < end; i++)
        {
            if (buffer[i] == value) return i - start;
        }
        return -1;
#else
        return buffer.AsSpan(start, count).IndexOf(value);
#endif
    } }

    // ---------------- 网络流 ----------------

    public static Task<int> ReadAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    { using (Watching.Common.Trace.Enter("Compat.ReadAsync")) {
#if WIN7
        return stream.ReadAsync(buffer, offset, count, ct);
#else
        return stream.ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
#endif
    } }

    public static Task WriteAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    { using (Watching.Common.Trace.Enter("Compat.WriteAsync")) {
#if WIN7
        return stream.WriteAsync(buffer, offset, count, ct);
#else
        return stream.WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
#endif
    } }
}

// TracePatch:done
