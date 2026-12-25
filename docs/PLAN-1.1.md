# 1.1 功能实现规格（A–E 一起做）

> 这份文件是施工蓝图：所有接口、文件、格式、CPU 策略都先定死，避免多轮之间丢决策。
> 原则：**能用现成帧就不重新抓屏**；能一次编译验完的功能攒在一起编（APK 单次 15~20 分钟）。

---

## A. 安卓界面（`src/WatchingMobile/MainActivity.cs`）

> **状态：A1 / A2 / A3 全部完成（2026-11-01，APK 1.0.14）**
> - A1：顶栏 3 秒不动 → 淡出成右下角 36dp 小圆点；`TouchRelayLayout` 统一转发触摸来重置计时；
>   控制模式不自动隐藏；点画面或点圆点都能把顶栏叫回来（比原计划「点画面不弹」更符合手机习惯）。
> - A2：跟随系统 → 锁竖屏 → 锁横屏 三态循环，存 `SharedPreferences: orientation`。
> - A3：`ServerBook.cs` —— 收藏存在 `SharedPreferences: servers` 的一段 JSON 里（等价于 servers.json），
>   最多 12 条、按最近连接倒序；连接成功 / 搜索到都会自动入库；登录页「收藏 ▾」可选取或管理删除。
> - 新增文件：`ServerBook.cs`、`TouchRelayLayout.cs`、`RecordingView.cs`、`Net/RecordingsApi.cs`。
> - **未验证**：这台机器没有安卓模拟器也没有真机，只到「编译通过 + 出 APK」，没跑过界面。

### A1 顶栏 3 秒自动隐藏 → 小圆点
- 顶部 HUD（状态/画质/适应/全屏/断开/控制）在**无操作 3 秒**后淡出（`Animate().Alpha(0f).SetDuration(220)`）并隐藏。
- 隐藏后显示一个**直径 36dp 的半透明圆点**（`GradientDrawable`，`#CC1B2029`，右下角内边距 12dp）。
- 点圆点 → HUD 淡入 + 重置计时；点画面任意处 → 只重置计时，不弹 HUD（避免误触）。
- 控制模式下**不自动隐藏**（要盯着"控制:开"状态）；切回观看模式再恢复自动隐藏。
- 实现要点：`Handler` + `_hudHideTick`（记录上次交互时间），`ApplyHudVisibility()` 统一处理横竖屏；`OnConfigurationChanged` 里重新布局后保持当前可见状态。

### A2 横竖屏锁定 / 跟随旋转
- 顶栏加「旋转」按钮，三态循环：**跟随系统 → 锁定竖屏 → 锁定横屏**。
- 实现：`RequestedOrientation = ScreenOrientation.Unspecified / Portrait / Landscape`；
  状态存 `SharedPreferences`（键 `orientation`），下次启动沿用。
- 记住：切换后 HUD 尺寸要重算（`Dp()` 已按 density 计算，无需改）。

### A3 多服务端收藏
- 登录页：`AutoCompleteTextView`（或自绘下拉）列出历史服务端，格式 `名字 · IP:端口`。
- 新表 `<AppData>/servers.json`（手机端用 `SharedPreferences` 里的一个 JSON 字符串即可，不引第三方库）：
  ```json
  [{"name":"客厅台式机","host":"192.168.1.33","port":8899,"pwd":"","last":"2026-11-02T10:00:00Z"}]
  ```
- 连接成功 → 写入/更新时间戳（最多保留 12 条，按时间倒序）。
- 长按某条 → 删除；点击 → 填入表单。
- 首次搜索到的服务端也自动进列表（名字用 `welcome` 里的 `machineName`）。

---

## B. 截图 / 录制（安卓 + Windows）

### B1 截图
- 安卓：把当前 `Bitmap` 存到 `Pictures/Watching/watching-yyyyMMdd-HHmmss.png`，用 `MediaScannerConnection` 通知相册，Toast「已保存到相册」。
- Windows 客户端：`图片/Watching/`（已有实现，保留），文件名加 `-client` 后缀区分服务端截图。

### B2 手动录制（客户端侧，录"我看到的画面"）
- 顶栏「录制」按钮：开始/停止，录制中按钮变红 + 显示时长。
- 格式：**MJPEG**，每小时一个文件 `watching-yyyyMMdd-HH.mjpg`（每帧 SOI..EOI 直接拼接，VLC/浏览器可播），零第三方依赖。
- 安卓落 `Movies/Watching/`；Windows 落 `视频/Watching/`。
- 写入用独立线程 + `ArrayBlockingQueue(8)`（满了丢最旧帧，绝不阻塞解码线程）。

---

## C. 服务端自动录屏（重点，CPU 极小）

### C1 数据来源（决定 CPU 成本）

> **2026-11-06 改版**：录屏从「一直按 5fps 录」改成 **「画面有变化才录」**：
> 空闲抓屏仍然 5fps 抓（为了发现变化），但先算 64×36 缩略图的差异，
> 变化字节数 < 24（约 0.35% 像素，光标闪烁/时钟跳秒这个量级）就整帧丢掉，
> **连 JPEG 都不编**；`Submit()` 里再按整帧哈希去重，同画面绝不写第二帧。

| 场景 | 录制帧来源 | 额外抓屏开销 |
| --- | --- | --- |
| 有客户端在看 | **复用发送链路已编码好的整帧 JPEG**（同图按哈希去重） | **0**（只写盘） |
| 无人观看 | 录制专用 5fps 低频抓屏，**只有变化才编码/写盘** | 静止时几乎 0；满负荷 ≈30% 单核 |
| 服务端正在看录屏 | 同上（若无人观看仍按 5fps 检测变化） | 同左 |
| 服务端看录屏 + 另一设备介入 | 回到「复用已编码帧」 | 0 |

- 实现：`CaptureEngine` 增加 `LastEncodedJpeg`（整帧编码后留一份，已有 `_latest` 类似字段，复用即可）与 `FrameProduced` 事件；`ScreenRecorder` 订阅它写盘。
- 无人观看时：`ServerHost` 让录制器自己跑一个 5fps 的 `CaptureEngine` 实例（`SubscriberCount==0` 不会启动主抓屏流，所以另开一条轻量流，`DeltaEnabled=false`、`quality=60`、`maxWidth=0`）。
- 录制器只做「拼接 + 写盘」，不做缩放/编码（JPEG 已经有了）。

### C2 文件与索引

> **2026-11-06 改版**：从小时间隔改成 **「每 N 分钟一段」的循环录屏**（默认 5 分钟），
> 总容量上限默认 **2 GB**（1~2GB 可调），超过就从最旧的段开始删。
> 每段配一个同名 `.wav`（µ-law 16kHz 单声道）存麦克风声音；再配一个 `.idx` 边车存帧偏移。

- 目录：`%AppData%\Watching\recordings\`（可在设置里改 `RecordFolder`）
- 视频：`2026-11-06_20-15.mjpg`（段起始本地时间，段长 `RecordSegmentMinutes`，默认 5 分钟）
- 音频：`2026-11-06_20-15.wav`（同一段；只有开了「录屏同时录麦克风」才有）
- 帧索引：`2026-11-06_20-15.mjpg.idx`（重启不用重扫几 GB）
- 索引：`index.json`（进程内维护 + 落盘）：
  ```json
  [{"file":"2026-11-06_20-15.mjpg","frames":300,"fps":5,"start":"...","end":"...","bytes":123456}]
  ```
- 清理规则：按文件名（=时间）从旧到新删，直到「总大小 ≤ `RecordMaxGB`」；可选再按
  `RecordKeepMinutes` / `RecordKeepDays` 限时。**正在写的那段永远不删。**
- 画面静止超过一段时长时：到点把当前段收尾（含 wav），**不建空文件**，
  等下一帧真来了再开新段（这期间的音频直接丢：没有画面的录音没意义）。

### C3 查看录屏：**录在服务端，看在客户端**（服务端不做查看界面）

> 改正：原先设想在服务端托盘点开录屏窗口，现在按需求改成「服务端只录、客户端才看」。
> 这样服务端保持极薄（没有播放器、没有解码），而且**客户端看录屏时录制照常继续**。

**服务端只提供只读接口**（不做任何界面）：
| 接口 | 说明 |
| --- | --- |
| `GET /api/recordings` | 索引 JSON：`[{file,frames,fps,start,end,bytes}]`，按时间倒序 |
| `GET /api/recordings/{file}` | 整段 `.mjpg`（`Accept-Ranges: bytes`，支持边下边播） |
| `GET /api/recordings/{file}/frame?i=N` | 单帧 JPEG（客户端拖动进度条时按需取帧，不用整段下完） |
| `DELETE /api/recordings/{file}` | 删除（需要访问密码，未启用时也要求本机/已认证会话） |

**录制与查看互不影响（重要）**：
- 客户端浏览/播放录屏 → 服务端**不建立任何抓屏流**（只读文件），也**不停录制**。
- 有人看录屏且没人看实时画面 → 录制仍按 **5fps** 低频抓屏继续。
- 有人看实时画面 → 录制改复用已编码整帧（零额外抓屏）—— 两种来源都写进同一条 `.mjpg`，帧率以实际写入为准。

**客户端侧（三端都要）**：
- Windows 客户端：主窗口加「录屏」标签页 —— 左侧列表（日期/时长/大小），右侧播放（`DispatcherTimer` 按索引 fps 播放 + 进度条用 `/frame?i=N` 拖拽 + ±1 段切换 + 导出当前帧）。
  > **状态：已完成（2026-11-01）**：`RecordingsView.xaml(.cs)` + `RecordingsClient.cs`；
  > 播放帧率按「帧数 / 实际时长」算（不是索引里写死的 5fps），慢速段自动加速；
  > 客户端顶部列表每 10 秒静默刷新，刷新不打断播放；支持保存当前帧、删除整段。
  > 顺手修了服务端 `/frame?i=N` 永远返回第 0 帧的 bug（query 从 `req.Path` 取不到），
  > 以及「取帧每次从头扫整个文件」→ 帧索引 + `.idx` 边车文件缓存。
- 安卓 App：顶栏加「录屏」入口 —— 列表页面，点开进播放页（`MediaPlayer` 播不了 mjpg，改用逐帧 `BitmapFactory` + `Handler` 定时刷新；拖动时用 `/frame?i=N`）。
  > **状态：已完成（2026-11-01，APK 1.0.14）**：`RecordingView.cs` + `Net/RecordingsApi.cs`。
  > 列表每 10 秒自动刷新、点一段进播放页并自动开始；播放帧率按「帧数 / 实际时长」算（不是写死的 5fps）；
  > 后台预取后面 4 帧；拖动走 `/frame?i=N`；删除整段。**未在真机验证**。
- 网页（`web/pc`、`web/mobile`）：加一个「录屏」面板，`<img>` 逐帧刷新 + 进度条。
- 三种客户端共用同一套接口，逻辑一致。

- 设置窗口（服务端）只保留：**「自动录屏」勾选框 + 保留天数 / 上限 GB**，没有任何查看入口。


### C4 配置项（`AppConfig`）
```csharp
public bool AutoRecord { get; set; }             // 默认 false（隐私优先，用户显式开启）
public int  RecordIdleFps { get; set; } = 5;     // 无人观看时的变化检测帧率
public int  RecordQuality { get; set; } = 60;
public string RecordFolder { get; set; }         // 空 = %AppData%\Watching\recordings
public int  RecordSegmentMinutes { get; set; } = 5;  // 每段几分钟（循环录屏）
public int  RecordMaxGB { get; set; } = 2;       // 容量上限，超过删最旧（1~2GB 常用）
public int  RecordKeepMinutes { get; set; }      // 0 = 不按时间清理
public int  RecordKeepDays { get; set; } = 7;
public bool RecordMicAudio { get; set; }         // 录屏是否同时录麦克风（默认 false）
public int  RecordMicDevice { get; set; } = -1;  // 录制用的麦克风序号（-1 = 系统默认）
public int  ListenMicDevice { get; set; } = -1;  // 客户端监听时默认用的麦克风
```

---

## D. 键盘快捷键映射（安卓 + Windows）

- 服务端已有 `key` 消息（`key`/`down`/`up` + `code`）。新增 `keys` 便捷消息：
  `{"t":"keys","combo":["ctrl","c"]}` → 服务端按顺序按下、逆序松开。
- `InputInjector` 增加 `SendCombo(string[] keys)`：把 `ctrl/alt/shift/win/c/v/x/z/a/s/f/tab/esc/enter/backspace/delete/home/end/up/down/left/right` 映射到 VK，统一走现有 `IsExtendedVk` 逻辑。
- 安卓键盘：`Ctrl`/`Alt`/`Shift` 作为**粘滞修饰键**（点一下变亮，再点一次取消），与字母键组合时发送 `keys`。
- Windows 客户端：连接后注册一组全局快捷键（`Ctrl+Alt+1..5` 可配置），默认映射发送 `Ctrl+C/V/X/Z/A`。

---

## E. Win7 独立程序（`src/Watching.Win7/`，net48）

> **状态：已完成（2026-11-01）**。落地方式与下面这份草稿略有调整，以实际代码为准：
> - 三个工程：`Watching.Win7.Core`（net48 共享库，链接同一批源码）+ `Watching.Win7.Server` + `Watching.Win7.Client`
>   （后两个直接链接现代版的 `Program.cs`，避免两份入口）
> - 兼容层只有两处：`src/Watching/Common/Compat.cs`（`#if WIN7` 双实现）和
>   `src/Watching.Win7/Watching.Win7.Core/Compat/Json.cs`（`System.Text.Json` 替代）
> - 打包：`build-win7.ps1` → `dist/WatchingWin7-Server.zip`、`dist/WatchingWin7-Client.zip`
> - 实测记录与**未验证项**见 `docs/WIN7.md`

> **必须是单独一个工程**，不污染现代 .NET 主工程。

- `Watching.Win7.csproj`：`net48`、`UseWPF`、`LangVersion=latest`，链接同一批源码（`..\Watching\Common|Server|Desktop`），加 `<DefineConstants>WIN7</DefineConstants>`。
- 需要 `#if WIN7` 的 API 替换：
  | 现代 API | net48 替代 |
  | --- | --- |
  | `System.Text.Json` | `Watching.Win7/Json.cs`（自写 ~150 行，零依赖） |
  | `Span` / `BinaryPrimitives` | 手写 `ReadUInt16BE/WriteUInt32LE` 等小工具 |
  | `Rfc2898DeriveBytes.Pbkdf2(...)` | `new Rfc2898DeriveBytes(pwd, salt, 120000, HashAlgorithmName.SHA256).GetBytes(32)` |
  | `CryptographicOperations.FixedTimeEquals` | 手写定长比较（常数时间循环） |
  | `RandomNumberGenerator.GetBytes(int)` | `RandomNumberGenerator.Create().GetBytes(buf)` |
  | `Math.Clamp` | 自写 `Clamp` |
  | `Environment.TickCount64` | `(long)Environment.TickCount`（或 `Stopwatch`） |
- 打包：`WatchingWin7-Server.zip` / `WatchingWin7-Client.zip`（框架依赖，Win7 装 .NET Framework 4.8 即可）。
- 不接受 Win7 上不支持的 API（如 `SetWindowDisplayAffinity` 是否存在取决于系统，需运行时 try/catch）。

---

## F. 麦克风与声音监听（2026-11-06 新增，已完成）

### F1 服务端采集
- `MicCapture.cs`：winmm `waveIn`（`CALLBACK_EVENT` + 轮询线程），零第三方依赖，Win7 也能用。
- 统一输出：**16 kHz / 单声道 / µ-law**（16 KB/s），每 20ms 一包 320 字节。
- 设备只支持 48k/44.1k 时按原生采样率采，再用线性插值降到 16k。
- 设备枚举 `MicCapture.GetDeviceNames()`；winmm 的设备名最多 31 字符（API 限制，不是 bug）。
- **踩过的坑**：重投缓冲时如果把 `dwFlags` 整个清 0，会把驱动标记的 `WHDR_PREPARED` 擦掉，
  之后 `waveInAddBuffer` 永远返回 34（`WAVERR_UNPREPARED`），表现为「只录到最开始 6 个缓冲」。
  正确做法是只清 `WHDR_DONE`。

### F2 分发与接口
- `AudioHub`：一路采集 → 每个监听者一个 1 秒有界队列（满了丢最旧，防止延迟越积越大）。
- `GET /api/audio/devices` → `{devices:[…], current, running, listeners, recordMicAudio}`
- `GET /api/audio?dev=N` → chunked `audio/basic`（µ-law）流；一个连接一个订阅者，断开自动退订。
- 没人听、录屏也不要声音时麦克风自动关闭；有监听者时切到它请求的设备。
- `GET /api/recordings/{file}/audio` → 该段的 `.wav`（边录边读也行，长度字段按实际大小重算）。

### F3 录屏带声音
- 开关 `RecordMicAudio` + 设备 `RecordMicDevice`（设置窗口里选，保存即生效）。
- 每段写 `<段名>.wav`（44 字节头 + µ-law 数据；关闭分段时回填长度）。
- **踩过的坑**：切段和 `WriteAudio` 必须互斥（同一把锁），否则麦克风线程会在
  「关掉旧 wav、还没换新名字」的空档用旧名字重建文件，把刚收尾的 wav 截断成 0 字节。

### F4 客户端
- **Windows**：HUD 上「🔊 声音」→ `SoundWindow`：服务端麦克风下拉 + 本机播放设备下拉 + 开始/停止。
  `--sound` 启动参数可直接打开它。录屏页：选中段时拉 `/audio`，回放时按
  「帧序号 ÷ 回放帧率」算出音频偏移，跟画面一起播（可静音）。
- **安卓**：HUD 上「🔊 声音」→ 选服务端麦克风 → `AudioTrack` 播放；退到后台/断开自动停。
  安卓**暂不支持录屏音频回放**（只做实时监听）。

---

## G. 远程执行命令（2026-11-15 新增，已完成）

> 需求：能远程执行命令，**服务端确认一次后永久信任**（不是每条都问）。

### G1 协议
| 方向 | 消息 |
| --- | --- |
| 客户端 → 服务端 | `{"t":"exec","id":"abc12345","cmd":"ipconfig /all","secs":30}` |
| 服务端 → 客户端 | `{"t":"exec","id":"…","state":"pending"}`（首次，等本机确认） |
| | `{"t":"exec","id":"…","state":"running"}` |
| | `{"t":"exec","id":"…","state":"denied","msg":"本机用户拒绝了这次授权（或超时未确认）"}` |
| | `{"t":"exec","id":"…","state":"done","code":0,"out":"…","err":"…"}` |

### G2 信任模型（按设备）
- `AppConfig.AllowRemoteExec`：总开关，默认 **false**（关着时一律 `denied`）。
- `AppConfig.ExecTrustedClients`：**已信任的客户端 IP 列表**。某台设备第一次请求时弹窗确认，
  允许后把它的 IP 加进列表并落盘，之后这台设备**直接执行不再弹窗**。
- 关掉总开关 → 清空信任列表；设置里可以「撤销选中」单台，或「全部撤销」。
- 同一时刻只允许一个待确认的请求（`SemaphoreSlim(1,1)` 非阻塞抢锁，抢不到就回 denied）。
- 确认窗口**固定 20 秒**倒计时（与命令执行超时无关），超时自动拒绝且不写信任。

### G3 执行器（`RemoteProcess`）
- `cmd.exe /d /c <命令>`，`CreateNoWindow` + 重定向，无交互。
- 超时由客户端选择（30 秒 ~ 1 小时，默认 1 分钟；服务端夹在 5~3600 秒），
  到点 `Kill(entireProcessTree)`（net48 退化为 `Kill()`）。
- 输出按系统 OEM 代码页解码（中文 Windows = GBK），最多回传 64K 字符。
- 命令长度上限 2000 字符；空命令直接拒。

### G4 客户端
- Windows：`RemoteExecWindow`（HUD「⌨ 命令」打开）：命令框 + **超时下拉**（30 秒/1/5/10/30 分钟/1 小时）
  + **左侧历史列表**（双击填回、可清空，存 `config.json` 的 `ExecHistory`，最多 30 条）+ 输出区。
- 安卓：自定义 AlertDialog：输入框 + **超时三档按钮**（30 秒/5 分钟/30 分钟）+ 执行 + **历史**（存 SharedPreferences）
  + 可滚动输出；收到 `exec` 消息按 id 回填。
- 两端的 `id` 是 8 位随机串，只处理与当前请求匹配的结果；等待结果期间执行按钮禁用。

### G5 实测（本机）
| 项 | 结果 |
| --- | --- |
| `echo` | exit 0，输出 `hello-from-remote` |
| `dir` | exit 0，516 字符 |
| `ping -n 10 127.0.0.1` 限 3 秒 | `TimedOut=True`，进程被终止 |
| `exit 7` | 退出码 7 |
| 总开关关闭时请求 | 回 `denied`，不弹窗 |
| 已信任时请求（端到端 WebSocket） | 收到 `running` → `done`，`out="ws-exec-ok"` |
| 未信任时请求 | 弹窗 + `pending`；点「允许」后把 `127.0.0.1` 写进 `ExecTrustedClients` 并执行成功 |
| 已信任设备请求（超时 1800 秒） | 日志 `执行（该设备已信任）`、`开始执行（超时 1800 秒）`，输出 `trusted-device` |
| 只有别的 IP 被信任时 | 源码地址 `127.0.0.1` 仍弹窗（`pending`），证明是**按设备**而不是全局 |

---
## H. 后续功能路线图（用户 35 项需求，2026-11-22 确认）

> MKV 已按需求撤回（#24），只保留 MJPEG + MP4。**系统级功能（任务管理器/窗口管理器、
> 自签名证书）排到最后**（用户明确要求）。iOS/macOS/HarmonyOS/Linux 暂不做（#9）。
> （#19 的「虚拟麦克风」原属系统级，已按用户 2026-11-27 决定**取消**，见文末 I 节。）

| 轮次 | 内容 | 状态 |
| --- | --- | --- |
| — | #24 撤回 MKV；#5 确认 ffmpeg 在 Win7 可用 | ✅ 已完成 |
| **A 存储地基** | #1 多录屏文件夹（主 + 多个备用，各自上限）、#2/#6 容量按磁盘可用空间自适应、#4 缩容自动删最早、#7/#18 录屏页显示文件夹/磁盘占用、#12 推荐空间最大的盘（只推荐不默认选）、#10 AppData 录像开关默认关且相关设置仅在开启时显示 | ✅ 完成（`bf4fba9`/`4c3f461`/`a46b4e8`/`8283d05`） |
| **B 客户端体验** | #8 客户端放大回放、#30 播放速度按录制帧率自适应、#25 本地录屏/截屏到 Downloads、#23 单独导出麦克风/扬声器音轨 | ✅ 完成（Win 滚轮/拖动/双击、安卓双指；右键导出 wav；截图与存图进「下载\Watching」） |
| **C 访问记录与调试** | #13 客户端访问记录（设备信息、时长、流量）、#14/#21 Debug 模式（Win 双确认后才进主窗口；安卓在连接页右上角）、#20 网络传输日志 | ✅ 完成（access-log.json 实测；debug.log [NET] 实测；安卓 Debug 右上角） |
| **D 远程管理** | #15 安卓屏幕键盘（全部 Win 按键）、#19 对讲（只播放到本机扬声器） | ✅ #19 对讲**上行**已完成（输出固定为播放到本机扬声器，见文末 I 节）；虚拟麦克风需内核驱动，**不做** |
| **E 文件浏览** | #26 服务端文件浏览（5 秒刷新且保持滚动位置，默认「此电脑」盘符列表）、#27 一键下载、#28 文件/文件夹详情、#29 在线预览（音视频/文档）、#33 文件访问授权 | 待做 |
| **F 升级与杂项** | #17 在线升级（gitee 配置驱动；Win7/Win10、服务端/客户端分开；安卓只下载不安装）、#31/#32 U 盘/USB 接入提示、#35 捐赠码（三种支付宝码）、#11 继续优化体积 | 待做 |
| **G 系统级** | #16 任务管理器 + 窗口管理器（仿 snug 的窗口管理器部分）、#34 自签名证书（含受信任根证书自动安装） | 待做 |
| **H 其它操作系统（最最最后）** | #9 适配 iOS / macOS / HarmonyOS / Linux（Linux 分 deb 软件包 + 便携版） | 最最后 |

> 排序说明（用户 2026-11-22 补充）：**「最最最后」指的是其它操作系统的适配（#9）**，
> 不是系统级功能；#16/#34 按正常顺序排在 F 之后、H 之前。
> #19 的虚拟麦克风**不做**（用户 2026-11-27 定：需要内核音频驱动，普通程序实现不了，也没有实际意义）。
## 验证清单（每项都要跑）
| 项 | 方法 |
| --- | --- |
| A1/A2 | 真机手动：3 秒消失、点圆点回来、旋转锁定三态 |
| A3 | 连接两台服务端（可本机 + 局域网），列表顺序/删除/预填 |
| B1/B2 | 截图落相册、录制 30 秒后文件可播（VLC） |
| C1 | 有客户端在看时录制：`[录制]` 日志显示"复用帧"，服务端 CPU 增量 <2% |
| C1b | 无人观看时录制：CPU ≈ 30% 单核、录制文件帧率 ≈ 5fps |
| C3 | 打开录屏窗口时 `SubscriberCount==0`（日志确认没有启动抓屏流） |
| C5 | 录屏只在画面变化时写帧：静止时新增帧应接近 0（本机实测时有别的窗口动画干扰，只验证了采样+阈值逻辑） |
| C6 | 分段：1 分钟段实测每分钟切文件、`.wav` 数据长度 = 16 KB/s × 秒数、切段时 wav 不被截断 |
| C7 | 麦克风：枚举到 4 个录音设备；`/api/audio` 3 秒收 ~48KB；真实麦克风 139 种采样值、峰值 197 |
| C8 | 播放器环回：`AudioPlayer` 播到 VB-Cable → `MicCapture` 采回，非静音 37181/76800、峰值 231 |
| D | `keys` 组合键在记事本里生效（用受限测试，不干扰用户输入） |
| E | Win7 虚机/真机启动、连接、观看（无 Win7 环境时仅编译验证并标注） |

---

## I. 对讲（#19 上行：客户端说 → 服务端听，2026-11-26 新增）

> 需求：Windows 客户端和安卓客户端都能把本机麦克风送到服务端；服务端可开关，输出**固定为
> 「播放到本机扬声器」**（用户 2026-11-27 定：虚拟麦克风要内核驱动、做不到，录 WAV 没意义，两者都砍掉）；
> 现有的「客户端听服务端麦克风」完全不动，两条通道可以同时开。

### I1 传输方案：独立 HTTP POST 流（不是 WebSocket）

`POST /api/talk?dev=N&name=xxx`，请求体就是**裸 µ-law 字节**（16 kHz 单声道，20ms/320 字节），
chunked 上传；结束时服务端回一段 JSON 统计（收了多少包 / 丢了多少包 / 为什么结束）。

选 HTTP POST 流的理由：
- 和下行 `GET /api/audio`（chunked µ-law）**完全对称**：一条连接 = 一个会话，断开就该收摊，
  排查时看一条流就够；
- **不碰视频那条 WebSocket**：那条在跑 5fps 大帧，塞音频进去会互相拖累（帧一大音频就堵）；
- 请求体不用自定义封装，服务端按 320 字节切包即可，客户端只管写字节；
- 鉴权沿用 `NetServer.Authorized(req)`（Basic 或 `?pwd=`），和其它接口同一套；
- 客户端先 `GET /api/talk` 问一次「开没开」，没开就**不开麦克风**（隐私优先），
  再决定要不要上传 —— WebSocket 还要多写一套 JSON/音频多路复用，收益为零。

### I2 服务端（`Server/TalkHub.cs`）

- 每个会话一个 **1 秒有界队列**（50 包），满了**丢最旧**，网络线程只做入队（O(1)），
  解码/混音/播放全在 `watching-talk` 线程上 —— 网络线程永远不被播放设备拖住。
- 多人同时说：PCM 相加后限幅再送出去（真混音，不是「谁后来说谁抢麦」）。
- 输出只有一种：**播放到服务端本机扬声器** —— 复用 `Watching.Desktop.AudioPlayer`
  （服务端工程也编译 Desktop 目录，无需重写 waveOut）。攒 100ms 送一次，播放器没有空位时
  `Write` 会阻塞住混音线程 = 天然限流（不丢网络线程）。
  - 播放器**只在有人说话时才打开**，最后一个会话结束就关掉（不长期占着播放设备）。
  - 不做虚拟麦克风：那需要内核音频驱动，普通进程实现不了（用户已定不做）。
- 隐私：`ApplyOptions` 里一旦关掉开关，现有会话全部置取消位，
  网络线程读到下一包就退出并发完 JSON 收尾；客户端写 socket 失败后自己停采集。
- 日志：`[对讲] 开始/结束/设置已应用/输出失败`，结束那行含时长、收包数、丢包数和丢包率。

### I3 接口

| 接口 | 说明 |
| --- | --- |
| `GET /api/talk` | `{enabled, mode:"speaker", talkers, output, sampleRate, blockBytes, blockMs, note}`（`mode` 恒为 `"speaker"`；`toWav`/`wavPath` 已删除） |
| `POST /api/talk?dev=N&name=xxx` | 上行音频流（裸 µ-law，chunked）；403 = 没开对讲/播放设备打不开；结束回 `{ok,blocks,seconds,dropped,reason}` |

`NetServer` 的改动很小但很关键：
- 允许 `POST`（原来只放行 GET/HEAD/DELETE）；
- 读请求头时**多读进来的字节要留下**给请求体（`HttpRequestInfo.BodyPrefix`）——
  否则 POST 的头部和第一包 body 挤在一个 TCP 段里时，第一包音频会被吞掉；
- 请求体的极简读取器（`TalkBodyReader`）同时支持 `Transfer-Encoding: chunked` 和 `Content-Length`；
- 长连接 socket 设 15 秒接收超时：客户端拔网线/掉 WiFi 时服务端不会挂着不放。

### I4 客户端

- **Windows**（`Desktop/TalkClient.cs`）：采集直接复用服务端那套 `MicCapture`
  （winmm waveIn，自动重采样到 16k + µ-law 编码），上传用 `TcpClient` 手写 HTTP chunked POST
  （net48 也能用，不受 `HttpClient` 上传语义影响）。队列 0.5 秒（25 包），满了丢最旧。
  `SoundWindow` 加「🎤 对讲」区：本机麦克风下拉 + 开始/停止 + 「已上传 x 秒 / 本机丢 y 包」。
- **安卓**（`Net/TalkStream.cs`）：`AudioRecord` 16k 单声道 PCM16 采集 → `ULaw.Encode`
  → 同一个 HTTP POST 格式上传。HUD 加「🎤 对讲」（点击开/关），
  运行时申请 `RECORD_AUDIO`（API 23+）；退到后台 / 断开连接自动停，按钮和 HUD 小字都显示状态。
- 两端都有「先 `GET /api/talk` 问开没开」这一步：没开就弹提示、不碰麦克风。

### I5 已知限制（必须如实告知用户）

1. **只支持播放到本机扬声器，虚拟麦克风不做。** 普通进程造不出麦克风设备（要内核音频驱动），
   所以被控机上的微信 / 腾讯会议 / 录音机 / 浏览器 **读不到**这段声音（有意为之）。
   「录成 WAV」模式已按用户要求取消（没有实际意义），`TalkToWav`/`TalkWavPath` 配置项和
   界面上那两个单选、路径输入都已删除。
2. 上行是「说话方本机采集 → 服务端播放」，**没有回声消除**：两端都开着扬声器时会有啸叫，
   请戴耳机或错开使用。
3. 服务端在 Session 0（服务方式启动）时打不开播放设备，会回 403 并在日志里写原因。
4. 网页端（`GET /mobile/`、`/pc/`）**没有**对讲入口：浏览器 `getUserMedia` 需要 HTTPS 安全上下文，
   局域网 http 下拿不到麦克风；要做得上自签名证书（#34）。
5. 多人同时说话是简单相加 + 限幅，不是 AGC/降噪，声音大小不齐是正常的。

### I6 手工验证

1. 起服务端（`WatchingServer.exe`），设置 → 对讲：**先不勾**「允许客户端对讲」，保存。
2. 客户端连上 → 「🔊 声音」→ 点「🎤 开始对讲」→ 应弹出「服务端没有允许对讲」，且**本机没有开麦克风**。
3. 服务端勾上「允许客户端对讲」，保存 → 客户端再点「🎤 开始对讲」→ 开始说话，
   服务端那台电脑的扬声器应能听到；服务端设置窗口里「当前 1 个客户端在对讲 · 输出：本机扬声器」。
4. 服务端 `watching.log` 应有：`[对讲] 设置已应用：允许=True，输出=本机扬声器`、`[对讲] 开始对讲：<机器名>…`、
   停止后 `[对讲] 结束对讲：… 时长 x 秒，收 y 包，播放丢 0 包（0.0%）`。
5. 界面检查：设置 → 对讲里**只有**「允许客户端对讲」一个勾选框 + 固定说明「输出：本机扬声器（默认播放设备）」
   —— 没有「录成 WAV」单选、没有 WAV 路径框、没有「选择…」按钮；
   `%AppData%\Watching\talk\` 目录不再被创建，`GET /api/talk` 的返回里也没有 `toWav`/`wavPath`。
6. 对讲中直接取消勾选「允许客户端对讲」→ 客户端几秒内提示中断、`[对讲] 服务端关闭了对讲：断开 1 个…`，
   客户端麦克风停止（任务栏麦克风图标消失 / 日志 `[对讲] 停止上行…`）。
7. 同时开「🔊 声音」（听服务端麦克风）和「🎤 对讲」→ 两条流互不影响。
8. 安卓：第一次点「🎤 对讲」应弹系统录音权限；拒绝后提示去系统设置里开；
   允许后服务端日志出现 `[对讲] 开始对讲：<手机型号>`；按 Home 退到后台后立刻停。
