using System;
using System.IO;

namespace Watching.Common;

/// <summary>
/// Debug 模式（#14/#20）：命令行加 --debug 打开。
/// 打开后：
///   * 写超详细日志到 %AppData%\Watching\debug.log（每帧/每条控制消息、网络收发都记）
///   * Win 端在进入主窗口前要求**两次确认**（由 UI 层负责弹窗，这里只提供开关状态）
///   * 安卓端在连接页右上角有开关，确认时其它按钮不可交互（UI 层负责）
///
/// 这里只做「开关 + 写文件」，不依赖任何 UI，任何平台都能调用。
/// </summary>
public static class DebugMode
{
    private static readonly object Gate = new();
    private static bool _enabled;

    /// <summary>是否处于 Debug 模式。</summary>
    public static bool Enabled
    {
        get { return _enabled; }
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            if (value) Write("DEBUG", "Debug 模式已开启");
            else Write("DEBUG", "Debug 模式已关闭");
        }
    }

    /// <summary>debug.log 的完整路径。</summary>
    public static string LogPath
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Watching");
            return Path.Combine(dir, "debug.log");
        }
    }

    /// <summary>解析命令行里的 --debug（不区分大小写，也接受 -debug / /debug）。</summary>
    public static bool HasDebugFlag(string[] args)
    {
        if (args == null) return false;

        foreach (var arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg)) continue;
            var text = arg.Trim().TrimStart('-', '/');
            if (string.Equals(text, "debug", StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>按命令行初始化（Win 服务端/客户端启动时调用一次）。</summary>
    public static void InitFromArgs(string[] args)
    {
        if (HasDebugFlag(args)) Enabled = true;
    }

    /// <summary>写一条 Debug 日志；没开 Debug 时什么都不做（零开销）。</summary>
    /// <summary>#12：给日志窗口用 —— 返回当前应该显示的 debug 文件路径（未启用时也返回标准路径，便于提示）。</summary>
    public static string DebugPathOrNull() => _currentPath ?? LogPath;
    public static void Write(string tag, string message)
    {
        if (!_enabled) return;

        try
        {
            lock (Gate)
            {
                string dir = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                // #12：超过 35MB **新建**一个文件（debug-20261130-183000.log），
                // 旧的不删除、不覆盖 —— 用户明确要求保留历史。
                var info = new FileInfo(_currentPath ?? LogPath);
                if (info.Exists && info.Length > 35L * 1024 * 1024)
                {
                    _currentPath = MakeRollPath(Path.GetDirectoryName(LogPath));
                }
                else if (_currentPath == null)
                {
                    _currentPath = LogPath;
                }

                File.AppendAllText(_currentPath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{tag}] {message}{Environment.NewLine}");
            }
        }
        catch { }
    }

    /// <summary>当前实际写入的文件（滚动后会变成 debug-时间戳.log）。</summary>
    private static string _currentPath;

    private static string MakeRollPath(string dir)
    {
        string name = "debug-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log";
        string path = string.IsNullOrEmpty(dir) ? name : Path.Combine(dir, name);
        int n = 1;
        while (File.Exists(path))
        {
            path = Path.Combine(dir ?? "", "debug-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + (n++) + ".log");
        }
        return path;
    }

    /// <summary>网络收发（#20）。</summary>
    public static void Net(string direction, string peer, int bytes, string detail = null)
        => Write("NET", $"{direction} {peer} {bytes}B" + (string.IsNullOrEmpty(detail) ? "" : " " + detail));
}
