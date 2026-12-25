using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using WinForms = System.Windows.Forms;
using Watching.Common;
using Clipboard = System.Windows.Clipboard;

namespace Watching.Server;

/// <summary>
/// 托盘图标：服务端唯一的可见界面（一个托盘小图标），右键可以进设置或退出。
/// 服务端本身不会显示任何被截屏的内容。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly ServerHost _host;
    private readonly AppConfig _config;
    private SettingsWindow _settings;
    private LogWindow _logWindow;

    /// <summary>#17 自动检查更新的结果（托盘菜单里显示「有新版本 x.y.z」）。</summary>
    private UpdateResult _update;

    /// <summary>「有新版本」的托盘气泡只冒一次。</summary>
    private bool _updateBalloonShown;

    public TrayIcon(ServerHost host, AppConfig config)
    {
        _host = host;
        _config = config;

        _icon = new WinForms.NotifyIcon
        {
            Icon = BuildIcon(),
            Text = "Watching 服务端 - 静默运行中",
            Visible = true
        };

        _icon.DoubleClick += (_, _) => ShowSettings();
        _icon.ContextMenuStrip = BuildMenu();
        _host.Changed += UpdateTooltip;

        // #17：启动 3 秒后在后台静默查一次（24 小时内只查一次），有新版才弹气泡，
        // 网络失败什么都不说。手动入口是菜单里的「检查更新…」。
        Watching.Desktop.AutoUpdate.Checked += OnAutoUpdateChecked;
        Watching.Desktop.AutoUpdate.ScheduleCheckOnce();
    }

    /// <summary>后台检查回来了：有新版就在托盘冒个气泡（不弹窗口、不挡操作）。</summary>
    private void OnAutoUpdateChecked(UpdateResult result)
    { using (Watching.Common.Trace.Enter("TrayIcon.OnAutoUpdateChecked")) {
        try
        {
            if (result == null || !result.Ok || !result.HasUpdate) return;

            _update = result;

            // 冒泡只冒一次（重复弹只会让人烦）
            if (_updateBalloonShown) return;
            _updateBalloonShown = true;

            _icon.ShowBalloonTip(6000, "Watching 服务端有新版本",
                $"发现 {result.LatestVersion}（当前 {result.LocalVersion}）。\n" +
                "右键托盘图标 →「检查更新…」查看更新说明并下载。",
                WinForms.ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            Log.Write("提示新版本失败（忽略）：" + ex.Message);
        }
    } }

    /// <summary>托盘菜单「检查更新…」：手动入口，永远立即查（不拿缓存结果糊弄人）。</summary>
    private void ShowUpdateWindow()
    { using (Watching.Common.Trace.Enter("TrayIcon.ShowUpdateWindow")) {
        try
        {
            Watching.Desktop.UpdateWindow.ShowWindow(null);
        }
        catch (Exception ex)
        {
            Log.Error("打开检查更新窗口失败", ex);
        }
    } }

    private WinForms.ContextMenuStrip BuildMenu()
    { using (Watching.Common.Trace.Enter("TrayIcon.BuildMenu")) {
        var menu = new WinForms.ContextMenuStrip { ShowImageMargin = false };
        menu.Opening += (_, _) => Rebuild(menu);
        Rebuild(menu);
        return menu;
    } }

    private void Rebuild(WinForms.ContextMenuStrip menu)
    { using (Watching.Common.Trace.Enter("TrayIcon.Rebuild")) {
        menu.Items.Clear();

        var title = new WinForms.ToolStripMenuItem("Watching 服务端 · 运行中")
        {
            Enabled = false,
            Font = new Font(WinForms.Control.DefaultFont, System.Drawing.FontStyle.Bold)
        };
        menu.Items.Add(title);

        menu.Items.Add(new WinForms.ToolStripMenuItem(_host.DescribeClients()) { Enabled = false });

        var urls = _host.LocalUrls();
        foreach (var url in urls)
        {
            var item = new WinForms.ToolStripMenuItem("手机访问：" + url);
            item.Click += (_, _) => OpenUrl(url);
            menu.Items.Add(item);
        }

        var copy = new WinForms.ToolStripMenuItem("复制本机地址");
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(string.Join(Environment.NewLine, urls)); } catch { }
        };
        menu.Items.Add(copy);

        menu.Items.Add(new WinForms.ToolStripSeparator());

        // 网络自检：防火墙没放行是「手机连不上」的头号原因，直接放在菜单第一行
        var diag = _host.RefreshDiagnostics();
        var netItem = new WinForms.ToolStripMenuItem("网络自检：" + Shorten(diag.Summary(), 42));
        netItem.Click += (_, _) => ShowNetworkCheck();
        menu.Items.Add(netItem);

        if (diag.NeedsFix)
        {
            var allow = new WinForms.ToolStripMenuItem("⚠ 一键放行防火墙（需要管理员）");
            allow.Font = new Font(WinForms.Control.DefaultFont, System.Drawing.FontStyle.Bold);
            allow.Click += (_, _) => RunFirewallFix();
            menu.Items.Add(allow);
        }

        if (_host.DiscoveryRunning)
        {
            menu.Items.Add(new WinForms.ToolStripMenuItem(
                $"自动发现已开启（已应答 {_host.Discovery?.ProbesAnswered ?? 0} 次搜索）") { Enabled = false });
        }

        menu.Items.Add(new WinForms.ToolStripSeparator());

        var settings = new WinForms.ToolStripMenuItem("设置…（需要密码）");
        settings.Click += (_, _) => ShowSettings();
        menu.Items.Add(settings);

        // #13：访问记录（谁在什么时候连过、连了多久、收发多少）
        var accessLog = new WinForms.ToolStripMenuItem("访问记录…");
        accessLog.Click += (_, _) => ShowSettings();
        menu.Items.Add(accessLog);

        // 录屏状态 + 打开文件夹 + 自检：Win7 上「勾了没文件」就靠这三个定位
        var recItem = new WinForms.ToolStripMenuItem(_host.RecordingEnabled
            ? "自动录屏：录制中（点击打开文件夹）"
            : "自动录屏：未开启（去「设置」里勾选）");
        recItem.Click += (_, _) => OpenFolder(_host.RecorderFolder);
        menu.Items.Add(recItem);

        var openRec = new WinForms.ToolStripMenuItem("打开录屏文件夹");
        openRec.Click += (_, _) => OpenFolder(_host.RecorderFolder);
        menu.Items.Add(openRec);

        var recTest = new WinForms.ToolStripMenuItem("录屏自检（抓一张试试）");
        recTest.Click += (_, _) =>
        {
            string result = _host.RecordingSelfTest();
            Log.Write("[录屏][自检]\n" + result);
            WinForms.MessageBox.Show(result, "录屏自检", WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Information);
        };
        menu.Items.Add(recTest);

        // 系统声音（WASAPI 回环）：默认开启，这里只显示「采集中 / 不可用」，点一下进设置
        var sysAudioItem = new WinForms.ToolStripMenuItem("系统声音：" + _host.SystemAudioStatus());
        sysAudioItem.Click += (_, _) => ShowSettings();
        menu.Items.Add(sysAudioItem);

        var state = new WinForms.ToolStripMenuItem(_host.RemoteControlEnabled
            ? "远程控制：已开启（点击关闭）"
            : "远程控制：已关闭（点击开启）");
        state.Click += (_, _) =>
        {
            if (!_host.RemoteControlEnabled && !PasswordGate.HasPassword)
            {
                WinForms.MessageBox.Show("开启远程控制前，请先在设置里设置一个密码。",
                    "Watching", WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Information);
                ShowSettings();
                return;
            }

            if (_host.RemoteControlEnabled || PasswordGate.Verify(PromptPassword()))
                _host.ApplySettings(remote: !_host.RemoteControlEnabled);
        };
        menu.Items.Add(state);

        // #33 文件访问授权：一眼看出开没开、授权了几台设备（点一下进设置去改）
        var fileAccess = new WinForms.ToolStripMenuItem(_host.AllowFileAccess
            ? $"文件访问：已开启（已授权 {_host.FileTrustedCount} 台设备，只读）"
            : "文件访问：未开启（去「设置」里打开）");
        fileAccess.Click += (_, _) => ShowSettings();
        menu.Items.Add(fileAccess);

        menu.Items.Add(new WinForms.ToolStripSeparator());

        // #16 任务管理器 / 窗口管理器（本机窗口永远可用，不受「允许客户端」开关限制）
        var taskItem = new WinForms.ToolStripMenuItem("任务管理器…（本机进程）");
        taskItem.Click += (_, _) => OpenTaskManager();
        menu.Items.Add(taskItem);

        var windowItem = new WinForms.ToolStripMenuItem("窗口管理器…（本机窗口）");
        windowItem.Click += (_, _) => OpenWindowManager();
        menu.Items.Add(windowItem);

        // 远程开关：默认关闭，打开需要先有访问密码（否则局域网里谁都能结束进程）
        var remoteTasks = new WinForms.ToolStripMenuItem(_host.AllowTaskManager
            ? $"允许客户端任务管理：已开启（已授权 {_host.TaskTrustedCount} 台设备，点击关闭）"
            : "允许客户端任务管理：未开启（点击开启）");
        remoteTasks.Click += (_, _) => ToggleRemoteTool(RemoteToolKind.Tasks);
        menu.Items.Add(remoteTasks);

        var remoteWindows = new WinForms.ToolStripMenuItem(_host.AllowWindowManager
            ? $"允许客户端窗口管理：已开启（已授权 {_host.WindowTrustedCount} 台设备，点击关闭）"
            : "允许客户端窗口管理：未开启（点击开启）");
        remoteWindows.Click += (_, _) => ToggleRemoteTool(RemoteToolKind.Windows);
        menu.Items.Add(remoteWindows);

        if (_host.TaskTrustedCount > 0 || _host.WindowTrustedCount > 0)
        {
            var revoke = new WinForms.ToolStripMenuItem("撤销所有任务 / 窗口管理授权");
            revoke.Click += (_, _) =>
            {
                if (WinForms.MessageBox.Show("确定要撤销所有设备的任务管理 / 窗口管理授权吗？\n\n" +
                        "撤销后，下次使用要重新在本机弹窗确认。",
                        "Watching", WinForms.MessageBoxButtons.YesNo, WinForms.MessageBoxIcon.Question)
                    != WinForms.DialogResult.Yes) return;

                _host.RevokeAllRemoteToolTrust(RemoteToolKind.Tasks);
                _host.RevokeAllRemoteToolTrust(RemoteToolKind.Windows);
            };
            menu.Items.Add(revoke);
        }

        menu.Items.Add(new WinForms.ToolStripSeparator());

        // #17 在线升级检查：只查 + 下载，不自动替换（详情见 UpdateWindow）
        var update = new WinForms.ToolStripMenuItem(
            _update != null && _update.HasUpdate
                ? $"检查更新…（有新版本 {_update.LatestVersion}）"
                : "检查更新…");
        update.Click += (_, _) => ShowUpdateWindow();
        menu.Items.Add(update);

        // #34 自签名代码签名证书：没装进「受信任的根证书」的机器可以从这里手动重试（会弹一次 UAC）
        var certItem = new WinForms.ToolStripMenuItem(CertificateSetup.MenuLabel());
        certItem.Click += (_, _) => CertificateSetup.InstallNow();
        menu.Items.Add(certItem);

        var log = new WinForms.ToolStripMenuItem("查看日志");
        log.Click += (_, _) => ShowLog();
        menu.Items.Add(log);

        var exit = new WinForms.ToolStripMenuItem("退出服务端");
        exit.Click += (_, _) =>
        {
            if (WinForms.MessageBox.Show("确定要退出 Watching 服务端吗？退出后客户端将无法连接。",
                    "Watching", WinForms.MessageBoxButtons.YesNo, WinForms.MessageBoxIcon.Question)
                == WinForms.DialogResult.Yes)
            {
                ExitApp();
            }
        };
        menu.Items.Add(exit);
    } }

    private static void OpenUrl(string url)
    { using (Watching.Common.Trace.Enter("TrayIcon.OpenUrl")) {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("打开浏览器失败", ex);
        }
    } }

    // ---------------- #16 任务管理器 / 窗口管理器 ----------------

    /// <summary>托盘「任务管理器…」：本机进程（直接调 TaskService，不走 HTTP、不需要授权）。</summary>
    private void OpenTaskManager()
    { using (Watching.Common.Trace.Enter("TrayIcon.OpenTaskManager")) {
        try
        {
            Watching.Desktop.TaskManagerWindow.ShowLocal(_host.Tasks, _host.Windows);
        }
        catch (Exception ex)
        {
            Log.Error("[任务管理器] 打开失败", ex);
            WinForms.MessageBox.Show("打开任务管理器失败：" + ex.Message, "Watching",
                WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Warning);
        }
    } }

    /// <summary>托盘「窗口管理器…」：本机窗口。</summary>
    private void OpenWindowManager()
    { using (Watching.Common.Trace.Enter("TrayIcon.OpenWindowManager")) {
        try
        {
            Watching.Desktop.WindowManagerWindow.ShowLocal(_host.Tasks, _host.Windows);
        }
        catch (Exception ex)
        {
            Log.Error("[窗口管理器] 打开失败", ex);
            WinForms.MessageBox.Show("打开窗口管理器失败：" + ex.Message, "Watching",
                WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Warning);
        }
    } }

    /// <summary>
    /// 开 / 关「允许客户端使用任务管理器 / 窗口管理器」。
    /// 开启是危险方向（等于把结束进程的能力交给局域网），所以和「远程控制」一样：
    /// 必须先设置过访问密码，再验一次设置密码；关闭不需要密码（关闭总是安全的）。
    /// </summary>
    private void ToggleRemoteTool(RemoteToolKind kind)
    { using (Watching.Common.Trace.Enter("TrayIcon.ToggleRemoteTool")) {
        bool enabled = kind == RemoteToolKind.Tasks ? _host.AllowTaskManager : _host.AllowWindowManager;
        string what = kind == RemoteToolKind.Tasks ? "任务管理器" : "窗口管理器";

        if (!enabled)
        {
            if (!PasswordGate.HasPassword)
            {
                WinForms.MessageBox.Show(
                    "开启远程「" + what + "」前，请先在设置里设置一个客户端访问密码。\n\n" +
                    "否则局域网里任何设备都能连上来使用这个功能（包括结束进程）。",
                    "Watching", WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Information);
                ShowSettings();
                return;
            }

            if (!PasswordGate.Verify(PromptPassword())) return;

            var confirm = WinForms.MessageBox.Show(
                "允许客户端使用「" + what + "」？\n\n" +
                (kind == RemoteToolKind.Tasks
                    ? "对方可以查看本机所有进程、结束进程（强制关掉程序）、把窗口切到前台 / 最小化。"
                    : "对方可以查看本机所有窗口、置顶 / 移动 / 缩放 / 隐藏窗口、关闭窗口。") +
                "\n\n每台设备第一次使用时会在这台电脑上弹窗确认一次，允许后永久信任。",
                "Watching", WinForms.MessageBoxButtons.YesNo, WinForms.MessageBoxIcon.Warning);
            if (confirm != WinForms.DialogResult.Yes) return;
        }

        _host.SetRemoteToolEnabled(kind, !enabled);
        UpdateTooltip();
    } }

    private string PromptPassword()
    { using (Watching.Common.Trace.Enter("TrayIcon.PromptPassword")) {
        var dlg = new PasswordDialog(PasswordDialogMode.Verify, "请输入设置密码");
        return dlg.ShowDialog() == true ? dlg.Password : null;
    } }

    private static string Shorten(string text, int max)
    { using (Watching.Common.Trace.Enter("TrayIcon.Shorten")) {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text.Substring(0, max - 1) + "…";
    } }

    /// <summary>弹出一个自检报告窗口，并可以直接一键放行防火墙。</summary>
    public void ShowNetworkCheck()
    { using (Watching.Common.Trace.Enter("TrayIcon.ShowNetworkCheck")) {
        try
        {
            var diag = _host.RefreshDiagnostics();
            var sb = new System.Text.StringBuilder();

            sb.AppendLine("结论：" + diag.Summary());
            sb.AppendLine();
            sb.AppendLine($"防火墙规则：TCP {(diag.TcpRuleExists ? "已放行 ✅" : "未放行 ❌")}    " +
                          $"UDP {(diag.UdpRuleExists ? "已放行 ✅" : "未放行 ❌")}");
            sb.AppendLine($"自动发现：{(_host.DiscoveryRunning ? "已开启" : "未开启")}" +
                          $"    监听端口：{_host.Port}");
            sb.AppendLine();
            sb.AppendLine("本机可用地址（推荐用第一个）：");
            var urls = _host.LocalUrls();
            foreach (var url in urls) sb.AppendLine("    " + url);
            sb.AppendLine();
            sb.AppendLine("网卡明细：");
            foreach (var a in diag.Adapters)
            {
                sb.AppendLine($"    {a.Ip,-16} {(a.LooksUsable ? "可用" : a.LooksVirtual ? "虚拟机网卡（客户端一般连不上）" : "不推荐")}    {a.Name}");
            }

            // ---- 最近收到的局域网活动：判断包到底有没有进来 ----
            sb.AppendLine();
            sb.AppendLine("最近收到（本机视角，最多 12 条）：");
            var recent = Common.NetworkActivity.Recent(12);
            if (recent.Count == 0)
            {
                sb.AppendLine("    （什么都没有）");
            }
            else
            {
                foreach (var e in recent) sb.AppendLine("    " + e);
            }

            if (!Common.NetworkActivity.HasRemote)
            {
                sb.AppendLine();
                sb.AppendLine("⚠ 从来没有收到过别的设备的连接或探测 —— 说明包根本没到这台电脑，");
                sb.AppendLine("   服务端这边没问题，请检查：");
                sb.AppendLine("   1) 对方填的 IP 是不是上面「推荐用第一个」的那个（本机 IP 会变）；");
                sb.AppendLine("   2) 手机/电脑和这台电脑是不是连的同一个 WiFi（不同频段/访客网络可能互通不了）；");
                sb.AppendLine("   3) 路由器有没有开「AP 隔离 / 客户端隔离」，开了就互相都连不上。");
            }

            if (diag.NeedsFix)
            {
                sb.AppendLine();
                sb.AppendLine("⚠ 防火墙没有放行 Watching 的端口，手机和别的电脑都连不上。");
                sb.AppendLine("   点「否」只关闭本窗口；点「是」会弹出 UAC 提权对话框自动放行。");
            }

            var result = WinForms.MessageBox.Show(sb.ToString(), "Watching 网络自检",
                diag.NeedsFix ? WinForms.MessageBoxButtons.YesNo : WinForms.MessageBoxButtons.OK,
                diag.NeedsFix ? WinForms.MessageBoxIcon.Warning : WinForms.MessageBoxIcon.Information);

            if (diag.NeedsFix && result == WinForms.DialogResult.Yes) RunFirewallFix();
        }
        catch (Exception ex)
        {
            Log.Error("网络自检失败", ex);
        }
    } }

    /// <summary>一键放行（会弹 UAC）。</summary>
    public void RunFirewallFix()
    { using (Watching.Common.Trace.Enter("TrayIcon.RunFirewallFix")) {
        try
        {
            bool ok = _host.FixFirewall(out string message);
            var after = _host.RefreshDiagnostics();

            WinForms.MessageBox.Show(
                (ok ? "✅ 已放行\n\n" : "⚠ 没能完成\n\n") + message + "\n\n" + after.Summary(),
                "Watching 防火墙",
                WinForms.MessageBoxButtons.OK,
                ok ? WinForms.MessageBoxIcon.Information : WinForms.MessageBoxIcon.Warning);

            UpdateTooltip();
        }
        catch (Exception ex)
        {
            Log.Error("放行防火墙失败", ex);
            WinForms.MessageBox.Show("操作失败：" + ex.Message, "Watching",
                WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Error);
        }
    } }

    public void ShowSettings()
    { using (Watching.Common.Trace.Enter("TrayIcon.ShowSettings")) {
        try
        {
            if (!PasswordGate.HasPassword)
            {
                // 从未设置密码：允许直接进入设置，并在里面引导设置密码
                Log.Write("尚未设置密码，直接进入设置");
            }
            else
            {
                var dlg = new PasswordDialog(PasswordDialogMode.Verify, "进入设置需要密码");
                if (dlg.ShowDialog() != true) return;
            }

            if (_settings != null && _settings.IsVisible)
            {
                _settings.Activate();
                return;
            }

            _settings = new SettingsWindow(_host, _config);
            _settings.Closed += (_, _) => _settings = null;
            _settings.Show();
            _settings.Activate();
        }
        catch (Exception ex)
        {
            Log.Error("打开设置窗口失败", ex);
        }
    } }

    private static void OpenFolder(string path)
    { using (Watching.Common.Trace.Enter("TrayIcon.OpenFolder")) {
        try
        {
            System.IO.Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start("explorer.exe", "\"" + path + "\"");
        }
        catch (Exception ex) { Log.Write("打开文件夹失败：" + ex.Message); }
    } }

    private void ShowLog()
    { using (Watching.Common.Trace.Enter("TrayIcon.ShowLog")) {
        if (_logWindow != null && _logWindow.IsVisible)
        {
            _logWindow.Activate();
            return;
        }
        _logWindow = new LogWindow();
        _logWindow.Closed += (_, _) => _logWindow = null;
        _logWindow.Show();
        _logWindow.Activate();
    } }

    /// <summary>
    /// 托盘「退出服务端」= 真正退出进程，不是隐藏托盘图标（#36）。
    ///
    /// 服务端没有主窗口，全靠 <c>Application.Shutdown()</c> 让 <c>Program.Main</c> 里的 <c>app.Run()</c>
    /// 返回；返回之后 <c>Main</c> 的 finally 会 <c>Environment.Exit(0)</c> 收尾。
    /// 这里的看门狗兜住最坏情况：某个 Dispose（抓屏 / 音频 / 推流线程 join）卡住，
    /// Shutdown 就永远走不到，进程会赖在后台并占着单实例互斥体 —— 下次双击只会说「已经在运行」。
    /// 3 秒还没结束就直接硬退，绝不留后台进程。
    /// </summary>
    private void ExitApp()
    { using (Watching.Common.Trace.Enter("TrayIcon.ExitApp")) {
        Log.Write("用户从托盘退出服务端");

        // 先摘图标：用户立刻看到「已经退出」的反馈（万一后面清理很慢也不会以为没反应）
        try { _icon.Visible = false; } catch { }

        try
        {
            var watchdog = new System.Threading.Thread(() =>
            {
                try { System.Threading.Thread.Sleep(3000); } catch { }
                try { Log.Write("退出服务端超时（清理没有收尾），强制结束进程"); } catch { }
                Environment.Exit(0);
            })
            { IsBackground = true, Name = "watching-exit-watchdog" };
            watchdog.Start();
        }
        catch { }

        try { _host.Dispose(); } catch { }
        Dispose();
        App.ShutdownApp();
    } }

    private void UpdateTooltip()
    { using (Watching.Common.Trace.Enter("TrayIcon.UpdateTooltip")) {
        try
        {
            var text = _host.ClientCount == 0
                ? "Watching 服务端 - 静默运行中"
                : $"Watching 服务端 - {_host.ClientCount} 个客户端正在观看";
            if (text.Length > 62) text = text.Substring(0, 62);
            _icon.Text = text;
        }
        catch { }
    } }

    // ---------------- 托盘图标绘制 ----------------

    private static Icon BuildIcon()
    { using (Watching.Common.Trace.Enter("TrayIcon.BuildIcon")) {
        try
        {
            int size = 32;
            using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                using var bg = new SolidBrush(Color.FromArgb(255, 30, 41, 59));
                using var path = RoundedRect(new Rectangle(0, 0, size - 1, size - 1), 7);
                g.FillPath(bg, path);

                using var pen = new Pen(Color.FromArgb(255, 96, 165, 250), 2.2f);
                // 眼睛轮廓
                g.DrawArc(pen, 5, 11, 22, 14, 200, 140);
                g.DrawArc(pen, 5, 11, 22, 14, 20, 140);
                // 瞳孔
                using var iris = new SolidBrush(Color.FromArgb(255, 226, 232, 240));
                g.FillEllipse(iris, 13, 14, 6, 6);
                using var pupil = new SolidBrush(Color.FromArgb(255, 37, 99, 235));
                g.FillEllipse(pupil, 14.5f, 15.5f, 3, 3);
            }

            IntPtr h = bmp.GetHicon();
            try
            {
                using var tmp = Icon.FromHandle(h);
                return (Icon)tmp.Clone();
            }
            finally
            {
                NativeDestroyIcon(h);
            }
        }
        catch
        {
            return SystemIcons.Application;
        }
    } }

    private static GraphicsPath RoundedRect(Rectangle r, int radius)
    { using (Watching.Common.Trace.Enter("TrayIcon.RoundedRect")) {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    } }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private static void NativeDestroyIcon(IntPtr h) { using (Watching.Common.Trace.Enter("TrayIcon.NativeDestroyIcon")) { DestroyIcon(h); } }

    public void Show()
    { using (Watching.Common.Trace.Enter("TrayIcon.Show")) {
        _icon.Visible = true;
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("TrayIcon.Dispose")) {
        try { _host.Changed -= UpdateTooltip; } catch { }
        try { Watching.Desktop.AutoUpdate.Checked -= OnAutoUpdateChecked; } catch { }
        try { _icon.Visible = false; _icon.Dispose(); } catch { }
    } }
}

// TracePatch:done
