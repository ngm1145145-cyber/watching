using System;
using System.Threading;
using System.Windows;
using Watching.Common;
using Application = System.Windows.Application;

namespace Watching.ClientApp;

/// <summary>
/// 客户端入口：连接窗口 + 命名管道（其它程序可用管道让它去连某台机器 / 把窗口叫到前面）。
///
/// 退出约定（#36「点了退出但进程留在后台」的修复）：
///   * <c>ShutdownMode.OnMainWindowClose</c>：主窗口一关，WPF 自己就 Shutdown，不再挂着进程；
///   * <c>app.Exit</c> 里释放单实例互斥体 —— 不释放的话下次启动会走「已经在运行」分支然后直接退出，
///     用户看到的就是「双击没反应 / 打不开」；
///   * <c>Main</c> 的 finally 里兜一层 <c>Environment.Exit(0)</c>：命名管道线程、后台任务、
///     第三方库的前台线程都不可能再拖住进程。
///
/// 注意：这个文件同时被 Win7 版（net48，ImplicitUsings 关掉）链接编译，
/// 所以只能写两套都有的 API，不能依赖隐式 using / 只在新版框架里存在的类型。
/// </summary>
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        args ??= Array.Empty<string>();

        // #静默提权：提权子进程专用入口（创建高权限计划任务），必须在单实例检查之前
        if (Watching.Common.SilentElevation.HandleSetup(args, "Client")) return;

        // #静默提权：非管理员时首次弹一次 UAC 安装计划任务，之后每次启动／开机自启都静默提权
        if (!Watching.Common.SilentElevation.Ensure(args, "Client")) return;

        // #34 代码签名证书的提权安装入口必须放在「单实例检查」之前：
        // 提权出来的是同一个 exe，如果先做单实例检查，它会撞上「已经在运行」直接退出，证书就装不上。
        // （只读内嵌/自带的那张 .cer，不接受任何命令行路径参数。）
        if (Watching.Server.CertificateSetup.TryHandleInstallCert(args)) return;

        var options = CommandLineOptions.Parse(args);
        if (!string.IsNullOrWhiteSpace(options.ConfigPath)) AppConfig.SetPath(options.ConfigPath);

        // #14：客户端 --debug 只写详细日志，不弹确认（客户端不承载服务，风险低）
        DebugMode.InitFromArgs(args);
        if (DebugMode.Enabled) DebugMode.Write("APP", "客户端以 Debug 模式启动");

        SingleInstance instance = null;
        Application app = null;
        AppConfig config = null;

        try
        {
            instance = new SingleInstance(App.InstanceName("Client"));
            if (!instance.IsPrimary)
            {
                // 已经有客户端在跑：把这次要连的地址交给它（没地址就只让它把窗口叫到前面来），然后自己退出。
                // 以前没有 host 时是「什么都不做直接 return」—— 用户看到的现象就是「双击没反应、打不开」。
                if (!string.IsNullOrEmpty(options.Host))
                {
                    NamedPipeHelper.TrySend($"connect|{options.Host}|{(options.Port > 0 ? options.Port : 8899)}");
                }
                else if (!NamedPipeHelper.TrySend("activate"))
                {
                    System.Windows.MessageBox.Show(
                        "Watching 客户端已经在运行了。\n\n" +
                        "如果看不到窗口，请在任务栏里找一下（窗口可能被最小化了）；\n" +
                        "实在找不到就在任务管理器里结束 WatchingClient 再重新打开。",
                        "Watching 客户端", MessageBoxButton.OK, MessageBoxImage.Information);
                }

                instance.Dispose();
                instance = null;
                return;
            }

            // #36 关键一行：以前是 OnExplicitShutdown，关掉主窗口进程还在后台（没窗口、没托盘），
            // 单实例互斥体又被它占着 —— 再次启动就会走上面的「已经在运行」分支退出。
            app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri(App.ThemeUri)
            });

            Watching.App.Instance = instance;
            Watching.App.LaunchedAsServer = false;
            config = AppConfig.Load();
            Watching.App.Config = config;

            Log.Write($"启动电脑客户端（WatchingClient.exe）：host='{options.Host ?? "(空)"}' port={options.Port} fullscreen={options.Fullscreen}");

            var win = new Watching.Desktop.MainWindow(options.Host, options.Port,
                options.Fullscreen || !string.IsNullOrEmpty(options.Host), options.Password,
                options.ShowRecordings, options.ShowSound);
            app.MainWindow = win;

            // 双保险：主窗口关掉就直接 Shutdown（OnMainWindowClose 已经会做，这里防以后有人改 ShutdownMode）
            win.Closed += (_, _) =>
            {
                try { app.Shutdown(); } catch { }
            };

            win.Show();
            if (options.Fullscreen) win.EnterFullscreen();

            // #34 启动检测本机是否信任代码签名证书：没装就引导装一次（拒绝也不影响运行）。
            // 证书公钥已经内嵌在 exe 里，提权子进程直接读内嵌那份，不依赖磁盘上的 .cer。
            app.Dispatcher.BeginInvoke(new Action(Watching.Server.CertificateSetup.StartupCheck));

            try
            {
                var listener = new Thread(() =>
                {
                    NamedPipeHelper.Serve(App.InstanceName("Client"), msg =>
                    {
                        var parts = msg.Split('|');
                        if (parts.Length >= 1 && parts[0] == "activate")
                        {
                            app.Dispatcher.Invoke(() => BringToFront(app));
                            return;
                        }

                        if (parts.Length >= 3 && parts[0] == "connect")
                        {
                            app.Dispatcher.Invoke(() =>
                            {
                                if (app.MainWindow is Watching.Desktop.MainWindow mw)
                                    mw.ConnectTo(parts[1], int.TryParse(parts[2], out var p) ? p : 8899);
                                else
                                    BringToFront(app);
                            });
                        }
                    });
                })
                { IsBackground = true, Name = "watching-client-pipe" };
                listener.Start();
            }
            catch { /* 管道不可用不影响主功能 */ }

            app.Exit += (_, _) =>
            {
                try { config.Save(); } catch { }
                // 退出时立刻放开单实例互斥体：释放得越早，用户马上再点一次图标越不会撞「已经在运行」
                try { instance?.Dispose(); } catch { }
                instance = null;
            };

            app.Run();
        }
        catch (Exception ex)
        {
            try { Log.Error("客户端启动/运行失败", ex); } catch { }
            try
            {
                System.Windows.MessageBox.Show("Watching 客户端启动失败：" + ex.Message,
                    "Watching 客户端", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { }
        }
        finally
        {
            // 兜底三件套：释放互斥体 → 存配置 → 硬退出，绝不留后台进程。
            try { instance?.Dispose(); } catch { }
            try { config?.Save(); } catch { }
            Environment.Exit(0);
        }
    }

    /// <summary>把主窗口恢复出来并激活（已经最小化就还原）。</summary>
    private static void BringToFront(Application app)
    {
        try
        {
            var win = app == null ? null : app.MainWindow;
            if (win == null) return;
            if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
            win.Show();
            win.Activate();
            win.Topmost = true;
            win.Topmost = false;
        }
        catch { }
    }
}
