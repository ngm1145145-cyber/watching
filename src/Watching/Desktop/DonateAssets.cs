using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Windows.Media.Imaging;
using Watching.Common;

namespace Watching.Desktop;

/// <summary>
/// #35 捐赠作者（客户端半边）：读内嵌的 5 张支付宝二维码（连接页 / 状态栏「❤ 捐赠作者」窗口用）。
///
/// 图片只有一份，放在 <c>src/Watching/Desktop/Assets/donations/</c>，由**共享库** Watching.Core /
/// Watching.Win7.Core 内嵌（<c>EmbeddedResource</c>），逻辑名 <c>Watching.Assets.donations.xxx.png</c>。
/// 本文件的界面代码也编在这两个共享库里，资源和代码同一个程序集，正常情况下第一次就命中。
///
/// 历史：以前资源内嵌在两个 exe 工程（WatchingClient / WatchingClientWin7）里，逻辑名
/// <c>Watching.Client.Assets.donations.*</c>。代码和资源不在同一个程序集，只能靠「入口 exe →
/// 本程序集 → 已加载程序集」去扫，一旦某个工程的 EmbeddedResource 没生效，界面就整页
/// 「二维码不可用」。所以这里**两套前缀都认**（老工程/老发布包也还能跑），再按后缀兜底。
///
/// 找法：先按约定的完整逻辑名精确找（<c>Watching.Assets.donations.xxx.png</c>、
/// <c>Watching.Client.Assets.donations.xxx.png</c>），精确名都找不到再退回「资源名后缀」匹配
/// （<c>donations.xxx.png</c>）—— 服务端是 <c>Watching.Assets.donations.*</c>（在服务端 exe 里）、
/// 安卓是 <c>Watching.Mobile.Assets.donations.*</c>，客户端进程里不会同时出现两份，不会串。
///
/// 每个选项卡对应「一组」图，所以这里返回列表：
/// <c>GetCustom()</c> = [收款码, 余额充值码]，<c>GetFixed10()</c> = [10 元收款码, 余额充值码]，
/// <c>GetWatch()</c> = [手表码]。
/// **列表里缺的图是 null**（位置保留），界面据此在位子上显示「二维码不可用」，不会崩、也不会前后串位。
/// </summary>
public static class DonateAssets
{
    /// <summary>
    /// 客户端 exe 里的资源前缀。第一个是现在（Watching.Core / Watching.Win7.Core 内嵌）用的；
    /// 第二个是历史前缀（资源曾经嵌在 WatchingClient / WatchingClientWin7 exe 里），留着兼容老包。
    /// </summary>
    private static readonly string[] LogicalPrefixes =
    {
        "Watching.Assets.donations.",
        "Watching.Client.Assets.donations.",
    };

    private const string Custom1 = "custom_1.png";     // 支付宝收款码，无金额
    private const string Custom2 = "custom_2.png";     // 支付宝「余额充值」码
    private const string Fixed10No1 = "fixed10_1.png"; // 支付宝收款码，¥10.00
    private const string Fixed10No2 = "fixed10_2.png"; // 支付宝「余额充值」码
    private const string Watch = "watch_1.png";        // 手表端扫码用

    private static readonly object Gate = new object();

    /// <summary>按文件名缓存；读不到也缓存 null（内嵌资源不会在运行时长出来，没必要反复扫程序集）。</summary>
    private static readonly Dictionary<string, BitmapImage> Cache =
        new Dictionary<string, BitmapImage>(5, StringComparer.OrdinalIgnoreCase);

    /// <summary>「自定义金额」页的两张码：[收款码, 余额充值码]（缺的是 null）。</summary>
    public static List<BitmapImage> GetCustom() { using (Watching.Common.Trace.Enter("DonateAssets.GetCustom")) { return GetMany(Custom1, Custom2); } }

    /// <summary>「10 元」页的两张码：[10 元收款码, 余额充值码]（缺的是 null）。</summary>
    public static List<BitmapImage> GetFixed10() { using (Watching.Common.Trace.Enter("DonateAssets.GetFixed10")) { return GetMany(Fixed10No1, Fixed10No2); } }

    /// <summary>「手表码」页的一张码（缺的是 null）。</summary>
    public static List<BitmapImage> GetWatch() { using (Watching.Common.Trace.Enter("DonateAssets.GetWatch")) { return GetMany(Watch); } }

    /// <summary>按顺序取一组图；每次都新建列表，调用方改自己的副本不会影响缓存。</summary>
    private static List<BitmapImage> GetMany(params string[] fileNames)
    { using (Watching.Common.Trace.Enter("DonateAssets.GetMany")) {
        var list = new List<BitmapImage>(fileNames.Length);
        foreach (string fileName in fileNames) list.Add(Get(fileName));
        return list;
    } }

    private static BitmapImage Get(string fileName)
    { using (Watching.Common.Trace.Enter("DonateAssets.Get")) {
        lock (Gate)
        {
            BitmapImage cached;
            if (Cache.TryGetValue(fileName, out cached)) return cached;

            BitmapImage image = Load(fileName);
            Cache[fileName] = image;
            return image;
        }
    } }

    private static BitmapImage Load(string fileName)
    { using (Watching.Common.Trace.Enter("DonateAssets.Load")) {
        try
        {
            using (Stream stream = OpenResource(fileName))
            {
                if (stream == null) return null;

                BitmapImage bitmap = new BitmapImage();
                bitmap.BeginInit();
                // OnLoad：EndInit 时就把整张图解码进内存，之后流可以立刻关掉（不锁文件）。
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                if (bitmap.CanFreeze) bitmap.Freeze();   // 冻结后可以放心复用/跨线程
                return bitmap;
            }
        }
        catch (Exception ex)
        {
            try { Log.Write("捐赠二维码读取失败（" + fileName + "）：" + ex.Message); } catch { }
            return null;
        }
    } }

    private static Stream OpenResource(string fileName)
    { using (Watching.Common.Trace.Enter("DonateAssets.OpenResource")) {
        // donations.xxx.png —— 兜底用；两套逻辑名前缀都找不到时才走后缀匹配。
        string suffix = "donations." + fileName;

        foreach (Assembly assembly in CandidateAssemblies())
        {
            try
            {
                // 1) 先按完整逻辑名精确找（Watching.Assets.donations.xxx.png /
                //    Watching.Client.Assets.donations.xxx.png）。前缀是客户端专用的，
                //    不会误拿服务端 / 安卓那一份。
                foreach (string prefix in LogicalPrefixes)
                {
                    Stream hit = assembly.GetManifestResourceStream(prefix + fileName);
                    if (hit != null) return hit;
                }

                // 2) 精确名都找不到（比如以后又改了 LogicalName）就退回后缀匹配。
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

    /// <summary>
    /// 先找入口 exe（历史布局：资源在 WatchingClient / WatchingClientWin7 里），再找本程序集
    /// （现在的布局：资源在 Watching.Core / Watching.Win7.Core 里），最后兜底扫一遍已加载的程序集。
    /// </summary>
    private static IEnumerable<Assembly> CandidateAssemblies()
    { using (Watching.Common.Trace.Enter("DonateAssets.CandidateAssemblies")) {
        Assembly entry = null;
        try { entry = Assembly.GetEntryAssembly(); } catch { }
        if (entry != null) yield return entry;

        Assembly self = typeof(DonateAssets).Assembly;
        if (self != null && self != entry) yield return self;

        Assembly[] loaded;
        try { loaded = AppDomain.CurrentDomain.GetAssemblies(); }
        catch { loaded = new Assembly[0]; }

        foreach (Assembly assembly in loaded)
            if (assembly != null && assembly != entry && assembly != self) yield return assembly;
    } }
}

// TracePatch:done
