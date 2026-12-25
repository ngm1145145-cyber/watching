using System;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using Watching.Common;
using MessageBox = System.Windows.MessageBox;

namespace Watching.Server;

public partial class SettingsWindow : Window
{
    private readonly ServerHost _host;
    private readonly AppConfig _config;
    private readonly DispatcherTimer _timer;
    private bool _loading = true;
    private bool _remoteBackup;
    private string _accessBackup;

    // ---------------- #35 捐赠作者 ----------------
    /// <summary>XAML 里 IsChecked="True" 会在 InitializeComponent 期间就触发一次 Checked，
    /// 那会儿 DonateCodesPanel 还没建好；用这个标记挡住，构造最后再统一刷新一次。</summary>
    private bool _donateReady;

    /// <summary>卡片里每张码显示多宽（点开放大到 460 宽）。</summary>
    private const double DonateImageWidth = 200;

    /// <summary>码的显示高度：480×720 的海报按 200 宽正好 300 高。比例不一样的码（比如手表码接近正方形）
    /// 在框里居中留边，这样每一格高度一致 —— 同一行两张的小字对得齐，换 tab 时卡片也不会跳高度。</summary>
    private const double DonateImageHeight = 300;

    /// <summary>每页的码和它图下面那行小字；顺序和 DonationAssets 返回列表的下标一一对应。
    /// 注意：文案里不出现收款人姓名。</summary>
    private static readonly string[] DonateCustomCaptions = { "收款码", "余额充值码" };

    private static readonly string[] DonateFixed10Captions = { "10 元收款码", "余额充值码" };

    private static readonly string[] DonateWatchCaptions = { "手表码" };

    /// <summary>底部说明：支付宝收款 / 充值码两页统一这么说。</summary>
    private const string DonatePayHint = "支付宝扫码";

    /// <summary>底部说明：手表码页写适用场景。</summary>
    private const string DonateWatchHint = "手表码，适用于手表端扫码支付";

    // ---------------- #11 录屏体积：录制分辨率下拉框 ----------------
    // 下拉项 → AppConfig.RecordMaxWidth：0 = 跟随「发送宽度」，-1 = 不缩放（原始分辨率），其它 = 具体宽度
    private static readonly string[] RecSizeLabels =
    {
        "跟随发送宽度（推荐）",
        "原始分辨率（最费空间）",
        "1920 宽",
        "1600 宽",
        "1280 宽",
        "1024 宽"
    };

    private static readonly int[] RecSizeValues = { 0, -1, 1920, 1600, 1280, 1024 };

    /// <summary>下拉框实际绑定的两份列表（手改过 config.json 的自定义宽度会追加进来）。</summary>
    private System.Collections.Generic.List<string> _recSizeLabels;

    private System.Collections.Generic.List<int> _recSizeValues;

    /// <summary>录制器判断「画面变没变」用的缩略图字节数：64×36×3 = 6912。</summary>
    private const int RecSampleBytes = 64 * 36 * 3;

    public SettingsWindow(ServerHost host, AppConfig config)
    {
        InitializeComponent();

        // #12 点击日志：在窗口级监听所有 Button / CheckBox / RadioButton 的 Click，
        // 不用给 87 个控件逐个加埋点。只在 --debug 下生效，正常运行时几乎零开销。
        try { ClickLog.Attach(this, "设置"); } catch { }

        _host = host;
        _config = config;

        FpsSlider.Value = config.Fps;
        QualitySlider.Value = config.Quality;
        WidthSlider.Value = config.MaxWidth <= 0 ? 1920 : config.MaxWidth;
        _remoteBackup = config.RemoteControlEnabled;
        RemoteCheck.IsChecked = config.RemoteControlEnabled;
        AccessCheck.IsChecked = config.AccessPasswordEnabled;
        AccessBox.Text = config.AccessPassword ?? "";
        _accessBackup = config.AccessPassword;
        AutoStartCheck.IsChecked = AutoStartHelper.IsEnabled();

        DiscoveryCheck.IsChecked = config.DiscoveryEnabled;
        SkipUnchangedCheck.IsChecked = config.SkipUnchangedFrames;
        DeltaCheck.IsChecked = config.DeltaEnabled;
        AdaptiveCheck.IsChecked = config.AdaptiveQuality;
        DrawCursorCheck.IsChecked = config.DrawCursor;
        AutoRecordCheck.IsChecked = config.AutoRecord;
        RemoteExecCheck.IsChecked = config.AllowRemoteExec;

        // #33 文件访问：默认关闭，只读
        FileAccessCheck.IsChecked = config.AllowFileAccess;

        // 录制格式
        UpdateFolderUi();

        _folders = new System.Collections.Generic.List<AppConfig.RecordFolderSpec>();
        if (config.RecordFolders != null)
        {
            foreach (var spec in config.RecordFolders)
                if (spec != null && !string.IsNullOrWhiteSpace(spec.Path))
                    _folders.Add(new AppConfig.RecordFolderSpec { Path = spec.Path, MaxGB = spec.MaxGB });
        }
        RenderFolders();

        RecMp4Check.IsChecked = config.RecordMp4;

        RecMp4CrfSlider.Value = Compat.Clamp(config.RecordMp4Crf, 16, 34);

        RecMp4CrfText.Text = config.RecordMp4Crf.ToString();

        FfmpegText.Text = FfmpegTool.Available
            ? "已找到 ffmpeg：" + FfmpegTool.ExePath
            : "没找到 ffmpeg.exe —— MP4 现在录不了（把 ffmpeg.exe 放到程序目录即可，MJPEG 不受影响）。";
        UpdateExecTrustUi();
        UpdateFileTrustUi();
        RecQualitySlider.Value = config.RecordQuality;
        RecFpsSlider.Value = config.RecordIdleFps;
        RecSegmentSlider.Value = config.RecordSegmentMinutes > 0 ? config.RecordSegmentMinutes : 5;
        RecMaxGbSlider.Value = config.RecordMaxGB > 0 ? config.RecordMaxGB : 2;

        // #11 录屏体积：录制分辨率（0 = 跟随发送宽度，-1 = 原始分辨率）
        _recSizeLabels = new System.Collections.Generic.List<string>(RecSizeLabels);
        _recSizeValues = new System.Collections.Generic.List<int>(RecSizeValues);
        if (!_recSizeValues.Contains(config.RecordMaxWidth))
        {
            // 手改过 config.json 的自定义宽度：也列出来，别在保存时悄悄改成别的值
            _recSizeValues.Add(config.RecordMaxWidth);
            _recSizeLabels.Add("自定义 " + config.RecordMaxWidth + " 宽");
        }
        RecSizeBox.ItemsSource = _recSizeLabels;
        RecSizeBox.SelectedIndex = Math.Max(0, _recSizeValues.IndexOf(config.RecordMaxWidth));

        // #11 变化阈值 / 自适应画质 / 静止降帧
        RecChangeSlider.Value = Compat.Clamp(config.RecordChangeThreshold, 16, 96);
        RecAdaptiveCheck.IsChecked = config.RecordAdaptiveQuality;
        RecDownshiftCheck.IsChecked = config.RecordIdleDownshift;
            RecMotionCheck.IsChecked = config.RecordMotionDetect;

        RecMicCheck.IsChecked = config.RecordMicAudio;
        LoadMicDevices(config.RecordMicDevice);

        // 系统声音（WASAPI 回环）：默认开启，勾选框只是给用户一个关掉的入口
        CaptureSystemAudioCheck.IsChecked = config.CaptureSystemAudio;
        RefreshSystemAudioState();

        UpdateRecLabels();

        // 对讲（#19）：默认关；输出固定为播放到本机扬声器，没有模式可选
        TalkEnableCheck.IsChecked = config.AllowClientTalk;
        RefreshTalkState();

        UpdatePasswordState();
        UpdateSubtitle();

        _loading = false;
        UpdateLabels();

        ListenText.Text = "局域网访问地址：" + string.Join("    ", host.LocalUrls());
        RefreshNetworkStatus();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
        RefreshClients();
        RefreshAccessLog();
        _accessLogClientCount = _host.ClientCount;

        // #35 捐赠作者：把三页内嵌的收款码准备好（读失败的只显示占位文字，不影响其它设置）
        _donateReady = true;
        UpdateDonationCard();

        Closed += (_, _) =>
        {
            _timer.Stop();
            // 被取消 / 直接关窗时回滚远程控制与访问密码
            if (RemoteCheck.IsChecked != _remoteBackup || (AccessBox.Text ?? "") != (_accessBackup ?? ""))
            {
                _config.RemoteControlEnabled = _remoteBackup;
                _config.AccessPassword = _accessBackup;
                _host.ApplySettings(remote: _remoteBackup, save: true);
            }
        };
    }

    // ================= #35 捐赠作者 =================

    /// <summary>「自定义金额 / 10 元 / 手表码」三选一：换选项卡就换成那一页的全部码。</summary>
    private void DonateTab_Changed(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.DonateTab_Changed")) {
        if (!_donateReady) return;
        UpdateDonationCard();
    } }

    /// <summary>
    /// 把当前选项卡对应的**这一页全部码**横排进 DonateCodesPanel（每页源图压缩包里有几张就几张）。
    /// 列表可能整页为空，也可能某个位置是 null（那张图读不到）：两种都按「这一格不可用」处理，
    /// 下标和文案始终对齐 —— 缺一张只影响它自己那格，另一格照常显示，也不崩。
    /// </summary>
    private void UpdateDonationCard()
    { using (Watching.Common.Trace.Enter("SettingsWindow.UpdateDonationCard")) {
        if (DonateCodesPanel == null) return;
        DonateCodesPanel.Children.Clear();

        System.Collections.Generic.List<System.Windows.Media.Imaging.BitmapImage> codes;
        string[] captions;
        string hint;
        if (DonateWatchTab.IsChecked == true)
        {
            codes = DonationAssets.GetWatch();
            captions = DonateWatchCaptions;
            hint = DonateWatchHint;
        }
        else if (DonateFixed10Tab.IsChecked == true)
        {
            codes = DonationAssets.GetFixed10();
            captions = DonateFixed10Captions;
            hint = DonatePayHint;
        }
        else
        {
            codes = DonationAssets.GetCustom();
            captions = DonateCustomCaptions;
            hint = DonatePayHint;
        }

        if (DonateHint != null) DonateHint.Text = hint;

        for (int i = 0; i < captions.Length; i++)
        {
            var code = (codes != null && i < codes.Count) ? codes[i] : null;
            DonateCodesPanel.Children.Add(BuildDonateCell(code, captions[i]));
        }
    } }

    /// <summary>一格：200 宽的二维码框 + 图下面一行小字；读不到图就只显示「二维码不可用」占位。</summary>
    private FrameworkElement BuildDonateCell(System.Windows.Media.Imaging.BitmapImage code, string caption)
    { using (Watching.Common.Trace.Enter("SettingsWindow.BuildDonateCell")) {
        var cell = new System.Windows.Controls.StackPanel
        {
            // 右边留 12：两格之间、以及最后一格和卡片右边缘之间都有空隙
            Margin = new Thickness(0, 0, 12, 12),
        };

        var frame = new System.Windows.Controls.Border
        {
            Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x0E, 0x11, 0x16)),
            BorderBrush = TryFindResource("Line") as System.Windows.Media.Brush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Cursor = code != null ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow,
        };

        if (code != null)
        {
            var image = new System.Windows.Controls.Image
            {
                Source = code,
                Width = DonateImageWidth,
                Height = DonateImageHeight,                        // 等高：换 tab 卡片不跳，两张小字对得齐
                Stretch = System.Windows.Media.Stretch.Uniform,    // 只按比例缩放，不拉伸变形
            };
            System.Windows.Media.RenderOptions.SetBitmapScalingMode(
                image, System.Windows.Media.BitmapScalingMode.HighQuality);
            frame.Child = image;
            frame.ToolTip = "点一下放大显示（手机离屏幕近一些更好扫）";
            // 点整格（含边框）都能放大，命中区域比只点图大
            frame.MouseLeftButtonUp += (_, _) => ShowDonatePreview(code);
        }
        else
        {
            // 占位也占同样的位置（200×300），另一格不会被挤走
            var box = new System.Windows.Controls.Grid
            {
                Width = DonateImageWidth,
                Height = DonateImageHeight,
            };
            box.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "二维码不可用",
                TextAlignment = System.Windows.TextAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = TryFindResource("FgDim") as System.Windows.Media.Brush,
            });
            frame.Child = box;
        }

        var label = new System.Windows.Controls.TextBlock
        {
            Text = caption,
            // 和外框同宽（200 的图 + 左右各 6 内边距 + 1 边框），小字在图的下面居中
            Width = DonateImageWidth + 14,
            Margin = new Thickness(0, 6, 0, 0),
            TextAlignment = System.Windows.TextAlignment.Center,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = TryFindResource("FgDim") as System.Windows.Media.Brush,
        };

        cell.Children.Add(frame);
        cell.Children.Add(label);
        return cell;
    } }

    /// <summary>点某一张码放大显示：200 宽在部分屏幕上模块偏小，放大到 460 宽更好扫。</summary>
    private void ShowDonatePreview(System.Windows.Media.Imaging.BitmapImage code)
    { using (Watching.Common.Trace.Enter("SettingsWindow.ShowDonatePreview")) {
        if (code == null) return;

        try
        {
            var dialog = new Window
            {
                Title = "捐赠二维码（点图片或按 Esc 关闭）",
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                WindowStyle = WindowStyle.ToolWindow,
                Background = TryFindResource("Bg") as System.Windows.Media.Brush,
            };

            // 默认 460 宽（卡片里是 200，放大约 2.3 倍）；屏幕不够高时按比例缩，别顶出屏幕
            double ratio = code.PixelWidth / (double)code.PixelHeight;
            double width = 460;
            double height = width / ratio;
            double maxHeight = SystemParameters.WorkArea.Height * 0.8;
            if (height > maxHeight)
            {
                height = maxHeight;
                width = height * ratio;
            }

            var image = new System.Windows.Controls.Image
            {
                Source = code,
                Width = Math.Round(width),
                Stretch = System.Windows.Media.Stretch.Uniform,
                Margin = new Thickness(16),
                Cursor = System.Windows.Input.Cursors.Hand,
            };
            System.Windows.Media.RenderOptions.SetBitmapScalingMode(
                image, System.Windows.Media.BitmapScalingMode.HighQuality);
            image.MouseLeftButtonUp += (_, _) => dialog.Close();
            dialog.Content = image;
            dialog.PreviewKeyDown += (_, ke) =>
            {
                if (ke.Key == System.Windows.Input.Key.Escape) dialog.Close();
            };
            dialog.ShowDialog();
        }
        catch
        {
            // 放大窗口起不来不影响主界面
        }
    } }

    private void UpdateSubtitle()
    { using (Watching.Common.Trace.Enter("SettingsWindow.UpdateSubtitle")) {
        SubtitleText.Text = $"{Environment.MachineName} · 端口 {_config.Port} · 客户端可通过 IP 地址连接";
    } }

    private void RefreshClients()
    { using (Watching.Common.Trace.Enter("SettingsWindow.RefreshClients")) {
        try
        {
            ClientsText.Text = _host.DescribeClients();
        }
        catch { }
    } }

    /// <summary>每秒刷新一次界面上的实时信息；访问记录只在连接数变化时才重读文件。</summary>
    private void OnTick()
    {
        RefreshClients();
        RefreshTalkState();
        RefreshSystemAudioState();

        int count = _host.ClientCount;
        if (count != _accessLogClientCount)
        {
            _accessLogClientCount = count;
            RefreshAccessLog();
        }
    }

    // ---------------- 对讲（#19） ----------------

    /// <summary>「当前有几个客户端在对讲」+ 声音到底去了哪儿。</summary>
    private void RefreshTalkState()
    { using (Watching.Common.Trace.Enter("SettingsWindow.RefreshTalkState")) {
        if (TalkStateText == null) return;

        try
        {
            var talk = _host.Talk;
            if (!talk.Enabled)
            {
                TalkStateText.Text = "当前：不允许对讲（默认关闭）";
                return;
            }

            int n = talk.TalkerCount;
            string text = n <= 0 ? "当前没有客户端在对讲" : $"当前 {n} 个客户端在对讲";
            text += " · 输出：" + talk.CurrentOutput;
            if (talk.TotalDropped > 0)
                text += $" · 累计丢包 {talk.TotalDropped}（播不过来时丢最旧的，不会阻塞网络）";

            TalkStateText.Text = text;
        }
        catch { }
    } }

    /// <summary>开关一改就生效（不等「保存」）：关掉对讲时正在说话的客户端会被立刻断开。</summary>
    private void TalkSetting_Changed(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.TalkSetting_Changed")) {
        if (_loading) return;

        _config.AllowClientTalk = TalkEnableCheck.IsChecked == true;

        _config.Save();
        _host.ApplyTalkSettings();
        RefreshTalkState();
    } }

    // ---------------- 系统声音（WASAPI 回环） ----------------

    /// <summary>显示「系统声音：采集中（扬声器 xxx）/ 不可用（没有播放设备）」，每秒刷一次。</summary>
    private void RefreshSystemAudioState()
    { using (Watching.Common.Trace.Enter("SettingsWindow.RefreshSystemAudioState")) {
        if (SystemAudioStateText == null) return;

        try
        {
            SystemAudioStateText.Text = "系统声音：" + _host.SystemAudioStatus();
        }
        catch
        {
            // 状态文字刷新失败不影响设置窗口
        }
    } }

    // ---------------- 访问记录（#13） ----------------
    private int _accessLogClientCount = -1;

    /// <summary>读 %AppData%\Watching\access-log.json，把最近 200 条显示出来。</summary>
    private void RefreshAccessLog()
    { using (Watching.Common.Trace.Enter("SettingsWindow.RefreshAccessLog")) {
        if (AccessLogBox == null) return;

        try
        {
            var list = AccessLog.Recent(200);
            if (list.Count == 0)
            {
                AccessLogBox.Text = "（还没有记录：客户端连上服务端、再断开，这里就会出现一条）";
            }
            else
            {
                var sb = new System.Text.StringBuilder();
                foreach (var entry in list) sb.AppendLine(DescribeAccess(entry));
                AccessLogBox.Text = sb.ToString();
            }

            AccessLogStateText.Text = list.Count == 0
                ? "记录文件：" + AccessLog.LogPath
                : $"最近 {list.Count} 条 · 记录文件：{AccessLog.LogPath}";
        }
        catch (Exception ex)
        {
            Common.Log.Error("刷新访问记录失败", ex);
            AccessLogStateText.Text = "读取访问记录失败：" + ex.Message;
        }
    } }

    private void AccessLogRefresh_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("SettingsWindow.AccessLogRefresh_Click")) { RefreshAccessLog(); } }

    private void AccessLogClear_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.AccessLogClear_Click")) {
        var answer = MessageBox.Show(this,
            "清空全部访问记录？\n\n（只删除这台电脑上的历史记录，当前正在观看的客户端不受影响）",
            "Watching", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK) return;

        AccessLog.Clear();
        RefreshAccessLog();
        Log.Write("已清空访问记录");
    } }

    private void AccessLogFolder_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.AccessLogFolder_Click")) {
        try
        {
            string path = AccessLog.LogPath;
            string dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);

            if (System.IO.File.Exists(path))
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\"");
            else if (!string.IsNullOrEmpty(dir))
                System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
        }
        catch (Exception ex)
        {
            Log.Write("打开访问记录文件夹失败：" + ex.Message);
        }
    } }

    /// <summary>一条访问记录 → 一行给人看的文本。</summary>
    private static string DescribeAccess(AccessLog.Entry entry)
    { using (Watching.Common.Trace.Enter("SettingsWindow.DescribeAccess")) {
        if (entry == null) return "";

        string time = entry.time ?? "";
        DateTime parsed;
        if (DateTime.TryParse(time, out parsed)) time = parsed.ToString("MM-dd HH:mm");

        string kind = string.IsNullOrWhiteSpace(entry.kind) ? "unknown" : entry.kind;
        string who = string.IsNullOrWhiteSpace(entry.ip) ? "?" : entry.ip;
        if (!string.IsNullOrWhiteSpace(entry.name)) who += " (" + entry.name + ")";
        if (!string.IsNullOrWhiteSpace(entry.version)) who += " v" + entry.version;

        string line = string.Format("{0,-11} {1,-7} {2}  连了 {3}  下行 {4} 上行 {5}",
            time, kind, who, AccessDuration(entry.seconds),
            AccessSize(entry.bytesOut), AccessSize(entry.bytesIn));

        if (!string.IsNullOrWhiteSpace(entry.end) &&
            !string.Equals(entry.end, "closed", StringComparison.OrdinalIgnoreCase))
        {
            line += "  " + entry.end;
        }

        return line;
    } }

    private static string AccessDuration(double seconds)
    { using (Watching.Common.Trace.Enter("SettingsWindow.AccessDuration")) {
        int total = (int)Math.Round(seconds);
        if (total < 0) total = 0;

        if (total < 60) return total + "秒";
        if (total < 3600) return (total / 60) + "分" + (total % 60).ToString("00") + "秒";
        return (total / 3600) + "小时" + ((total % 3600) / 60) + "分";
    } }

    private static string AccessSize(long bytes)
    { using (Watching.Common.Trace.Enter("SettingsWindow.AccessSize")) {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return bytes + "B";
        if (bytes < 1024L * 1024) return (bytes / 1024.0).ToString("0.#") + "KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("0.#") + "MB";
        return (bytes / (1024.0 * 1024 * 1024)).ToString("0.##") + "GB";
    } }

    /// <summary>刷新网络体检结果（防火墙是否放行、有哪些可用网卡）。</summary>
    private void RefreshNetworkStatus()
    { using (Watching.Common.Trace.Enter("SettingsWindow.RefreshNetworkStatus")) {
        try
        {
            var diag = _host.RefreshDiagnostics();

            NetworkStatusText.Text = diag.Summary();
            NetworkStatusText.Foreground = diag.NeedsFix
                ? (System.Windows.Media.Brush)FindResource("Danger")
                : (System.Windows.Media.Brush)FindResource("Ok");

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"防火墙：TCP {(diag.TcpRuleExists ? "已放行" : "未放行")} / UDP {(diag.UdpRuleExists ? "已放行" : "未放行")}" +
                          $"    自动发现：{(_host.DiscoveryRunning ? "开启" : "关闭")}");
            foreach (var a in diag.Adapters)
                sb.AppendLine($"{a.Ip,-16} {(a.LooksUsable ? "可用" : a.LooksVirtual ? "虚拟机网卡" : "不推荐")}");

            NetworkDetailText.Text = sb.ToString();
            FixFirewallButton.IsEnabled = diag.NeedsFix;
            FixFirewallButton.Content = diag.NeedsFix ? "一键放行防火墙" : "防火墙已放行";
        }
        catch (Exception ex)
        {
            Common.Log.Error("刷新网络状态失败", ex);
        }
    } }

    private void NetCheck_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("SettingsWindow.NetCheck_Click")) { RefreshNetworkStatus(); } }

    private void FixFirewall_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.FixFirewall_Click")) {
        try
        {
            FixFirewallButton.IsEnabled = false;
            FixFirewallButton.Content = "正在提权…";

            bool ok = _host.FixFirewall(out string message);
            RefreshNetworkStatus();
            ListenText.Text = "局域网访问地址：" + string.Join("    ", _host.LocalUrls());

            MessageBox.Show(this,
                (ok ? "✅ 已放行，手机/其它电脑现在可以连了。\n\n" : "⚠ 没能完成放行\n\n") + message,
                "Watching 防火墙", MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "操作失败：" + ex.Message, "Watching",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            RefreshNetworkStatus();
        }
    } }

    private void UpdateLabels()
    { using (Watching.Common.Trace.Enter("SettingsWindow.UpdateLabels")) {
        FpsText.Text = $"{(int)FpsSlider.Value} fps";
        QualityText.Text = $"{(int)QualitySlider.Value}";
        WidthText.Text = $"{(int)WidthSlider.Value} px";
    } }

    private void UpdateRecLabels()
    { using (Watching.Common.Trace.Enter("SettingsWindow.UpdateRecLabels")) {
        if (RecQualityText != null) RecQualityText.Text = ((int)RecQualitySlider.Value) + "";
        if (RecFpsText != null) RecFpsText.Text = ((int)RecFpsSlider.Value) + " fps";
        if (RecSegmentText != null) RecSegmentText.Text = ((int)RecSegmentSlider.Value) + " 分钟";
        if (RecMaxGbText != null) RecMaxGbText.Text = RecMaxGbSlider.Value.ToString("0.#") + " GB";

        // #11 变化阈值：同时显示「相当于画面多少比例」，比裸数字好理解
        if (RecChangeText != null)
        {
            int changed = (int)RecChangeSlider.Value;
            RecChangeText.Text = changed + " · " + (changed * 100.0 / RecSampleBytes).ToString("0.00") + "%";
        }
    } }

    /// <summary>把系统的录音设备填进下拉框；第一项是「系统默认」。</summary>
    private void LoadMicDevices(int selected)
    { using (Watching.Common.Trace.Enter("SettingsWindow.LoadMicDevices")) {
        try
        {
            var names = Watching.Server.MicCapture.GetDeviceNames();
            var items = new System.Collections.Generic.List<string> { "（系统默认）" };
            items.AddRange(names);
            MicDeviceBox.ItemsSource = items;

            int index = selected + 1;     // -1（默认）→ 0
            MicDeviceBox.SelectedIndex = index >= 0 && index < items.Count ? index : 0;
        }
        catch
        {
            MicDeviceBox.ItemsSource = new[] { "（系统默认）" };
            MicDeviceBox.SelectedIndex = 0;
        }
    } }

    /// <summary>刷新「已信任设备」列表。</summary>
    private void UpdateExecTrustUi()
    { using (Watching.Common.Trace.Enter("SettingsWindow.UpdateExecTrustUi")) {
        if (ExecTrustText == null) return;

        var list = _config.ExecTrustedClients ?? new System.Collections.Generic.List<string>();
        ExecTrustList.ItemsSource = null;
        ExecTrustList.ItemsSource = list;

        if (!_config.AllowRemoteExec)
            ExecTrustText.Text = "远程命令未开启";
        else if (list.Count == 0)
            ExecTrustText.Text = "已信任设备：无（每台设备第一次执行时会弹窗确认一次）";
        else
            ExecTrustText.Text = "已信任设备（这些设备执行命令不会再弹窗）：";

        if (ExecUntrustButton != null)
            ExecUntrustButton.IsEnabled = list.Count > 0;
    } }

    private void UntrustSelected_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.UntrustSelected_Click")) {
        if (ExecTrustList.SelectedItem is not string ip || string.IsNullOrWhiteSpace(ip))
        {
            MessageBox.Show(this, "先在列表里选中一台设备。", "Watching", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _config.ExecTrustedClients?.Remove(ip);
        _config.Save();
        UpdateExecTrustUi();
    } }

    private void UntrustAll_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.UntrustAll_Click")) {
        var answer = MessageBox.Show(this, "撤销所有设备的信任？之后每台设备执行命令都要重新确认一次。\n\n（不会影响「允许远程执行命令」总开关）",
            "Watching", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK) return;

        _config.ExecTrustedClients?.Clear();
        _config.Save();
        UpdateExecTrustUi();
    } }

    // ---------------- 文件访问授权（#33，仿远程命令的「按设备信任」） ----------------

    private void FileAccess_Toggled(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("SettingsWindow.FileAccess_Toggled")) { UpdateFileTrustUi(); } }

    /// <summary>刷新「已授权文件访问的设备」列表。</summary>
    private void UpdateFileTrustUi()
    { using (Watching.Common.Trace.Enter("SettingsWindow.UpdateFileTrustUi")) {
        if (FileTrustText == null) return;

        var list = _config.FileTrustedClients ?? new System.Collections.Generic.List<string>();
        FileTrustList.ItemsSource = null;
        FileTrustList.ItemsSource = list;

        bool enabled = FileAccessCheck != null && FileAccessCheck.IsChecked == true;

        if (!enabled)
        {
            FileTrustText.Text = "文件访问未开启（关掉总开关会清空下面的授权列表）";
        }
        else if (list.Count == 0)
        {
            FileTrustText.Text = "已授权设备：无（每台设备第一次浏览文件时会弹窗确认一次）";
        }
        else
        {
            FileTrustText.Text = "已授权设备（这些设备浏览/下载文件不会再弹窗）：";
        }

        if (FileUntrustButton != null) FileUntrustButton.IsEnabled = list.Count > 0;
        if (FileRiskText != null) FileRiskText.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
    } }

    private void FileUntrustSelected_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.FileUntrustSelected_Click")) {
        if (FileTrustList.SelectedItem is not string ip || string.IsNullOrWhiteSpace(ip))
        {
            MessageBox.Show(this, "先在列表里选中一台设备。", "Watching", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _host.RevokeFileTrust(ip);
        UpdateFileTrustUi();
    } }

    private void FileUntrustAll_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.FileUntrustAll_Click")) {
        var answer = MessageBox.Show(this,
            "撤销所有设备的文件访问授权？之后每台设备浏览文件都要重新确认一次。\n\n（不会影响「允许客户端浏览本机文件」总开关）",
            "Watching", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK) return;

        _host.RevokeAllFileTrust();
        UpdateFileTrustUi();
    } }

    // ---------------- 录屏文件夹管理（#1） ----------------

    private System.Collections.Generic.List<AppConfig.RecordFolderSpec> _folders =
        new System.Collections.Generic.List<AppConfig.RecordFolderSpec>();


    private void UpdateFolderUi()
    { using (Watching.Common.Trace.Enter("SettingsWindow.UpdateFolderUi")) {
    } }

    private void RenderFolders()
    { using (Watching.Common.Trace.Enter("SettingsWindow.RenderFolders")) {
        var lines = new System.Collections.Generic.List<string>();
        for (int i = 0; i < _folders.Count; i++)
        {
            var spec = _folders[i];
            lines.Add((i == 0 ? "[主] " : "[备] ") + spec.Path + "   " + spec.MaxGB.ToString("0.##") + " GB");
        }

        FolderList.ItemsSource = null;
        FolderList.ItemsSource = lines;
        if (_folders.Count > 0 && FolderList.SelectedIndex < 0) FolderList.SelectedIndex = 0;
    } }

    private AppConfig.RecordFolderSpec SelectedFolder()
    { using (Watching.Common.Trace.Enter("SettingsWindow.SelectedFolder")) {
        int i = FolderList.SelectedIndex;
        if (i < 0 || i >= _folders.Count) return null;
        return _folders[i];
    } }

    private void FolderAdd_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.FolderAdd_Click")) {
        var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择录屏文件夹",
            ShowNewFolderButton = true
        };

        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        if (string.IsNullOrWhiteSpace(dialog.SelectedPath)) return;

        double size = 2;   // 新加的文件夹默认 2GB，之后双击该行用滑块调

        _folders.Add(new AppConfig.RecordFolderSpec { Path = dialog.SelectedPath, MaxGB = size });
        RenderFolders();
        FolderList.SelectedIndex = _folders.Count - 1;
    } }

    private void FolderRemove_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.FolderRemove_Click")) {
        var spec = SelectedFolder();
        if (spec == null) return;

        int i = _folders.IndexOf(spec);
        _folders.Remove(spec);
        RenderFolders();
        if (_folders.Count > 0) FolderList.SelectedIndex = Math.Min(i, _folders.Count - 1);
    } }

    private void FolderUp_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.FolderUp_Click")) {
        var spec = SelectedFolder();
        if (spec == null) return;

        int i = _folders.IndexOf(spec);
        if (i <= 0) return;
        _folders.RemoveAt(i);
        _folders.Insert(i - 1, spec);
        RenderFolders();
        FolderList.SelectedIndex = i - 1;
    } }

    private void FolderDown_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.FolderDown_Click")) {
        var spec = SelectedFolder();
        if (spec == null) return;

        int i = _folders.IndexOf(spec);
        if (i < 0 || i >= _folders.Count - 1) return;
        _folders.RemoveAt(i);
        _folders.Insert(i + 1, spec);
        RenderFolders();
        FolderList.SelectedIndex = i + 1;
    } }

    // ---------------- #9 双击文件夹行 → 拖动滑块调容量 ----------------

    /// <summary>滑块面板正在编辑的文件夹下标（-1 = 面板没打开）。</summary>
    private int _folderSizeIndex = -1;

    private void FolderList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.FolderList_MouseDoubleClick")) {
        int i = FolderList.SelectedIndex;
        if (i < 0 || i >= _folders.Count) return;
        _folderSizeIndex = i;
        var spec = _folders[i];

        // 滑块上限 = 该磁盘**可用空间** + 这个文件夹**已被录屏占用**的空间
        // （用户要求：滑块代表"还能给录屏用多少"，所以已占用的要算进去，否则调不到比现状更小的合理值）
        long usedBytes = 0, freeBytes = 0;
        string driveNote = "";
        try
        {
            string root = System.IO.Path.GetPathRoot(spec.Path);
            if (!string.IsNullOrEmpty(root))
            {
                var di = new System.IO.DriveInfo(root);
                if (di.IsReady) { freeBytes = di.AvailableFreeSpace; driveNote = di.Name.TrimEnd('\\'); }
            }
        }
        catch { }
        try { usedBytes = Watching.Server.StorageInfo.MeasureFolder(spec.Path); } catch { }

        double maxGB = Math.Floor((freeBytes + usedBytes) / 1024.0 / 1024.0 / 1024.0);
        if (maxGB < 0.1) maxGB = 0.1;
        if (maxGB > 2000) maxGB = 2000;

        FolderSizeSlider.Minimum = 0.1;   // 最小 100MB（用户指定）
        FolderSizeSlider.Maximum = maxGB;

        double cur = spec.MaxGB <= 0 ? 2 : spec.MaxGB;
        if (cur < FolderSizeSlider.Minimum) cur = FolderSizeSlider.Minimum;
        if (cur > FolderSizeSlider.Maximum) cur = FolderSizeSlider.Maximum;

        FolderSizeTitle.Text = spec.Path;
        FolderSizeSlider.Value = cur;
        FolderSizeValue.Text = cur.ToString("0.0") + " GB";

        // 面板下面的说明：把"可用 + 已占 = 上限"算给用户看
        if (FolderSizeHint != null)
        {
            FolderSizeHint.Text = "滑块上限 " + maxGB.ToString("0") + " GB = 磁盘可用 " + GB(freeBytes) +
                                  " + 本文件夹已占用 " + GB(usedBytes) + (driveNote == "" ? "" : "（磁盘 " + driveNote + "）");
        }

        FolderSizePanel.Visibility = Visibility.Visible;
    } }

    private static string GB(long bytes)
    {
        double g = bytes / 1024.0 / 1024.0 / 1024.0;
        if (g >= 10) return g.ToString("0") + " GB";
        return g.ToString("0.0") + " GB";
    }

    private void FolderSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.FolderSizeSlider_ValueChanged")) {
        if (FolderSizeValue != null) FolderSizeValue.Text = e.NewValue.ToString("0.0") + " GB";
    } }

    private void FolderSizeApply_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.FolderSizeApply_Click")) {
        if (_folderSizeIndex < 0 || _folderSizeIndex >= _folders.Count) { FolderSizePanel.Visibility = Visibility.Collapsed; return; }
        double gb = Math.Round(FolderSizeSlider.Value, 2);
        _folders[_folderSizeIndex].MaxGB = gb;
        Log.Write("[设置] 文件夹容量改为 " + gb + " GB：" + _folders[_folderSizeIndex].Path);
        FolderSizePanel.Visibility = Visibility.Collapsed;
        _folderSizeIndex = -1;
        RenderFolders();

        // 调小到比已占用还小时要**立刻**删最旧的段（用户要求），
        // 所以这里不能只改内存里的数字：写入配置 + 让录制器按新上限裁一遍。
        try
        {
            _config.RecordFolders = _folders;
            _config.Save();
            _host.ApplyRecordingSettings();      // 内部会 EnforceRetention：逐文件夹删最旧直到不超上限
            Log.Write("[设置] 已按新容量上限裁剪旧录屏（删最旧）");
        }
        catch (Exception ex) { Log.Error("[设置] 应用容量上限失败", ex); }
    } }

    private void FolderSizeCancel_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.FolderSizeCancel_Click")) {
        FolderSizePanel.Visibility = Visibility.Collapsed;
        _folderSizeIndex = -1;
    } }

    private void RecMp4Crf_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.RecMp4Crf_Changed")) {
        if (RecMp4CrfText != null) RecMp4CrfText.Text = ((int)Math.Round(e.NewValue)).ToString();
    } }


    private void RecSegment_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.RecSegment_Changed")) {
        if (_loading) return;
        UpdateRecLabels();
    } }

    private void RecMaxGb_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.RecMaxGb_Changed")) {
        if (_loading) return;
        UpdateRecLabels();
    } }

    private void RecQuality_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.RecQuality_Changed")) {
        if (_loading) return;
        UpdateRecLabels();
    } }

    private void RecFps_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.RecFps_Changed")) {
        if (_loading) return;
        UpdateRecLabels();
    } }

    /// <summary>#11 变化阈值滑块：只更新数值显示，保存时才写进配置。</summary>
    private void RecChange_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.RecChange_Changed")) {
        if (_loading) return;
        UpdateRecLabels();
    } }

    private void UpdatePasswordState()
    { using (Watching.Common.Trace.Enter("SettingsWindow.UpdatePasswordState")) {
        if (PasswordGate.HasPassword)
        {
            PwdStateText.Text = "已设置密码（进入设置需要输入）";
            PwdButton.Content = "修改密码";
            PwdClearButton.Visibility = Visibility.Visible;
        }
        else
        {
            PwdStateText.Text = "尚未设置密码 —— 现在任何人都能打开这个设置窗口";
            PwdButton.Content = "设置密码";
            PwdClearButton.Visibility = Visibility.Collapsed;
        }
    } }

    /// <summary>取消密码保护（先验证当前密码）。</summary>
    private void ClearPassword_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.ClearPassword_Click")) {
        if (!PasswordGate.HasPassword)
        {
            MessageBox.Show(this, "当前没有设置密码。", "Watching", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new PasswordDialog(PasswordDialogMode.Verify, "取消密码保护需要验证当前密码") { Owner = this };
        if (dlg.ShowDialog() != true)
        {
            MessageBox.Show(this, "未通过验证，密码保护保持不变。", "Watching", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        PasswordGate.SetPassword(null);
        UpdatePasswordState();
        MessageBox.Show(this, "已取消密码保护。下次打开设置窗口不再需要密码。", "Watching",
            MessageBoxButton.OK, MessageBoxImage.Information);
    } }

    private void Fps_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.Fps_Changed")) {
        if (_loading) return;
        UpdateLabels();
        _host.ApplySettings(fps: (int)FpsSlider.Value, save: false);
    } }

    private void Quality_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.Quality_Changed")) {
        if (_loading) return;
        UpdateLabels();
        _host.ApplySettings(quality: (int)QualitySlider.Value, save: false);
    } }

    private void Width_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.Width_Changed")) {
        if (_loading) return;
        UpdateLabels();
        _host.ApplySettings(maxWidth: (int)WidthSlider.Value, save: false);
    } }

    private void Access_Toggled(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.Access_Toggled")) {
        if (_loading) return;

        if (AccessCheck.IsChecked == true && string.IsNullOrWhiteSpace(AccessBox.Text))
        {
            AccessBox.Text = RandomPassword();
        }

        _config.AccessPasswordEnabled = AccessCheck.IsChecked == true;
        _config.AccessPassword = AccessBox.Text?.Trim() ?? "";
        _config.Save();
    } }

    private void RandomPwd_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.RandomPwd_Click")) {
        AccessBox.Text = RandomPassword();
        _config.AccessPassword = AccessBox.Text;
        if (AccessCheck.IsChecked != true) AccessCheck.IsChecked = true;
        _config.Save();
        MessageBox.Show(this, "已生成新的访问密码：\n\n" + AccessBox.Text + "\n\n请在客户端输入这个密码。",
            "Watching", MessageBoxButton.OK, MessageBoxImage.Information);
    } }

    private static string RandomPassword()
    { using (Watching.Common.Trace.Enter("SettingsWindow.RandomPassword")) {
        const string chars = "abcdefghijkmnpqrstuvwxyz23456789";
        var rnd = new Random();
        return new string(Enumerable.Range(0, 6).Select(_ => chars[rnd.Next(chars.Length)]).ToArray());
    } }

    private void SetPassword_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.SetPassword_Click")) {
        var mode = PasswordGate.HasPassword ? PasswordDialogMode.Change : PasswordDialogMode.Create;
        var dlg = new PasswordDialog(mode, mode == PasswordDialogMode.Change ? "修改密码" : "设置密码") { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            PasswordGate.SetPassword(dlg.Password);
            UpdatePasswordState();
            MessageBox.Show(this, "密码已保存。", "Watching", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    } }

    private void Log_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.Log_Click")) {
        var win = new LogWindow { Owner = this };
        win.Show();
    } }

    /// <summary>#12：把与录屏/传输相关的关键配置拼成多行文本，用于保存前后 diff。</summary>
    private string DumpSettings()
    { using (Watching.Common.Trace.Enter("SettingsWindow.DumpSettings")) {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("远程控制=" + _config.RemoteControlEnabled);
        sb.AppendLine("访问密码=" + _config.AccessControlActive);
        sb.AppendLine("帧率=" + _config.Fps);
        sb.AppendLine("画质=" + _config.Quality);
        sb.AppendLine("最大宽度=" + _config.MaxWidth);
        sb.AppendLine("增量传输=" + _config.DeltaEnabled);
        sb.AppendLine("画光标=" + _config.DrawCursor);
        sb.AppendLine("自动发现=" + _config.DiscoveryEnabled);
        sb.AppendLine("自动录屏=" + _config.AutoRecord);
        sb.AppendLine("录制帧率=" + _config.RecordIdleFps);
        sb.AppendLine("录制画质=" + _config.RecordQuality);
        sb.AppendLine("录制宽度上限=" + _config.RecordMaxWidth);
        sb.AppendLine("自适应画质=" + _config.RecordAdaptiveQuality);
        sb.AppendLine("静止降帧=" + _config.RecordIdleDownshift);
        sb.AppendLine("动态判定=" + _config.RecordMotionDetect);
        sb.AppendLine("变化阈值=" + _config.RecordChangeThreshold);
        sb.AppendLine("分段分钟=" + _config.RecordSegmentMinutes);
        sb.AppendLine("容量上限GB=" + _config.RecordMaxGB);
        sb.AppendLine("保留天数=" + _config.RecordKeepDays);
        sb.AppendLine("同时录MP4=" + _config.RecordMp4);
        sb.AppendLine("MP4 CRF=" + _config.RecordMp4Crf);
        sb.AppendLine("录麦克风=" + _config.RecordMicAudio);
        sb.AppendLine("采集系统声音=" + _config.CaptureSystemAudio);
        sb.AppendLine("文件夹=" + string.Join("|", (_config.RecordFolders ?? new System.Collections.Generic.List<AppConfig.RecordFolderSpec>())
            .ConvertAll(f => (f == null ? "" : f.Path + ":" + f.MaxGB))));
        sb.AppendLine("允许对讲=" + _config.AllowClientTalk);
        sb.AppendLine("允许文件访问=" + _config.AllowFileAccess);
        sb.AppendLine("允许任务管理器=" + _config.AllowTaskManager);
        sb.AppendLine("允许窗口管理器=" + _config.AllowWindowManager);
        sb.AppendLine("允许远程执行=" + _config.AllowRemoteExec);
        return sb.ToString();
    } }
    private void Save_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SettingsWindow.Save_Click")) {
        // #12 日志：保存前把关键配置拍个快照，保存后逐项比对写日志（改前 → 改后）
        string before = DumpSettings();
        // 远程控制：开启前必须有密码，并且要验证
        if (RemoteCheck.IsChecked == true && _remoteBackup == false)
        {
            if (!PasswordGate.HasPassword)
            {
                MessageBox.Show(this, "开启远程控制前，请先设置一个密码（上面的“安全”一栏）。",
                    "Watching", MessageBoxButton.OK, MessageBoxImage.Warning);
                RemoteCheck.IsChecked = false;
                return;
            }

            var dlg = new PasswordDialog(PasswordDialogMode.Verify, "开启远程控制需要验证密码") { Owner = this };
            if (dlg.ShowDialog() != true)
            {
                RemoteCheck.IsChecked = false;
                MessageBox.Show(this, "未通过密码验证，远程控制保持关闭。",
                    "Watching", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }

        _config.AccessPasswordEnabled = AccessCheck.IsChecked == true;
        _config.AccessPassword = AccessBox.Text?.Trim() ?? "";
        _config.RemoteControlEnabled = RemoteCheck.IsChecked == true;
        _config.AllowRemoteExec = RemoteExecCheck.IsChecked == true;
        if (!_config.AllowRemoteExec) _config.ExecTrustedClients?.Clear();

        // #33 文件访问：当前版本恒为只读；关掉总开关就清空已授权设备
        _config.AllowFileAccess = FileAccessCheck.IsChecked == true;
        _config.FileReadOnly = true;
        if (!_config.AllowFileAccess) _config.FileTrustedClients?.Clear();

        _config.RecordFolders = _folders;

        _config.RecordMp4 = RecMp4Check.IsChecked == true;

        _config.RecordMp4Crf = (int)Math.Round(RecMp4CrfSlider.Value);
   // 关掉总开关就别留着信任
        _config.Fps = (int)FpsSlider.Value;
        _config.Quality = (int)QualitySlider.Value;
        _config.MaxWidth = (int)WidthSlider.Value;
        _config.AutoStart = AutoStartCheck.IsChecked == true;

        bool discoveryWas = _config.DiscoveryEnabled;
        _config.DiscoveryEnabled = DiscoveryCheck.IsChecked == true;
        _config.SkipUnchangedFrames = SkipUnchangedCheck.IsChecked == true;
        _config.AdaptiveQuality = AdaptiveCheck.IsChecked == true;
        _config.DeltaEnabled = DeltaCheck.IsChecked == true;
        _config.DrawCursor = DrawCursorCheck.IsChecked == true;
        _config.AutoRecord = AutoRecordCheck.IsChecked == true;
        _config.RecordQuality = (int)RecQualitySlider.Value;
        _config.RecordIdleFps = (int)RecFpsSlider.Value;
        _config.RecordSegmentMinutes = (int)RecSegmentSlider.Value;
                // 容量按文件夹单独设置（双击行调滑块）；全局值只作为「没配文件夹」时的兜底
                if (_folders != null && _folders.Count > 0)
                    _config.RecordMaxGB = (int)Math.Max(1, Math.Round(_folders[0].MaxGB));
        if (_config.RecordMaxGB < 1) _config.RecordMaxGB = 1;
        _config.RecordMicAudio = RecMicCheck.IsChecked == true;
        _config.RecordMicDevice = MicDeviceBox.SelectedIndex > 0 ? MicDeviceBox.SelectedIndex - 1 : -1;

        // 系统声音（WASAPI 回环）：默认 true，这里保存用户的选择；ApplyAudioSettings() 立刻生效
        _config.CaptureSystemAudio = CaptureSystemAudioCheck.IsChecked == true;

        // #11 录屏体积参数（保存后由 ApplyRecordingSettings 立刻同步给录屏器，不用重启）
        int recSizeIndex = RecSizeBox.SelectedIndex;
        _config.RecordMaxWidth = recSizeIndex >= 0 && recSizeIndex < _recSizeValues.Count
            ? _recSizeValues[recSizeIndex]
            : 0;
        _config.RecordChangeThreshold = (int)RecChangeSlider.Value;
        _config.RecordAdaptiveQuality = RecAdaptiveCheck.IsChecked == true;
        _config.RecordIdleDownshift = RecDownshiftCheck.IsChecked == true;
            _config.RecordMotionDetect = RecMotionCheck.IsChecked == true;

        // 对讲（#19）：开关已经即时生效了，保存时再同步一次
        _config.AllowClientTalk = TalkEnableCheck.IsChecked == true;

        if (AutoStartCheck.IsChecked == true)
        {
            if (!AutoStartHelper.Apply(true))
            {
                MessageBox.Show(this, "写入开机启动项失败（可能被安全软件拦截），其它设置已保存。",
                    "Watching", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        else
        {
            AutoStartHelper.Apply(false);
        }

        _remoteBackup = _config.RemoteControlEnabled;
        _accessBackup = _config.AccessPassword;

        _host.ApplySettings(_config.Quality, _config.Fps, _config.MaxWidth <= 0 ? 0 : _config.MaxWidth,
            _config.RemoteControlEnabled, _config.DrawCursor, _config.DeltaEnabled);
        _config.Save();

        // 分段/容量/麦克风这几项可以立刻生效，不用重启服务端
        _host.ApplyRecordingSettings();
        _host.ApplyAudioSettings();
        _host.ApplyTalkSettings();
        _host.ApplyFileAccessSettings();
        RefreshTalkState();
        RefreshSystemAudioState();

        Log.Write($"设置已保存：远程控制={_config.RemoteControlEnabled}，访问密码={_config.AccessControlActive}，" +
                  $"帧率={_config.Fps}，画质={_config.Quality}，宽度={_config.MaxWidth}，" +
                  $"自动发现={_config.DiscoveryEnabled}，跳重复帧={_config.SkipUnchangedFrames}，自适应={_config.AdaptiveQuality}，" +
                  $"对讲={_config.AllowClientTalk}（播放到本机扬声器），" +
                  $"文件访问={_config.AllowFileAccess}（已授权 {_config.FileTrustedClients?.Count ?? 0} 台，只读）");

        // #12：逐项 diff 写日志（改前 → 改后），只在 debug 模式下展开细节
        try
        {
            string after = DumpSettings();
            if (!string.Equals(before, after, StringComparison.Ordinal))
            {
                var a = before.Split('\n');
                var b = after.Split('\n');
                int n = Math.Min(a.Length, b.Length);
                for (int i = 0; i < n; i++)
                {
                    if (!string.Equals(a[i].Trim(), b[i].Trim(), StringComparison.Ordinal))
                        DebugMode.Write("设置", a[i].Trim() + "  ->  " + b[i].Trim());
                }
            }
            else
            {
                DebugMode.Write("设置", "保存了一个没有任何变化的设置");
            }
        }
        catch (Exception ex) { DebugMode.Write("设置", "diff 失败：" + ex.Message); }
        // #11 录屏体积参数：录得太大/太糊时先看这一行
        Log.Write($"录屏体积：录制分辨率={(_config.RecordMaxWidth == 0 ? "跟随发送宽度" : _config.RecordMaxWidth < 0 ? "原始" : _config.RecordMaxWidth + " 宽")}，" +
                  $"画质={_config.RecordQuality}（小改动 {_config.RecordQualityLow}），变化阈值={_config.RecordChangeThreshold}，" +
                  $"自适应画质={_config.RecordAdaptiveQuality}，静止降帧={_config.RecordIdleDownshift}，录制帧率={_config.RecordIdleFps}fps");
        Log.Write("系统声音（这台电脑正在播放的声音）：" + _host.SystemAudioStatus());

        if (discoveryWas != _config.DiscoveryEnabled)
        {
            MessageBox.Show(this,
                _config.DiscoveryEnabled
                    ? "自动发现设置已保存，重启服务端后生效。"
                    : "已关闭自动发现，重启服务端后生效（客户端需要手动输入 IP）。",
                "Watching", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        Close();
    } }
}

// TracePatch:done
