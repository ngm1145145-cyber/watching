using System;
using System.Windows;
using System.Windows.Threading;

namespace Watching.Server;

/// <summary>
/// 文件访问授权确认窗口（#33）：和 <see cref="ExecConfirmWindow"/> 一个风格 ——
/// 把「谁请求的、允许后对方能看到什么、风险是什么」全摊开给本机用户看，
/// 倒计时结束自动拒绝，避免「没人看见就当同意」。
/// </summary>
public partial class FileAccessConfirmWindow : Window
{
    private readonly DispatcherTimer _timer;
    private int _secondsLeft;

    /// <summary>用户是否点了「允许」（超时/关窗都是 false）。</summary>
    public bool Approved { get; private set; }

    public FileAccessConfirmWindow(string clientInfo, int seconds)
    {
        InitializeComponent();

        ClientText.Text = string.IsNullOrEmpty(clientInfo) ? "未知客户端" : clientInfo;

        _secondsLeft = Math.Max(3, seconds);
        UpdateCountdown();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            _secondsLeft--;
            UpdateCountdown();
            if (_secondsLeft <= 0) Close();
        };
        _timer.Start();

        Loaded += (_, _) =>
        {
            try { Activate(); AllowButton.Focus(); } catch { }
            try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
        };

        Closed += (_, _) => _timer.Stop();
    }

    private void UpdateCountdown()
    { using (Watching.Common.Trace.Enter("FileAccessConfirmWindow.UpdateCountdown")) {
        CountdownText.Text = _secondsLeft > 0 ? _secondsLeft + " 秒后自动拒绝" : "已自动拒绝";
    } }

    private void Allow_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("FileAccessConfirmWindow.Allow_Click")) {
        Approved = true;
        DialogResult = true;
        Close();
    } }

    private void Deny_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("FileAccessConfirmWindow.Deny_Click")) {
        Approved = false;
        DialogResult = false;
        Close();
    } }

    /// <summary>在 UI 线程上弹窗询问；超时或直接关窗都算拒绝。</summary>
    public static bool Ask(string clientInfo, int seconds)
    { using (Watching.Common.Trace.Enter("FileAccessConfirmWindow.Ask")) {
        var window = new FileAccessConfirmWindow(clientInfo, seconds);
        bool? result = window.ShowDialog();
        return result == true && window.Approved;
    } }
}

// TracePatch:done
