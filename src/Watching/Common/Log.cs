using System;
using System.Diagnostics;
using System.IO;

namespace Watching.Common;

/// <summary>极简日志：写到 %AppData%\Watching\watching.log，并可选输出到控制台。</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly bool HasConsole = TryGetConsole();

    private static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Watching");

    public static string LogPath => Path.Combine(Dir, "watching.log");

    private static bool TryGetConsole()
    {
        try { return Console.Out != null; }
        catch { return false; }
    }

    public static void Write(string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
        Debug.WriteLine(line);
        if (HasConsole)
        {
            try { Console.WriteLine(line); } catch { }
        }
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Dir);
                var info = new FileInfo(LogPath);
                if (info.Exists && info.Length > 2 * 1024 * 1024)
                    File.Delete(LogPath);
                File.AppendAllText(LogPath, line + Environment.NewLine);
            }
        }
        catch { }
    }

    public static void Error(string message, Exception ex = null)
    {
        if (ex == null) { Write("[ERROR] " + message); return; }

        // 把 InnerException 链也写出来（XamlParseException 的真正原因都在内层），
        // 否则只看 "设置属性 Style 时引发了异常" 根本定位不到是哪个资源 key。
        var sb = new System.Text.StringBuilder();
        sb.Append("[ERROR] ").Append(message).Append(" :: ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
        var inner = ex.InnerException;
        int depth = 0;
        while (inner != null && depth < 6)
        {
            sb.Append(" | INNER ").Append(inner.GetType().Name).Append(": ").Append(inner.Message);
            inner = inner.InnerException;
            depth++;
        }
        if (ex is System.Windows.Markup.XamlParseException x)
        {
            sb.Append(" | XAML Line=").Append(x.LineNumber).Append(" Pos=").Append(x.LinePosition);
        }
        sb.Append(" | STACK ").Append(ex.StackTrace ?? "");
        Write(sb.ToString());
    }
}
