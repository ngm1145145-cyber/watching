using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Windows.Media.Imaging;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// #35 捐赠作者：读内嵌的支付宝收款码（设置窗口最后一个卡片用）。
///
/// 三个捐赠页 = 三个源图压缩包，每页要显示该页的**全部**码：
/// <code>
///   自定义捐赠 → custom_1.png（收款码）+ custom_2.png（余额充值码）
///   10 元      → fixed10_1.png（收款码 ¥10）+ fixed10_2.png（余额充值码）
///   手表码     → watch_1.png（手表端扫码用）
/// </code>
///
/// 资源放在 <c>src/Watching/Server/Assets/donations/</c>，由两个服务端工程各自内嵌成
/// <c>EmbeddedResource</c>（WatchingServer / WatchingServerWin7）。因为界面代码编在共享库
/// Watching.Core / Watching.Win7.Core 里、资源却在 exe 里，所以「执行程序集」里其实没有这些
/// 资源名 —— 这里按「已加载的程序集 + 资源名后缀（donations.custom_1.png）」去找，两个工程
/// 无论程序集名/根命名空间怎么变都能命中；两个 csproj 里另外用固定的 LogicalName 兜了一层。
///
/// 返回值按下标和界面上的格子一一对应：某一张读不到，那个位置就是 null（界面显示
/// 「二维码不可用」，不影响同一页的另一张）；整页一张都读不到则返回空列表。不抛异常、不崩。
/// </summary>
public static class DonationAssets
{
    /// <summary>资源名后缀：csproj 里的 LogicalName 是 Watching.Assets.donations.%(Filename)%(Extension)。</summary>
    private static readonly string[] CustomSuffixes =
    {
        "donations.custom_1.png",    // 支付宝收款码（无金额）
        "donations.custom_2.png",    // 支付宝「余额充值」码
    };

    private static readonly string[] Fixed10Suffixes =
    {
        "donations.fixed10_1.png",   // 支付宝收款码（¥10.00）
        "donations.fixed10_2.png",   // 支付宝「余额充值」码
    };

    private static readonly string[] WatchSuffixes =
    {
        "donations.watch_1.png",     // 手表端扫码用
    };

    private static readonly object Gate = new object();

    /// <summary>每页缓存「按后缀顺序的图」：null = 那一张读不到。失败也缓存（内嵌资源不会在运行时长出来）。</summary>
    private static readonly Dictionary<string, List<BitmapImage>> Cache =
        new Dictionary<string, List<BitmapImage>>(3, StringComparer.OrdinalIgnoreCase);

    /// <summary>「自定义金额」页的全部码（顺序：custom_1、custom_2）。缺哪张那个位置是 null。</summary>
    public static List<BitmapImage> GetCustom() { using (Watching.Common.Trace.Enter("DonationAssets.GetCustom")) { return GetPage("custom", CustomSuffixes); } }

    /// <summary>「10 元」页的全部码（顺序：fixed10_1、fixed10_2）。缺哪张那个位置是 null。</summary>
    public static List<BitmapImage> GetFixed10() { using (Watching.Common.Trace.Enter("DonationAssets.GetFixed10")) { return GetPage("fixed10", Fixed10Suffixes); } }

    /// <summary>「手表码」页的全部码（顺序：watch_1）。缺哪张那个位置是 null。</summary>
    public static List<BitmapImage> GetWatch() { using (Watching.Common.Trace.Enter("DonationAssets.GetWatch")) { return GetPage("watch", WatchSuffixes); } }

    private static List<BitmapImage> GetPage(string key, string[] suffixes)
    { using (Watching.Common.Trace.Enter("DonationAssets.GetPage")) {
        lock (Gate)
        {
            List<BitmapImage> cached;
            // 给调用方一份副本：界面那边以后想改列表也不会污染缓存。
            if (Cache.TryGetValue(key, out cached)) return new List<BitmapImage>(cached);

            var page = new List<BitmapImage>(suffixes.Length);
            int loaded = 0;
            foreach (string suffix in suffixes)
            {
                BitmapImage image = Load(suffix);
                if (image != null) loaded++;
                // 读不到的留 null 占位（而不是跳过）：下标必须和界面上的格子/小字对齐。
                page.Add(image);
            }

            // 整页一张都没读到：返回空列表（旧版「失败返回 null」的列表版），界面全显示占位。
            List<BitmapImage> result = loaded > 0 ? page : new List<BitmapImage>();
            Cache[key] = result;
            return new List<BitmapImage>(result);
        }
    } }

    private static BitmapImage Load(string suffix)
    { using (Watching.Common.Trace.Enter("DonationAssets.Load")) {
        try
        {
            using (Stream stream = OpenResource(suffix))
            {
                if (stream == null) return null;

                BitmapImage bitmap = new BitmapImage();
                bitmap.BeginInit();
                // OnLoad：EndInit 时就把整张图解码进内存，之后流/文件可以立刻关掉（不锁文件）。
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                if (bitmap.CanFreeze) bitmap.Freeze();   // 冻结后可以放心复用/跨线程
                return bitmap;
            }
        }
        catch (Exception ex)
        {
            try { Log.Write("捐赠二维码读取失败（" + suffix + "）：" + ex.Message); } catch { }
            return null;
        }
    } }

    private static Stream OpenResource(string suffix)
    { using (Watching.Common.Trace.Enter("DonationAssets.OpenResource")) {
        foreach (Assembly assembly in CandidateAssemblies())
        {
            try
            {
                foreach (string name in assembly.GetManifestResourceNames())
                {
                    // 链接进工程的资源，名字里的目录分隔符可能是反斜杠，统一成点再比。
                    string flat = name.Replace('\\', '.').Replace('/', '.');
                    if (flat.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        return assembly.GetManifestResourceStream(name);
                }
            }
            catch
            {
                // 动态程序集之类拿不到资源清单，跳过继续找下一个。
            }
        }
        return null;
    } }

    /// <summary>先找宿主 exe（资源在那里），再找本程序集，最后兜底扫一遍已加载的程序集。</summary>
    private static IEnumerable<Assembly> CandidateAssemblies()
    { using (Watching.Common.Trace.Enter("DonationAssets.CandidateAssemblies")) {
        Assembly entry = null;
        try { entry = Assembly.GetEntryAssembly(); } catch { }
        if (entry != null) yield return entry;

        Assembly self = typeof(DonationAssets).Assembly;
        if (self != null && self != entry) yield return self;

        Assembly[] loaded;
        try { loaded = AppDomain.CurrentDomain.GetAssemblies(); }
        catch { loaded = new Assembly[0]; }

        foreach (Assembly assembly in loaded)
            if (assembly != null && assembly != entry && assembly != self) yield return assembly;
    } }
}

// TracePatch:done
