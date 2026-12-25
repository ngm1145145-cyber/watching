using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Watching.Common;

namespace Watching.Server;

public partial class LogWindow : Window
{
    private readonly DispatcherTimer _timer;

    public LogWindow()
    {
        InitializeComponent();
        PathText.Text = Log.LogPath;
        Refresh();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    private void Refresh()
    { using (Watching.Common.Trace.Enter("LogWindow.Refresh")) {
        try
        {
            // #12：勾上「显示 debug.log」就看详细日志，否则看运行日志
            string path = (DebugCheck != null && DebugCheck.IsChecked == true)
                ? DebugMode.DebugPathOrNull()
                : Log.LogPath;

            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                LogBox.Text = (DebugCheck != null && DebugCheck.IsChecked == true)
                    ? "（没有 debug.log：服务端需要以 --debug 启动才会写详细日志）"
                    : "（暂无日志）";
                if (PathText != null) PathText.Text = path ?? "";
                return;
            }

            if (PathText != null) PathText.Text = path;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            var text = sr.ReadToEnd();

            const int max = 200_000;
            if (text.Length > max) text = "…（已省略较早内容）…\r\n" + text.Substring(text.Length - max);

            if (LogBox.Text != text)
            {
                LogBox.Text = text;
                LogBox.ScrollToEnd();      // 有变化就滚到最底部（用户要求）
            }
        }
        catch (Exception ex)
        {
            LogBox.Text = "读取日志失败：" + ex.Message;
        }
    } }

    private void DebugCheck_Changed(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("LogWindow.DebugCheck_Changed")) {
        LogBox.Text = "";      // 强制重读并滚到底
        Refresh();
    } }

    private void Refresh_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("LogWindow.Refresh_Click")) { Refresh(); } }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("LogWindow.OpenFolder_Click")) {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + Log.LogPath + "\"") { UseShellExecute = true });
        }
        catch { }
    } }

    private void Close_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("LogWindow.Close_Click")) { Close(); } }
}

// TracePatch:done
