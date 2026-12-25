# HarmonyOS 客户端开发规格书（给 AI / 开发者直接照做）

> 目标读者：接手 HarmonyOS 客户端的 AI 或开发者。
> 本文把「Watching」的协议、端点、功能清单、目录结构、坑点一次写全，照做即可，不需要再读 Windows/安卓源码。
> 版本基准：Watching 1.0.21（Windows 服务端协议；安卓客户端 Java/C# 版为功能参照）。

---

## 0. 可行性结论（先看这个）

**可以做，但只能做「客户端 + 只能看 + 只能控制自己的 UI」。**

| 能力 | HarmonyOS 能不能做 | 说明 |
| --- | --- | --- |
| 连接 Windows 服务端、看实时画面 | ✅ 可以 | 标准 WebSocket + HTTP，无特殊权限 |
| 触摸/鼠标控制远端 | ✅ 可以 | 只是发消息，不碰系统 |
| 键盘/文字输入远端 | ✅ 可以 | 同上 |
| 看录屏列表、回放、下载 MP4 | ✅ 可以 | 纯 HTTP |
| 听服务端麦克风/系统声音 | ✅ 可以 | HTTP 流 + 本地 µ-law 解码 |
| 对讲（手机说 → 服务端听） | ✅ 可以 | 需要录音权限，HTTP 上传 |
| 文件浏览/下载/预览 | ✅ 可以 | 纯 HTTP |
| 任务管理器/窗口管理器 | ✅ 可以 | 纯 HTTP |
| 截图保存到相册/下载目录 | ✅ 可以 | 需要相册写入权限 |
| **录制别人屏幕** | ❌ 不允许 | 鸿蒙沙箱禁止第三方 App 采集他人屏幕 |
| **系统级屏幕控制**（模拟其它 App 的点击） | ❌ 不允许 | 只能通过服务端注入实现（本项目正是这么做的） |
| **后台常驻长连接** | ⚠️ 受限 | 需要「长时任务」权限，且用户可见；建议前台页面内保持连接 |

**结论：HarmonyOS 客户端 = 与安卓客户端功能完全对等（除系统级能力外），完全可行。**

---

## 1. 技术选型

| 项 | 选择 | 理由 |
| --- | --- | --- |
| 语言 | **ArkTS**（TypeScript 方言） | 官方唯一推荐，ArkUI 声明式 |
| UI | **ArkUI 声明式**（`@Entry`/`@Component`/`build()`） | 原生性能最好，不需要 WebView |
| 网络 | **`@ohos.net.webSocket`** + **`@ohos.net.http`** | 系统内置，零依赖 |
| 图片解码 | **`@ohos.multimedia.image`**（`createImageSource` → `PixelMap`） | 解码 JPEG |
| 音频播放 | **`@ohos.multimedia.audio`**（`AudioRenderer`，PCM 16bit/16kHz/单声道） | µ-law 要自己解码成 PCM |
| 音频采集 | `AudioCapturer`（16kHz/单声道/PCM16） | 对讲上行 |
| 文件 | `@ohos.file.fs`（读写）+ `@ohos.file.picker`/相册写入 | 保存截图/下载 |
| 开发工具 | **DevEco Studio**（Windows 上可直接用） | 不需要 Mac |
| 目标 API | HarmonyOS NEXT（API 12+），AppScope/app.json5 里 `minAPIVersion: 12` | 新项目建议只支持 NEXT |

**依赖策略：零第三方库**（与主项目一致：不用 axios、不用 socket.io，全部用系统 API）。

---

## 2. 连接与鉴权

### 2.1 基本信息

- 服务端在局域网内，默认端口 **8899**（用户在 Windows 服务端设置里可改，也会广播发现）。
- 两种鉴权方式，效果等同：
  - HTTP 头：`Authorization: Basic base64(":" + 密码)`（用户名任意，冒号前为空）
  - 查询参数：`?pwd=密码`（URL 编码）
- 密码可能为空（服务端未开启访问控制），此时**不带** `Authorization` 头即可。
- **重要**：WebSocket 握手时也要带同一个 `Authorization` 头，否则握手被拒（401）。

### 2.2 局域网自动发现（可选，建议做）

服务端开启「自动发现」后监听 **UDP 8898**（广播），收到探测包会回一个 JSON：

```json
{ "name": "DESKTOP-XXX", "port": 8899, "machine": "DESKTOP-XXX", "version": "1.0.21" }
```

客户端可以：
1. 向 `255.255.255.255:8898` 发任意内容（建议发 `WATCHING_DISCOVER`），等待 1 秒收包；
2. 也可直接让用户输 IP。

> 若不确定端点细节，**优先实现手动输入 IP**，发现功能作为增强。

---

## 3. 协议：实时画面（WebSocket）

### 3.1 建立连接

```
ws://<host>:<port>/ws
Header: Authorization: Basic <base64(":"+pwd)>
```

Android 客户端用 `ClientWebSocket` 的等价物：`webSocket.createWebSocket()` → `connect(url, { header: { Authorization: 'Basic ...' } })`。

### 3.2 客户端 → 服务端（JSON 文本帧）

所有消息共用一个形状（省略的字段表示不改）：

```jsonc
// 1) 上线（必须第一条）
{ "t":"hello", "kind":"pc", "name":"HarmonyOS 手机", "version":"1.0.21" }
// kind 可取 "pc" / "android" / "web"；name 会显示在服务端托盘，≤40 字符

// 2) 调画质（0 表示跟随服务端设置）
{ "t":"quality", "q":60, "fps":15, "maxw":1280 }

// 3) 裁剪区域（归一化 0~1，全屏就都不发或发 0/1）
{ "t":"crop", "x0":0, "y0":0, "x1":1, "y1":1 }

// 4) 鼠标/触摸（x,y 也是归一化 0~1，相对服务端虚拟屏幕）
{ "t":"input", "kind":"move", "x":0.5, "y":0.5 }
{ "t":"input", "kind":"down", "x":0.5, "y":0.5, "button":"left" }   // button: left/right/middle
{ "t":"input", "kind":"up",   "x":0.5, "y":0.5, "button":"left" }
{ "t":"input", "kind":"wheel","x":0.5, "y":0.5, "delta":120 }       // 正=上滚
{ "t":"input", "kind":"key", "key":"enter", "ctrl":false, "alt":false, "shift":false, "win":false }
// key 支持：单字符 a-z/A-Z/0-9、其它单字符（走 Unicode 直打）、以及名字：
// backspace tab enter return esc escape space pageup pagedown end home left up right down
// insert delete del win lwin rwin num0..num9 numlock scrolllock f1..f24
// 需要"按住"时用 up 字段：按下 up=false，抬起 up=true（不传 = 按下+抬起一次完整敲击）

// 5) 远程命令（服务端会弹窗确认，首次授权后永久信任）
{ "t":"exec", "id":"abcd1234", "cmd":"ipconfig /all", "secs":60 }

// 6) 心跳（服务端会回 pong）
{ "t":"ping" }
```

### 3.3 服务端 → 客户端

**文本帧**（JSON）：

```jsonc
{ "t":"settings", "q":60, "fps":15, "maxw":1280, "sw":1920, "sh":1080, "remote":false, "name":"DESKTOP" }
{ "t":"pong", "ts":1764240600000 }
{ "t":"error", "msg":"访问密码错误" }
{ "t":"exec", "id":"abcd1234", "state":"done", "code":0, "out":"...", "err":"" }
{ "t":"device", "dev":"usbdrive", "devt":"arrived", "devl":"F:", "devv":"我的U盘", "devs":32000000000, "devf":13200000000 }
```

**二进制帧**（画面）：见下一节。

### 3.4 二进制画面帧格式（必须照做）

```
偏移  长度   内容
0     4      magic "WF01"
4     1      version = 1
5     1      flags   bit0 = 全帧, bit1 = 增量帧, bit2 = 带裁剪
6     2      width   (uint16 LE，全帧时有效)
8     2      height  (uint16 LE)
10    4      seq     (uint32 LE，帧序号)
14    2      blocks  (uint16 LE，增量帧的分块数，全帧为 0)
16    4      jpegLen (uint32 LE，紧随其后的 JPEG 字节数)
20    248    保留（全 0）
268   jpegLen JPEG 数据（全帧=整张画面；增量帧=各分块的小 JPEG）
```

- **全帧**：把 JPEG 解码成 PixelMap，直接显示。
- **增量帧**：`blocks > 0`，268 之后是 `blocks` 个分块，每个分块的头部：
  ```
  偏移 0: uint16 x      （图片坐标）
  偏移 2: uint16 y
  偏移 4: uint16 w
  偏移 6: uint16 h
  偏移 8: uint32 len    （紧跟的 JPEG 字节数）
  ```
  每个分块解码后贴到画布的 (x,y)，实现"只重画变化区域"。
- **容错**：`jpegLen` 超出包长、或 magic 不对 → **丢弃这一帧，不要崩**。
- **跳号**：`seq` 不连续时画面可能花，可发 `{"t":"ping"}` 或等下一个全帧（服务端会定期发全帧）。
- **性能提示**：HarmonyOS 上频繁 `createPixelMap` 会 GC 抖动，建议：
  - 用同一个 `PixelMap` + `writePixels`（若 API 支持），或
  - 全帧才重建成新 PixelMap，增量帧用小 Canvas 绘制叠加；
  - 限制解码并发（一次最多一个解码任务，丢弃中间帧）。

---

## 4. HTTP 端点清单（客户端用到的全部）

> 默认都要鉴权（Basic 或 `?pwd=`）。未标明的都是 GET。
> 统一错误体：`{"ok":false,"code":"xxx","error":"中文说明"}`

### 4.1 基础

| 端点 | 说明 |
| --- | --- |
| `GET /api/info` | `{name, version, screen:"1920x1080", remote:bool, record:bool, ...}` 用于首页显示服务端信息 |
| `GET /api/storage` | 录屏文件夹占用 + 磁盘空间 + 推荐盘 |
| `GET /api/selftest` | 服务端自检文本（排查用，可直接展示） |

### 4.2 录屏（回放）

| 端点 | 说明 |
| --- | --- |
| `GET /api/recordings` | 段列表 `[{file:"2026-11-27_10-00.mjpg", frames:1234, fps:5, start:"...", end:"...", bytes:123456, mp4:true}]` |
| `GET /api/recordings/{file}/frame?i=N` | 第 N 帧的 JPEG（**回放就靠它**，按需拉取，不要整段下载） |
| `GET /api/recordings/{file}/audio` | 该段音频 WAV（可能 404） |
| `GET /api/recordings/{file}/mp4` | 该段 MP4（有则 200，无则 404） |
| `DELETE /api/recordings/{file}` | 删除该段 |

**回放策略**（与安卓一致）：
- `PlaybackFps = clamp(frames / 实际时长秒数, 1, 15)`，用定时器按这个间隔拉下一帧；
- 预取 2~3 帧缓存，避免卡顿；
- 拖动进度条时丢弃在途请求（用序号标记，回来的旧请求直接丢）。

### 4.3 实时声音（听服务端）

| 端点 | 说明 |
| --- | --- |
| `GET /api/audio/devices` | `{devices:["麦克风1",...], current:2, running:true, listeners:0, recordMicAudio:false, captureSystemAudio:true, systemAudioStatus:"采集中（扬声器 …）"}` |
| `GET /api/audio?dev=N` | **chunked 流**，body 是裸 µ-law 字节（16kHz 单声道，每 20ms 320 字节，16KB/s） |

- `dev=-1` 表示服务端默认设备。
- 客户端收到字节后：**每 320 字节 → µ-law 解码成 320 个 int16 → 送 AudioRenderer**。
- µ-law 解码（标准 G.711，与 Windows/安卓实现一致）：

```ts
function ulawToPcm(u: number): number {
  u = ~u & 0xff;
  const sign = u & 0x80 ? -1 : 1;
  const exponent = (u >> 4) & 0x07;
  const mantissa = u & 0x0f;
  let sample = ((mantissa << 3) + 0x84) << exponent;
  sample -= 0x84;
  return sign * sample; // int16 范围
}
```

### 4.4 对讲（手机说 → 服务端听）

| 端点 | 说明 |
| --- | --- |
| `GET /api/talk` | `{enabled:true, mode:"speaker", talkers:1, output:"本机扬声器", sampleRate:16000, blockBytes:320}` |
| `POST /api/talk?dev=N&name=手机` | **请求体是裸 µ-law 字节流**，20ms/320B，一直 POST 直到停止（chunked） |

- **先 GET 查 `enabled`**，为 false 时**不要打开麦克风**（隐私）。
- 采集：`AudioCapturer` 16kHz/单声道/PCM16 → 每 320 样本编码成 320 字节 µ-law → 写入请求体。
- µ-law 编码：

```ts
function pcmToUlaw(sample: number): number {
  const BIAS = 0x84, CLIP = 32635;
  let sign = sample < 0 ? 0x80 : 0;
  if (sample < 0) sample = -sample;
  if (sample > CLIP) sample = CLIP;
  sample += BIAS;
  let exponent = 7;
  for (let mask = 0x4000; (sample & mask) === 0 && exponent > 0; mask >>= 1) exponent--;
  const mantissa = (sample >> (exponent + 3)) & 0x0f;
  return (~(sign | (exponent << 4) | mantissa)) & 0xff;
}
```

### 4.5 远程命令

| 端点 | 说明 |
| --- | --- |
| 走 WebSocket | `{"t":"exec", ...}`，见 3.2；不需要 HTTP |

### 4.6 文件浏览（服务端文件）

| 端点 | 说明 |
| --- | --- |
| `GET /api/files/drives` | 盘符列表，含 `totalBytes/freeBytes/usedPercent/totalText/freeText` |
| `GET /api/files?path=` | 目录列表；**path 为空 = 「此电脑」**（返回 kind=computer + drives） |
| `GET /api/files/detail?path=` | 详情；`preview` 字段决定能否在线看（image/video/audio/text/binary） |
| `GET /api/files/preview?path=&max=50000` | 文本预览（**max 单位是字符**）；图片直接返回图片字节；音视频 415 |
| `GET /api/files/download?path=` | 文件流，支持 Range |

目录项字段（**注意大小写与命名，这是联调踩过的坑**）：

```jsonc
{ "name":"a.mp4", "path":"D:\\Media\\a.mp4", "kind":"file", "isDir":false,
  "size":1234567, "sizeText":"1.2 MB", "modified":"2026-11-27 10:00:00",
  "modifiedMs":1795764000000, "ext":".mp4", "hidden":false, "link":false }
```

列表响应：`{ok, path, name, parent, canUp, kind:"computer"|"directory", count, truncated, entries:[...], drives:[...]}`

详情响应（平铺，**没有 extra 嵌套**）：`{ok, kind, path, name, ext, isDir, size, sizeText, drive, created, modified, accessed, readOnly, hidden, system, archive, link, attributes, preview, mime, width, height, durationSeconds, bitrateKbps, lines, encoding, textPreview, fileVersion, fileCount, dirCount, totalBytes}`

### 4.7 任务管理器 / 窗口管理器

| 端点 | 说明 |
| --- | --- |
| `GET /api/tasks?sort=cpu` | 进程列表 |
| `POST /api/tasks/kill?pid=123&confirm=1` | **必须带 confirm=1**，否则 400 |
| `POST /api/tasks/activate?pid=123` / `minimize?pid=` | 切前台 / 最小化 |
| `GET /api/windows[?all=1]` | 窗口列表 |
| `POST /api/windows/topmost?hwnd=<handle>&on=1` | 置顶 |
| `POST /api/windows/move?hwnd=&x=&y=&w=&h=` | 移动/缩放 |
| `POST /api/windows/show?hwnd=&show=1` / `close?hwnd=&confirm=1` / `activate?hwnd=` | 显示/关闭/切换 |

**关键**：`hwnd` 参数要用响应里的 **`handle` 字符串**（如 `0x30250`），不要用整型（避免精度问题）。

进程项：`{pid, name, title, workingSet, privateBytes, cpu, startedMs, started, foreground, responding, access}`
（`access:false` = 受保护进程，操作会返回 denied）

窗口项：`{hwnd, handle, title, className, process, pid, x, y, w, h, visible, minimized, maximized, topmost, foreground}`

### 4.8 首次授权（重要）

访问 `/api/files*`、`/api/tasks*`、`/api/windows*` 时，若服务端未信任本设备，**服务端会弹窗**（20 秒倒计时）。此时客户端会收到 **403**：

```json
{"ok":false,"code":"forbidden","error":"服务端没有开启「允许客户端浏览本机文件」…"}
```

UI 必须显示「**需要服务端授权，第一次访问会在服务端弹窗确认**」并提供「重试」按钮。

### 4.9 在线升级（可选）

`GET https://gitee.com/api/v5/repos/ngm1145145-cyber/watching/releases/latest`
→ 取 `tag_name` 与 `assets[]`，按文件名 `WatchingMobile-*.apk` 找包；HarmonyOS 无 HAP 资产时提示"暂无鸿蒙版本"。

---

## 5. 功能清单（按优先级）

### P0（没有就不能用）

1. **连接页**：IP、端口、密码输入；「连接」按钮；错误提示（密码错/连不上/端口不通）
2. **实时画面**：全屏显示 PixelMap，适配屏宽；旋转跟随服务端画面比例
3. **触摸控制**：单击=左键单击、拖动=移动+按下/抬起、双指=滚轮、长按=右键
4. **断开**
5. **设置画质**（画质/帧率/最大宽度三档：低/中/高）

### P1（核心体验）

6. **HUD**（顶部浮层，3 秒自动淡出成小圆点）：
   - 画质、旋转锁定、录屏、文件、声音、对讲、命令、截图
7. **录屏回放**：列表（时间/帧数/大小/时长）→ 拖动进度条 → 播放
8. **听服务端声音**：选择设备 → 播放（µ-law 解码）
9. **对讲**：按钮开关，先查 `/api/talk`
10. **远程命令**：输入框 + 执行 + 输出区
11. **截图**：保存当前帧到相册/下载目录

### P2（进阶）

12. **文件浏览器**：盘符 → 目录（5 秒刷新且保持滚动位置）→ 详情 → 下载/预览
13. **任务管理器 / 窗口管理器**
14. **Debug 模式开关**（连接页右上角，确认框期间禁用其它控件）
15. **在线升级检测**（可选）
16. **多服务端收藏**（本地保存多个 host，点击切换）

---

## 6. 建议的目录结构

```
entry/src/main/ets/
├── entryability/EntryAbility.ets        # 入口，加载 Index
├── pages/
│   ├── Index.ets                        # 连接页（IP/端口/密码、收藏、Debug 开关、更新）
│   ├── Live.ets                         # 实时画面 + HUD
│   ├── Recordings.ets                   # 录屏列表 + 回放
│   ├── Files.ets                        # 文件浏览器
│   └── Tasks.ets / Windows.ets          # 任务/窗口管理器
├── model/
│   ├── Protocol.ets                     # 所有 JSON 消息的 interface（照第 3 节抄）
│   ├── FrameParser.ets                  # WF01 二进制帧解析（全帧/增量/分块）
│   ├── ScreenClient.ets                 # WebSocket 封装：连接/重连/发消息/收帧/收 JSON
│   ├── HttpApi.ets                      # 统一 HTTP 封装（Basic 鉴权 + 错误体解析）
│   ├── FilesApi.ets / RecApi.ets / ToolsApi.ets
│   ├── AudioStream.ets                  # /api/audio 拉流 + µ-law 解码 + AudioRenderer
│   ├── TalkStream.ets                   # AudioCapturer + µ-law 编码 + POST /api/talk
│   ├── ULaw.ets                         # 编解码（第 4.3/4.4 节的函数）
│   └── Settings.ets                     # Preferences 持久化（收藏、画质、Debug）
├── view/
│   ├── Hud.ets                          # 顶部浮层
│   ├── KeyPad.ets                       # 屏幕键盘（可选）
│   └── Toast.ets                        # 轻提示
└── res/                                 # 资源
```

---

## 7. HarmonyOS 特有的坑（务必处理）

| 坑 | 处理 |
| --- | --- |
| **WebSocket 需要 INTERNET 权限** | `module.json5` 的 `requestPermissions` 加 `ohos.permission.INTERNET` |
| **明文 HTTP 默认禁止** | HarmonyOS 默认只允许 HTTPS。需在 `module.json5` 加 `"metadata": [{"name":"network_security_config", ...}]`，或用 `http.request` 时允许明文 —— 具体查当前 API 版本的「网络安全配置」开关，**这是最容易卡住的一步** |
| **后台断连** | 切后台 30 秒内会被挂起。做法：`onPageHide` 主动断开，`onPageShow` 重连；或申请长时任务 |
| **PixelMap 内存** | 解码后必须 `release()`，否则几十帧就 OOM |
| **µ-law 无内置支持** | 自己实现（第 4.3 节）；`AudioRenderer` 只吃 PCM |
| **AudioRenderer 格式** | 必须显式设 `sampleRate: 16000, channel: 1, sampleFormat: SAMPLE_FORMAT_S16LE, encodingType: ENCODING_TYPE_RAW` |
| **相册写入** | 用 `photoAccessHelper.createAsset`，需要 `ohos.permission.WRITE_IMAGEVIDEO`（或用户授权） |
| **大文件下载** | 用 `http.createHttp().request` 的流式接口或 `requestInStream`，不要一次性读进内存 |
| **密集触摸事件** | 用节流（最多 60 次/秒），否则会淹服务端 |

---

## 8. 与服务端对接时怎么自测

1. 起 Windows 服务端，看托盘「手机访问：http://192.168.x.x:8899/」
2. 浏览器打开这个地址 → 能连上说明服务端正常（网页端是同一套协议）
3. HarmonyOS 客户端先只做「连接 + 显示全帧画面」，通了再做增量帧
4. 抓包/日志：每收到一帧打印 `seq/flags/blocks/jpegLen`，便于定位
5. 文件/任务/窗口这三个模块，**先测 403 分支**（服务端默认关闭），确认提示正确，再让服务端授权

---

## 9. 与 Windows/安卓版本的差异（需要提前告知用户）

| 功能 | Windows | 安卓 | HarmonyOS（本规格） |
| --- | --- | --- | --- |
| 实时画面/控制 | ✅ | ✅ | ✅ |
| 录屏回放 | ✅ | ✅ | ✅ |
| 听声音/对讲 | ✅ | ✅ | ✅ |
| 文件/任务/窗口 | ✅ | ✅ | ✅ |
| **本地屏幕录屏** | ✅ | ❌ | ❌（鸿蒙禁止） |
| **本机截屏到相册** | ✅ | ✅ | ✅ |
| **在线升级** | ✅ | ✅（只下载） | ⚠️ 无 HAP 资产时只能提示 |

---

## 10. 交付验收清单

- [ ] 能手动输入 IP 连接成功，密码错有明确提示
- [ ] 实时画面流畅（全帧 + 增量帧都对），旋转/横竖屏正确
- [ ] 触摸控制能操作远端（含滚轮、右键）
- [ ] 画质三档生效
- [ ] 录屏列表能拉、能拖进度条播放、能播放 MP4（用系统播放器或内置）
- [ ] 能听服务端声音（有声/静音都不炸）
- [ ] 对讲能开能关，服务端日志有开始/结束
- [ ] 远程命令能执行并显示输出
- [ ] 截图能存到相册
- [ ] 文件浏览能进目录、能回上级、能下载（含中文文件名）
- [ ] 任务/窗口管理器可用，403 时提示正确
- [ ] 切后台/回前台能正确断连/重连
- [ ] 无内存泄漏（连续看 10 分钟画面，内存不持续上涨）

---

## 附：最小可用骨架伪代码

```ts
// ScreenClient.ets 核心
import webSocket from '@ohos.net.webSocket';

export class ScreenClient {
  private ws = webSocket.createWebSocket();
  onFrame?: (buf: ArrayBuffer) => void;
  onJson?: (msg: any) => void;
  onState?: (ok: boolean, err?: string) => void;

  connect(host: string, port: number, pwd: string) {
    const auth = 'Basic ' + base64(':' + pwd);
    this.ws.on('open', () => {
      this.ws.send(JSON.stringify({ t: 'hello', kind: 'android', name: 'HarmonyOS', version: '1.0.21' }));
      this.onState?.(true);
    });
    this.ws.on('message', (err, data) => {
      if (typeof data === 'string') this.onJson?.(JSON.parse(data));
      else this.onFrame?.(data as ArrayBuffer);
    });
    this.ws.on('close', () => this.onState?.(false, '连接断开'));
    this.ws.on('error', (e) => this.onState?.(false, '连接失败'));
    this.ws.connect(`ws://${host}:${port}/ws`, { header: { Authorization: auth } });
  }

  send(msg: object) { this.ws.send(JSON.stringify(msg)); }

  quality(q: number, fps: number, maxw: number) {
    this.send({ t: 'quality', q, fps, maxw });
  }

  touch(kind: string, x: number, y: number, button?: string) {
    this.send({ t: 'input', kind, x, y, button });
  }

  close() { this.ws.close(); }
}
```

```ts
// FrameParser.ets 核心
export interface Frame { full: boolean; width: number; height: number; seq: number; blocks: number; jpeg: Uint8Array; }

export function parseFrame(buf: ArrayBuffer): Frame | null {
  const v = new DataView(buf);
  if (v.getUint8(0) !== 0x57 || v.getUint8(1) !== 0x46 || v.getUint8(2) !== 0x30 || v.getUint8(3) !== 0x31) return null;
  const flags = v.getUint8(5);
  const jpegLen = v.getUint32(16, true);
  if (268 + jpegLen > buf.byteLength) return null;
  return {
    full: (flags & 1) !== 0,
    width: v.getUint16(6, true),
    height: v.getUint16(8, true),
    seq: v.getUint32(10, true),
    blocks: v.getUint16(14, true),
    jpeg: new Uint8Array(buf, 268, jpegLen),
  };
}
```

---

**文档版本**：对应 Watching 1.0.21。协议若有变更，以 `src/Watching/Common/Protocol.cs` 与 `src/Watching/Server/NetServer.cs` 为准。
