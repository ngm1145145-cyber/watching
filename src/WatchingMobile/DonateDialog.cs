using System;
using System.Collections.Generic;
using System.Reflection;
using Android.App;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using Log = Android.Util.Log;

namespace Watching.Mobile;

/// <summary>
/// #35 捐赠作者（安卓端）：连接页右下角「❤ 捐赠」点开的对话框。
///
/// 三个选项卡对应三页收款码，每页把该压缩包里的码全部摆出来（一共两张，横向排列，
/// 屏宽不够时可以左右划）：
/// <list type="bullet">
///   <item>自定义金额：收款码 + 余额充值码</item>
///   <item>10 元：10 元收款码 + 余额充值码</item>
///   <item>手表码：手表码一张</item>
/// </list>
/// 文案里不写收款人姓名（用户要求），只描述「这是哪种码」。
/// 每张码 220dp 宽、下面一行小字说明，点一下弹大图（再点一下关掉）。
/// 图读不到就在原位写「二维码不可用」，不崩。
///
/// 图片是 <c>EmbeddedResource</c>（LogicalName <c>Watching.Mobile.Assets.donations.*</c>），
/// 不用 AndroidAsset：这样资源在程序集里，走 <see cref="Assembly.GetManifestResourceStream(string)"/> 读，
/// 和桌面端 / 服务端是同一套做法（前缀各不相同，互不冲突）。
/// 读取逻辑照抄桌面端 Desktop\DonateAssets.cs，只是解码换成 BitmapFactory。
/// </summary>
public sealed class DonateDialog
{
    private const string Tag = "Watching";

    // 和 MainActivity / UpdateDialog 一致的配色
    private const string ColorFg = "#E6EAF2";
    private const string ColorDim = "#98A2B3";
    private const string ColorAccent = "#3B82F6";
    private const string ColorPanel = "#161B26";
    private const string ColorPanelHi = "#232A36";
    private const string ColorBox = "#0E1116";

    // 资源名：csproj 里 LogicalName 是 Watching.Mobile.Assets.donations.%(Filename)%(Extension)。
    // 前缀是安卓专用的（桌面端 Watching.Client.Assets.*、服务端 Watching.Assets.*），不会互相串。
    private const string LogicalPrefix = "Watching.Mobile.Assets.donations.";

    private const string Custom1File = "custom_1.png";     // 支付宝收款码，无金额
    private const string Custom2File = "custom_2.png";     // 支付宝「余额充值」码
    private const string Fixed10File1 = "fixed10_1.png";   // 支付宝收款码，¥10.00
    private const string Fixed10File2 = "fixed10_2.png";   // 支付宝「余额充值」码
    private const string WatchFile = "watch_1.png";        // 手表端扫码用

    /// <summary>选项卡宽度基准：一张码 220dp（和服务端设置窗口、电脑客户端一个量级）。</summary>
    private const int CodeWidthDp = 220;

    private readonly MainActivity _activity;

    private AlertDialog _dialog;
    private HorizontalScrollView _scroll;
    private LinearLayout _customPage, _fixed10Page, _watchPage;
    private Button _customTab, _fixed10Tab, _watchTab;
    private TextView _hint;

    /// <summary>每页内容高度（按页里最高的那张图算），切换选项卡时改滚动区高度。</summary>
    private int _customPageHeight, _fixed10PageHeight, _watchPageHeight;

    public DonateDialog(MainActivity activity)
    {
        _activity = activity;
    }

    // ---------------- 显示 ----------------

    public void Show()
    {
        if (_activity == null || _activity.IsFinishing) return;

        try
        {
            View root = BuildView();
            _dialog = new AlertDialog.Builder(_activity).SetView(root).Create();
            _dialog.SetCanceledOnTouchOutside(true);
            _dialog.Show();

            ShowPage(0);
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "打开捐赠对话框失败: " + ex.Message);
            Toast.MakeText(_activity, "打开捐赠失败", ToastLength.Short).Show();
        }
    }

    /// <summary>关掉对话框。</summary>
    public void Close()
    {
        try { _dialog?.Dismiss(); } catch { }
    }

    // ---------------- 界面 ----------------

    private View BuildView()
    {
        var root = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        root.SetBackgroundColor(Color.ParseColor(ColorPanel));
        root.SetPadding(Dp(18), Dp(16), Dp(18), Dp(8));

        var title = new TextView(_activity) { Text = "捐赠作者" };
        title.SetTextSize(Android.Util.ComplexUnitType.Sp, 17f);
        title.SetTextColor(Color.ParseColor(ColorFg));
        title.SetTypeface(null, TypefaceStyle.Bold);
        root.AddView(title);

        var subtitle = new TextView(_activity)
        {
            Text = "Watching 完全免费，如果你觉得有用，可以请作者喝杯奶茶（纯自愿）"
        };
        subtitle.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
        subtitle.SetTextColor(Color.ParseColor(ColorDim));
        subtitle.SetPadding(0, Dp(6), 0, 0);
        root.AddView(subtitle);

        // 三个选项卡（小按钮切换，选中的那个高亮成主色）
        var tabs = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        _customTab = MakeTabButton("自定义金额", 0);
        _fixed10Tab = MakeTabButton("10 元", 1);
        _watchTab = MakeTabButton("手表码", 2);

        tabs.AddView(_customTab);
        var tabLp2 = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        tabLp2.LeftMargin = Dp(8);
        tabs.AddView(_fixed10Tab, tabLp2);
        var tabLp3 = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        tabLp3.LeftMargin = Dp(8);
        tabs.AddView(_watchTab, tabLp3);

        var tabsLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        tabsLp.TopMargin = Dp(14);
        root.AddView(tabs, tabsLp);

        // 三页码：自定义金额 / 10 元 各两张，手表码一张
        var custom = new List<Bitmap> { Codes.Get(Custom1File), Codes.Get(Custom2File) };
        var fixed10 = new List<Bitmap> { Codes.Get(Fixed10File1), Codes.Get(Fixed10File2) };
        var watch = new List<Bitmap> { Codes.Get(WatchFile) };

        var host = new FrameLayout(_activity);
        _customPage = BuildPage(custom, new[] { "收款码", "余额充值码" }, out _customPageHeight);
        _fixed10Page = BuildPage(fixed10, new[] { "10 元收款码", "余额充值码" }, out _fixed10PageHeight);
        _watchPage = BuildPage(watch, new[] { "手表码" }, out _watchPageHeight);

        _fixed10Page.Visibility = ViewStates.Gone;
        _watchPage.Visibility = ViewStates.Gone;

        host.AddView(_customPage);
        host.AddView(_fixed10Page);
        host.AddView(_watchPage);

        // 横向滚动：两张码并排，手机竖屏放不下时可以左右划（不缩图，扫起来更稳）
        _scroll = new HorizontalScrollView(_activity);
        _scroll.HorizontalScrollBarEnabled = false;
        _scroll.AddView(host, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        var scrollLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, CapHeight(_customPageHeight));
        scrollLp.TopMargin = Dp(12);
        root.AddView(_scroll, scrollLp);

        // 当前选项卡的小字说明
        _hint = new TextView(_activity) { Text = "支付宝扫码" };
        _hint.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        _hint.SetTextColor(Color.ParseColor(ColorDim));
        var hintLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        hintLp.TopMargin = Dp(8);
        root.AddView(_hint, hintLp);

        // 关闭
        var bottom = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        bottom.SetGravity(GravityFlags.End);
        var close = MakeButton("关闭", ColorPanelHi, ColorFg);
        close.Click += (_, _) => Close();
        bottom.AddView(close);
        var bottomLp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        bottomLp.TopMargin = Dp(10);
        root.AddView(bottom, bottomLp);

        return root;
    }

    /// <summary>一页 = 若干张码横向排列，每张 220dp 宽、下面一行小字。</summary>
    private LinearLayout BuildPage(IList<Bitmap> codes, string[] captions, out int pageHeight)
    {
        var page = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        int tallest = Dp(120);

        int count = codes == null ? 0 : codes.Count;
        for (int i = 0; i < count; i++)
        {
            string caption = captions != null && i < captions.Length ? captions[i] : "";
            int codeHeight;
            View slot = BuildSlot(codes[i], caption, out codeHeight);
            if (codeHeight > tallest) tallest = codeHeight;

            var lp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
            if (i > 0) lp.LeftMargin = Dp(12);
            page.AddView(slot, lp);
        }

        pageHeight = tallest + Dp(30);   // 图 + 下面那行说明
        return page;
    }

    /// <summary>一张码：能读到就显示图（可点，点开大图），读不到就显示「二维码不可用」。</summary>
    private View BuildSlot(Bitmap code, string caption, out int codeHeight)
    {
        var slot = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        int width = Dp(CodeWidthDp);

        if (code != null && code.Width > 0)
        {
            // 按原图比例算高（收款码是 480×720、余额充值码 480×636、手表码 480×479），不裁切
            codeHeight = Math.Max(Dp(60), (int)Math.Round(width * code.Height / (double)code.Width));
            // 小屏手机上别比半屏还高：超了就让 ImageView 按 FitCenter 等比缩一点（宽度仍是 220dp 的格子）
            codeHeight = Math.Min(codeHeight, MaxImageHeight);

            var image = new ImageView(_activity);
            image.SetImageBitmap(code);
            image.SetScaleType(ImageView.ScaleType.FitCenter);
            image.Clickable = true;
            image.Click += (_, _) => ShowZoom(code);
            slot.AddView(image, new LinearLayout.LayoutParams(width, codeHeight));
        }
        else
        {
            codeHeight = Math.Min(Dp(120), MaxImageHeight);

            var placeholder = new TextView(_activity)
            {
                Text = "二维码不可用",
                Gravity = GravityFlags.Center
            };
            placeholder.SetTextSize(Android.Util.ComplexUnitType.Sp, 12f);
            placeholder.SetTextColor(Color.ParseColor(ColorDim));
            placeholder.SetBackgroundColor(Color.ParseColor(ColorBox));
            slot.AddView(placeholder, new LinearLayout.LayoutParams(width, codeHeight));
        }

        var text = new TextView(_activity) { Text = caption ?? "" };
        text.SetTextSize(Android.Util.ComplexUnitType.Sp, 11f);
        text.SetTextColor(Color.ParseColor(ColorDim));
        text.SetPadding(0, Dp(6), 0, 0);
        text.Gravity = GravityFlags.CenterHorizontal;
        slot.AddView(text, new LinearLayout.LayoutParams(
            width, ViewGroup.LayoutParams.WrapContent));

        return slot;
    }

    private Button MakeTabButton(string text, int page)
    {
        var button = new Button(_activity) { Text = text };
        button.SetAllCaps(false);
        button.SetTextSize(Android.Util.ComplexUnitType.Sp, 13f);
        button.SetMinWidth(0);
        button.SetMinimumWidth(0);
        button.SetMinHeight(0);
        button.SetMinimumHeight(0);
        button.SetPadding(Dp(12), Dp(6), Dp(12), Dp(6));
        button.Click += (_, _) => ShowPage(page);
        return button;
    }

    private Button MakeButton(string text, string background, string foreground)
    {
        var button = new Button(_activity) { Text = text };
        button.SetTextColor(Color.ParseColor(foreground));
        button.SetTextSize(Android.Util.ComplexUnitType.Sp, 14f);
        button.SetAllCaps(false);

        var shape = new GradientDrawable();
        shape.SetShape(ShapeType.Rectangle);
        shape.SetCornerRadius(Dp(6));
        shape.SetColor(Color.ParseColor(background));
        button.Background = shape;

        button.SetMinWidth(Dp(72));
        button.SetMinHeight(Dp(38));
        button.SetPadding(Dp(10), 0, Dp(10), 0);
        return button;
    }

    private int Dp(float value) => (int)(value * _activity.Resources.DisplayMetrics.Density + 0.5f);

    /// <summary>滚动区里一张码最多能有多高（半屏再给说明行留点地方），小屏手机上等比缩一点，不裁切。</summary>
    private int MaxImageHeight
    {
        get
        {
            int halfScreen = (int)(_activity.Resources.DisplayMetrics.HeightPixels * 0.5);
            return Math.Max(Dp(100), halfScreen - Dp(46));
        }
    }

    // ---------------- 切换 / 放大 ----------------

    /// <summary>切到第 page 页（0 自定义 / 1 十元 / 2 手表码），顺手改小字和滚动区高度。</summary>
    private void ShowPage(int page)
    {
        if (_customPage == null || _scroll == null) return;

        _customPage.Visibility = page == 0 ? ViewStates.Visible : ViewStates.Gone;
        _fixed10Page.Visibility = page == 1 ? ViewStates.Visible : ViewStates.Gone;
        _watchPage.Visibility = page == 2 ? ViewStates.Visible : ViewStates.Gone;

        StyleTab(_customTab, page == 0);
        StyleTab(_fixed10Tab, page == 1);
        StyleTab(_watchTab, page == 2);

        if (_hint != null)
        {
            _hint.Text = page == 2
                ? "手表码，适用于手表端扫码支付"
                : "支付宝扫码";
        }

        int height = page == 1 ? _fixed10PageHeight : (page == 2 ? _watchPageHeight : _customPageHeight);
        _scroll.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, CapHeight(height));
    }

    /// <summary>
    /// 滚动区高度：按页里最高的码算，但最多占半屏 —— 小屏手机上别把对话框撑出屏幕
    /// （超了 ImageView 会按 FitCenter 等比缩小一点，不会裁切、也不会把「关闭」顶没）。
    /// </summary>
    private int CapHeight(int height)
    {
        int halfScreen = (int)(_activity.Resources.DisplayMetrics.HeightPixels * 0.5);
        int max = Math.Max(Dp(160), halfScreen);
        return Math.Max(Dp(120), Math.Min(height, max));
    }

    private void StyleTab(Button button, bool selected)
    {
        if (button == null) return;

        try
        {
            var shape = new GradientDrawable();
            shape.SetShape(ShapeType.Rectangle);
            shape.SetCornerRadius(Dp(6));
            shape.SetColor(Color.ParseColor(selected ? ColorAccent : ColorPanelHi));
            button.Background = shape;
            button.SetTextColor(Color.ParseColor(selected ? "#FFFFFF" : ColorDim));
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "捐赠选项卡着色失败: " + ex.Message);
        }
    }

    /// <summary>点二维码弹大图（再点一下关掉），尺寸按屏幕留边，长图会按高度缩。</summary>
    private void ShowZoom(Bitmap code)
    {
        if (code == null || _activity == null || _activity.IsFinishing) return;

        try
        {
            int screenWidth = _activity.Resources.DisplayMetrics.WidthPixels;
            int screenHeight = _activity.Resources.DisplayMetrics.HeightPixels;

            int maxWidth = Math.Max(Dp(160), screenWidth - Dp(48));
            int maxHeight = Math.Max(Dp(200), (int)(screenHeight * 0.72));

            double ratio = code.Width / (double)code.Height;
            int width = Math.Min(Dp(360), maxWidth);
            int height = (int)Math.Round(width / ratio);
            if (height > maxHeight)
            {
                height = maxHeight;
                width = (int)Math.Round(height * ratio);
            }

            var image = new ImageView(_activity);
            image.SetImageBitmap(code);
            image.SetScaleType(ImageView.ScaleType.FitCenter);
            image.Clickable = true;

            var holder = new FrameLayout(_activity);
            holder.SetPadding(Dp(8), Dp(8), Dp(8), Dp(8));
            holder.AddView(image, new FrameLayout.LayoutParams(width, height));

            var dialog = new AlertDialog.Builder(_activity).SetView(holder).Create();
            dialog.SetCanceledOnTouchOutside(true);
            image.Click += (_, _) => { try { dialog.Dismiss(); } catch { } };
            dialog.Show();
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "放大捐赠二维码失败: " + ex.Message);
        }
    }

    // ---------------- 内嵌资源 ----------------

    /// <summary>
    /// 读内嵌的二维码（逻辑名 Watching.Mobile.Assets.donations.*）。
    /// 先按完整逻辑名精确找（前缀是安卓专用的），找不到再退回资源名后缀匹配；
    /// 按「本程序集 → 已加载的程序集」扫，程序集名/根命名空间变了也能命中。
    /// 失败返回 null（界面显示「二维码不可用」），并且连 null 一起缓存，不反复扫程序集。
    /// </summary>
    private static class Codes
    {
        private static readonly object Gate = new object();

        private static readonly Dictionary<string, Bitmap> Cache =
            new Dictionary<string, Bitmap>(5, StringComparer.OrdinalIgnoreCase);

        public static Bitmap Get(string fileName)
        {
            lock (Gate)
            {
                Bitmap cached;
                if (Cache.TryGetValue(fileName, out cached)) return cached;

                Bitmap bitmap = Load(fileName);
                Cache[fileName] = bitmap;
                return bitmap;
            }
        }

        private static Bitmap Load(string fileName)
        {
            try
            {
                using (System.IO.Stream stream = OpenResource(fileName))
                {
                    if (stream == null) return null;
                    return BitmapFactory.DecodeStream(stream);
                }
            }
            catch (Exception ex)
            {
                try { Log.Warn(Tag, "捐赠二维码读取失败（" + fileName + "）：" + ex.Message); } catch { }
                return null;
            }
        }

        private static System.IO.Stream OpenResource(string fileName)
        {
            string exact = LogicalPrefix + fileName;    // Watching.Mobile.Assets.donations.custom_1.png
            string suffix = "donations." + fileName;    // donations.custom_1.png（兜底用）

            foreach (Assembly assembly in CandidateAssemblies())
            {
                try
                {
                    // 1) 先按完整逻辑名精确找：前缀是安卓专用的，不会拿到桌面端/服务端那一份。
                    System.IO.Stream hit = assembly.GetManifestResourceStream(exact);
                    if (hit != null) return hit;

                    // 2) 精确名找不到（比如以后改了 LogicalName）就退回后缀匹配。
                    foreach (string name in assembly.GetManifestResourceNames())
                    {
                        // 资源名里的目录分隔符可能是反斜杠，统一成点再比。
                        string flat = name.Replace('\\', '.').Replace('/', '.');
                        if (flat.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                            return assembly.GetManifestResourceStream(name);
                    }
                }
                catch
                {
                    // 拿不到资源清单的程序集跳过，继续找下一个。
                }
            }
            return null;
        }

        /// <summary>先找本程序集（安卓 exe，资源就在这里），再兜底扫一遍已加载的程序集。</summary>
        private static IEnumerable<Assembly> CandidateAssemblies()
        {
            Assembly self = null;
            try { self = typeof(DonateDialog).Assembly; } catch { }
            if (self != null) yield return self;

            Assembly[] loaded;
            try { loaded = AppDomain.CurrentDomain.GetAssemblies(); }
            catch { loaded = new Assembly[0]; }

            foreach (Assembly assembly in loaded)
                if (assembly != null && assembly != self) yield return assembly;
        }
    }
}
