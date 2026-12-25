using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Win32;
using Watching.Common;

namespace Watching.Server;

/// <summary>#31 #32：一次设备变化（U 盘 / USB 设备 接入或拔出）。</summary>
public sealed class DeviceEvent
{
    /// <summary>设备种类：<see cref="DeviceNotice.KindUsbDrive"/> / <see cref="DeviceNotice.KindUsbDevice"/>。</summary>
    public string Kind { get; set; }

    /// <summary>动作：<see cref="DeviceNotice.ActionArrived"/> / <see cref="DeviceNotice.ActionRemoved"/>。</summary>
    public string Action { get; set; }

    /// <summary>设备名（USB 设备是友好名，拿不到时是 PnP 设备 ID；U 盘这里是卷标）。</summary>
    public string Name { get; set; }

    /// <summary>盘符（U 盘才有），形如 <c>F:</c>。</summary>
    public string Letter { get; set; }

    /// <summary>卷标（U 盘才有）。</summary>
    public string Label { get; set; }

    /// <summary>总容量（字节，U 盘才有；拿不到是 0）。</summary>
    public long TotalBytes { get; set; }

    /// <summary>可用空间（字节，U 盘才有；拿不到是 0）。</summary>
    public long FreeBytes { get; set; }

    /// <summary>事件时间（本机时间）。</summary>
    public DateTime Time { get; set; } = DateTime.Now;

    /// <summary>一条人能看的说明（服务端日志 / 客户端通知条共用同一套说法）。</summary>
    public string Describe()
    { using (Watching.Common.Trace.Enter("DeviceEvent.Describe")) {
        return DeviceNotice.Format(Kind, Action, Name, Letter, Label,
            TotalBytes > 0 ? TotalBytes : (long?)null,
            FreeBytes > 0 ? FreeBytes : (long?)null);
    } }
}

/// <summary>
/// #31 #32：U 盘 / USB 设备接入检测器（轮询实现，零 NuGet 依赖、不需要管理员权限）。
///
/// 设计要点：
///   * <b>U 盘</b>：每 <see cref="PollIntervalMs"/> 毫秒枚举一次 <see cref="DriveInfo.GetDrives"/>，
///     只看 <see cref="DriveType.Removable"/> 且已就绪、容量大于 0 的盘。盘符集合一变就报事件；
///     卷标 / 总容量 / 可用空间都从 <see cref="DriveInfo"/> 拿。
///     不用 WMI（System.Management 是额外引用，还要权限，Win7 上更容易出问题）。
///   * <b>USB 设备</b>：读注册表 <c>HKLM\SYSTEM\CurrentControlSet\Enum\USB</c> 下
///     「VID_xxxx&amp;PID_yyyy\实例」子键集合，新出现的键 = 新接入的设备；
///     友好名取实例键的 <c>FriendlyName</c>，没有就把 <c>DeviceDesc</c>
///     （形如 <c>@usbhub.inf,%device%;USB 大容量存储设备</c>）里分号后面那段拿出来，
///     都没有就用 PnP 设备 ID。这个键普通用户可读，不需要管理员。
///   * <b>首次启动只建立基线</b>：<see cref="Start"/> 里先把「现在插着什么」记下来，
///     一个事件都不报，所以不会一开服务端就往客户端刷一堆「已接入」。
///   * 所有异常在这里吞掉并写日志：检测线程崩了也绝不影响推流。
/// </summary>
public sealed class DeviceWatcher : IDisposable
{
    /// <summary>轮询间隔（毫秒）。热插拔最多等这么久；2.5 秒的 CPU 开销可以忽略。</summary>
    public const int PollIntervalMs = 2500;

    /// <summary>USB 设备在注册表里的位置（当前控制集）。</summary>
    private const string UsbEnumKeyPath = @"SYSTEM\CurrentControlSet\Enum\USB";

    private const int MaxNameLength = 80;

    private readonly object _gate = new object();

    /// <summary>上一轮看到的移动存储：盘符 → 卷标/容量。</summary>
    private readonly Dictionary<string, DriveSnapshot> _drives =
        new Dictionary<string, DriveSnapshot>(StringComparer.OrdinalIgnoreCase);

    /// <summary>上一轮看到的 USB 设备：注册表实例路径（VID_x&amp;PID_y\实例）→ 设备名。</summary>
    private readonly Dictionary<string, string> _usbDevices =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private Thread _thread;
    private ManualResetEvent _stopEvent;
    private bool _running;

    /// <summary>基线是否已经建立（没有基线时只记录、不报事件）。</summary>
    private volatile bool _baselineReady;

    /// <summary>发现设备变化。<b>在检测线程上触发</b>，回调里的异常会被吞掉。</summary>
    public event Action<DeviceEvent> Changed;

    /// <summary>现在是否在轮询。</summary>
    public bool IsRunning
    {
        get { lock (_gate) return _running; }
    }

    /// <summary>开始检测：后台线程立刻扫一遍只建立基线（不报已有设备），之后每 2.5 秒一轮。</summary>
    public void Start()
    { using (Watching.Common.Trace.Enter("DeviceEvent.Start")) {
        lock (_gate)
        {
            if (_running) return;
            _running = true;
            _stopEvent = new ManualResetEvent(false);
            _baselineReady = false;

            _thread = new Thread(Loop)
            {
                IsBackground = true,          // 后台线程：服务端退出时绝不拦住进程
                Name = "watching-device-watch"
            };

            try
            {
                // 基线扫描（第一次枚举磁盘可能要几百毫秒）放在线程里做，Start() 立刻返回，
                // 不会拖慢服务端启动；这一轮只记下「现在插着什么」，一个事件都不报。
                _thread.Start();
                Log.Write("[设备] 已开始检测 U 盘 / USB 设备接入（每 " +
                          (PollIntervalMs / 1000.0).ToString("0.0") + " 秒一轮）");
            }
            catch (Exception ex)
            {
                _running = false;
                Log.Error("[设备] 启动检测线程失败", ex);
            }
        }
    } }

    /// <summary>停止检测并回收线程（服务端关闭时调用，不留后台线程）。</summary>
    public void Stop()
    { using (Watching.Common.Trace.Enter("DeviceEvent.Stop")) {
        Thread thread;
        ManualResetEvent stop;

        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            thread = _thread;
            _thread = null;
            stop = _stopEvent;
            _stopEvent = null;

            // 叫醒正在 WaitOne 的线程，让它立刻退出
            try { if (stop != null) stop.Set(); } catch { }
        }

        bool joined = true;
        if (thread != null && thread != Thread.CurrentThread)
        {
            try { joined = thread.Join(2000); }
            catch (Exception ex)
            {
                joined = false;
                Log.Write("[设备] 等待检测线程退出时出错（忽略）：" + ex.Message);
            }

            if (!joined) Log.Write("[设备] 检测线程没在 2 秒内退出（后台线程，不拦退出）");
        }

        // 只有线程确实退出了才释放句柄：否则它可能正卡在 WaitOne 里，释放会让它抛异常
        if (joined) { try { if (stop != null) stop.Dispose(); } catch { } }
    } }

    public void Dispose() { using (Watching.Common.Trace.Enter("DeviceEvent.Dispose")) { Stop(); } }

    // ==================== 轮询 ====================

    private void Loop()
    {
        try
        {
            var stop = _stopEvent;
            if (stop == null) return;

            // 第一轮马上跑（只建基线，不报事件），之后每 PollIntervalMs 一轮。
            // 注意每轮结束都要 WaitOne 一次：轮询出错时也不能空转刷 CPU。
            while (!stop.WaitOne(0))
            {
                bool report = _baselineReady;
                bool ok;

                try
                {
                    ok = PollOnce(report);
                }
                catch (Exception ex)
                {
                    Log.Error("[设备] 轮询失败（已忽略，继续下一轮）", ex);
                    ok = false;
                }

                // 基线那一轮如果没成功，这一轮只当基线用：别把老设备当成「刚接入」
                if (!report && ok) _baselineReady = true;

                if (stop.WaitOne(PollIntervalMs)) break;      // 等下一轮；被 Stop 叫醒就退出
            }
        }
        catch (Exception ex)
        {
            Log.Error("[设备] 检测线程退出", ex);
        }
    }

    /// <summary>扫一遍磁盘和注册表。返回本轮是否完整成功（失败的那部分不能拿来当基线）。</summary>
    private bool PollOnce(bool report)
    { using (Watching.Common.Trace.Enter("DeviceEvent.PollOnce")) {
        bool ok = true;
        var events = new List<DeviceEvent>(4);

        try
        {
            ScanDrives(report, events);
        }
        catch (Exception ex)
        {
            ok = false;
            Log.Error("[设备] 扫描移动存储失败", ex);
        }

        try
        {
            ScanUsbDevices(report, events);
        }
        catch (Exception ex)
        {
            ok = false;
            Log.Error("[设备] 扫描 USB 设备失败", ex);
        }

        if (report)
        {
            foreach (var ev in events) Raise(ev);
        }

        return ok;
    } }

    /// <summary>触发事件：订阅方（服务端广播）出问题也不能让检测线程挂掉。</summary>
    private void Raise(DeviceEvent ev)
    { using (Watching.Common.Trace.Enter("DeviceEvent.Raise")) {
        try
        {
            var handler = Changed;
            if (handler != null) handler(ev);
        }
        catch (Exception ex)
        {
            Log.Error("[设备] 处理设备事件失败", ex);
        }
    } }

    // ==================== U 盘（移动存储） ====================

    /// <summary>
    /// 枚举移动存储：新增盘符 = 接入，消失的盘符 = 拔出。
    /// 空读卡器槽位也会报 Removable，但没插卡时 IsReady=false、容量 0，这里跳过，所以不会误报。
    /// </summary>
    private void ScanDrives(bool report, List<DeviceEvent> events)
    { using (Watching.Common.Trace.Enter("DeviceEvent.ScanDrives")) {
        var current = new Dictionary<string, DriveSnapshot>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    // 只要真正的移动存储：U 盘 / 移动硬盘 / 读卡器里的卡
                    if (drive.DriveType != DriveType.Removable) continue;

                    // 没插卡 / 刚插入还没挂载好：先不算接入（下一轮就绪了再报）
                    if (!drive.IsReady) continue;

                    long total = drive.TotalSize;
                    if (total <= 0) continue;

                    string letter = DriveLetter(drive.Name);
                    if (letter.Length == 0) continue;

                    current[letter] = new DriveSnapshot
                    {
                        Label = SafeVolumeLabel(drive),
                        TotalBytes = total,
                        FreeBytes = SafeFreeSpace(drive)
                    };
                }
                catch (Exception ex)
                {
                    // 单个盘读不到（权限/坏盘/刚拔掉）不影响其它盘
                    Log.Write("[设备] 读取磁盘信息失败（忽略）：" + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("[设备] 枚举磁盘失败", ex);
        }

        if (report)
        {
            foreach (var pair in current)
            {
                if (_drives.ContainsKey(pair.Key)) continue;

                events.Add(new DeviceEvent
                {
                    Kind = DeviceNotice.KindUsbDrive,
                    Action = DeviceNotice.ActionArrived,
                    Letter = pair.Key,
                    Label = pair.Value.Label,
                    Name = pair.Value.Label,
                    TotalBytes = pair.Value.TotalBytes,
                    FreeBytes = pair.Value.FreeBytes
                });
            }

            foreach (var pair in _drives)
            {
                if (current.ContainsKey(pair.Key)) continue;

                events.Add(new DeviceEvent
                {
                    Kind = DeviceNotice.KindUsbDrive,
                    Action = DeviceNotice.ActionRemoved,
                    Letter = pair.Key,
                    Label = pair.Value.Label,
                    Name = pair.Value.Label
                });
            }
        }

        // 整体替换：这一轮的结果就是下一轮的「已知」
        _drives.Clear();
        foreach (var pair in current) _drives[pair.Key] = pair.Value;
    } }

    /// <summary><c>F:\</c> → <c>F:</c>（DriveInfo.Name 带尾部反斜杠）。</summary>
    private static string DriveLetter(string driveName)
    { using (Watching.Common.Trace.Enter("DeviceEvent.DriveLetter")) {
        string text = (driveName ?? "").Trim().TrimEnd('\\', '/');
        if (text.Length != 2 || text[1] != ':') return "";
        return text.ToUpperInvariant();
    } }

    private static string SafeVolumeLabel(DriveInfo drive)
    { using (Watching.Common.Trace.Enter("DeviceEvent.SafeVolumeLabel")) {
        try
        {
            string label = drive.VolumeLabel;
            return string.IsNullOrWhiteSpace(label) ? "" : label.Trim();
        }
        catch
        {
            return "";   // 没卷标 / 读不到：不显示卷标，不影响提示
        }
    } }

    private static long SafeFreeSpace(DriveInfo drive)
    { using (Watching.Common.Trace.Enter("DeviceEvent.SafeFreeSpace")) {
        try { return drive.AvailableFreeSpace; } catch { return 0; }
    } }

    // ==================== USB 设备（注册表） ====================

    /// <summary>
    /// 枚举 <c>Enum\USB</c> 下的设备实例：新出现的实例 = 新接入，消失的实例 = 拔出。
    /// 设备名只对「新出现/基线」的键读一次，之后复用缓存，所以每轮的注册表读取量很小。
    /// </summary>
    private void ScanUsbDevices(bool report, List<DeviceEvent> events)
    { using (Watching.Common.Trace.Enter("DeviceEvent.ScanUsbDevices")) {
        var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool incomplete = false;      // 这一轮有键读不到 → 不报「拔出」，免得误报

        try
        {
            using (var usb = Registry.LocalMachine.OpenSubKey(UsbEnumKeyPath, false))
            {
                if (usb == null)
                {
                    // 极少数机器上这个键不可读（组策略/权限收紧）：记一次日志，本轮跳过，
                    // 不动基线（否则会把所有设备当成「拔出了」）
                    Log.Write("[设备] 读不到 " + UsbEnumKeyPath + "，USB 设备检测本轮跳过");
                    return;
                }

                foreach (var deviceKeyName in SafeSubKeyNames(usb, ref incomplete))
                {
                    if (IsNoiseDeviceKey(deviceKeyName)) continue;

                    using (var deviceKey = SafeOpenSubKey(usb, deviceKeyName, ref incomplete))
                    {
                        if (deviceKey == null) continue;

                        foreach (var instanceName in SafeSubKeyNames(deviceKey, ref incomplete))
                        {
                            string id = deviceKeyName + "\\" + instanceName;

                            string name;
                            if (!_usbDevices.TryGetValue(id, out name))
                                name = ReadDeviceName(deviceKey, instanceName, id, ref incomplete);

                            if (string.IsNullOrEmpty(name)) name = "USB\\" + id;
                            current[id] = name;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("[设备] 读取 USB 设备列表失败", ex);
            return;      // 整体失败：保持旧基线，不报任何事件
        }

        if (report)
        {
            foreach (var pair in current)
            {
                if (_usbDevices.ContainsKey(pair.Key)) continue;

                events.Add(new DeviceEvent
                {
                    Kind = DeviceNotice.KindUsbDevice,
                    Action = DeviceNotice.ActionArrived,
                    Name = pair.Value
                });
            }

            if (!incomplete)
            {
                foreach (var pair in _usbDevices)
                {
                    if (current.ContainsKey(pair.Key)) continue;

                    events.Add(new DeviceEvent
                    {
                        Kind = DeviceNotice.KindUsbDevice,
                        Action = DeviceNotice.ActionRemoved,
                        Name = pair.Value
                    });
                }
            }
        }

        _usbDevices.Clear();
        foreach (var pair in current) _usbDevices[pair.Key] = pair.Value;
    } }

    /// <summary>
    /// 过滤掉不是「用户插了个新设备」的键：
    ///   <c>ROOT_HUBxx</c> —— 根集线器（一直在，不是新接入的）；
    ///   <c>*&amp;MI_xx</c> —— 复合设备的接口节点（同一个物理设备会冒出好几个，报一次就够）。
    /// </summary>
    private static bool IsNoiseDeviceKey(string deviceKeyName)
    { using (Watching.Common.Trace.Enter("DeviceEvent.IsNoiseDeviceKey")) {
        if (string.IsNullOrEmpty(deviceKeyName)) return true;
        if (deviceKeyName.StartsWith("ROOT_HUB", StringComparison.OrdinalIgnoreCase)) return true;
        if (deviceKeyName.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    } }

    /// <summary>
    /// 拿设备友好名：
    ///   1. 实例键的 <c>FriendlyName</c>（用户在设备管理器里改过名，或 INF 提供友好名）；
    ///   2. <c>DeviceDesc</c> 里分号后面那段（<c>@usbhub.inf,%device%;USB 大容量存储设备</c> → <c>USB 大容量存储设备</c>）；
    ///   3. 都没有 → PnP 设备 ID（<c>USB\VID_xxxx&amp;PID_yyyy\实例</c>）。
    /// </summary>
    private static string ReadDeviceName(RegistryKey deviceKey, string instanceName, string fallbackId, ref bool incomplete)
    { using (Watching.Common.Trace.Enter("DeviceEvent.ReadDeviceName")) {
        try
        {
            using (var instance = deviceKey.OpenSubKey(instanceName, false))
            {
                if (instance != null)
                {
                    string friendly = TrimName(instance.GetValue("FriendlyName") as string);
                    if (friendly.Length > 0) return friendly;

                    string desc = instance.GetValue("DeviceDesc") as string;
                    string text = TrimName(AfterSemicolon(desc));
                    if (text.Length > 0) return text;
                }
            }
        }
        catch (Exception ex)
        {
            incomplete = true;
            Log.Write("[设备] 读设备名失败（" + fallbackId + "）：" + ex.Message);
        }

        return TrimName("USB\\" + fallbackId);
    } }

    /// <summary>
    /// <c>@usbhub.inf,%device%;USB 大容量存储设备</c> → <c>USB 大容量存储设备</c>。
    /// 没有分号的（老驱动直接写人话）原样返回。
    /// </summary>
    private static string AfterSemicolon(string raw)
    { using (Watching.Common.Trace.Enter("DeviceEvent.AfterSemicolon")) {
        if (string.IsNullOrEmpty(raw)) return "";
        int index = raw.LastIndexOf(';');
        if (index < 0) return raw.Trim();
        if (index + 1 >= raw.Length) return raw.Trim();      // 分号在结尾，退回原文
        return raw.Substring(index + 1).Trim();
    } }

    private static string TrimName(string text)
    { using (Watching.Common.Trace.Enter("DeviceEvent.TrimName")) {
        if (string.IsNullOrEmpty(text)) return "";
        text = text.Trim();
        if (text.Length > MaxNameLength) text = text.Substring(0, MaxNameLength - 1) + "…";
        return text;
    } }

    private static string[] SafeSubKeyNames(RegistryKey key, ref bool incomplete)
    { using (Watching.Common.Trace.Enter("DeviceEvent.SafeSubKeyNames")) {
        try
        {
            return key.GetSubKeyNames();
        }
        catch (Exception ex)
        {
            incomplete = true;
            Log.Write("[设备] 枚举注册表子键失败（忽略）：" + ex.Message);
            return Array.Empty<string>();
        }
    } }

    private static RegistryKey SafeOpenSubKey(RegistryKey parent, string name, ref bool incomplete)
    { using (Watching.Common.Trace.Enter("DeviceEvent.SafeOpenSubKey")) {
        try
        {
            return parent.OpenSubKey(name, false);
        }
        catch (Exception ex)
        {
            incomplete = true;
            Log.Write("[设备] 打开注册表子键 " + name + " 失败（忽略）：" + ex.Message);
            return null;
        }
    } }

    /// <summary>一个移动存储的已知状态。</summary>
    private sealed class DriveSnapshot
    {
        public string Label { get; set; }
        public long TotalBytes { get; set; }
        public long FreeBytes { get; set; }
    }
}

// TracePatch:done
