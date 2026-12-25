using System;
using System.Windows;
using System.Windows.Threading;

namespace Watching.Server;

/// <summary>#16 远程管理的两种能力（决定确认窗口里显示什么文案）。</summary>
public enum RemoteToolKind
{
    /// <summary>任务管理器：看进程 / 结束进程 / 切换前台 / 最小化。</summary>
    Tasks,

    /// <summary>窗口管理器：看窗口 / 置顶 / 移动缩放 / 显示隐藏 / 关闭 / 切换。</summary>
    Windows
}

/// <summary>
/// 远程管理授权确认窗口（#16）：和 <see cref="FileAccessConfirmWindow"/> 一个套路 ——
/// 把「谁请求的、允许后对方能做什么、风险是什么」全摊开给本机用户看，
/// 倒计时结束自动拒绝，避免「没人看见就当同意」。
///
/// 这里没有直接复用 FileAccessConfirmWindow：那个窗口的文案全是「文件」，
/// 而任务/窗口管理的风险描述完全不同（结束进程 = 能关掉这台电脑上的任何程序）。
/// </summary>
public partial class RemoteAccessConfirmWindow : Window
{
    private readonly DispatcherTimer _timer;
    private int _secondsLeft;

    /// <summary>用户是否点了「允许」（超时/关窗都是 false）。</summary>
    public bool Approved { get; private set; }

    public RemoteAccessConfirmWindow(RemoteToolKind kind, string clientInfo, int seconds)
    {
        InitializeComponent();

        bool tasks = kind == RemoteToolKind.Tasks;

        Title = tasks ? "Watching · 任务管理器授权（仅首次）" : "Watching · 窗口管理器授权（仅首次）";
        TitleText.Text = tasks
            ? "有客户端请求远程管理这台电脑的进程"
            : "有客户端请求远程管理这台电脑的窗口";

        ClientText.Text = string.IsNullOrEmpty(clientInfo) ? "未知客户端" : clientInfo;

        ScopeText.Text = tasks
            ? "· 查看本机所有进程（PID、名称、窗口标题、内存、CPU%、启动时间）\n" +
              "· 结束进程（对方点一下就能把程序关掉，等同于「强制结束任务」）\n" +
              "· 把某个程序的窗口切换到前台 / 最小化"
            : "· 查看本机所有顶层窗口（标题、类名、所属进程、位置尺寸、是否置顶）\n" +
              "· 置顶 / 取消置顶、移动窗口、缩放窗口、显示 / 隐藏窗口\n" +
              "· 关闭窗口（发 WM_CLOSE，等同于点窗口右上角的 ✕）\n" +
              "· 把某个窗口切换到前台";

        RiskText.Text = tasks
            ? "⚠ 风险：结束进程会让对方直接关掉这台电脑上正在运行的程序 —— 未保存的文档、下载、\n" +
              "渲染中的任务都可能丢失，系统进程被杀还可能蓝屏。\n\n" +
              "只给你信任的设备授权。点了「允许」之后，这台电脑会永久信任该设备使用任务管理器\n" +
              "（以后不再弹窗），直到你在托盘菜单里关掉「允许客户端任务管理」或撤销授权。\n\n" +
              "不确认的话，倒计时结束自动拒绝，不会记住任何授权。"
            : "⚠ 风险：关闭窗口会让对方直接关掉这台电脑上的程序窗口 —— 可能丢失未保存的内容；\n" +
              "移动/隐藏窗口还可能让本机用户找不到自己正在用的程序。\n\n" +
              "只给你信任的设备授权。点了「允许」之后，这台电脑会永久信任该设备使用窗口管理器\n" +
              "（以后不再弹窗），直到你在托盘菜单里关掉「允许客户端窗口管理」或撤销授权。\n\n" +
              "不确认的话，倒计时结束自动拒绝，不会记住任何授权。";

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
    { using (Watching.Common.Trace.Enter("RemoteAccessConfirmWindow.UpdateCountdown")) {
        CountdownText.Text = _secondsLeft > 0 ? _secondsLeft + " 秒后自动拒绝" : "已自动拒绝";
    } }

    private void Allow_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("RemoteAccessConfirmWindow.Allow_Click")) {
        Approved = true;
        DialogResult = true;
        Close();
    } }

    private void Deny_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("RemoteAccessConfirmWindow.Deny_Click")) {
        Approved = false;
        DialogResult = false;
        Close();
    } }

    /// <summary>在 UI 线程上弹窗询问；超时或直接关窗都算拒绝。</summary>
    public static bool Ask(RemoteToolKind kind, string clientInfo, int seconds)
    { using (Watching.Common.Trace.Enter("RemoteAccessConfirmWindow.Ask")) {
        var window = new RemoteAccessConfirmWindow(kind, clientInfo, seconds);
        bool? result = window.ShowDialog();
        return result == true && window.Approved;
    } }
}

// TracePatch:done
