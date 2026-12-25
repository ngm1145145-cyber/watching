using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using Watching.Common;

namespace Watching.Desktop;

/// <summary>
/// 远程命令窗口：输入一条 cmd 命令发给服务端执行，结果显示在下面。
/// 服务端**按设备**信任：这台客户端第一次发命令时会弹窗确认一次，允许之后就一直免确认。
/// 左边的历史记录存在 config.json 里（最多 30 条），双击可以直接重跑。
/// </summary>
public partial class RemoteExecWindow : Window
{
    private const int MaxHistory = 30;

    private readonly FrameClient _client;
    private string _currentId;

    public RemoteExecWindow(FrameClient client, string host, int port)
    {
        InitializeComponent();

        _client = client;
        TargetText.Text = $"目标：{host}:{port}（服务端按设备信任：这台机器第一次会确认一次）";

        if (_client != null) _client.MessageReceived += OnMessage;
        Closed += (_, _) =>
        {
            if (_client != null) _client.MessageReceived -= OnMessage;
        };

        LoadHistory();
        Loaded += (_, _) => CommandBox.Focus();
    }

    // ---------------- 历史 ----------------

    private static List<string> History => App.Config?.ExecHistory;

    private void LoadHistory()
    { using (Watching.Common.Trace.Enter("RemoteExecWindow.LoadHistory")) {
        HistoryList.ItemsSource = null;
        HistoryList.ItemsSource = History;
    } }

    private void Remember(string command)
    { using (Watching.Common.Trace.Enter("RemoteExecWindow.Remember")) {
        var cfg = App.Config;
        if (cfg == null) return;

        if (cfg.ExecHistory == null) cfg.ExecHistory = new List<string>();

        cfg.ExecHistory.RemoveAll(x => string.Equals((x ?? "").Trim(), command, StringComparison.Ordinal));
        cfg.ExecHistory.Insert(0, command);
        while (cfg.ExecHistory.Count > MaxHistory)
            cfg.ExecHistory.RemoveAt(cfg.ExecHistory.Count - 1);

        cfg.Save();
        LoadHistory();
    } }

    private void History_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    { using (Watching.Common.Trace.Enter("RemoteExecWindow.History_DoubleClick")) {
        if (HistoryList.SelectedItem is not string command) return;
        CommandBox.Text = command;
        CommandBox.Focus();
        CommandBox.CaretIndex = CommandBox.Text.Length;
    } }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("RemoteExecWindow.ClearHistory_Click")) {
        var cfg = App.Config;
        if (cfg?.ExecHistory != null)
        {
            cfg.ExecHistory.Clear();
            cfg.Save();
        }
        LoadHistory();
        StatusText.Text = "历史已清空";
    } }

    // ---------------- 执行 ----------------

    private int SelectedTimeoutSeconds()
    { using (Watching.Common.Trace.Enter("RemoteExecWindow.SelectedTimeoutSeconds")) {
        if (TimeoutBox.SelectedItem is ComboBoxItem item && item.Tag is string tag && int.TryParse(tag, out var seconds))
            return seconds;
        return 60;
    } }

    private void OnMessage(object sender, ServerMessage msg)
    { using (Watching.Common.Trace.Enter("RemoteExecWindow.OnMessage")) {
        if (msg == null || msg.Type != "exec") return;
        if (string.IsNullOrEmpty(_currentId) || msg.ExecId != _currentId) return;

        Dispatcher.Invoke(() =>
        {
            switch ((msg.ExecState ?? "").ToLowerInvariant())
            {
                case "pending":
                    StatusText.Text = "等待服务端授权确认…（这台设备第一次会弹窗）";
                    break;

                case "running":
                    StatusText.Text = "服务端执行中…（超时 " + SelectedTimeoutSeconds() + " 秒）";
                    break;

                case "denied":
                    StatusText.Text = "被拒绝：" + (msg.Message ?? "服务端没有允许这条命令");
                    RunButton.IsEnabled = true;
                    break;

                case "done":
                    StatusText.Text = "完成 · 退出码 " + msg.ExitCode +
                                      (string.IsNullOrEmpty(msg.Message) ? "" : " · " + msg.Message);

                    var text = "";
                    if (!string.IsNullOrEmpty(msg.Output)) text += msg.Output;
                    if (!string.IsNullOrEmpty(msg.OutputError))
                        text += (text.Length > 0 ? "\r\n" : "") + "[错误输出]\r\n" + msg.OutputError;

                    OutputBox.Text = text.Length == 0 ? "（这条命令没有输出）" : text;
                    RunButton.IsEnabled = true;
                    break;
            }
        });
    } }

    private void Run_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("RemoteExecWindow.Run_Click")) {
        if (_client == null)
        {
            StatusText.Text = "还没连上服务端";
            return;
        }

        var command = (CommandBox.Text ?? "").Trim();
        if (command.Length == 0)
        {
            StatusText.Text = "先输入要执行的命令";
            CommandBox.Focus();
            return;
        }

        int seconds = SelectedTimeoutSeconds();

        _currentId = Guid.NewGuid().ToString("N").Substring(0, 8);
        _client.Send(new ClientMessage
        {
            Type = "exec",
            ExecId = _currentId,
            Command = command,
            TimeoutSeconds = seconds
        });

        Remember(command);

        OutputBox.Text = "";
        StatusText.Text = "已发送（超时 " + seconds + " 秒），等待服务端处理…";
        RunButton.IsEnabled = false;
    } }

    private void Clear_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("RemoteExecWindow.Clear_Click")) {
        OutputBox.Text = "";
        StatusText.Text = "已清空";
    } }
}

// TracePatch:done
