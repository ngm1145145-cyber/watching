using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// 找 ffmpeg 并把参数拼给它。
///
/// 查找顺序（先按系统位数挑，再退回另一个）：
///   1. 程序目录\ffmpeg.exe
///   2. 程序目录\ffmpeg\x64\ffmpeg.exe（64 位系统）或 ffmpeg\x86\ffmpeg.exe（32 位系统）
///   3. 另一个位数的目录（万一放错了也能救）
///   4. PATH 里的 ffmpeg.exe
/// 环境变量 WATCHING_FFMPEG 可以直接指定完整路径。
///
/// 找不到也不报错：MP4/MKV 自动跳过，只录 MJPEG（日志里会写一次原因）。
/// </summary>
public static class FfmpegTool
{
    private static readonly object Gate = new();
    private static bool _searched;
    private static string _path;
    private static bool _logged;

    /// <summary>ffmpeg 完整路径；没找到是 null。</summary>
    public static string ExePath
    {
        get
        {
            lock (Gate)
            {
                if (!_searched) { _searched = true; _path = Find(); }
                return _path;
            }
        }
    }

    public static bool Available => !string.IsNullOrEmpty(ExePath);

    private static string Find()
    { using (Watching.Common.Trace.Enter("FfmpegTool.Find")) {
        try
        {
            var env = Environment.GetEnvironmentVariable("WATCHING_FFMPEG");
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;

            string baseDir = AppContext.BaseDirectory;
            var candidates = new List<string>();

            candidates.Add(Path.Combine(baseDir, "ffmpeg.exe"));

            bool x64 = Environment.Is64BitOperatingSystem;
            string first = x64 ? "x64" : "x86";
            string second = x64 ? "x86" : "x64";

            candidates.Add(Path.Combine(baseDir, "ffmpeg", first, "ffmpeg.exe"));
            candidates.Add(Path.Combine(baseDir, "ffmpeg", second, "ffmpeg.exe"));

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate)) return candidate;
            }

            // PATH
            var paths = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in paths.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    string full = Path.Combine(dir.Trim(), "ffmpeg.exe");
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
        }
        catch { }

        return null;
    } }

    /// <summary>没找到时写一次日志（别刷屏）。</summary>
    public static void LogMissingOnce()
    { using (Watching.Common.Trace.Enter("FfmpegTool.LogMissingOnce")) {
        if (Available || _logged) return;
        _logged = true;
        Log.Write("[录制] 没找到 ffmpeg.exe，MP4/MKV 录制已跳过（只录 MJPEG）。" +
                  "把 ffmpeg.exe 放到程序目录或 ffmpeg\\x64 子目录即可开启。");
    } }

    /// <summary>跑一次 ffmpeg 并等它结束（混流/转封装用）。返回退出码，-1 表示启动失败。</summary>
    public static int Run(string arguments, int timeoutMs, out string errorText)
    { using (Watching.Common.Trace.Enter("FfmpegTool.Run")) {
        errorText = "";
        string exe = ExePath;
        if (string.IsNullOrEmpty(exe)) { errorText = "ffmpeg not found"; return -1; }

        try
        {
            var psi = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            using var process = new Process { StartInfo = psi };
            var err = new StringBuilder();

            // #12：ffmpeg 的输出**全量**落进 debug.log（用户要求「ffmpeg 本身要输出详细日志」）。
            // 命令本身也记下来，否则出了问题看不出是哪个参数不对。
            DebugMode.Write("FFMPEG", "启动：" + exe + " " + arguments);

            process.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                lock (err) { if (err.Length < 4000) err.AppendLine(e.Data); }
                DebugMode.Write("FFMPEG-ERR", e.Data);      // 不截断，逐行写 debug.log
            };

            if (!process.Start()) { errorText = "start failed"; return -1; }
            process.BeginErrorReadLine();

            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(); } catch { }
                errorText = "timeout";
                DebugMode.Write("FFMPEG", "超时被终止（" + timeoutMs + "ms）：" + arguments);
                return -1;
            }

            // 读干净的 stdout（防止管道写满卡住）
            try { process.StandardOutput.ReadToEnd(); } catch { }

            lock (err) errorText = err.ToString().Trim();
            DebugMode.Write("FFMPEG", "退出码 " + process.ExitCode + "：" + arguments);
            return process.ExitCode;
        }
        catch (Exception ex)
        {
            errorText = ex.Message;
            return -1;
        }
    } }
}

// TracePatch:done
