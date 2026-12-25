using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Watching.Common;

namespace Watching.Server;

/// <summary>远程命令的执行结果。</summary>
public sealed class ExecResult
{
    public bool TimedOut;
    public int ExitCode;
    public string Output = "";
    public string Error = "";
}

/// <summary>
/// 执行客户端请求的命令（cmd.exe）。**只有在服务端本机点了「允许执行」之后才会走到这里。**
///
/// 几点硬性约束：
///  * 不交互：CreateNoWindow + 重定向标准输出/错误，需要交互的命令会一直等到超时被强杀；
///  * 有超时：默认 30 秒，到点整棵进程树杀掉（`taskkill` 之后还活着的子进程也一起杀）；
///  * 有上限：输出最多回传 64K 字符，再多就截断，免得把 WebSocket 撑爆；
///  * 编码：按系统 OEM 代码页解码（中文 Windows 就是 GBK），这样 cmd 内置命令的中文不乱码。
/// </summary>
public static class RemoteProcess
{
    public const int MaxOutputChars = 64 * 1024;

    public static async Task<ExecResult> RunAsync(string command, int timeoutSeconds, CancellationToken ct)
    { using (Watching.Common.Trace.Enter("RemoteProcess.RunAsync")) {
        var result = new ExecResult();
        int seconds = Compat.Clamp(timeoutSeconds, 1, 3600);

        var encoding = ConsoleEncoding();
        var psi = new ProcessStartInfo("cmd.exe", "/d /c " + command)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding
        };

        using var process = new Process { StartInfo = psi };
        process.Start();

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();

        // net48 没有 WaitForExitAsync：包一层任务
        var exitTask = Task.Run(() =>
        {
            try { process.WaitForExit(); } catch { }
            return true;
        });

        var finished = await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(seconds), ct)).ConfigureAwait(false);
        bool exited = finished == exitTask;

        if (!exited)
        {
            result.TimedOut = true;
            try
            {
#if WIN7
                process.Kill();
#else
                process.Kill(true);
#endif
            }
            catch { }
            try { await Task.WhenAny(exitTask, Task.Delay(1500)).ConfigureAwait(false); } catch { }
        }
        else
        {
            try { result.ExitCode = process.ExitCode; } catch { }
        }

        result.Output = Truncate(SafeResult(stdout));
        result.Error = Truncate(SafeResult(stderr));
        return result;
    } }

    private static string SafeResult(Task<string> task)
    { using (Watching.Common.Trace.Enter("RemoteProcess.SafeResult")) {
        try
        {
            if (!task.Wait(2000)) return "";
            return task.Result ?? "";
        }
        catch { return ""; }
    } }

    private static string Truncate(string text)
    { using (Watching.Common.Trace.Enter("RemoteProcess.Truncate")) {
        if (string.IsNullOrEmpty(text)) return "";
        text = text.Replace("\0", "");
        if (text.Length <= MaxOutputChars) return text;
        return text.Substring(0, MaxOutputChars) + "\r\n…（输出过长，已截断）";
    } }

    private static Encoding ConsoleEncoding()
    { using (Watching.Common.Trace.Enter("RemoteProcess.ConsoleEncoding")) {
        try
        {
#if !WIN7
            // .NET Core 默认不带 OEM 代码页（936 等），要先注册
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
#endif
            return Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch
        {
            return Encoding.UTF8;
        }
    } }
}

// TracePatch:done
