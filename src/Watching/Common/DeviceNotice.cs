using System;
using System.Globalization;

namespace Watching.Common;

/// <summary>
/// #31 #32：设备接入 / 拔出的提示文案与协议常量。
///
/// 服务端日志、Windows 客户端通知条、安卓 Toast 说的必须是同一套话，
/// 所以文案集中在这里（安卓的 Protocol/文案是独立副本，那边照抄了一份同样的说法）。
///
/// 文案示例：
///   U 盘已接入：F: 我的U盘（可用 12.3 GB / 共 29.8 GB）
///   U 盘已拔出：F:
///   USB 设备已接入：USB 大容量存储设备
/// </summary>
public static class DeviceNotice
{
    /// <summary>U 盘 / 移动存储（有盘符的那种）。</summary>
    public const string KindUsbDrive = "usbdrive";

    /// <summary>USB 设备（鼠标、键盘、手机、U 盘本体……）。</summary>
    public const string KindUsbDevice = "usbdevice";

    /// <summary>接入。</summary>
    public const string ActionArrived = "arrived";

    /// <summary>拔出。</summary>
    public const string ActionRemoved = "removed";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// 拼一句提示。参数就是协议里那几个字段（<paramref name="totalBytes"/> / <paramref name="freeBytes"/>
    /// 为 null 或 &lt;= 0 表示拿不到容量，这时不显示括号里的空间信息）。
    /// </summary>
    public static string Format(string kind, string action, string name, string letter,
        string label, long? totalBytes, long? freeBytes)
    { using (Watching.Common.Trace.Enter("DeviceNotice.Format")) {
        bool removed = Is(action, ActionRemoved);

        if (Is(kind, KindUsbDrive))
        {
            string drive = Clean(letter);       // "F:"
            string volume = Clean(label);

            if (removed)
            {
                if (drive.Length > 0) return "U 盘已拔出：" + drive;
                return volume.Length > 0 ? "U 盘已拔出：" + volume : "U 盘已拔出";
            }

            var text = "U 盘已接入：" + drive;
            if (volume.Length > 0) text += " " + volume;
            if (totalBytes.HasValue && totalBytes.Value > 0)
            {
                text += "（可用 " + FormatSize(freeBytes ?? 0) + " / 共 " + FormatSize(totalBytes.Value) + "）";
            }
            return text;
        }

        // 其它都当 USB 设备：名字拿不到就用 PnP 设备 ID（服务端已经兜底过，这里只再兜一层）
        string who = Clean(name);
        if (who.Length == 0) who = "未知设备";
        return removed ? "USB 设备已拔出：" + who : "USB 设备已接入：" + who;
    } }

    /// <summary>
    /// 字节数转人能看的容量：12.3 GB / 512 MB / 800 KB。
    /// 用不变区域格式化，避免某些地区用逗号当小数点把提示弄花。
    /// </summary>
    public static string FormatSize(long bytes)
    { using (Watching.Common.Trace.Enter("DeviceNotice.FormatSize")) {
        if (bytes <= 0) return "未知";

        const double KB = 1024.0;
        const double MB = KB * 1024.0;
        const double GB = MB * 1024.0;
        const double TB = GB * 1024.0;

        if (bytes >= TB) return (bytes / TB).ToString("0.0", Inv) + " TB";
        if (bytes >= GB) return (bytes / GB).ToString("0.0", Inv) + " GB";
        if (bytes >= MB) return (bytes / MB).ToString("0", Inv) + " MB";
        return (bytes / KB).ToString("0", Inv) + " KB";
    } }

    /// <summary>去掉首尾空白，并把过长的名字截短（盘符/卷标不会太长，这里主要是防设备名超长）。</summary>
    public static string Clean(string value)
    { using (Watching.Common.Trace.Enter("DeviceNotice.Clean")) {
        if (string.IsNullOrEmpty(value)) return "";
        string text = value.Trim();
        if (text.Length > 80) text = text.Substring(0, 79) + "…";
        return text;
    } }

    private static bool Is(string value, string expected)
        { using (Watching.Common.Trace.Enter("DeviceNotice.Is")) { return string.Equals((value ?? "").Trim(), expected, StringComparison.OrdinalIgnoreCase); } }
}

// TracePatch:done
