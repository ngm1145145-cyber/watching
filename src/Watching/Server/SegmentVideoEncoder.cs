using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// 边录边编码：把每一帧 JPEG 从标准输入喂给 ffmpeg，让它实时编成 H.264。
///
/// 关键点是 **-use_wallclock_as_timestamps 1**：ffmpeg 按「读到这一帧时的墙上时间」打时间戳，
/// 所以画面变化才录（帧间隔不均匀）也能得到正确的时长，不会出现「5 分钟的录像 40 秒放完」。
///
/// 输出先写成临时 .mkv（流式写安全，进程被强杀也能恢复），分段结束时再由
/// <see cref="MuxAsync"/> 把音频混进去、转封装成 .mp4 / .mkv。
/// </summary>
public sealed class SegmentVideoEncoder : IDisposable
{
    private readonly Process _process;
    private readonly Stream _stdin;
    private readonly StringBuilder _stderr = new();
    private readonly object _stderrGate = new();
    private bool _closed;

    public string TempPath { get; }
    public bool Failed { get; private set; }

    private SegmentVideoEncoder(Process process, Stream stdin, string tempPath)
    {
        _process = process;
        _stdin = stdin;
        TempPath = tempPath;
    }

    /// <summary>
    /// 启动一个编码器；失败返回 null（调用方继续录 MJPEG）。
    /// 输入按**固定帧率**喂（画面没变化时重复上一帧），所以时长就是真实录制时长，
    /// 重复帧在 H.264 里只占几十字节，体积几乎不涨。
    /// </summary>
    public static SegmentVideoEncoder Start(string tempPath, int crf, int fps)
    { using (Watching.Common.Trace.Enter("SegmentVideoEncoder.Start")) {
        string exe = FfmpegTool.ExePath;
        if (string.IsNullOrEmpty(exe)) return null;

        int quality = Compat.Clamp(crf, 16, 34);
        int rate = Compat.Clamp(fps, 1, 30);

        string args =
            "-hide_banner -loglevel error -nostdin -y " +
            "-f mjpeg -framerate " + rate + " -i pipe:0 " +
            "-an -c:v libx264 -preset veryfast -crf " + quality +
            " -pix_fmt yuv420p -g " + (rate * 4) + " -f matroska " + Quote(tempPath);

        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            var process = new Process { StartInfo = psi };
            var encoder = new SegmentVideoEncoder(process, null, tempPath);
            process.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                lock (encoder._stderrGate)
                {
                    if (encoder._stderr.Length < 4000) encoder._stderr.AppendLine(e.Data);
                }
            };

            if (!process.Start())
            {
                process.Dispose();
                return null;
            }

            process.BeginErrorReadLine();

            // 包一层：拿到 stdin
            var started = new SegmentVideoEncoder(process, process.StandardInput.BaseStream, tempPath);
            return started;
        }
        catch (Exception ex)
        {
            Log.Write("[录制] 启动 H.264 编码器失败：" + ex.Message);
            return null;
        }
    } }

    /// <summary>喂一帧完整 JPEG。管道写失败就标记失败，后续不再写（下次分段重来）。</summary>
    public void Write(byte[] jpeg)
    { using (Watching.Common.Trace.Enter("SegmentVideoEncoder.Write")) {
        if (_closed || Failed || jpeg == null || jpeg.Length < 4) return;
        try
        {
            _stdin.Write(jpeg, 0, jpeg.Length);
            _stdin.Flush();
        }
        catch (Exception ex)
        {
            Failed = true;
            Log.Write("[录制] 写编码器管道失败：" + ex.Message);
        }
    } }

    /// <summary>收尾：关掉 stdin 让 ffmpeg 把文件写完整。返回是否成功（临时文件是否可用）。</summary>
    public bool Finish(int timeoutMs = 20000)
    { using (Watching.Common.Trace.Enter("SegmentVideoEncoder.Finish")) {
        if (_closed) return !Failed && File.Exists(TempPath);
        _closed = true;

        try { _stdin?.Flush(); } catch { }
        try { _stdin?.Dispose(); } catch { }
        try { _process.StandardInput.Close(); } catch { }

        try
        {
            if (!_process.WaitForExit(timeoutMs))
            {
                try { _process.Kill(); } catch { }
                Failed = true;
                Log.Write("[录制] 编码器收尾超时，已强制结束");
            }
            else if (_process.ExitCode != 0)
            {
                string err;
                lock (_stderrGate) err = _stderr.ToString().Trim();
                Failed = true;
                Log.Write($"[录制] 编码器退出码 {_process.ExitCode}：{Shorten(err, 300)}");
            }
        }
        catch (Exception ex)
        {
            Failed = true;
            Log.Write("[录制] 编码器收尾异常：" + ex.Message);
        }

        return !Failed && File.Exists(TempPath);
    } }

    /// <summary>
    /// 把「临时视频 + 麦克风 wav」混流成最终的 .mp4 / .mkv（视频流直接 copy，不重编码）。
    /// </summary>
    public static bool Mux(string tempPath, string wavPath, string outPath, string format, int timeoutMs = 120000)
    { using (Watching.Common.Trace.Enter("SegmentVideoEncoder.Mux")) {
        bool hasAudio = !string.IsNullOrEmpty(wavPath) && File.Exists(wavPath) &&
                        new FileInfo(wavPath).Length > 44;

        string audioIn = hasAudio ? " -i " + Quote(wavPath) : "";
        string audioOut = hasAudio ? " -c:a aac -b:a 64k -shortest" : " -an";
        string faststart = format == "mp4" ? " -movflags +faststart" : "";

        string args =
            "-hide_banner -loglevel error -y -i " + Quote(tempPath) + audioIn +
            " -c:v copy" + audioOut + faststart + " " + Quote(outPath);

        int code = FfmpegTool.Run(args, timeoutMs, out string error);
        if (code != 0)
        {
            Log.Write($"[录制] 生成 {format.ToUpperInvariant()} 失败（exit={code}）：{Shorten(error, 300)}");
            return false;
        }

        return File.Exists(outPath);
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("SegmentVideoEncoder.Dispose")) {
        try { if (!_closed) Finish(5000); } catch { }
        try { _process.Dispose(); } catch { }
    } }

    internal static string Quote(string text) { using (Watching.Common.Trace.Enter("SegmentVideoEncoder.Quote")) { return "\"" + (text ?? "").Replace("\"", "") + "\""; } }

    private static string Shorten(string text, int max)
    { using (Watching.Common.Trace.Enter("SegmentVideoEncoder.Shorten")) {
        if (string.IsNullOrEmpty(text)) return "";
        text = text.Replace("\r", " ").Replace("\n", " ");
        return text.Length <= max ? text : text.Substring(0, max) + "…";
    } }
}

// TracePatch:done
