using System;
using System.IO;
using Android.Content;

namespace Watching.Mobile;

/// <summary>
/// 安卓端 Debug 模式（#14/#21）。
///
/// 共享工程里的 Watching.Common.DebugMode 安卓工程不引用（那套写的是 %AppData%），
/// 所以这里给手机单独一份，行为对齐：
///   * 连接页右上角有开关，打开前必须先确认（UI 层负责弹窗）；
///   * 打开后往 App 私有目录写超详细日志（Context.FilesDir/debug.log），
///     每帧、每条控制消息、网络收发都记一行；
///   * 关掉时零开销：所有写入口先判 Enabled。
///
/// 日志放在 FilesDir 而不是「下载」：不需要存储权限，卸载 App 自动清掉，
/// 也不会把画面相关的调试信息留在公共目录里被别的 App 读到。
/// </summary>
public static class DebugMode
{
    /// <summary>单个日志文件的上限，超了就删掉重来（手机上别把空间写爆）。</summary>
    private const long MaxBytes = 8L * 1024 * 1024;

    private static readonly object Gate = new();
    private static volatile bool _enabled;
    private static string _logPath;

    /// <summary>在 Activity.OnCreate 里调一次，把日志路径定到 App 私有目录。</summary>
    public static void Init(Context context)
    {
        try
        {
            string dir = context?.FilesDir?.AbsolutePath;
            if (!string.IsNullOrEmpty(dir)) _logPath = Path.Combine(dir, "debug.log");
        }
        catch
        {
            // 拿不到目录就保持 null，Write 会静默跳过
        }
    }

    /// <summary>是否处于 Debug 模式（网络线程也会读，所以是 volatile）。</summary>
    public static bool Enabled
    {
        get { return _enabled; }
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            Write("DEBUG", value ? "Debug 模式已开启" : "Debug 模式已关闭");
        }
    }

    /// <summary>debug.log 的完整路径；拿不到时返回空串（界面上别显示 null）。</summary>
    public static string LogPath
    {
        get
        {
            if (!string.IsNullOrEmpty(_logPath)) return _logPath;

            try
            {
                // 没走 Init 的兜底：Application.Context 在 .NET Android 里总是有的
                var dir = Android.App.Application.Context?.FilesDir?.AbsolutePath;
                if (!string.IsNullOrEmpty(dir)) _logPath = Path.Combine(dir, "debug.log");
            }
            catch
            {
            }

            return _logPath ?? "";
        }
    }

    /// <summary>写一行日志；没开 Debug 时什么都不做（零开销）。</summary>
    public static void Write(string tag, string message)
    {
        if (!_enabled) return;

        try
        {
            string path = LogPath;
            if (string.IsNullOrEmpty(path)) return;

            lock (Gate)
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaxBytes) info.Delete();

                File.AppendAllText(path,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{tag}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Debug 日志写失败绝不影响功能
        }
    }

    /// <summary>网络收发（和共享工程 DebugMode.Net 同一个格式）。</summary>
    public static void Net(string direction, string peer, int bytes, string detail = null)
        => Write("NET", $"{direction} {peer} {bytes}B" +
                       (string.IsNullOrEmpty(detail) ? "" : " " + detail));
}
