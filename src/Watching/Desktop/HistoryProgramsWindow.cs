using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Watching.Common;
// 这个工程同时引用 WPF 与 WinForms（net48 有 global using System.Windows.Forms），
// 名字会撞车，必须用别名把控件钉死在 WPF 上。
using ListBox = System.Windows.Controls.ListBox;
using Button = System.Windows.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;
using StackPanel = System.Windows.Controls.StackPanel;

namespace Watching.Desktop
{
    /// <summary>
    /// 「历史程序」窗口：显示**本客户端**在文件管理器里打开过的程序（ProgramHistory），
    /// 点一下（或双击）直接调用 /api/files/run 运行，无需再弹信任确认。
    /// 用代码构建而不是 XAML，避免与共享资源字典冲突；net48 也能编。
    /// </summary>
    public class HistoryProgramsWindow : Window
    {
        private readonly FilesClient _client;
        private readonly CancellationToken _ct;
        private readonly ListBox _list;
        private readonly TextBlock _status;

        public HistoryProgramsWindow(FilesClient client, CancellationToken ct)
        {
            _client = client;
            _ct = ct;

            Title = "Watching · 历史程序";
            Width = 620; Height = 420;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = (System.Windows.Media.Brush)TryFindResource("Bg") ?? System.Windows.Media.Brushes.Black;

            var root = new Grid { Margin = new Thickness(14) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var title = new TextBlock
            {
                Text = "本客户端打开过的程序（仅记录在这台设备上，其它客户端看不到）",
                FontSize = 13, TextWrapping = TextWrapping.Wrap,
                Foreground = (System.Windows.Media.Brush)TryFindResource("FgDim") ?? System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 0, 0, 10)
            };
            Grid.SetRow(title, 0);
            root.Children.Add(title);

            _list = new ListBox
            {
                Background = (System.Windows.Media.Brush)TryFindResource("Panel") ?? System.Windows.Media.Brushes.Black,
                Foreground = (System.Windows.Media.Brush)TryFindResource("Fg") ?? System.Windows.Media.Brushes.White,
                BorderBrush = (System.Windows.Media.Brush)TryFindResource("Line") ?? System.Windows.Media.Brushes.Gray,
                BorderThickness = new Thickness(1),
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 12
            };
            _list.MouseDoubleClick += (_, __) => RunSelected();
            Grid.SetRow(_list, 1);
            root.Children.Add(_list);

            _status = new TextBlock
            {
                Text = "", FontSize = 12, Margin = new Thickness(0, 8, 0, 0),
                Foreground = (System.Windows.Media.Brush)TryFindResource("FgDim") ?? System.Windows.Media.Brushes.Gray,
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetRow(_status, 2);
            root.Children.Add(_status);

            var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            var run = new Button { Content = "运行", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
            run.Click += (_, __) => RunSelected();
            var remove = new Button { Content = "移除", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
            remove.Click += (_, __) => RemoveSelected();
            var close = new Button { Content = "关闭", Padding = new Thickness(14, 6, 14, 6) };
            close.Click += (_, __) => Close();
            buttons.Children.Add(run);
            buttons.Children.Add(remove);
            buttons.Children.Add(close);
            Grid.SetRow(buttons, 3);
            root.Children.Add(buttons);

            Content = root;
            Reload();
        }

        private ProgramHistory.Entry Selected()
        {
            return _list.SelectedItem as ProgramHistory.Entry;
        }

        private void Reload()
        {
            try { _list.ItemsSource = ProgramHistory.List(); }
            catch (Exception ex) { _status.Text = "读取失败：" + ex.Message; }
        }

        private async void RunSelected()
        {
            var e = Selected();
            if (e == null) { _status.Text = "先选一个程序"; return; }
            if (_client == null) { _status.Text = "没有连接"; return; }
            try
            {
                _status.Text = "正在启动：" + e.Path;
                await _client.RunProgramAsync(e.Path, _ct).ConfigureAwait(true);
                ProgramHistory.Add(e.Path);       // 更新「最近使用」时间
                _status.Text = "已启动：" + e.Path;
                Log.Write("[文件] 历史程序启动：" + e.Path);
                Reload();
            }
            catch (Exception ex)
            {
                _status.Text = "启动失败：" + ex.Message;
                Log.Error("[文件] 历史程序启动失败：" + e.Path, ex);
            }
        }

        private void RemoveSelected()
        {
            var e = Selected();
            if (e == null) return;
            ProgramHistory.Remove(e.Path);
            _status.Text = "已移除：" + e.Path;
            Reload();
        }
    }
}
