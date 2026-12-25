using System;
using System.Windows;
using Watching.Common;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace Watching.ServerApp;

/// <summary>
/// 服务端入口：托盘图标 + 抓屏推流，没有任何主窗口。
///
/// 退出约定（#36「点了退出但进程留在后台，下次打不开」的修复）：
///   * 托盘「退出服务端」= <c>TrayIcon.ExitApp()</c> → <c>App.ShutdownApp()</c> → <c>app.Run()</c> 返回；
///   * <c>app.Exit</c> 里释放单实例互斥体 + 关服务器 + 存配置；
///   * <c>Main</c> 的 finally 里兜一层 <c>Environment.Exit(0)</c>：服务端有一堆抓屏/音频/推流线程，
///     只要有一个前台线程没停干净，进程就会赖在后台占着单实例互斥体 ——
///     下次双击 exe 只会弹「已经在运行」，用户看到的就是「退出没生效」。
///
/// 这个文件同时被 Win7 版（net48，ImplicitUsings 关掉）链接编译，只能用两套都有的 API。
/// </summary>
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        args ??= Array.Empty<string>();

        // #静默提权：提权子进程专用入口（创建高权限计划任务），必须在单实例检查之前
        if (Watching.Common.SilentElevation.HandleSetup(args, "Server")) return;

        // #静默提权：非管理员时首次弹一次 UAC 安装计划任务，之后每次启动／开机自启都静默提权
        if (!Watching.Common.SilentElevation.Ensure(args, "Server")) return;

        // #34 自签名代码签名证书：--install-cert 是提权安装证书用的，必须放在单实例检查之前 ——
        // 提权出来的是同一个 exe，先做单实例检查的话它会撞上「已经在运行」直接退出，证书就装不上。
        // 只装内嵌/程序自带的那张 .cer，不接受任何命令行路径参数。
        if (Watching.Server.CertificateSetup.TryHandleInstallCert(args)) return;

        var options = CommandLineOptions.Parse(args);
        if (!string.IsNullOrWhiteSpace(options.ConfigPath)) AppConfig.SetPath(options.ConfigPath);

        // 注意：--debug 的两次确认必须放在「单实例检查」之后。
        // 以前放在最前面，结果是已经有一个服务端在跑时，用户先被迫连点两个确认框，
        // 然后才看到「已经在运行」的提示 —— 白问两遍，什么都没生效。
        var instance = new SingleInstance(App.InstanceName("Server"));
        if (!instance.IsPrimary)
        {
            MessageBox.Show("Watching 服务端已经在运行了。\n请在右下角托盘中找到它的图标。",
                "Watching 服务端", MessageBoxButton.OK, MessageBoxImage.Information);
            instance.Dispose();
            return;
        }

        AppConfig config = null;

        try
        {
            // #14：--debug 打开 Debug 模式（详细日志写 debug.log）
            DebugMode.InitFromArgs(args);
            if (DebugMode.Enabled)
            {
                var first = MessageBox.Show(
                    "即将开启 Debug 模式：会记录非常详细的运行日志（含每帧/每条控制消息），日志写入 %AppData%\\Watching\\debug.log。\n\n确定继续吗？",
                    "Watching · Debug 模式（1/2）", MessageBoxButton.OKCancel, MessageBoxImage.Warning);

                if (first != MessageBoxResult.OK)
                {
                    DebugMode.Enabled = false;
                }
                else
                {
                    var second = MessageBox.Show(
                        "再确认一次：Debug 模式会产生较大的日志文件（超过 32MB 自动滚动），且可能包含画面/文件路径等信息。\n\n仍要开启吗？",
                        "Watching · Debug 模式（2/2）", MessageBoxButton.OKCancel, MessageBoxImage.Warning);

                    if (second != MessageBoxResult.OK) DebugMode.Enabled = false;
                }
            }

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri(App.ThemeUri)
            });

            Watching.App.Instance = instance;
            Watching.App.LaunchedAsServer = true;
            config = AppConfig.Load();
            Watching.App.Config = config;

            if (config.Port <= 0) config.Port = 8899;
            if (options.Port > 0) config.Port = options.Port;
            if (options.Fps > 0) config.Fps = options.Fps;
            if (options.Quality > 0) config.Quality = options.Quality;
            if (options.MaxWidth > 0) config.MaxWidth = options.MaxWidth;
            config.Save();

            var host = new Watching.Server.ServerHost(config);
            try
            {
                host.Start();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"服务端启动失败：{ex.Message}\n\n端口 {config.Port} 可能已被占用。",
                    "Watching 服务端", MessageBoxButton.OK, MessageBoxImage.Error);
                try { host.Dispose(); } catch { }
                return;
            }

            var tray = new Watching.Server.TrayIcon(host, config);
            tray.Show();

            Log.Write($"服务端已启动（WatchingServer.exe），端口 {config.Port}");
            foreach (var url in host.LocalUrls()) Log.Write("  可访问：" + url);

            // #34 首次启动检测本机是否已信任代码签名证书；没装就引导用户提权安装一次（拒绝也不影响运行）。
            // 用 BeginInvoke 排到消息循环里执行：既不会在 app.Run() 之前卡住启动，也不会挡住托盘图标。
            app.Dispatcher.BeginInvoke(new Action(Watching.Server.CertificateSetup.StartupCheck));

            app.Exit += (_, _) =>
            {
                try { tray.Dispose(); } catch { }
                try { host.Dispose(); } catch { }
                try { config.Save(); } catch { }
                // 释放单实例互斥体：不释放的话，用户「退出」后马上再启动会撞「已经在运行」
                try { instance.Dispose(); } catch { }
            };

            app.Run();
        }
        catch (Exception ex)
        {
            try { Log.Error("服务端启动/运行失败", ex); } catch { }
            try
            {
                MessageBox.Show("Watching 服务端启动失败：" + ex.Message,
                    "Watching 服务端", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { }
        }
        finally
        {
            // 兜底三件套：释放互斥体 → 存配置 → 硬退出。
            // 托盘程序没有主窗口，Run 返回后如果还有前台线程（抓屏 / 音频 / 推流）没停干净，
            // 进程就会赖在后台，所以这里直接 Environment.Exit，保证「退出服务端」真的退出。
            try { instance?.Dispose(); } catch { }
            try { config?.Save(); } catch { }
            Environment.Exit(0);
        }
    }
}
