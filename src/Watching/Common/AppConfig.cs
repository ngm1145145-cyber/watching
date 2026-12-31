using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Watching.Common;

/// <summary>服务端设置，保存在 %AppData%\Watching\config.json。</summary>
public sealed class AppConfig
{
    /// <summary>程序版本号（握手、自动发现公告、Release 说明都用它，改版本只改这里）。</summary>
    public const string AppVersion = "1.0.16";

    /// <summary>监听端口。</summary>
    public int Port { get; set; } = 8899;

    /// <summary>最大帧率。</summary>
    public int Fps { get; set; } = 20;

    /// <summary>JPEG 画质 20-95（越高越清晰、流量越大）。</summary>
    public int Quality { get; set; } = 75;

    /// <summary>
    /// 发送给客户端的最大宽度（0 = 原始分辨率）。
    /// 上限放到 7680：4K/8K 显示器也能按原始分辨率发送，想要更清晰就调大它。
    /// 注意：只有「屏幕本身比这个值宽」时调大才有意义。
    /// </summary>
    public int MaxWidth { get; set; } = 1600;

    /// <summary>是否允许客户端远程控制鼠标键盘（默认关闭）。</summary>
    public bool RemoteControlEnabled { get; set; }

    /// <summary>是否允许客户端请求执行命令（默认关闭）。</summary>
    public bool AllowRemoteExec { get; set; }

    /// <summary>
    /// 已经确认过、被永久信任的客户端 IP 列表（**按设备信任**：每台机器第一次要确认一次）。
    /// 关掉 AllowRemoteExec 会清空它。
    /// </summary>
    public List<string> ExecTrustedClients { get; set; } = new List<string>();

    /// <summary>客户端「命令」窗口的历史记录（只客户端用，最新在前，最多 30 条）。</summary>
    public List<string> ExecHistory { get; set; } = new List<string>();

    // ---------------- 文件浏览 / 下载（#26 #27 #28 #29 #33） ----------------

    /// <summary>
    /// 是否允许客户端浏览这台电脑的文件（默认 **false**：隐私优先，必须由本机用户在设置里显式打开）。
    /// 打开后每台设备第一次请求时还要在本机弹窗确认一次（见 <see cref="FileTrustedClients"/>）。
    /// </summary>
    public bool AllowFileAccess { get; set; }

    /// <summary>
    /// 已经确认过、被永久信任可以浏览本机文件的客户端 IP 列表（**按设备信任**，和 ExecTrustedClients 一个套路）。
    /// 关掉 AllowFileAccess 会清空它。
    /// </summary>
    public List<string> FileTrustedClients { get; set; } = new List<string>();

    /// <summary>
    /// 文件访问是否只读（默认 true，而且当前版本**恒为 true**）。
    /// 字段先留着：#33 只做「看 + 下载」，删除/写入/上传一律没有实现，
    /// 将来真要放开写操作时再由这个开关来挡。
    /// </summary>
    public bool FileReadOnly { get; set; } = true;

    // ---------- #16 任务管理器 / 窗口管理器（服务端进程 + 窗口，默认关闭） ----------

    /// <summary>
    /// 是否允许客户端远程使用「任务管理器」（列进程 / 结束进程 / 切换前台 / 最小化）。
    /// 默认 **false**：能结束进程 = 能把这台电脑上的程序全关掉，必须由本机用户显式打开。
    /// 打开后每台设备第一次请求时还要在本机弹窗确认一次（见 <see cref="TaskTrustedClients"/>）。
    /// </summary>
    public bool AllowTaskManager { get; set; }

    /// <summary>
    /// 是否允许客户端远程使用「窗口管理器」（列顶层窗口 / 置顶 / 移动 / 显示隐藏 / 关闭 / 切换）。
    /// 默认 **false**；同样按设备首次确认（见 <see cref="WindowTrustedClients"/>）。
    /// </summary>
    public bool AllowWindowManager { get; set; }

    /// <summary>
    /// 已经确认过、被永久信任可以使用任务管理器的客户端 IP 列表
    /// （**按设备信任**，和 ExecTrustedClients / FileTrustedClients 一个套路）。
    /// 关掉 AllowTaskManager 会清空它。
    /// </summary>
    public List<string> TaskTrustedClients { get; set; } = new List<string>();

    /// <summary>已经确认过、被永久信任可以使用窗口管理器的客户端 IP 列表。关掉总开关会清空。</summary>
    public List<string> WindowTrustedClients { get; set; } = new List<string>();

    /// <summary>客户端连接是否需要访问密码。</summary>
    public bool AccessPasswordEnabled { get; set; }

    /// <summary>客户端连接密码（仅在启用时使用）。</summary>
    public string AccessPassword { get; set; }

    /// <summary>是否开机自动启动服务端。</summary>
    public bool AutoStart { get; set; }

    /// <summary>是否启用局域网自动发现（UDP 广播，客户端不用手填 IP）。</summary>
    public bool DiscoveryEnabled { get; set; } = true;

    /// <summary>是否对完全没变化的画面跳过重复帧（省流量）。</summary>
    public bool SkipUnchangedFrames { get; set; } = true;

    /// <summary>
    /// 是否启用增量传输（只发变化的 128×128 分块）。
    /// 默认开启；关掉后每帧都发整帧 —— 画面不会有任何残影风险，代价是流量大很多
    /// （整帧约 100–250KB/帧，同时服务端也不用做分块比对）。
    /// </summary>
    public bool DeltaEnabled { get; set; } = true;

    /// <summary>
    /// 在线升级的更新源：gitee（默认）/ github / auto（两家都查，取版本号高的）。
    /// 缺省或非法值都按 gitee 处理（<see cref="UpdateChecker.NormalizeSource"/>）。
    /// </summary>
    public string UpdateSource { get; set; } = "gitee";

    // ---------------- 自动录屏（服务端只录，客户端才看）----------------

    /// <summary>是否启用自动录屏（默认关闭：隐私优先，必须由用户显式打开）。</summary>
    public bool AutoRecord { get; set; }

    /// <summary>没有客户端在看时，录制用的抓屏帧率（默认 5fps，CPU 约 30% 单核）。</summary>
    public int RecordIdleFps { get; set; } = 5;

    /// <summary>
    /// 录制画面的 JPEG 画质（只影响无人观看时自己编码的那路）。
    ///
    /// **#11 默认值从 60 改成 50**（体积优先）：实测同一张未压缩桌面 1366×768，
    /// q60=122.7KB、q50=108.3KB（−12%）、q40=95.5KB（−22%）。画质 50 在桌面文字上
    /// 还能看清，肉眼差别很小；介意清晰度的老用户可以在设置里调回 60（配置文件里已有
    /// 这个字段的老配置**不会**被悄悄改掉，默认值只对新装/缺字段生效）。
    /// </summary>
    public int RecordQuality { get; set; } = 50;

    /// <summary>
    /// 自适应画质用的低画质值：比 <see cref="RecordQuality"/> 低 10，最低 20。
    /// 见 <see cref="RecordAdaptiveQuality"/>。
    /// </summary>
    [JsonIgnore]
    public int RecordQualityLow => Compat.Clamp(RecordQuality - 10, 20, 95);

    // ---------------- 录屏体积优化（#11） ----------------

    /// <summary>
    /// 录制画面宽度上限（#11 录屏体积优化的**第一大因素**）：
    ///   0  = 跟随「发送宽度」<see cref="MaxWidth"/>（默认，客户端看到的宽度就是录下来的宽度）
    ///   -1 = 不缩放，按屏幕原始分辨率录（老行为，最费空间）
    ///   其它 = 等比缩到这个宽度（只缩不放）
    ///
    /// 依据：MJPEG 每帧都是一张完整 JPEG，体积几乎跟像素数成正比。实测同一张桌面：
    /// 原生 1366×768 → q60 122.7KB；缩到 ×0.833（≈1920→1600）→ 85.2KB（−30%）；
    /// 缩到 ×0.667（≈1920→1280）→ 56.2KB（−54%）。
    /// </summary>
    public int RecordMaxWidth { get; set; }

    /// <summary>
    /// 自适应画质（#11）：画面只有很小一块在动（时钟、光标、进度条）时，
    /// 用 <see cref="RecordQualityLow"/> 编码这一帧（变化面积 ≤ 2% 时触发）。
    ///
    /// 为什么只能这么做：MJPEG 每帧必须是**完整** JPEG（客户端按帧解码、.idx 也按
    /// SOI..EOI 定位），没法只写变化区域，所以「只改一小块」只能靠整帧降画质来省。
    /// 实测小改动时 q50→q40 约省 12%（整帧重编，静态区域同样被压）。
    /// 代价：这些帧的静态区域比正常帧略糊，回放时可能看出轻微画质跳动 —— 关了就跟以前一样。
    /// </summary>
    public bool RecordAdaptiveQuality { get; set; } = true;

    /// <summary>
    /// 静止降帧率（#11）：连续 <c>ScreenRecorder.IdleDownshiftAfterMs</c>（20 秒）没有写出
    /// 任何一帧时，采样帧率从 <see cref="RecordIdleFps"/> 降到 1fps；一旦检测到变化立刻回满。
    /// 主要收益是 CPU（1080p BitBlt 一次 30~60ms，5fps 空转就是白烧半个核），
    /// 顺带减少缩略图噪声造成的「误判帧」，体积上省得不多（0~5%）。
    /// </summary>
    public bool RecordIdleDownshift { get; set; } = true;

    /// <summary>
    /// 变化阈值（#11）：64×36 缩略图（6912 字节）里有多少字节变了才算「画面真的变了」。
    /// 默认 32 ≈ 0.46% 画面（约 100×100 屏幕像素）；原来是写死的 24（0.35%）。
    /// 调大 = 更保守地写帧（更省空间，可能漏掉很小的改动）；调小 = 更灵敏（更费空间）。
    /// 注意：光标闪烁、任务栏时钟这类几百像素的改动本来就够不到这个阈值。
    /// </summary>
    public int RecordChangeThreshold { get; set; } = 32;

    /// <summary>是否同时录 MP4（H.264 + AAC，手机/微信能播）。需要 ffmpeg。</summary>
    public bool RecordMp4 { get; set; }


    /// <summary>MP4 画质（CRF 16~34，越小越清晰、文件越大）。</summary>
    public int RecordMp4Crf { get; set; } = 23;


    /// <summary>录屏总容量上限（GB），超出删最旧。</summary>
    public int RecordMaxGB { get; set; } = 10;   // 默认 10GB（取消缩放后体积变大）

    /// <summary>录屏保留天数（0 = 不按天数清理，只按容量）。</summary>
    public int RecordKeepDays { get; set; } = 7;


    /// <summary>旧字段（等价于 RecordFolders[0]，仅用于兼容老配置；空则用程序目录 recordings）。</summary>
    public string RecordFolder { get; set; }

    /// <summary>
    /// 录屏文件夹列表（#1）：第一个是主文件夹，后面是备用（可多个）。
    /// 每项各自有容量上限；主文件夹满了用备用，全部满了覆盖最旧的。
    /// 为空表示用「程序目录\recordings」（容量上限 RecordMaxGB）。
    /// </summary>
    public List<RecordFolderSpec> RecordFolders { get; set; } = new List<RecordFolderSpec>();

    /// <summary>
    /// 是否启用「动态判定」：只有画面变化超过阈值才写帧（省空间）。
    /// 关掉 = 不管画面动没动，都按录制帧率写帧（不会出现「画面在动却判定没变化」的问题，代价是体积大）。
    /// </summary>
    public bool RecordMotionDetect { get; set; } = true;

    /// <summary>每段录多久（分钟）：到点自动切新段（默认 5 分钟，循环录屏）。</summary>
    public int RecordSegmentMinutes { get; set; } = 5;

    /// <summary>只保留最近多少分钟的录屏（0 = 不按时间清理，只按容量上限）。</summary>
    public int RecordKeepMinutes { get; set; }

    /// <summary>录屏时是否同时录麦克风声音（默认关闭：隐私优先）。</summary>
    public bool RecordMicAudio { get; set; }

    /// <summary>录制用的麦克风设备序号（-1 = 系统默认）。</summary>
    public int RecordMicDevice { get; set; } = -1;

    /// <summary>客户端监听声音时默认使用的麦克风设备序号（-1 = 跟随录制设置）。</summary>
    public int ListenMicDevice { get; set; } = -1;

    /// <summary>
    /// 是否同时采集**系统声音**（这台电脑正在播放的声音，WASAPI Loopback）。
    ///
    /// 默认 **true**：服务端启动就自动开着，不需要用户去设置里勾（客户端听实时流、
    /// 录屏写 .wav 边车 / MP4 都自动带上它）。关掉后录屏与实时都只有麦克风。
    /// 采集的是「默认播放设备」；默认设备变了 30 秒内会自动切过去。
    /// </summary>
    public bool CaptureSystemAudio { get; set; } = true;

    // ---------------- 对讲（#19：客户端说 → 服务端听） ----------------

    /// <summary>
    /// 是否允许客户端对讲（客户端麦克风 → 这台电脑）。默认 **false**：隐私优先，
    /// 必须在「设置 → 对讲」里显式打开，服务端才开始接收上行声音。
    /// </summary>
    public bool AllowClientTalk { get; set; }

    /// <summary>网络拥塞时是否自动降画质/帧率（保证流畅不卡）。</summary>
    public bool AdaptiveQuality { get; set; } = true;

    /// <summary>是否把鼠标光标画进画面（Windows 抓屏默认不含光标，不开客户端就看不到鼠标）。</summary>
    public bool DrawCursor { get; set; } = true;

    /// <summary>客户端上次连接的地址（方便下次直接连）。</summary>
    public string LastHost { get; set; }

    /// <summary>客户端上次连接的端口。</summary>
    public int LastPort { get; set; } = 8899;

    /// <summary>客户端上次使用的访问密码。</summary>
    public string LastAccessPassword { get; set; }

    /// <summary>设置窗口密码的 PBKDF2 哈希（Base64）。</summary>
    public string PasswordHash { get; set; }

    /// <summary>密码盐（Base64）。</summary>
    public string PasswordSalt { get; set; }

    /// <summary>是否已设置过密码。</summary>
    [JsonIgnore]
    public bool HasPassword => !string.IsNullOrEmpty(PasswordHash) && !string.IsNullOrEmpty(PasswordSalt);

    /// <summary>客户端连接是否真的需要密码。</summary>
    [JsonIgnore]
    public bool AccessControlActive => AccessPasswordEnabled && !string.IsNullOrEmpty(AccessPassword);

    /// <summary>校验客户端访问密码（恒定时间比较，避免时序侧信道）。</summary>
    public bool CheckAccessPassword(string candidate)
    { using (Watching.Common.Trace.Enter("AppConfig.CheckAccessPassword")) {
        if (!AccessControlActive) return true;
        if (candidate == null) return false;
        var a = System.Text.Encoding.UTF8.GetBytes(candidate);
        var b = System.Text.Encoding.UTF8.GetBytes(AccessPassword);
        if (a.Length != b.Length) return false;
        return Compat.FixedTimeEquals(a, b);
    } }

    // ---------- 持久化 ----------

    private static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Watching");

    private static string _pathOverride;

    public static string ConfigPath => _pathOverride ?? Path.Combine(Dir, "config.json");

    /// <summary>用 --config 指定配置文件位置（用于多实例 / 隔离测试）。</summary>
    public static void SetPath(string path)
    { using (Watching.Common.Trace.Enter("AppConfig.SetPath")) {
        if (!string.IsNullOrWhiteSpace(path)) _pathOverride = path;
    } }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static AppConfig _current;

    public static AppConfig Load()
    { using (Watching.Common.Trace.Enter("AppConfig.Load")) {
        if (_current != null) return _current;
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts);
                if (cfg != null)
                {
                    cfg.Normalize();
                    _current = cfg;
                    return _current;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write("读取配置失败，使用默认值：" + ex.Message);
        }
        _current = new AppConfig();
        return _current;
    } }

    public void Normalize()
    { using (Watching.Common.Trace.Enter("AppConfig.Normalize")) {
        Port = Compat.Clamp(Port, 1, 65535);
        Fps = Compat.Clamp(Fps, 1, 60);
        Quality = Compat.Clamp(Quality, 20, 95);
        MaxWidth = MaxWidth <= 0 ? 0 : Compat.Clamp(MaxWidth, 320, 7680);

        // 录屏体积相关（#11）：字段可能是老的 config.json 里没有的，
        // 那种情况走属性初始值（RecordQuality=50 / 阈值=32 / 自适应=开 ...），这里只做越界夹取。
        RecordQuality = Compat.Clamp(RecordQuality, 20, 95);
        RecordIdleFps = Compat.Clamp(RecordIdleFps, 1, 60);   // #10 MJPEG 自己封顶 30，MP4 可到 60
        // 录制宽度：-1 = 原始、0 = 跟随发送宽度，这两个特殊值保留，其它夹到合理范围
        if (RecordMaxWidth != -1 && RecordMaxWidth != 0)
            RecordMaxWidth = Compat.Clamp(RecordMaxWidth, 320, 7680);
        // 阈值下限 8（再小等于每帧都写）、上限 1728（缩略图的 25%，再大等于永不写）
        RecordChangeThreshold = Compat.Clamp(RecordChangeThreshold, 8, 1728);

        // 在线升级的更新源：只接受 gitee / github / auto，其它一律回退 gitee
        UpdateSource = UpdateChecker.NormalizeSource(UpdateSource);

        // 文件访问先只读：即使有人手改了 config.json 写成 false，也强制回 true
        FileReadOnly = true;
        if (FileTrustedClients == null) FileTrustedClients = new List<string>();
        // 总开关关着就别留着信任（和远程命令一致）
        if (!AllowFileAccess) FileTrustedClients.Clear();

        // #16 任务管理器 / 窗口管理器：同样「总开关关着就别留着信任」
        if (TaskTrustedClients == null) TaskTrustedClients = new List<string>();
        if (!AllowTaskManager) TaskTrustedClients.Clear();
        if (WindowTrustedClients == null) WindowTrustedClients = new List<string>();
        if (!AllowWindowManager) WindowTrustedClients.Clear();
    } }

    public void Save()
    { using (Watching.Common.Trace.Enter("AppConfig.Save")) {
        try
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch (Exception ex)
        {
            Log.Write("保存配置失败：" + ex.Message);
        }
    } }
/// <summary>一个录屏文件夹（路径 + 该文件夹自己的容量上限）。</summary>
public sealed class RecordFolderSpec
{
    /// <summary>文件夹完整路径。</summary>
    public string Path { get; set; }

    /// <summary>这个文件夹最多占多少 GB（0.1 起步）。</summary>
    public double MaxGB { get; set; } = 2;
}
}

// TracePatch:done
