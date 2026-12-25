using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Watching.Common;

namespace Watching.Server;

/// <summary>服务端总控：抓屏流管理、客户端登记、全局设置广播。</summary>
public sealed class ServerHost : IDisposable
{
    private readonly AppConfig _config;
    private readonly CaptureHub _hub = new();
    private readonly NetServer _net;
    private readonly ConcurrentDictionary<string, ClientConnection> _clients = new();
    private readonly object _settingsGate = new();

    private int _quality;
    private int _fps;
    private int _maxWidth;
    private bool _remote;

    public event Action Changed;

    public AppConfig Config => _config;
    public int Port => _config.Port;
    public CaptureHub Hub => _hub;
    public bool IsRunning { get; private set; }

    public int Quality { get { lock (_settingsGate) return _quality; } }
    public int Fps { get { lock (_settingsGate) return _fps; } }
    public int MaxWidth { get { lock (_settingsGate) return _maxWidth; } }
    public bool RemoteControlEnabled { get { lock (_settingsGate) return _remote; } }

    public int ClientCount => _clients.Count;

    private DiscoveryService _discovery;

    /// <summary>局域网自动发现服务（UDP），可能为空（端口被占等情况）。</summary>
    public DiscoveryService Discovery => _discovery;
    public bool DiscoveryRunning => _discovery?.IsRunning == true;

    public ServerHost(AppConfig config)
    {
        _config = config;

        // #16：任务管理器服务要在别的初始化之前建好（它只依赖 _windows，没有副作用）
        _tasks = new TaskService(_windows);

        _quality = config.Quality;
        _fps = config.Fps;
        _maxWidth = config.MaxWidth;
        _remote = config.RemoteControlEnabled;
        _hub.DrawCursor = config.DrawCursor;
        CaptureEngine.GlobalDeltaEnabled = config.DeltaEnabled;

        // 自动录屏：默认关闭；打开后录制线程常驻（BelowNormal 优先级，写盘不阻塞抓屏）
        // 录屏器「总是」创建：没开录制时客户端照样能看/删历史录屏，但 CaptureEnabled=false 一帧也不收。
        try
        {
            var recordFolder = string.IsNullOrWhiteSpace(config.RecordFolder) ? null : config.RecordFolder.Trim();
            _recorder = new ScreenRecorder(recordFolder, Math.Max(30, config.Fps));
            _recorder.CaptureEnabled = config.AutoRecord;
            _recorder.SegmentMinutes = config.RecordSegmentMinutes;
            _recorder.Configure(config.RecordMaxGB, config.RecordKeepMinutes, config.RecordKeepDays);

            // 顺序很重要：必须先按 RecordFolders 定好文件夹，再开采集。
            // 以前这里只用了旧的单字段 config.RecordFolder，用户在设置里配的文件夹要等
            // Start() 里的 ApplyRecordingSettings() 才生效，于是开机自动录屏的第一段会落在
            // 默认目录（exe\recordings），看起来就是「启动前就改好文件夹了却还录到老地方」。
            _recorder.SetFolders(RecordingFolderSpecs());
            Log.Write("[录屏] 启动时录屏文件夹：" + _recorder.Folder);

            // (#11 优化录屏体积) 体积参数先设好：宽度上限 / 画质 / 自适应画质 / 静止降帧 / 变化阈值。
            // 设置窗口保存后 ApplyRecordingSettings() 会再调一次，改完立刻生效不用重启。
            ApplyIdleRecordingSettings();
            Log.Write("[录屏] 体积参数：" +
                      "宽度上限=" + (RecordWidth() > 0 ? RecordWidth() + "px" : "原始分辨率") +
                      "，画质=" + _config.RecordQuality +
                      (_config.RecordAdaptiveQuality ? "（小改动降到 " + _config.RecordQualityLow + "）" : "") +
                      "，变化阈值=" + _config.RecordChangeThreshold +
                      "，静止降帧=" + (_config.RecordIdleDownshift ? "开" : "关"));

            if (config.AutoRecord)
            {
                _recorder.EnforceRetention(config.RecordMaxGB, config.RecordKeepMinutes, config.RecordKeepDays);
                // 有人看也要 5fps：让抓屏引擎每 200ms 产出整帧，发送链路会顺手交给录制器
                CaptureEngine.GlobalRecordWanted = true;

                // 没人在看时自己按 5fps 低频抓屏（有人在看就跳过，走上面那条复用整帧的路）
                _recorder.StartIdleCapture(config.RecordIdleFps, config.RecordQuality,
                    () => _hub.StreamCount == 0);
                Log.Write("[录屏] 自动录屏已开启，目录：" + _recorder.Folder);
            }
            else
            {
                Log.Write("[录屏] 自动录屏未开启（不写盘）；历史录屏仍可查看，目录：" + _recorder.Folder);
            }
        }
        catch (Exception ex)
        {
            Log.Write("[录屏] 启动失败：" + ex.Message);
        }
        // 声音：麦克风 + 系统声音（WASAPI 回环）各采各的，再混成一路。
        // 混音器 20ms 一拍常开（缺的那一路当静音），实时和录屏都从它出 ——
        // 这样「系统声音」只要在这一处接进来，录屏和实时观看就自动都带上了。
        _mixer = new AudioMixer();
        _mixer.Mixed += OnMixed;                // 实时监听：麦克风 + 系统声音
        _mixer.RecordMixed += OnRecordMixed;    // 录屏：系统声音 +（勾了「录麦克风」时的）麦克风
        _mixer.RecordMicEnabled = _config.RecordMicAudio;
        _mixer.Start();

        // 麦克风：默认不采集，只有「录屏要声音」或「有客户端在听」时才起
        _mic = new MicCapture();
        _mic.Data += OnMicData;

        // 系统声音：默认开启（用户要求「服务端自动打开，不用去设置里勾」），打不开只记日志
        _sysAudio = new SystemAudioCapture();
        _sysAudio.Data += OnSystemAudioData;

        _net = new NetServer(config, _hub, this);

        // #31 #32：U 盘 / USB 设备接入检测（轮询，零依赖、不需要管理员）。
        // 这里只建对象；真正开始轮询在 Start()，Stop()/Dispose() 里停掉，不留后台线程。
        _devices = new DeviceWatcher();
        _devices.Changed += OnDeviceEvent;

        // 对讲（#19）：默认关闭，先把配置里的开关同步过去
        ApplyTalkSettings();

        // 系统声音（WASAPI 回环）：默认开着，失败也不影响服务端启动
        ApplyAudioSettings();

        RefreshMicState();
    }

    // ==================== 对讲（客户端说 → 服务端听） ====================

    private readonly TalkHub _talk = new();

    /// <summary>对讲中枢：收上行 µ-law → 混音 → 播放到本机扬声器。</summary>
    public TalkHub Talk => _talk;

    /// <summary>设置窗口保存后调用：开/关立刻生效（关掉会断开正在对讲的客户端）。</summary>
    public void ApplyTalkSettings()
    { using (Watching.Common.Trace.Enter("ServerHost.ApplyTalkSettings")) {
        try
        {
            _talk.ApplyOptions(_config.AllowClientTalk);
        }
        catch (Exception ex)
        {
            Log.Write("[对讲] 应用设置失败：" + ex.Message);
        }
    } }

    // ==================== 麦克风 / 系统声音 / 声音监听 ====================

    private readonly MicCapture _mic;
    private readonly SystemAudioCapture _sysAudio;
    private readonly AudioMixer _mixer;
    private readonly AudioHub _audio = new();
    private bool _micFallbackLogged;

    /// <summary>声音分发给所有监听客户端（内容 = 麦克风 + 系统声音的混音）。</summary>
    public AudioHub Audio => _audio;

    /// <summary>麦克风采集器（设备枚举也走它）。</summary>
    public MicCapture Mic => _mic;

    /// <summary>系统声音采集器（WASAPI 回环：这台电脑正在播放的声音）。</summary>
    public SystemAudioCapture SystemAudio => _sysAudio;

    /// <summary>混音器（麦克风 + 系统声音 → 一路 µ-law）。</summary>
    public AudioMixer Mixer => _mixer;

    /// <summary>麦克风每 20ms 一包 → 先进混音器（不直接发/写）。</summary>
    private void OnMicData(byte[] ulaw)
    { using (Watching.Common.Trace.Enter("ServerHost.OnMicData")) {
        _mixer.PushMic(ulaw);
    } }

    /// <summary>系统声音每 20ms 一包 → 进混音器。</summary>
    private void OnSystemAudioData(byte[] ulaw)
    { using (Watching.Common.Trace.Enter("ServerHost.OnSystemAudioData")) {
        _mixer.PushSystem(ulaw);
    } }

    /// <summary>混好的音频 → 实时推给所有监听者（/api/audio）。</summary>
    private void OnMixed(byte[] ulaw)
    { using (Watching.Common.Trace.Enter("ServerHost.OnMixed")) {
        _audio.Publish(ulaw);
    } }

    /// <summary>
    /// 录屏那一份 → 写 WAV 边车（MP4 由 SegmentVideoEncoder 从 WAV 混流）。
    /// 和实时分开是为了隐私：没勾「录屏同时录麦克风」时，就算有客户端在听、麦克风正开着，
    /// 落到磁盘的也只有系统声音。
    /// </summary>
    private void OnRecordMixed(byte[] ulaw)
    { using (Watching.Common.Trace.Enter("ServerHost.OnRecordMixed")) {
        if (_recorder == null || !_config.AutoRecord) return;
        if (!_config.RecordMicAudio && !_config.CaptureSystemAudio) return;
        try { _recorder.WriteAudio(ulaw); } catch { }
    } }

    /// <summary>确保麦克风在某台设备上采集（&lt; 0 表示系统默认）。</summary>
    public bool EnsureMic(int device)
    { using (Watching.Common.Trace.Enter("ServerHost.EnsureMic")) {
        try
        {
            if (device != -1 && device >= MicCapture.DeviceCount) device = -1;
            if (_mic.IsRunning && _mic.CurrentDevice == device) return true;

            if (_mic.Start(device)) return true;

            // 打不开麦克风（这台机器没插麦 / 被别的程序独占）但系统声音能采：
            // 照样让 /api/audio 的客户端接进来 —— 听到的是「只有系统声音」的混音。
            if (_config.CaptureSystemAudio && _sysAudio.CanProvideAudio)
            {
                if (!_micFallbackLogged)
                {
                    _micFallbackLogged = true;
                    Log.Write("[声音] 麦克风打不开，客户端先只听系统声音（录屏不受影响）");
                }
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Log.Write("[声音] 启动麦克风失败：" + ex.Message);
            return false;
        }
    } }

    /// <summary>
    /// 按当前需求决定麦克风要不要开着：
    /// 有监听者 → 必须开；只在录屏要声音 → 用录制设备；两边都不要 → 关掉省 CPU。
    /// 系统声音不走这里：它由 <see cref="ApplyAudioSettings"/> 按配置常开。
    /// </summary>
    public void RefreshMicState()
    { using (Watching.Common.Trace.Enter("ServerHost.RefreshMicState")) {
        try
        {
            bool needForRecording = _config.AutoRecord && _config.RecordMicAudio;
            bool needForListeners = _audio.SubscriberCount > 0;

            if (!needForRecording && !needForListeners)
            {
                if (_mic.IsRunning) _mic.Stop();
                return;
            }

            if (needForListeners) return;      // 监听设备由 /api/audio?dev= 决定
            EnsureMic(_config.RecordMicDevice);
        }
        catch (Exception ex)
        {
            Log.Write("[声音] 刷新麦克风状态失败：" + ex.Message);
        }
    } }

    /// <summary>
    /// 设置窗口保存后调用：系统声音采集开/关立刻生效（不用重启服务端）。
    /// 默认（<see cref="AppConfig.CaptureSystemAudio"/> = true）就是自动开着的。
    /// </summary>
    public void ApplyAudioSettings()
    { using (Watching.Common.Trace.Enter("ServerHost.ApplyAudioSettings")) {
        try
        {
            _mixer.RecordMicEnabled = _config.RecordMicAudio;

            if (_config.CaptureSystemAudio)
            {
                _sysAudio.Start();             // 已经在跑就直接返回，无播设备时它会自己每 5 秒重试
            }
            else
            {
                _sysAudio.Stop();
            }

            Log.Write("[声音] 系统声音采集：" + SystemAudioStatus());
        }
        catch (Exception ex)
        {
            Log.Write("[声音] 应用音频设置失败：" + ex.Message);
        }
    } }

    /// <summary>给设置窗口 / 托盘显示的系统声音状态（一句话）。</summary>
    public string SystemAudioStatus()
    { using (Watching.Common.Trace.Enter("ServerHost.SystemAudioStatus")) {
        try
        {
            if (!_config.CaptureSystemAudio) return "已关闭（设置里关掉了）";
            return _sysAudio.StatusText;
        }
        catch
        {
            return "未知";
        }
    } }

    /// <summary>设置窗口保存后调用：分段/容量/麦克风立刻生效（自动录屏开关仍需重启）。</summary>
    public void ApplyRecordingSettings()
    { using (Watching.Common.Trace.Enter("ServerHost.ApplyRecordingSettings")) {
        try
        {
            if (_recorder != null)
            {
                _recorder.SegmentMinutes = _config.RecordSegmentMinutes;
                _recorder.Configure(_config.RecordMaxGB, _config.RecordKeepMinutes, _config.RecordKeepDays);
                _recorder.SetFolders(RecordingFolderSpecs());   // #1 多文件夹（主 → 备用）

                // 开/关「自动录屏」立刻反映到录制器（托盘那句「录制中」以前不会跟着变，
                // 于是出现「暂停/关掉自动录屏了，托盘还显示正在录屏」）。
                if (_recorder.CaptureEnabled != _config.AutoRecord)
                {
                    _recorder.CaptureEnabled = _config.AutoRecord;
                    CaptureEngine.GlobalRecordWanted = _config.AutoRecord;
                    Log.Write(_config.AutoRecord
                        ? "[录屏] 已开启自动录屏，目录：" + _recorder.Folder
                        : "[录屏] 已停止自动录屏（不再写盘）");
                }
                _recorder.Mp4Enabled = _config.RecordMp4;

                _recorder.Mp4Crf = _config.RecordMp4Crf;

                _recorder.VideoFps = Compat.Clamp(_config.RecordIdleFps, 1, 60);   // #10 MP4 支持到 60fps

                // (#11) 体积参数也即时生效：以前画质/帧率只有重启服务端才读一次，
                // 在设置里改了「录制画质」其实没生效 —— 顺手修掉。
                ApplyIdleRecordingSettings();
                Log.Write($"[录屏] 录制参数：MP4={_config.RecordMp4} CRF={_config.RecordMp4Crf} ffmpeg={(FfmpegTool.Available ? FfmpegTool.ExePath : "未找到")}");
                Log.Write("[录屏] 体积参数：" +
                          "宽度上限=" + (RecordWidth() > 0 ? RecordWidth() + "px" : "原始分辨率") +
                          "，画质=" + _config.RecordQuality +
                          (_config.RecordAdaptiveQuality ? "（小改动降到 " + _config.RecordQualityLow + "）" : "") +
                          "，变化阈值=" + _config.RecordChangeThreshold +
                          "，静止降帧=" + (_config.RecordIdleDownshift ? "开" : "关") +
                          "，录制帧率=" + _config.RecordIdleFps + "fps");
                _recorder.EnforceRetention(_config.RecordMaxGB, _config.RecordKeepMinutes, _config.RecordKeepDays);
            }

            // 「录屏同时录麦克风」改了要立刻反映到混音器的录制那一路（不勾就只有系统声音）
            _mixer.RecordMicEnabled = _config.RecordMicAudio;

            RefreshMicState();
        }
        catch (Exception ex)
        {
            Log.Write("[录屏] 应用录制设置失败：" + ex.Message);
        }
    } }

    /// <summary>
    /// 录制画面的宽度上限。**用户要求：不再支持自定义录制分辨率** ——
    /// 缩放会导致录出来的画面分辨率和实际屏幕不一致（看起来"分辨率不对"），
    /// 所以统一返回 0 = 不缩放，按屏幕原生分辨率录制。
    /// RecordMaxWidth / MaxWidth 一律不再影响录制。
    /// </summary>
    private int RecordWidth()
    { using (Watching.Common.Trace.Enter("ServerHost.RecordWidth")) {
        return 0;      // 0 = 不缩放，按 VirtualScreen 原始分辨率
    } }

    /// <summary>把 #11 的录制体积参数同步给录屏器（启动时 + 每次保存设置后各调一次）。</summary>
    private void ApplyIdleRecordingSettings()
    { using (Watching.Common.Trace.Enter("ServerHost.ApplyIdleRecordingSettings")) {
        if (_recorder == null) return;
        _recorder.ApplyIdleSettings(Math.Min(_config.RecordIdleFps, 30), _config.RecordQuality, RecordWidth(), _config.RecordAdaptiveQuality, _config.RecordIdleDownshift, _config.RecordChangeThreshold, _config.RecordMotionDetect);   // #10 MJPEG 封顶 30fps
    } }

    // ==================== 录屏诊断（排查「勾了自动录屏但没文件」） ====================

    /// <summary>
    /// 存储统计（#7/#18）：各录屏文件夹占用 + 上限 + 所在盘空间，以及所有磁盘的占用。
    /// 前端拿来画「文件夹大小 / 磁盘可用 / 还能录多少」。
    /// </summary>
    public string StorageJson()
    { using (Watching.Common.Trace.Enter("ServerHost.StorageJson")) {
        try
        {
            var folders = new System.Collections.Generic.List<object>();
            var specs = RecordingFolderSpecs();

            foreach (var spec in specs)
            {
                var stat = StorageInfo.Describe(spec.path, spec.maxGB);
                long used = stat.usedBytes;
                double fit = StorageInfo.FitCap(spec.maxGB, used, stat.diskFreeBytes);

                folders.Add(new
                {
                    path = stat.path,
                    usedBytes = used,
                    capBytes = stat.capBytes,
                    fittedCapGB = fit,
                    diskFreeBytes = stat.diskFreeBytes,
                    diskTotalBytes = stat.diskTotalBytes,
                    writableBytes = stat.writableBytes,
                    exists = stat.exists
                });
            }

            var drives = StorageInfo.Drives().ConvertAll(d => new
            {
                name = d.name,
                label = d.label,
                format = d.format,
                freeBytes = d.freeBytes,
                totalBytes = d.totalBytes,
                recommended = d.recommended
            });

            var payload = new
            {
                defaultFolder = ScreenRecorder.RecordingDirectory,
                folders,
                drives
            };

            return System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = false });
        }
        catch (Exception ex)
        {
            Log.Error("[存储] 统计失败", ex);
            return "{\"error\":\"" + ex.Message.Replace("\"", "'") + "\"}";
        }
    } }

    /// <summary>当前生效的录屏文件夹列表：配置里没写就用默认目录 + RecordMaxGB。</summary>
    public System.Collections.Generic.List<(string path, double maxGB)> RecordingFolderSpecs()
    { using (Watching.Common.Trace.Enter("ServerHost.RecordingFolderSpecs")) {
        var list = new System.Collections.Generic.List<(string, double)>();


        var configured = _config.RecordFolders;
        if (configured != null && configured.Count > 0)
        {
            foreach (var spec in configured)
            {
                if (spec == null || string.IsNullOrWhiteSpace(spec.Path)) continue;
                list.Add((spec.Path.Trim(), spec.MaxGB <= 0 ? 2 : spec.MaxGB));
            }
        }

        if (list.Count == 0)
        {
            string single = string.IsNullOrWhiteSpace(_config.RecordFolder)
                ? ScreenRecorder.RecordingDirectory
                : _config.RecordFolder.Trim();
            list.Add((single, _config.RecordMaxGB <= 0 ? 2 : _config.RecordMaxGB));
        }

        return list;
    } }

    /// <summary>录屏目录（给托盘「打开录屏文件夹」用）。</summary>
    public string RecorderFolder => _recorder?.Folder ?? ScreenRecorder.RecordingDirectory;

    /// <summary>现在到底在不在录（勾了自动录屏 && 录制器活着）。</summary>
    public bool RecordingEnabled => _recorder != null && _recorder.CaptureEnabled;

    /// <summary>
    /// 录屏自检：真的抓一张屏、编成 JPEG、写进录屏目录，把每一步的结果都返回。
    /// Win7 上「勾了自动录屏但没文件」时，用它就能看出是没开、抓不到屏、还是写不了盘。
    /// </summary>
    public string RecordingSelfTest()
    { using (Watching.Common.Trace.Enter("ServerHost.RecordingSelfTest")) {
        var sb = new System.Text.StringBuilder();
        try
        {
            string folder = RecorderFolder;
            sb.AppendLine("录屏目录：" + folder);
            sb.AppendLine("    目录存在=" + System.IO.Directory.Exists(folder) + "，能写文件=" + TryWriteProbe(folder));
            sb.AppendLine("自动录屏：" + (RecordingEnabled ? "已开启 ✓" : "未开启 ← 这就是没文件的原因，去「设置」里勾上并保存"));
            sb.AppendLine("分段=" + _config.RecordSegmentMinutes + " 分钟，容量上限=" + _config.RecordMaxGB + " GB");
            // (#11) 体积相关参数：录得太大/太糊时先看这一行
            sb.AppendLine("体积参数：宽度上限=" + (RecordWidth() > 0 ? RecordWidth() + "px" : "原始分辨率") +
                          "，画质=" + _config.RecordQuality +
                          (_config.RecordAdaptiveQuality ? "（小改动降到 " + _config.RecordQualityLow + "）" : "") +
                          "，变化阈值=" + _config.RecordChangeThreshold +
                          "，静止降帧=" + (_config.RecordIdleDownshift ? "开" : "关") +
                          "，录制帧率=" + _config.RecordIdleFps + "fps");
            sb.AppendLine();

            var vs = ScreenEncoder.VirtualScreenBounds();
            sb.AppendLine("虚拟屏幕：" + vs.Width + "x" + vs.Height + "（" + vs.X + "," + vs.Y + "）");

            using (var bmp = new System.Drawing.Bitmap(Math.Max(1, vs.Width), Math.Max(1, vs.Height), System.Drawing.Imaging.PixelFormat.Format24bppRgb))
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(vs.X, vs.Y, 0, 0,
                        new System.Drawing.Size(bmp.Width, bmp.Height), System.Drawing.CopyPixelOperation.SourceCopy);
                }

                bool anyColor = false;
                int sampleSum = 0;
                for (int i = 1; i <= 4; i++)
                {
                    var c = bmp.GetPixel(bmp.Width * i / 5, bmp.Height * i / 5);
                    sampleSum += c.R + c.G + c.B;
                    if (c.R + c.G + c.B > 12) anyColor = true;
                }
                sb.AppendLine("抓屏取样：" + (anyColor ? "有画面内容 ✓（亮度 " + sampleSum / 4 + "）" : "全黑 ← 抓屏没拿到画面，多半是 DWM/权限/会话问题"));

                using (var ms = new System.IO.MemoryStream())
                {
                    SaveJpeg(bmp, ms, 85);
                    sb.AppendLine("JPEG 编码：" + (ms.Length / 1024) + " KB ✓");

                    System.IO.Directory.CreateDirectory(folder);
                    string testPath = System.IO.Path.Combine(folder, "_录制自检.jpg");
                    System.IO.File.WriteAllBytes(testPath, ms.ToArray());
                    sb.AppendLine("写盘：✓ " + testPath);
                }
            }

            sb.AppendLine();
            sb.AppendLine("如果上面全部 ✓ 但还是没录屏文件，把 %AppData%\\Watching\\watching.log 里 [录屏] 开头的几行发我。");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            sb.AppendLine();
            sb.AppendLine("失败：" + ex.GetType().Name + "：" + ex.Message);
            return sb.ToString();
        }
    } }

    private static bool TryWriteProbe(string folder)
    { using (Watching.Common.Trace.Enter("ServerHost.TryWriteProbe")) {
        try
        {
            System.IO.Directory.CreateDirectory(folder);
            string probe = System.IO.Path.Combine(folder, ".write-probe");
            System.IO.File.WriteAllText(probe, "ok");
            System.IO.File.Delete(probe);
            return true;
        }
        catch { return false; }
    } }

    private static void SaveJpeg(System.Drawing.Bitmap bmp, System.IO.Stream stream, long quality)
    { using (Watching.Common.Trace.Enter("ServerHost.SaveJpeg")) {
        var codec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
        if (codec == null) { bmp.Save(stream, System.Drawing.Imaging.ImageFormat.Jpeg); return; }

        using var parameters = new System.Drawing.Imaging.EncoderParameters(1);
        parameters.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
        bmp.Save(stream, codec, parameters);
    } }

    public void Start()
    { using (Watching.Common.Trace.Enter("ServerHost.Start")) {
        _net.Start();
        IsRunning = true;
        Log.Write($"监听 0.0.0.0:{_config.Port}");

        // #31 #32：开始轮询设备。首次只建基线，所以已经插着的 U 盘/USB 设备不会一启动就刷一堆提示。
        try { _devices.Start(); }
        catch (Exception ex) { Log.Error("[设备] 启动设备检测失败", ex); }

        if (_config.DiscoveryEnabled)
        {
            _discovery = new DiscoveryService(
                _config,
                () => ClientCount,
                () => Environment.MachineName,
                () => _config.AccessControlActive);
            _discovery.Start();
        }

        // 启动时顺手体检一次：防火墙没放行是「手机连不上」的头号原因
        var diag = NetworkDiagnostics.Run();
        Log.Write("网络自检：" + diag.Summary());

        WarmRecordingIndex();

        // 启动时就把录制参数（分段/容量/MP4/MKV 开关）同步给录制器，
        // 否则只有「点一次保存」才会生效，开机自动录的画面就没有 MP4/MKV。
        ApplyRecordingSettings();
    } }

    /// <summary>
    /// 后台预热录屏帧索引：硬盘上的旧录屏第一次被列出来要扫一遍（1.5GB ≈ 十几秒），
    /// 启动后先在 BelowNormal 线程里扫完并落边车文件，客户端点开录屏页就是秒开。
    /// </summary>
    private void WarmRecordingIndex()
    { using (Watching.Common.Trace.Enter("ServerHost.WarmRecordingIndex")) {
        if (_recorder == null) return;
        var recorder = _recorder;
        var t = new System.Threading.Thread(() =>
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                recorder.BuildIndexJson();
                Log.Write($"[录屏] 帧索引预热完成（{sw.ElapsedMilliseconds} ms）");
            }
            catch (Exception ex)
            {
                Log.Write("[录屏] 帧索引预热失败：" + ex.Message);
            }
        })
        {
            IsBackground = true,
            Name = "watching-recindex-warmup",
            Priority = System.Threading.ThreadPriority.BelowNormal
        };
        t.Start();
    } }

    /// <summary>重新体检网络（用户点「刷新」或改完防火墙后调用）。</summary>
    public NetworkDiagnostics RefreshDiagnostics() { using (Watching.Common.Trace.Enter("ServerHost.RefreshDiagnostics")) { return NetworkDiagnostics.Run(); } }

    /// <summary>尝试添加防火墙放行规则（会弹一次 UAC）。</summary>
    public bool FixFirewall(out string message)
    { using (Watching.Common.Trace.Enter("ServerHost.FixFirewall")) {
        bool ok = FirewallHelper.AddRulesWithElevation(_config.Port, out message);

        // 规则变化后重启发现服务，让 UDP 监听也吃到新规则
        try
        {
            _discovery?.Dispose();
            _discovery = null;
            if (_config.DiscoveryEnabled && ok)
            {
                _discovery = new DiscoveryService(_config, () => ClientCount,
                    () => Environment.MachineName, () => _config.AccessControlActive);
                _discovery.Start();
            }
        }
        catch (Exception ex)
        {
            Log.Error("重启发现服务失败", ex);
        }

        Changed?.Invoke();
        return ok;
    } }

    internal void RegisterClient(ClientConnection client)
    { using (Watching.Common.Trace.Enter("ServerHost.RegisterClient")) {
        _clients[client.Id] = client;
        Changed?.Invoke();
    } }

    internal void OnClientClosed(ClientConnection client)
    { using (Watching.Common.Trace.Enter("ServerHost.OnClientClosed")) {
        if (_clients.TryRemove(client.Id, out var removed))
        {
            Log.Write($"客户端断开 [{removed.Kind}] {removed.RemoteAddress}");
            removed.Dispose();
            Changed?.Invoke();
        }
    } }

    public IReadOnlyList<ClientConnection> Clients => _clients.Values.ToList();

    public string DescribeClients()
    { using (Watching.Common.Trace.Enter("ServerHost.DescribeClients")) {
        var list = Clients;
        if (list.Count == 0) return "当前没有客户端连接";
        return $"{list.Count} 个客户端已连接：" + string.Join("、", list.Select(c => c.Describe()));
    } }

    /// <summary>
    /// 本机所有可用的局域网地址（用于显示给用户 / 生成连接二维码文本）。
    /// 走 NetworkDiagnostics 的过滤与排序：排除 169.254 和虚拟机网卡，
    /// 把「Windows 实际对外发包用的那块网卡」排在最前面。
    /// </summary>
    public List<string> LocalUrls()
    { using (Watching.Common.Trace.Enter("ServerHost.LocalUrls")) {
        try
        {
            var urls = NetworkDiagnostics.Run().Urls(_config.Port);
            if (urls.Count > 0) return urls;
        }
        catch (Exception ex)
        {
            Log.Error("枚举本机地址失败", ex);
        }
        return new List<string> { $"http://127.0.0.1:{_config.Port}/" };
    } }

    /// <summary>推荐给用户填的那个地址（多网卡时最可能是对的那个）。</summary>
    public string PrimaryUrl()
    { using (Watching.Common.Trace.Enter("ServerHost.PrimaryUrl")) {
        var urls = LocalUrls();
        return urls.Count > 0 ? urls[0] : $"http://127.0.0.1:{_config.Port}/";
    } }

    public List<string> LocalHostNames()
    { using (Watching.Common.Trace.Enter("ServerHost.LocalHostNames")) {
        var names = new List<string> { "127.0.0.1" };
        try { names.Add(Dns.GetHostName()); } catch { }
        return names;
    } }

    // ---------------- 设置 ----------------

    private ScreenRecorder _recorder;

    /// <summary>自动录屏器（未开启自动录屏时为 null）。发送链路把整帧 JPEG 丢给它，零额外抓屏。</summary>
    public ScreenRecorder Recorder => _recorder;

    /// <summary>更新全局设置并广播给所有客户端（不会写入 config.json，由调用方决定）。</summary>
    public void ApplySettings(int? quality = null, int? fps = null, int? maxWidth = null,
        bool? remote = null, bool? drawCursor = null, bool? deltaEnabled = null, bool save = true)
    { using (Watching.Common.Trace.Enter("ServerHost.ApplySettings")) {
        lock (_settingsGate)
        {
            if (quality.HasValue) _quality = Compat.Clamp(quality.Value, 20, 95);
            if (fps.HasValue) _fps = Compat.Clamp(fps.Value, 1, 60);
            if (maxWidth.HasValue) _maxWidth = maxWidth.Value <= 0 ? 0 : Compat.Clamp(maxWidth.Value, 200, 7680);
            if (remote.HasValue) _remote = remote.Value;

            _config.Quality = _quality;
            _config.Fps = _fps;
            _config.MaxWidth = _maxWidth;
            _config.RemoteControlEnabled = _remote;
            if (drawCursor.HasValue) _config.DrawCursor = drawCursor.Value;
            if (deltaEnabled.HasValue) _config.DeltaEnabled = deltaEnabled.Value;
        }

        if (drawCursor.HasValue) _hub.ApplyDrawCursor(drawCursor.Value);
        if (deltaEnabled.HasValue)
        {
            CaptureEngine.GlobalDeltaEnabled = deltaEnabled.Value;
            _hub.RequestAllKeyFrames();   // 切换后立刻整帧，避免客户端拼错画面
        }

        if (save) _config.Save();

        var msg = new ServerMessage
        {
            Type = "settings",
            Quality = _quality,
            Fps = _fps,
            MaxWidth = _maxWidth,
            RemoteControl = _remote
        };
        BroadcastText(msg);
        Changed?.Invoke();
    } }

    // ==================== 远程命令（首次确认 → 永久信任） ====================

    private readonly System.Threading.SemaphoreSlim _execGate = new(1, 1);

    /// <summary>
    /// 客户端请求执行一条命令。
    ///  * 总开关没开 → 直接拒；
    ///  * 这台设备已经确认过（ExecTrustedClients 里有它的 IP）→ 直接执行，不再打扰本机用户；
    ///  * 否则弹窗确认一次，允许后写进配置永久信任（设置里可撤销）。
    /// </summary>
    public void HandleExecRequest(ClientConnection client, string id, string command, int timeoutSeconds)
    { using (Watching.Common.Trace.Enter("ServerHost.HandleExecRequest")) {
        if (client == null || string.IsNullOrEmpty(id)) return;

        if (!_config.AllowRemoteExec)
        {
            client.QueueText(new ServerMessage
            {
                Type = "exec", ExecId = id, ExecState = "denied",
                Message = "服务端没有开启「允许远程执行命令」"
            });
            return;
        }

        command = (command ?? "").Trim();
        if (command.Length == 0)
        {
            client.QueueText(new ServerMessage
            {
                Type = "exec", ExecId = id, ExecState = "denied", Message = "命令为空"
            });
            return;
        }
        if (command.Length > 2000)
        {
            client.QueueText(new ServerMessage
            {
                Type = "exec", ExecId = id, ExecState = "denied", Message = "命令太长（上限 2000 字符）"
            });
            return;
        }

        int seconds = Compat.Clamp(timeoutSeconds, 5, 3600);   // 长命令（clone/编译）可以要到 1 小时

        var clientIp = (client.RemoteAddress ?? "").Trim();

        // 这台设备已经确认过：直接执行
        if (IsExecTrusted(clientIp))
        {
            Log.Write($"[命令] {client.Describe()} 执行（该设备已信任）：{command}");
            _ = RunAndReplyAsync(client, id, command, seconds);
            return;
        }

        // 第一次：弹窗确认一次，允许后永久信任
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || !_execGate.Wait(0))
        {
            client.QueueText(new ServerMessage
            {
                Type = "exec", ExecId = id, ExecState = "denied",
                Message = dispatcher == null ? "服务端界面不可用" : "服务端正在等另一次确认，请稍后再试"
            });
            return;
        }

        Log.Write($"[命令] {client.Describe()} 首次请求执行：{command}");

        dispatcher.InvokeAsync(async () =>
        {
            try
            {
                client.QueueText(new ServerMessage { Type = "exec", ExecId = id, ExecState = "pending" });

                // 确认窗口的倒计时固定 20 秒：它只管「让不让人执行」，跟命令能跑多久无关
                Log.Write("[命令] 准备弹窗确认…");
                bool approved = ExecConfirmWindow.Ask(client.Describe(), command, 20);
                Log.Write("[命令] 弹窗返回：" + (approved ? "允许" : "拒绝"));
                if (!approved)
                {
                    Log.Write("[命令] 本机用户拒绝：" + command);
                    client.QueueText(new ServerMessage
                    {
                        Type = "exec", ExecId = id, ExecState = "denied",
                        Message = "本机用户拒绝了这次授权（或超时未确认）。"
                    });
                    return;
                }

                // 一次确认 = 这台设备永久信任（写进 config.json，重启也有效）
                if (!string.IsNullOrEmpty(clientIp))
                {
                    if (_config.ExecTrustedClients == null) _config.ExecTrustedClients = new System.Collections.Generic.List<string>();
                    if (!IsExecTrusted(clientIp)) _config.ExecTrustedClients.Add(clientIp);
                    _config.Save();
                    Log.Write("[命令] 已永久信任该设备执行命令：" + clientIp + "（可在设置里撤销）");
                }

                await RunAndReplyAsync(client, id, command, seconds);
            }
            catch (Exception ex)
            {
                Log.Error("[命令] 确认流程失败", ex);
                try
                {
                    client.QueueText(new ServerMessage
                    {
                        Type = "exec", ExecId = id, ExecState = "done", ExitCode = -1, OutputError = ex.Message
                    });
                }
                catch { }
            }
            finally
            {
                try { _execGate.Release(); } catch { }
            }
        });
    } }

    /// <summary>这台设备是否已经被确认信任过（按 IP 精确匹配，忽略大小写）。</summary>
    private bool IsExecTrusted(string ip)
    { using (Watching.Common.Trace.Enter("ServerHost.IsExecTrusted")) {
        if (string.IsNullOrEmpty(ip)) return false;
        var list = _config.ExecTrustedClients;
        if (list == null) return false;

        foreach (var item in list)
        {
            if (string.Equals((item ?? "").Trim(), ip.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    } }

    /// <summary>真正执行并回传结果（信任与否都走这里）。</summary>
    private async System.Threading.Tasks.Task RunAndReplyAsync(ClientConnection client, string id, string command, int seconds)
    { using (Watching.Common.Trace.Enter("ServerHost.RunAndReplyAsync")) {
        try
        {
            client.QueueText(new ServerMessage { Type = "exec", ExecId = id, ExecState = "running" });

            Log.Write($"[命令] 开始执行（超时 {seconds} 秒）：{command}");

            var result = await RemoteProcess.RunAsync(command, seconds, System.Threading.CancellationToken.None);

            client.QueueText(new ServerMessage
            {
                Type = "exec",
                ExecId = id,
                ExecState = "done",
                ExitCode = result.ExitCode,
                Output = result.Output,
                OutputError = result.Error,
                Message = result.TimedOut ? "超时（>" + seconds + " 秒）已终止" : ""
            });

            Log.Write($"[命令] 完成：exit={result.ExitCode}，输出 {result.Output.Length} 字符{(result.TimedOut ? "（超时）" : "")}");
        }
        catch (Exception ex)
        {
            Log.Error("[命令] 执行失败", ex);
            try
            {
                client.QueueText(new ServerMessage
                {
                    Type = "exec", ExecId = id, ExecState = "done", ExitCode = -1, OutputError = ex.Message
                });
            }
            catch { }
        }
    } }
    // ==================== 文件浏览 / 下载（#26 #27 #28 #29 #33） ====================

    private readonly FileService _files = new();
    private readonly System.Threading.SemaphoreSlim _fileAuthGate = new(1, 1);

    /// <summary>文件浏览服务（只读 + 5 秒缓存）。HTTP 端点都走它。</summary>
    public FileService Files => _files;

    /// <summary>「允许客户端浏览本机文件」总开关（#33，默认关闭）。</summary>
    public bool AllowFileAccess => _config.AllowFileAccess;

    /// <summary>已授权可以浏览本机文件的设备（IP 列表，设置里可逐个撤销）。</summary>
    public List<string> FileTrustedClients
    {
        get
        {
            if (_config.FileTrustedClients == null) _config.FileTrustedClients = new List<string>();
            return _config.FileTrustedClients;
        }
    }

    /// <summary>已授权设备数（托盘/设置显示用）。</summary>
    public int FileTrustedCount => _config.FileTrustedClients?.Count ?? 0;

    /// <summary>这台设备是否已经被确认信任过（按 IP 精确匹配，忽略大小写）。</summary>
    public bool IsFileTrusted(string ip)
    { using (Watching.Common.Trace.Enter("ServerHost.IsFileTrusted")) {
        if (string.IsNullOrEmpty(ip)) return false;
        var list = _config.FileTrustedClients;
        if (list == null) return false;

        foreach (var item in list)
        {
            if (string.Equals((item ?? "").Trim(), ip.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    } }

    /// <summary>
    /// 文件访问授权（#33，仿 #16 命令授权）：
    ///  * 总开关没开 → 直接拒；
    ///  * 这台设备已经确认过（FileTrustedClients 里有它的 IP）→ 放行，不再打扰本机用户；
    ///  * 否则在服务端弹窗确认**一次**，允许后写进配置永久信任（设置里可撤销）。
    ///
    /// 注意：HTTP 请求在后台线程上，所以这里用 Dispatcher.Invoke 同步等用户点按钮
    /// （弹窗本身有 20 秒倒计时，超时算拒绝）。
    /// </summary>
    public bool EnsureFileAccess(string ip, string clientInfo, out string reason)
    { using (Watching.Common.Trace.Enter("ServerHost.EnsureFileAccess")) {
        reason = null;
        ip = (ip ?? "").Trim();

        if (!_config.AllowFileAccess)
        {
            reason = "服务端没有开启「允许客户端浏览本机文件」（本机用户可在 设置 → 安全 → 文件访问 里打开）";
            return false;
        }

        if (IsFileTrusted(ip)) return true;

        if (string.IsNullOrEmpty(ip) || ip == "?")
        {
            reason = "无法确认客户端地址";
            return false;
        }

        // 只让一个请求弹窗：并发请求排队等结果，等到了再看一眼信任列表（可能刚被批准）
        if (!_fileAuthGate.Wait(TimeSpan.FromSeconds(15)))
        {
            reason = "服务端正在等另一次文件访问确认，请稍后再试";
            return false;
        }

        try
        {
            if (IsFileTrusted(ip)) return true;

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                reason = "服务端界面不可用，无法弹窗确认文件访问授权";
                return false;
            }

            Log.Write($"[文件] 首次请求浏览本机文件：{clientInfo}（{ip}）");

            bool approved = false;
            try
            {
                approved = dispatcher.Invoke(
                    () => FileAccessConfirmWindow.Ask(clientInfo, 20),
                    System.Windows.Threading.DispatcherPriority.Normal,
                    System.Threading.CancellationToken.None,
                    TimeSpan.FromSeconds(120));
            }
            catch (Exception ex)
            {
                Log.Error("[文件] 确认窗口失败", ex);
                reason = "确认窗口打开失败：" + ex.Message;
                return false;
            }

            if (!approved)
            {
                Log.Write("[文件] 本机用户拒绝（或超时未确认）文件访问：" + ip);
                reason = "本机用户拒绝了这次文件访问授权（或超时未确认）";
                return false;
            }

            if (_config.FileTrustedClients == null) _config.FileTrustedClients = new List<string>();
            if (!IsFileTrusted(ip))
            {
                _config.FileTrustedClients.Add(ip);
                _config.Save();
                Log.Write("[文件] 已永久信任该设备浏览本机文件：" + ip + "（可在设置里撤销）");
            }
            return true;
        }
        finally
        {
            try { _fileAuthGate.Release(); } catch { }
        }
    } }

    /// <summary>撤销一台设备的文件访问授权（设置窗口用）。</summary>
    public void RevokeFileTrust(string ip)
    { using (Watching.Common.Trace.Enter("ServerHost.RevokeFileTrust")) {
        if (string.IsNullOrWhiteSpace(ip)) return;
        _config.FileTrustedClients?.RemoveAll(item =>
            string.Equals((item ?? "").Trim(), ip.Trim(), StringComparison.OrdinalIgnoreCase));
        _config.Save();
        Log.Write("[文件] 已撤销文件访问授权：" + ip);
    } }

    /// <summary>撤销所有设备的文件访问授权。</summary>
    public void RevokeAllFileTrust()
    { using (Watching.Common.Trace.Enter("ServerHost.RevokeAllFileTrust")) {
        _config.FileTrustedClients?.Clear();
        _config.Save();
        Log.Write("[文件] 已撤销所有设备的文件访问授权");
    } }

    /// <summary>设置窗口保存后调用：关掉总开关就清空信任，并清掉文件列表缓存。</summary>
    public void ApplyFileAccessSettings()
    { using (Watching.Common.Trace.Enter("ServerHost.ApplyFileAccessSettings")) {
        _config.FileReadOnly = true;                       // 当前版本恒为只读
        if (!_config.AllowFileAccess) _config.FileTrustedClients?.Clear();
        try { _files.ClearCache(); } catch { }
    } }

    // ==================== 任务管理器 / 窗口管理器（#16） ====================

    private readonly WindowService _windows = new WindowService();

    /// <summary>任务管理器服务（进程枚举 + 结束/前台/最小化）。窗口操作走同一个 WindowService。</summary>
    private readonly TaskService _tasks;

    private readonly System.Threading.SemaphoreSlim _taskAuthGate = new(1, 1);
    private readonly System.Threading.SemaphoreSlim _windowAuthGate = new(1, 1);

    /// <summary>任务管理器服务（HTTP 端点和本机窗口共用，CPU% 采样状态才连续）。</summary>
    public TaskService Tasks => _tasks;

    /// <summary>窗口管理器服务（无状态，随便调）。</summary>
    public WindowService Windows => _windows;

    /// <summary>「允许客户端使用任务管理器」总开关（#16，默认关闭）。</summary>
    public bool AllowTaskManager => _config.AllowTaskManager;

    /// <summary>「允许客户端使用窗口管理器」总开关（#16，默认关闭）。</summary>
    public bool AllowWindowManager => _config.AllowWindowManager;

    /// <summary>已经授权使用任务管理器的设备数（托盘菜单显示用）。</summary>
    public int TaskTrustedCount => _config.TaskTrustedClients?.Count ?? 0;

    /// <summary>已经授权使用窗口管理器的设备数。</summary>
    public int WindowTrustedCount => _config.WindowTrustedClients?.Count ?? 0;

    /// <summary>这台设备是否已经被确认信任（按 IP 精确匹配，忽略大小写）。</summary>
    public bool IsTaskTrusted(string ip) { using (Watching.Common.Trace.Enter("ServerHost.IsTaskTrusted")) { return IsTrusted(_config.TaskTrustedClients, ip); } }

    /// <summary>这台设备是否已经被确认信任使用窗口管理器。</summary>
    public bool IsWindowTrusted(string ip) { using (Watching.Common.Trace.Enter("ServerHost.IsWindowTrusted")) { return IsTrusted(_config.WindowTrustedClients, ip); } }

    private static bool IsTrusted(List<string> list, string ip)
    { using (Watching.Common.Trace.Enter("ServerHost.IsTrusted")) {
        if (string.IsNullOrEmpty(ip) || list == null) return false;
        foreach (var item in list)
        {
            if (string.Equals((item ?? "").Trim(), ip.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    } }

    /// <summary>
    /// 任务管理器授权（#16，仿 #33 的文件访问授权）：
    ///  * 总开关没开 → 直接拒；
    ///  * 这台设备已经确认过 → 放行，不再打扰本机用户；
    ///  * 否则在服务端弹窗确认**一次**，允许后写进配置永久信任（托盘菜单里可撤销）。
    ///
    /// HTTP 请求在后台线程上，所以这里用 Dispatcher.Invoke 同步等用户点按钮
    /// （弹窗本身有 20 秒倒计时，超时算拒绝）。
    /// </summary>
    public bool EnsureTaskAccess(string ip, string clientInfo, out string reason)
        { using (Watching.Common.Trace.Enter("ServerHost.EnsureTaskAccess")) { return EnsureRemoteToolAccess(RemoteToolKind.Tasks, ip, clientInfo, out reason); } }

    /// <summary>窗口管理器授权（同上）。</summary>
    public bool EnsureWindowAccess(string ip, string clientInfo, out string reason)
        { using (Watching.Common.Trace.Enter("ServerHost.EnsureWindowAccess")) { return EnsureRemoteToolAccess(RemoteToolKind.Windows, ip, clientInfo, out reason); } }

    private bool EnsureRemoteToolAccess(RemoteToolKind kind, string ip, string clientInfo, out string reason)
    { using (Watching.Common.Trace.Enter("ServerHost.EnsureRemoteToolAccess")) {
        reason = null;
        ip = (ip ?? "").Trim();

        bool tasks = kind == RemoteToolKind.Tasks;
        string what = tasks ? "任务管理器" : "窗口管理器";
        string toggle = tasks ? "AllowTaskManager" : "AllowWindowManager";

        if (tasks ? !_config.AllowTaskManager : !_config.AllowWindowManager)
        {
            reason = "服务端没有开启「允许客户端使用" + what + "」" +
                     "（本机用户可在服务端托盘菜单里打开，配置项 " + toggle + "）";
            return false;
        }

        var trusted = tasks ? _config.TaskTrustedClients : _config.WindowTrustedClients;
        var gate = tasks ? _taskAuthGate : _windowAuthGate;

        if (IsTrusted(trusted, ip)) return true;

        if (string.IsNullOrEmpty(ip) || ip == "?")
        {
            reason = "无法确认客户端地址";
            return false;
        }

        // 只让一个请求弹窗：并发请求排队等结果，等到了再看一眼信任列表（可能刚被批准）
        if (!gate.Wait(TimeSpan.FromSeconds(15)))
        {
            reason = "服务端正在等另一次" + what + "确认，请稍后再试";
            return false;
        }

        try
        {
            if (IsTrusted(trusted, ip)) return true;

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                reason = "服务端界面不可用，无法弹窗确认" + what + "授权";
                return false;
            }

            Log.Write($"[{what}] 首次请求：{clientInfo}（{ip}）");

            bool approved = false;
            try
            {
                approved = dispatcher.Invoke(
                    () => RemoteAccessConfirmWindow.Ask(kind, clientInfo, 20),
                    System.Windows.Threading.DispatcherPriority.Normal,
                    System.Threading.CancellationToken.None,
                    TimeSpan.FromSeconds(120));
            }
            catch (Exception ex)
            {
                Log.Error("[" + what + "] 确认窗口失败", ex);
                reason = "确认窗口打开失败：" + ex.Message;
                return false;
            }

            if (!approved)
            {
                Log.Write($"[{what}] 本机用户拒绝（或超时未确认）：" + ip);
                reason = "本机用户拒绝了这次" + what + "授权（或超时未确认）";
                return false;
            }

            if (trusted == null)
            {
                trusted = new List<string>();
                if (tasks) _config.TaskTrustedClients = trusted;
                else _config.WindowTrustedClients = trusted;
            }

            if (!IsTrusted(trusted, ip))
            {
                trusted.Add(ip);
                _config.Save();
                Log.Write($"[{what}] 已永久信任该设备：{ip}（可在托盘菜单里撤销）");
            }

            Changed?.Invoke();
            return true;
        }
        finally
        {
            try { gate.Release(); } catch { }
        }
    } }

    /// <summary>打开 / 关闭「允许客户端使用任务管理器 / 窗口管理器」（托盘菜单里点，立刻存盘）。</summary>
    public void SetRemoteToolEnabled(RemoteToolKind kind, bool enabled)
    { using (Watching.Common.Trace.Enter("ServerHost.SetRemoteToolEnabled")) {
        if (kind == RemoteToolKind.Tasks)
        {
            _config.AllowTaskManager = enabled;
            if (!enabled) _config.TaskTrustedClients?.Clear();
        }
        else
        {
            _config.AllowWindowManager = enabled;
            if (!enabled) _config.WindowTrustedClients?.Clear();
        }

        _config.Save();
        Log.Write((kind == RemoteToolKind.Tasks ? "[任务管理器] " : "[窗口管理器] ") +
                  (enabled ? "已允许客户端使用" : "已关闭（并清空已授权设备）"));
        Changed?.Invoke();
    } }

    /// <summary>撤销所有设备的任务管理 / 窗口管理授权（托盘菜单用）。</summary>
    public void RevokeAllRemoteToolTrust(RemoteToolKind kind)
    { using (Watching.Common.Trace.Enter("ServerHost.RevokeAllRemoteToolTrust")) {
        if (kind == RemoteToolKind.Tasks) _config.TaskTrustedClients?.Clear();
        else _config.WindowTrustedClients?.Clear();

        _config.Save();
        Log.Write((kind == RemoteToolKind.Tasks ? "[任务管理器] " : "[窗口管理器] ") + "已撤销所有设备的授权");
        Changed?.Invoke();
    } }

    // ==================== 设备接入提示（#31 #32：U 盘 / USB 设备） ====================

    private readonly DeviceWatcher _devices;

    /// <summary>U 盘 / USB 设备接入检测器（Start() 里开始轮询，Dispose() 里停）。</summary>
    public DeviceWatcher Devices => _devices;

    /// <summary>
    /// 检测到设备变化 → 转成一条 <c>Type = "device"</c> 的服务端消息广播给所有客户端。
    /// 客户端自己组织文案（通知条 / Toast），服务端不弹任何东西、也不打断本机操作。
    /// 这里必须吞掉所有异常：它是在 watcher 线程上被回调的。
    /// </summary>
    private void OnDeviceEvent(DeviceEvent ev)
    { using (Watching.Common.Trace.Enter("ServerHost.OnDeviceEvent")) {
        if (ev == null) return;

        try
        {
            Log.Write("[设备] " + ev.Describe());

            BroadcastText(new ServerMessage
            {
                Type = "device",
                DeviceKind = ev.Kind,
                DeviceAction = ev.Action,
                DeviceName = ev.Name,
                DeviceLetter = ev.Letter,
                DeviceLabel = ev.Label,
                // 拿不到容量就发 null（序列化时直接省掉这两个字段）
                DeviceTotal = ev.TotalBytes > 0 ? ev.TotalBytes : (long?)null,
                DeviceFree = ev.FreeBytes > 0 ? ev.FreeBytes : (long?)null
            });
        }
        catch (Exception ex)
        {
            Log.Error("[设备] 广播设备事件失败", ex);
        }
    } }

    public void BroadcastText(ServerMessage msg)
    { using (Watching.Common.Trace.Enter("ServerHost.BroadcastText")) {
        foreach (var c in Clients) c.QueueText(msg);
    } }

    /// <summary>把某个客户端新请求的画质/裁剪同步到它自己的抓屏流。</summary>
    public void OnClientSettingsChanged(ClientConnection client)
    { using (Watching.Common.Trace.Enter("ServerHost.OnClientSettingsChanged")) {
        Changed?.Invoke();
    } }

    public void Dispose()
    { using (Watching.Common.Trace.Enter("ServerHost.Dispose")) {
        // 先停设备检测：关服务端时不再往已经断开的客户端广播「设备接入」
        try { _devices?.Stop(); } catch { }
        try { _discovery?.Dispose(); } catch { }
        _discovery = null;
        foreach (var c in Clients) c.Close();
        _clients.Clear();
        _net.Dispose();
        _hub.Dispose();
        try { _talk?.Dispose(); } catch { }
        try { _sysAudio?.Dispose(); } catch { }
        try { _mixer?.Dispose(); } catch { }
        try { _mic?.Stop(); } catch { }
        IsRunning = false;
    } }
}

// TracePatch:done
