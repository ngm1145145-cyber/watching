using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Watching.Common;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Key = System.Windows.Input.Key;
using Keyboard = System.Windows.Input.Keyboard;
using MessageBox = System.Windows.MessageBox;

namespace Watching.Desktop;

public partial class MainWindow : Window
{
    private FrameClient _client;
    private FullscreenWindow _fullscreen;
    private SoundWindow _soundWindow;
    private RemoteExecWindow _execWindow;
    private FileBrowserWindow _filesWindow;
    private bool _remoteEnabled;
    private readonly bool _showRecordingsOnStart;
    private readonly bool _showSoundOnStart;

    // ---- #31 #32 设备接入提示（非模态通知条） ----
    private DispatcherTimer _toastTimer;
    private readonly List<string> _toastLines = new();

    /// <summary>一条提示最多占几行（U 盘插入时通常「U 盘 + USB 设备」两条一起来，合在一起显示）。</summary>
    private const int ToastMaxLines = 3;

    public MainWindow(string host, int port, bool startFullscreen, string password = null,
        bool showRecordings = false, bool showSound = false)
    {
        InitializeComponent();

        // #12 点击日志：一行覆盖该窗口所有按钮/勾选框（仅 --debug 时写入）
        try { ClickLog.Attach(this, "主窗口"); } catch { }
        _showRecordingsOnStart = showRecordings;
        _showSoundOnStart = showSound;

        // 小屏（1366×768）上窗口别高过桌面可用区域，否则录屏页底部的播放条会被挤出屏幕
        try
        {
            MaxHeight = SystemParameters.WorkArea.Height;
            MaxWidth = SystemParameters.WorkArea.Width;
            if (Height > MaxHeight) Height = MaxHeight;
            if (Width > MaxWidth) Width = MaxWidth;
        }
        catch { }

        View.FullscreenToggleRequested += ToggleFullscreen;
        View.AudioRequested += OpenSoundWindow;
        View.CommandRequested += OpenExecWindow;
        View.ExitRequested += () =>
        {
            if (_fullscreen != null) { _fullscreen.Close(); _fullscreen = null; }
            Disconnect();
        };

        // #31 #32：设备提示条 6 秒后自动收起（收到新消息会重新计时）
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _toastTimer.Tick += (_, _) => HideDeviceNotice();

        var cfg = App.Config;
        HostBox.Text = string.IsNullOrEmpty(host)
            ? (string.IsNullOrEmpty(cfg.LastHost) ? "" : cfg.LastHost)
            : host;
        PortBox.Text = (port > 0 ? port : (cfg.LastPort > 0 ? cfg.LastPort : cfg.Port)).ToString();
        PwdBox.Password = password ?? cfg.LastAccessPassword ?? "";

        Loaded += (_, _) =>
        {
            Common.Log.Write($"客户端窗口已加载：host='{HostBox.Text}' port='{PortBox.Text}' autoConnect={startFullscreen} rec={showRecordings}");
            HostBox.Focus();
            if (startFullscreen && !string.IsNullOrEmpty(HostBox.Text)) Connect();
            if (_showRecordingsOnStart) ShowRecordingsTab();
            if (_showSoundOnStart) OpenSoundWindow();

            // #17：启动 3 秒后在后台静默查一次更新（24 小时内只查一次，失败不打扰）
            AutoUpdate.ScheduleCheckOnce();
        };
        Closed += (_, _) => Cleanup();

        // #17：后台查到新版本就把「⭱ 更新」按钮点亮
        AutoUpdate.Checked += OnAutoUpdateChecked;

        PreviewKeyDown += Window_PreviewKeyDown;
    }

    // ---------------- 检查更新（#17） ----------------

    /// <summary>连接栏的「⭱ 更新」：弹检查更新窗口（只查 / 只下，不自动安装）。</summary>
    private void Update_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("MainWindow.Update_Click")) {
        UpdateWindow.ShowWindow(this);
    } }

    /// <summary>状态栏右下角的「❤ 捐赠作者」：打开捐赠窗口（读内嵌二维码，不联网、不影响连接）。</summary>
    private void Donate_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("MainWindow.Donate_Click")) {
        try
        {
            DonateWindow.ShowWindow(this);
        }
        catch (Exception ex)
        {
            Log.Error("打开捐赠窗口失败", ex);
        }
    } }

    /// <summary>
    /// #35 捐赠入口现在**常驻**状态栏：连上以后也照样显示、照样能点开。
    ///
    /// 以前是「连上就收起、断开才显示」（模仿手机端），实测反馈是「连着的时候根本找不到捐赠入口」，
    /// 所以改成永不隐藏。方法签名保留下来（调用点不用改），参数不再影响结果：
    /// 传 false 也照样可见 —— 这样以后再有人接回显隐逻辑，也不会又把入口藏起来。
    /// </summary>
    private void SetDonateEntryVisible(bool visible)
    { using (Watching.Common.Trace.Enter("MainWindow.SetDonateEntryVisible")) {
        _ = visible;   // 故意忽略：捐赠入口常驻，不再随连接状态显隐

        try
        {
            if (DonateButton != null)
                DonateButton.Visibility = Visibility.Visible;
        }
        catch
        {
            // 窗口正在关闭时控件可能已经没了，忽略
        }
    } }

    /// <summary>后台检查回来了：有新版本就改按钮文字（不弹窗、不打断正在看画面）。</summary>
    private void OnAutoUpdateChecked(UpdateResult result)
    { using (Watching.Common.Trace.Enter("MainWindow.OnAutoUpdateChecked")) {
        try
        {
            if (result == null || !result.Ok || !result.HasUpdate) return;

            UpdateButton.Content = "⭱ 新版 " + result.LatestVersion;
            UpdateButton.ToolTip =
                $"发现新版本 {result.LatestVersion}（当前 {result.LocalVersion}），点这里看更新说明并下载";
            UpdateButton.Foreground = (System.Windows.Media.Brush)FindResource("Ok");
        }
        catch (Exception ex)
        {
            Log.Write("更新按钮提示失败（忽略）：" + ex.Message);
        }
    } }

    // ---------------- 标签页 ----------------

    /// <summary>切到「录屏」页时才去拉服务端的录屏列表（没打开过就不发请求）。</summary>
    private void MainTabs_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MainTabs)) return;
        if (MainTabs.SelectedIndex == 1) SyncRecordings();
    }

    /// <summary>把当前填的地址/密码告诉录屏页；换了服务端它会自动重建客户端。</summary>
    private void SyncRecordings()
    { using (Watching.Common.Trace.Enter("MainWindow.SyncRecordings")) {
        int port = int.TryParse(PortBox.Text, out var p) && p > 0 ? p : 8899;
        Recordings.Configure(HostBox.Text, port, PwdBox.Password);
        Recordings.LoadIfNeeded();
    } }

    /// <summary>直接打开「录屏」页（--rec 启动参数用）。</summary>
    public void ShowRecordingsTab()
    { using (Watching.Common.Trace.Enter("MainWindow.ShowRecordingsTab")) {
        SyncRecordings();
        MainTabs.SelectedIndex = 1;
    } }

    // ---------------- 连接 ----------------

    public void ConnectTo(string host, int port)
    { using (Watching.Common.Trace.Enter("MainWindow.ConnectTo")) {
        HostBox.Text = host;
        PortBox.Text = port.ToString();
        Connect();
    } }

    private void Connect_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("MainWindow.Connect_Click")) { Connect(); } }

    private void Local_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("MainWindow.Local_Click")) {
        HostBox.Text = "127.0.0.1";
        PortBox.Text = App.Config.Port.ToString();
    } }

    /// <summary>局域网自动搜索服务端（UDP 广播），用户不用再手抄 IP。</summary>
    private async void Search_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("MainWindow.Search_Click")) {
        try
        {
            SearchButton.IsEnabled = false;
            SearchButton.Content = "搜索中…";
            StateText.Text = "正在局域网内搜索服务端…";

            int port = int.TryParse(PortBox.Text, out var p) && p > 0 ? p : 8899;
            var servers = await DiscoveryClient.SearchAsync(port, 3000);

            if (servers.Count == 0)
            {
                StateText.Text = "没搜到服务端";
                MessageBox.Show(this,
                    "局域网里没有搜到 Watching 服务端。\n\n" +
                    "请确认：\n" +
                    "  1. 服务端那台电脑已经启动 Watching 服务端\n" +
                    "  2. 两台机器在同一个 WiFi / 局域网\n" +
                    "  3. 服务端已放行防火墙（服务端托盘右键 → 网络自检 → 一键放行）\n\n" +
                    "也可以直接手动输入 IP 后点「连接」。",
                    "Watching", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (servers.Count > 1)
            {
                var lines = servers.Select((s, i) => $"{i + 1}. {s.Describe()}").ToArray();
                int pick = PromptPick(lines);
                if (pick < 0) { StateText.Text = "已取消"; return; }
                HostBox.Text = servers[pick].Host;
                PortBox.Text = servers[pick].Port.ToString();
            }
            else
            {
                HostBox.Text = servers[0].Host;
                PortBox.Text = servers[0].Port.ToString();
            }

            StateText.Text = $"找到 {servers.Count} 个服务端，正在连接 {HostBox.Text}:{PortBox.Text}";
            Connect();
        }
        catch (Exception ex)
        {
            Common.Log.Error("搜索服务端失败", ex);
            StateText.Text = "搜索失败：" + ex.Message;
        }
        finally
        {
            SearchButton.IsEnabled = true;
            SearchButton.Content = "搜索服务端";
        }
    } }

    /// <summary>搜到多个服务端时让用户挑一个（返回索引，-1 表示取消）。</summary>
    private int PromptPick(string[] lines)
    { using (Watching.Common.Trace.Enter("MainWindow.PromptPick")) {
        var win = new Window
        {
            Title = "选择要连接的服务端",
            Width = 460,
            Height = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = (System.Windows.Media.Brush)FindResource("Bg")
        };

        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "局域网里找到多个服务端，选一个：",
            Margin = new Thickness(0, 0, 0, 10)
        });

        var list = new System.Windows.Controls.ListBox { Height = 170 };
        foreach (var l in lines) list.Items.Add(l);
        list.SelectedIndex = 0;
        panel.Children.Add(list);

        int result = -1;
        var ok = new System.Windows.Controls.Button
        {
            Content = "连接",
            Margin = new Thickness(0, 12, 0, 0),
            Padding = new Thickness(14, 7, 14, 7)
        };
        ok.Click += (_, _) =>
        {
            result = list.SelectedIndex;
            win.Close();
        };
        panel.Children.Add(ok);

        win.Content = panel;
        win.ShowDialog();
        return result;
    } }

    private void Connect()
    { using (Watching.Common.Trace.Enter("MainWindow.Connect")) {
        string host = (HostBox.Text ?? "").Trim();
        if (host.Length == 0)
        {
            MessageBox.Show(this, "请输入服务端 IP 地址。", "Watching", MessageBoxButton.OK, MessageBoxImage.Information);
            HostBox.Focus();
            return;
        }

        if (host.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) host = host.Substring(7);
        if (host.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) host = host.Substring(8);
        host = host.TrimEnd('/');
        if (host.IndexOf(':') >= 0)
        {
            var parts = host.Split(':');
            host = parts[0];
            if (parts.Length > 1 && int.TryParse(parts[1], out var p)) PortBox.Text = p.ToString();
        }

        if (!int.TryParse(PortBox.Text, out int port) || port <= 0 || port > 65535)
        {
            MessageBox.Show(this, "端口不正确。", "Watching", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Disconnect();

        _client = new FrameClient(Dispatcher) { DisplayName = Environment.MachineName, Kind = "pc" };
        _client.StateChanged += OnStateChanged;
        _client.MessageReceived += OnMessage;
        View.Attach(_client);
        View.AllowRemoteInput = _remoteEnabled;

        App.Config.LastHost = host;
        App.Config.LastPort = port;
        App.Config.LastAccessPassword = PwdBox.Password;
        App.Config.Save();

        _client.Connect(host, port, PwdBox.Password);
        ConnectButton.Content = "断开";
        ConnectButton.Click -= Connect_Click;
        ConnectButton.Click += Disconnect_Click;

        // #35 捐赠入口常驻（连上以后也不收起），这里调一下只是保证它一定可见
        SetDonateEntryVisible(true);

        // 录屏页开着的话，地址/密码可能变了：重建它的 HTTP 客户端
        if (MainTabs.SelectedIndex == 1) SyncRecordings();
    } }

    private void Disconnect_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("MainWindow.Disconnect_Click")) { Disconnect(); } }

    /// <summary>HUD「命令」：打开远程命令窗口（服务端首次会弹窗确认）。</summary>
    private void OpenExecWindow()
    { using (Watching.Common.Trace.Enter("MainWindow.OpenExecWindow")) {
        if (_client == null)
        {
            MessageBox.Show(this, "请先连接到服务端，再执行远程命令。", "Watching",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string host = (HostBox.Text ?? "").Trim();
        if (host.Length == 0) return;
        int port = int.TryParse(PortBox.Text, out var p) && p > 0 ? p : 8899;

        if (_execWindow == null)
        {
            _execWindow = new RemoteExecWindow(_client, host, port);
            _execWindow.Closed += (_, _) => _execWindow = null;
        }

        _execWindow.Show();
        _execWindow.Activate();
    } }

    /// <summary>顶部「📁 文件」：用当前地址/密码另开一个文件浏览窗口。</summary>
    private void Files_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("MainWindow.Files_Click")) {
        string host = (HostBox.Text ?? "").Trim();
        if (host.Length == 0)
        {
            MessageBox.Show(this, "请先填服务端 IP（或先点「连接」）。", "Watching",
                MessageBoxButton.OK, MessageBoxImage.Information);
            HostBox.Focus();
            return;
        }

        // 和 Connect 一样先把用户可能粘进来的 http:// 前缀、端口尾巴去掉
        if (host.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) host = host.Substring(7);
        if (host.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) host = host.Substring(8);
        host = host.TrimEnd('/');
        if (host.IndexOf(':') >= 0) host = host.Split(':')[0];

        int port = int.TryParse(PortBox.Text, out var p) && p > 0 ? p : 8899;
        string password = PwdBox.Password ?? "";

        // 同一个服务端就别重开窗口了，直接把它叫到前面来
        if (_filesWindow != null && _filesWindow.MatchesConnection(host, port, password))
        {
            _filesWindow.Activate();
            return;
        }

        try { _filesWindow?.Close(); } catch { }
        _filesWindow = null;

        try
        {
            _filesWindow = new FileBrowserWindow(host, port, password);
            _filesWindow.Closed += (_, _) => _filesWindow = null;
            _filesWindow.Show();
            _filesWindow.Activate();
        }
        catch (Exception ex)
        {
            Log.Error("打开文件窗口失败", ex);
            MessageBox.Show(this, "打开文件窗口失败：" + ex.Message, "Watching",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    } }

    /// <summary>HUD「声音」：用当前连接参数打开声音窗口。</summary>
    private void OpenSoundWindow()
    { using (Watching.Common.Trace.Enter("MainWindow.OpenSoundWindow")) {
        if (_client == null)
        {
            MessageBox.Show(this, "请先连接到服务端，再监听声音。", "Watching", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string host = (HostBox.Text ?? "").Trim();
        if (host.Length == 0) return;
        int port = int.TryParse(PortBox.Text, out var p) && p > 0 ? p : 8899;

        if (_soundWindow == null)
        {
            _soundWindow = new SoundWindow { Owner = this };
            _soundWindow.Closed += (_, _) => _soundWindow = null;
        }

        _soundWindow.Open(host, port, PwdBox.Password);
        _soundWindow.Show();
        _soundWindow.Activate();
    } }

    private void Disconnect()
    { using (Watching.Common.Trace.Enter("MainWindow.Disconnect")) {
        // 断开后服务端不会再发设备提示，把还挂着的通知条一起收掉
        HideDeviceNotice();

        try { _soundWindow?.Close(); } catch { }
        _soundWindow = null;
        try { _execWindow?.Close(); } catch { }
        _execWindow = null;
        try { _filesWindow?.Close(); } catch { }      // 文件窗口跟着连接一起关
        _filesWindow = null;

        if (_client != null)
        {
            _client.StateChanged -= OnStateChanged;
            _client.MessageReceived -= OnMessage;
            _client.Dispose();
            _client = null;
        }

        ConnectButton.Content = "连接";
        ConnectButton.Click -= Disconnect_Click;
        ConnectButton.Click += Connect_Click;
        StateText.Text = "未连接";
        RemoteCheck.IsChecked = false;
        RemoteCheck.IsEnabled = false;
        _remoteEnabled = false;
        View.AllowRemoteInput = false;

        // #35 回到连接页了，捐赠入口重新露出来
        SetDonateEntryVisible(true);
    } }

    private void OnStateChanged(object sender, ClientState state)
    { using (Watching.Common.Trace.Enter("MainWindow.OnStateChanged")) {
        StateText.Text = state switch
        {
            ClientState.Connecting => "正在连接…",
            ClientState.Connected => $"已连接 {HostBox.Text}:{PortBox.Text}",
            ClientState.Failed => "连接失败，正在重试…",
            ClientState.Closed => "已断开",
            _ => "未连接"
        };

        // #35 捐赠入口常驻：连上 / 掉线 / 被断开都保持可见（见 SetDonateEntryVisible 的说明）
        SetDonateEntryVisible(true);
    } }

    private void OnMessage(object sender, ServerMessage msg)
    { using (Watching.Common.Trace.Enter("MainWindow.OnMessage")) {
        if (msg.Type == "welcome")
        {
            _remoteEnabled = msg.RemoteControl;
            RemoteCheck.IsEnabled = msg.RemoteControl;
            RemoteCheck.IsChecked = msg.RemoteControl;
            View.AllowRemoteInput = msg.RemoteControl;

            var server = string.IsNullOrEmpty(msg.MachineName) ? HostBox.Text : msg.MachineName;
            StateText.Text = $"已连接 {server} ({HostBox.Text}:{PortBox.Text})" +
                             (msg.RemoteControl ? " · 可远程控制" : "");

            HintText.Text = msg.RemoteControl
                ? "远程控制已开启：移动鼠标即可操作对方 · 以管理员身份运行的窗口需要服务端也用管理员启动才能控制 · F11 全屏"
                : "F11 全屏 · Ctrl+滚轮 缩放 · Esc 退出全屏（远程控制未开启，只能看）";
        }
        else if (msg.Type == "state")
        {
            _remoteEnabled = msg.RemoteControl;
            RemoteCheck.IsEnabled = msg.RemoteControl;
            RemoteCheck.IsChecked = msg.RemoteControl;
            View.AllowRemoteInput = msg.RemoteControl;
        }
        else if (msg.Type == "error" && !string.IsNullOrEmpty(msg.Message))
        {
            StateText.Text = msg.Message;
        }
        else if (msg.Type == "device")
        {
            // #31 #32：服务端发现了 U 盘 / USB 设备接入、拔出。
            // 用非模态通知条提示（绝不弹 MessageBox：用户可能正在远程操作，模态框会挡输入）。
            ShowDeviceNotice(DeviceNotice.Format(msg.DeviceKind, msg.DeviceAction, msg.DeviceName,
                msg.DeviceLetter, msg.DeviceLabel, msg.DeviceTotal, msg.DeviceFree));
        }
    } }

    // ---------------- #31 #32 设备接入提示 ----------------
    //
    // 一条轻量通知条（MainWindow.xaml 里的 DeviceToast）：
    //   * 平时 Collapsed，收到消息显示，6 秒后自动隐藏；
    //   * 多条消息合并显示（最多 3 行），新消息会把 6 秒重新计时；
    //   * 覆盖在画面区顶部，不挤压画面，也不吃鼠标（只有 ✕ 可点）—— 不打断正在进行的远程操作。

    /// <summary>显示一条设备提示（已格式化好的文本）。</summary>
    private void ShowDeviceNotice(string text)
    { using (Watching.Common.Trace.Enter("MainWindow.ShowDeviceNotice")) {
        if (string.IsNullOrWhiteSpace(text)) return;

        try
        {
            Log.Write("[设备提示] " + text);

            // 合并：同样的那句不重复加；超过上限就把最早的一条挤掉
            if (!_toastLines.Contains(text))
            {
                if (_toastLines.Count >= ToastMaxLines) _toastLines.RemoveAt(0);
                _toastLines.Add(text);
            }

            DeviceToastText.Text = string.Join(Environment.NewLine, _toastLines);
            DeviceToast.Visibility = Visibility.Visible;

            _toastTimer.Stop();
            _toastTimer.Start();
        }
        catch (Exception ex)
        {
            Log.Write("显示设备提示失败（忽略）：" + ex.Message);
        }
    } }

    /// <summary>收起提示条并清空排队的文本。</summary>
    private void HideDeviceNotice()
    { using (Watching.Common.Trace.Enter("MainWindow.HideDeviceNotice")) {
        try
        {
            _toastTimer.Stop();
            _toastLines.Clear();
            DeviceToastText.Text = "";
            DeviceToast.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // 窗口正在关闭时控件可能已经没了，忽略
        }
    } }

    private void DeviceToastClose_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("MainWindow.DeviceToastClose_Click")) { HideDeviceNotice(); } }

    // ---------------- 全屏 ----------------

    public void EnterFullscreen() { using (Watching.Common.Trace.Enter("MainWindow.EnterFullscreen")) { ToggleFullscreen(); } }

    private void ToggleFullscreen()
    { using (Watching.Common.Trace.Enter("MainWindow.ToggleFullscreen")) {
        if (_fullscreen != null)
        {
            _fullscreen.Close();
            _fullscreen = null;
            return;
        }

        if (_client == null)
        {
            MessageBox.Show(this, "请先连接到服务端。", "Watching", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _fullscreen = new FullscreenWindow(View, _remoteEnabled);
        _fullscreen.Closed += (_, _) =>
        {
            _fullscreen = null;
            Activate();
        };
        _fullscreen.Show();
        _fullscreen.Activate();
    } }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    { using (Watching.Common.Trace.Enter("MainWindow.Window_KeyDown")) {
        // 录屏页不需要全屏，也不该把方向键（拖进度条）转发到对面机器
        if (MainTabs.SelectedIndex != 0) return;

        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (_remoteEnabled && _client != null && Keyboard.FocusedElement is not System.Windows.Controls.TextBox
            && Keyboard.FocusedElement is not System.Windows.Controls.PasswordBox)
        {
            View.ForwardKey(e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers);
        }
    } }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    { using (Watching.Common.Trace.Enter("MainWindow.Window_PreviewKeyDown")) {
        if (e.Key == Key.F11 && MainTabs.SelectedIndex == 0)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
    } }

    private void Cleanup()
    { using (Watching.Common.Trace.Enter("MainWindow.Cleanup")) {
        try { AutoUpdate.Checked -= OnAutoUpdateChecked; } catch { }
        try { _toastTimer?.Stop(); } catch { }
        try { if (_fullscreen != null) { _fullscreen.Close(); _fullscreen = null; } } catch { }
        Disconnect();
        App.Config.Save();
    } }
}

// TracePatch:done
