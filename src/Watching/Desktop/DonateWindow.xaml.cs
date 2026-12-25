using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using Watching.Common;
using Image = System.Windows.Controls.Image;

namespace Watching.Desktop;

/// <summary>
/// #35 捐赠作者（客户端半边）：主窗口**状态栏**「❤ 捐赠作者」点开的窗口。
/// （入口常驻，连上服务端以后也照样能点开；以前连上就收起，用户反馈找不到。）
///
/// 三个选项卡对应三页收款码，每页把该压缩包里的码全部摆出来：
/// <list type="bullet">
///   <item>自定义金额：收款码 + 余额充值码</item>
///   <item>10 元：10 元收款码 + 余额充值码</item>
///   <item>手表码：手表码一张</item>
/// </list>
/// 文案里不写收款人姓名（用户要求），只描述「这是哪种码」。
/// 点任意一张放大（另开一个小窗口，点图或 Esc 关闭）；图读不到就在原位写「二维码不可用」。
///
/// 这个工程同时引用了 WPF 和 WinForms（net48 的 GlobalUsings 里有 global using System.Windows.Forms;），
/// 所以 <c>Image</c> 用别名、<c>Brush</c>/<c>Cursors</c> 一律写全名，别让 System.Drawing / WinForms 撞进来。
/// </summary>
public partial class DonateWindow : Window
{
    /// <summary>同一时刻只留一个捐赠窗口（连点两次不要弹两个）。</summary>
    private static DonateWindow _open;

    /// <summary>Tag → 已读到的二维码（点图放大时按 Tag 取）。</summary>
    private readonly Dictionary<string, System.Windows.Media.Imaging.BitmapImage> _codes =
        new Dictionary<string, System.Windows.Media.Imaging.BitmapImage>(5, StringComparer.OrdinalIgnoreCase);

    /// <summary>XAML 里的 RadioButton 带 IsChecked=True 会先于页面控件触发 Checked，用它挡住。</summary>
    private bool _ready;

    public DonateWindow()
    {
        InitializeComponent();

        // #12 点击日志：一行覆盖该窗口所有按钮/勾选框（仅 --debug 时写入）
        try { ClickLog.Attach(this, "捐赠"); } catch { }
        Closed += (_, _) =>
        {
            if (ReferenceEquals(_open, this)) _open = null;
        };

        // Esc 关闭（底部的「关闭」按钮已经是 IsCancel，这里再兜一层，焦点在图上时也管用）
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                try { Close(); } catch { }
            }
        };

        Prepare();
    }

    /// <summary>打开窗口；<paramref name="owner"/> 非空时居中挂在主窗口上（已经开着就只叫到前面）。</summary>
    public static void ShowWindow(Window owner = null)
    { using (Watching.Common.Trace.Enter("DonateWindow.ShowWindow")) {
        try
        {
            if (_open != null)
            {
                _open.Activate();
                return;
            }

            var win = new DonateWindow();
            if (owner != null)
            {
                win.Owner = owner;
                win.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }

            _open = win;
            win.Show();
            win.Activate();
        }
        catch (Exception ex)
        {
            Log.Error("打开捐赠窗口失败", ex);
        }
    } }

    /// <summary>把 5 张码读出来铺到三个页面上（读不到的那格会显示「二维码不可用」）。</summary>
    private void Prepare()
    { using (Watching.Common.Trace.Enter("DonateWindow.Prepare")) {
        try
        {
            List<System.Windows.Media.Imaging.BitmapImage> custom = DonateAssets.GetCustom();
            List<System.Windows.Media.Imaging.BitmapImage> fixed10 = DonateAssets.GetFixed10();
            List<System.Windows.Media.Imaging.BitmapImage> watch = DonateAssets.GetWatch();

            Bind("custom_1", Custom1Box, Custom1Image, Custom1Placeholder, At(custom, 0));
            Bind("custom_2", Custom2Box, Custom2Image, Custom2Placeholder, At(custom, 1));
            Bind("fixed10_1", Fixed10Box1, Fixed10Image1, Fixed10Placeholder1, At(fixed10, 0));
            Bind("fixed10_2", Fixed10Box2, Fixed10Image2, Fixed10Placeholder2, At(fixed10, 1));
            Bind("watch", WatchBox, WatchImage, WatchPlaceholder, At(watch, 0));
        }
        catch (Exception ex)
        {
            Log.Error("准备捐赠二维码失败", ex);
        }
        finally
        {
            _ready = true;
        }

        UpdatePage();
    } }

    /// <summary>列表取第 index 个（缺图 / 越界都返回 null，界面自己显示占位）。</summary>
    private static System.Windows.Media.Imaging.BitmapImage At(
        List<System.Windows.Media.Imaging.BitmapImage> list, int index)
    { using (Watching.Common.Trace.Enter("DonateWindow.At")) {
        if (list == null || index < 0 || index >= list.Count) return null;
        return list[index];
    } }

    /// <summary>把一张码塞进某个格子；code 为 null 就把「二维码不可用」显示出来。</summary>
    private void Bind(string key, System.Windows.Controls.Border box, Image image,
        System.Windows.Controls.TextBlock placeholder, System.Windows.Media.Imaging.BitmapImage code)
    { using (Watching.Common.Trace.Enter("DonateWindow.Bind")) {
        if (code != null) _codes[key] = code;

        if (image != null)
        {
            image.Source = code;
            image.Visibility = code == null ? Visibility.Collapsed : Visibility.Visible;
        }

        if (placeholder != null)
            placeholder.Visibility = code == null ? Visibility.Visible : Visibility.Collapsed;

        // 没有码就别显示「点一下放大」的手型光标 / 提示
        if (box != null)
        {
            box.Cursor = code == null ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.Hand;
            box.ToolTip = code == null ? null : "点一下放大，手机离屏幕近一点更好扫";
        }
    } }

    // ---------------- 选项卡 ----------------

    private void Tab_Changed(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("DonateWindow.Tab_Changed")) {
        if (!_ready) return;
        UpdatePage();
    } }

    /// <summary>只显示当前选项卡那一页，并把底部小字换成对应说明。</summary>
    private void UpdatePage()
    { using (Watching.Common.Trace.Enter("DonateWindow.UpdatePage")) {
        if (CustomPage == null) return;

        bool watch = WatchTab.IsChecked == true;
        bool fixed10 = Fixed10Tab.IsChecked == true;

        CustomPage.Visibility = (!watch && !fixed10) ? Visibility.Visible : Visibility.Collapsed;
        Fixed10Page.Visibility = fixed10 ? Visibility.Visible : Visibility.Collapsed;
        WatchPage.Visibility = watch ? Visibility.Visible : Visibility.Collapsed;

        if (DonateHint != null)
        {
            DonateHint.Text = watch
                ? "手表码，适用于手表端扫码支付"
                : "支付宝扫码";
        }
    } }

    // ---------------- 放大 ----------------

    /// <summary>点任意一张码放大：另开一个 460 宽的小窗口，点图或按 Esc 关闭。</summary>
    private void Qr_Click(object sender, MouseButtonEventArgs e)
    { using (Watching.Common.Trace.Enter("DonateWindow.Qr_Click")) {
        var element = sender as FrameworkElement;
        string key = element == null ? null : element.Tag as string;
        if (string.IsNullOrEmpty(key)) return;

        System.Windows.Media.Imaging.BitmapImage code;
        if (!_codes.TryGetValue(key, out code) || code == null) return;

        ShowZoom(code);
    } }

    private void ShowZoom(System.Windows.Media.Imaging.BitmapImage code)
    { using (Watching.Common.Trace.Enter("DonateWindow.ShowZoom")) {
        try
        {
            var dialog = new Window
            {
                Title = "捐赠二维码 - 点图片或按 Esc 关闭",
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                WindowStyle = WindowStyle.ToolWindow,
                Background = TryFindResource("Bg") as System.Windows.Media.Brush,
            };

            // 默认 460 宽；屏幕不够高时按比例缩，别顶出屏幕
            double ratio = code.PixelWidth / (double)code.PixelHeight;
            double width = 460;
            double height = width / ratio;
            double maxHeight = SystemParameters.WorkArea.Height * 0.8;
            if (height > maxHeight)
            {
                height = maxHeight;
                width = height * ratio;
            }

            var image = new Image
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
                if (ke.Key == Key.Escape) dialog.Close();
            };

            dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            // 放大窗口起不来不影响主界面
            Log.Error("放大捐赠二维码失败", ex);
        }
    } }

    private void Close_Click(object sender, RoutedEventArgs e)
    { using (Watching.Common.Trace.Enter("DonateWindow.Close_Click")) {
        try { Close(); } catch { }
    } }
}

// TracePatch:done
