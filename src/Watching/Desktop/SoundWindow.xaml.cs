using System;
using System.Threading.Tasks;
using System.Windows;
using Watching.Common;
using Watching.Server;
using MessageBox = System.Windows.MessageBox;

namespace Watching.Desktop;

/// <summary>
/// 声音窗口：选服务端的录音设备 + 本机的播放设备，然后开始/停止监听；
/// 另外还有「🎤 对讲」（#19）——把本机麦克风的声音送到服务端。
///
/// 非模态，窗口关掉就停止监听 **和** 对讲（不会偷偷占着麦克风）。
/// </summary>
public partial class SoundWindow : Window
{
    private readonly AudioStreamClient _audio = new();
    private readonly TalkClient _talk = new();
    private bool _talkBusy;
    private string _host;
    private int _port;
    private string _password;

    public SoundWindow()
    {
        InitializeComponent();

        _audio.StatusChanged += message => Dispatcher.Invoke(() =>
        {
            StatusText.Text = message;
            if (!_audio.IsRunning) ToggleButton.Content = "开始监听";
        });

        _audio.BytesReceived += bytes => Dispatcher.Invoke(() =>
        {
            var seconds = bytes / (double)AudioCodec.SampleRate;
            StatusText.Text = $"正在监听 · 已收 {seconds:0.0} 秒";
        });

        // 对讲：状态 + 上传统计（丢包数直接显示出来）
        _talk.StatusChanged += message => Dispatcher.Invoke(() =>
        {
            TalkStatusText.Text = message;
            if (!_talk.IsRunning) TalkButton.Content = "🎤 开始对讲";
        });

        _talk.StatsChanged += stats => Dispatcher.Invoke(() =>
        {
            TalkStatusText.Text = $"正在对讲 · 已上传 {stats.Seconds:0.0} 秒" +
                                  (stats.Dropped > 0 ? $" · 本机丢 {stats.Dropped} 包" : "");
        });

        OutputDeviceBox.ItemsSource = AudioPlayer.GetDeviceNames();
        if (OutputDeviceBox.Items.Count > 0) OutputDeviceBox.SelectedIndex = 0;

        // 本机麦克风（客户端自己采集）：和服务端用的是同一个 MicCapture
        try
        {
            MicDeviceBox.ItemsSource = MicCapture.GetDeviceNames();
            if (MicDeviceBox.Items.Count > 0) MicDeviceBox.SelectedIndex = 0;
        }
        catch { }

        Closed += (_, _) =>
        {
            try { _audio.Stop(); } catch { }
            try { _talk.Stop(); } catch { }      // 关窗就停采集，绝不后台偷录
        };
    }

    /// <summary>由主窗口在连上之后调用：告诉这个窗口服务端地址。</summary>
    public void Open(string host, int port, string password)
    { using (Watching.Common.Trace.Enter("SoundWindow.Open")) {
        bool changed = host != _host || port != _port || (password ?? "") != (_password ?? "");
        _host = host;
        _port = port;
        _password = password ?? "";

        TargetText.Text = $"服务端：{host}:{port}";
        if (changed && !_audio.IsRunning) _ = RefreshDevicesAsync();

        // 换服务端时，正在对讲的那条流要断掉（不然声音还发到旧的那台）
        if (changed && _talk.IsRunning)
        {
            _talk.Stop();
            TalkButton.Content = "🎤 开始对讲";
            TalkStatusText.Text = "服务端已切换，对讲已停止";
        }
    } }

    private async void Refresh_Click(object sender, RoutedEventArgs e) { using (Watching.Common.Trace.Enter("SoundWindow.Refresh_Click")) { await RefreshDevicesAsync(); } }

    private async Task RefreshDevicesAsync()
    { using (Watching.Common.Trace.Enter("SoundWindow.RefreshDevicesAsync")) {
        if (string.IsNullOrEmpty(_host)) return;

        RefreshButton.IsEnabled = false;
        StatusText.Text = "正在读取服务端的录音设备…";
        try
        {
            var result = await AudioStreamClient.GetServerDevicesAsync(_host, _port, _password);
            ServerDeviceBox.ItemsSource = result.devices;

            if (result.devices.Count > 0)
            {
                ServerDeviceBox.SelectedIndex =
                    result.current >= 0 && result.current < result.devices.Count ? result.current : 0;
            }

            StatusText.Text = result.devices.Count == 0
                ? "服务端没有可用的录音设备"
                : $"共 {result.devices.Count} 个录音设备" + (result.recordMicAudio ? " · 服务端正在录屏录声音" : "");
        }
        catch (Exception ex)
        {
            StatusText.Text = "读取失败：" + ex.Message;
        }
        finally
        {
            RefreshButton.IsEnabled = true;
        }
    } }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SoundWindow.Toggle_Click")) {
        if (_audio.IsRunning)
        {
            _audio.Stop();
            ToggleButton.Content = "开始监听";
            return;
        }

        if (string.IsNullOrEmpty(_host))
        {
            StatusText.Text = "请先连接到服务端";
            return;
        }
        if (ServerDeviceBox.SelectedIndex < 0)
        {
            StatusText.Text = "请先选一个服务端的麦克风（点「刷新」）";
            return;
        }

        _audio.Start(_host, _port, _password, ServerDeviceBox.SelectedIndex, OutputDeviceBox.SelectedIndex);
        ToggleButton.Content = "停止监听";
    } }

    // ---------------- 对讲（#19：本机麦克风 → 服务端） ----------------

    private async void Talk_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("SoundWindow.Talk_Click")) {
        if (_talk.IsRunning)
        {
            _talk.Stop();
            TalkButton.Content = "🎤 开始对讲";
            return;
        }

        if (string.IsNullOrEmpty(_host))
        {
            TalkStatusText.Text = "请先连接到服务端";
            return;
        }
        if (_talkBusy) return;

        int device = MicDeviceBox.SelectedIndex;
        if (device < 0)
        {
            TalkStatusText.Text = "这台电脑没有可用的麦克风（服务端那边听不到你说话）";
            return;
        }

        _talkBusy = true;
        TalkButton.IsEnabled = false;
        TalkStatusText.Text = "正在检查服务端…";
        try
        {
            // 先问服务端开没开：没开就别白开麦克风（隐私优先）
            var info = await TalkClient.GetServerInfoAsync(_host, _port, _password);
            if (!info.enabled)
            {
                TalkStatusText.Text = "服务端没有允许对讲";
                MessageBox.Show(this,
                    "服务端现在不允许客户端对讲。\n\n" +
                    "请在服务端那台电脑上打开「设置 → 对讲」，勾上「允许客户端对讲」并保存，然后再试一次。",
                    "Watching", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!_talk.Start(_host, _port, _password, device, Environment.MachineName))
            {
                TalkStatusText.Text = "对讲没能启动（麦克风打不开？）";
                return;
            }

            TalkButton.Content = "⏹ 停止对讲";
            string where = string.IsNullOrEmpty(info.output)
                ? "服务端：扬声器"
                : "服务端输出：" + info.output;
            TalkStatusText.Text = "正在对讲 · " + where;
        }
        catch (Exception ex)
        {
            TalkStatusText.Text = "对讲失败：" + ex.Message;
        }
        finally
        {
            _talkBusy = false;
            TalkButton.IsEnabled = true;
        }
    } }
}

// TracePatch:done
