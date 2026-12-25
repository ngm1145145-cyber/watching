using System;
using Watching.Common;

namespace Watching;

/// <summary>
/// 两个 exe（WatchingServer / WatchingClient）共用的静态入口状态。
///
/// 以前这些成员挂在 WPF 的 App : Application 上；拆成两个程序之后，
/// Application 只能由各自的 exe 创建，所以这里只留「数据 + 关闭」这几样，
/// 这样 TrayIcon / MainWindow 里现有的 App.Config、App.ShutdownApp() 一行都不用改。
/// </summary>
public static class App
{
    /// <summary>当前配置（exe 启动时赋值，之后全局共用这一份）。</summary>
    public static AppConfig Config { get; set; }

    /// <summary>单实例守卫（由 exe 持有，防止被 GC）。</summary>
    public static SingleInstance Instance { get; set; }

    /// <summary>本进程是服务端还是客户端（给需要区分的代码用）。</summary>
    public static bool LaunchedAsServer { get; set; }

    /// <summary>当前进程的 exe 名字，写日志用。</summary>
    public static string RoleName => LaunchedAsServer ? "服务端" : "客户端";

    /// <summary>
    /// 构建分支：Win7 版是另一个程序集（net48），界面样式表、单实例互斥体的名字都要区分，
    /// 否则同一台机器上同时装了现代版和 Win7 版会互相顶掉（"已经在运行了"）。
    /// </summary>
    public const string Flavor =
#if WIN7
        "Win7";
#else
        "";
#endif

    /// <summary>单实例互斥体 / 命名管道用的名字，例如 Watching.Server 或 Watching.Win7.Server。</summary>
    public static string InstanceName(string role) =>
        string.IsNullOrEmpty(Flavor) ? "Watching." + role : "Watching." + Flavor + "." + role;

    /// <summary>共享样式表（Themes/Styles.xaml）的 pack URI：Win7 版的程序集名不一样。</summary>
    public const string ThemeUri =
#if WIN7
        "pack://application:,,,/Watching.Win7.Core;component/Themes/Styles.xaml";
#else
        "pack://application:,,,/Watching.Core;component/Themes/Styles.xaml";
#endif

    public static void ShutdownApp()
    {
        try { System.Windows.Application.Current?.Shutdown(); } catch { }
    }
}
