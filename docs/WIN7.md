# Windows 7 版（.NET Framework 4.8）

> 目标：让 Win7 / Win8 / Win8.1 的机器也能跑 Watching 的服务端和客户端。
> 做法：**同一套源码**再编译一份到 `net48`，用一层兼容代码补齐老框架缺的 API，
> 而不是另开一份会慢慢分叉的代码。

---

## 1. 为什么不是「再写一个 Win7 版」

现代版是 `net10.0-windows`。Win7 上装不了 .NET 10（.NET 6 起就不支持 Win7 了），
所以必须落到 **.NET Framework 4.8**（Win7 能装的最后一个官方运行时）。

如果复制一份源码另改，两边修 bug 会立刻分叉。这里的做法是：

- 源码仍然只有一份：`src/Watching/Common|Server|Desktop|web`
- 现代版由 `src/Watching.Core` 引用它（`net10.0-windows`）
- Win7 版由 `src/Watching.Win7/Watching.Win7.Core` 引用**同一批文件**（`net48`），
  只是多定义了一个 `WIN7` 编译常量
- 老框架没有的 API 全部收敛到两个文件里，用 `#if WIN7` 给两套实现

---

## 2. 目录结构

```
src/Watching.Win7/
├─ Watching.Win7.Core/          net48 共享库（链接 ..\Watching\ 下的源码）
│   ├─ Watching.Win7.Core.csproj
│   ├─ GlobalUsings.cs          补齐 net48 工程缺的隐式 using（和现代版对齐）
│   └─ Compat/
│       ├─ Json.cs              System.Text.Json 的最小替代实现
│       └─ IsExternalInit.cs    C# 9 `init;` 访问器需要的标记类型
├─ Watching.Win7.Server/        → WatchingServerWin7.exe（链接现代版的 Program.cs）
└─ Watching.Win7.Client/        → WatchingClientWin7.exe（链接现代版的 Program.cs）
```

以及共享源码里的一个兼容层文件：

```
src/Watching/Common/Compat.cs   Math.Clamp / Environment.TickCount64 / PBKDF2 /
                                FixedTimeEquals / 随机数 / File.Move(...,true) /
                                Stream.ReadAsync(Memory) / 定长字节查找 ...
```

现代构建走 `#else` 分支（原生的 .NET API），Win7 构建走 `#if WIN7` 分支（等价实现），
**调用方只写 `Compat.Xxx(...)`，两边共用同一行代码。**

---

## 3. 构建

```powershell
# 只要 Win7 版（需要一次 NuGet 还原：System.Memory）
powershell -ExecutionPolicy Bypass -File .\build-win7.ps1

# 产物
dist\WatchingWin7-Server.zip    约 0.27 MB
dist\WatchingWin7-Client.zip    约 0.27 MB
```

包里附了 `check-dotnet.cmd`（双击看 Release 是否 ≥528040）和 `README-Win7-RUNTIME.txt`（安装步骤 + 官方下载页）；
Win7 机器上先跑一下那个 cmd 就知道缺不缺运行时。

包很小是因为**不带运行时**：目标机只要有 .NET Framework 4.8 就行（Win7 SP1 装完更新一般都有；
没有就装一次微软官方的离线运行时，约 110 MB）。

Win7 上首次运行可能弹「Windows 已保护你的电脑」或防火墙提示：
- 前者：点「更多信息 → 仍要运行」，或先解除文件锁定；
- 后者：勾选「专用网络」放行，否则手机/别的电脑连不上。

命令行参数和现代版完全一致：

```bat
WatchingServerWin7.exe                 :: 托盘 + 推流（默认 8899）
WatchingClientWin7.exe --host 192.168.1.8
WatchingClientWin7.exe --rec           :: 直接打开「录屏」页
WatchingServerWin7.exe --config D:\watching\config.json --port 9000 --fps 15
```

---

## 4. 移植时踩到的坑（都在编译期暴露并已修）

| 现代 API | net48 的做法 |
| --- | --- |
| `System.Text.Json` | 自写 `Compat/Json.cs`：反射版 POCO/List/Dictionary 序列化 + 递归下降解析，支持 `[JsonPropertyName]` / `[JsonIgnore]` / `WriteIndented` / `WhenWritingNull` |
| `Math.Clamp` | `Compat.Clamp`（int/long/float/double） |
| `Environment.TickCount64` | `Compat.NowMs`（`Stopwatch` 单调毫秒） |
| `Rfc2898DeriveBytes.Pbkdf2(...)` | `Compat.Pbkdf2`（实例构造 + `HashAlgorithmName.SHA256`） |
| `CryptographicOperations.FixedTimeEquals` | `Compat.FixedTimeEquals`（定长异或循环） |
| `RandomNumberGenerator.GetBytes(n)` | `Compat.RandomBytes`（`Create().GetBytes`） |
| `File.Move(src, dst, overwrite)` | `Compat.MoveReplace`（先删后移） |
| `Environment.ProcessPath` | `Compat.ExecutablePath`（`Assembly.GetEntryAssembly().Location`） |
| `Stream.ReadAsync(Memory<byte>)` / `WriteAsync(Memory<byte>)` | `Compat.ReadAsync` / `WriteAsync`（`byte[] + offset + count` 重载） |
| `int.TryParse(ReadOnlySpan<char>)` | `Compat.TryParseInt`（Win7 分支先 `ToString()`） |
| `Span<T>.IndexOf(byte)`（帧扫描） | `Compat.IndexOfByte`（Win7 分支用字节循环） |
| `BinaryPrimitives` / `Span<byte>` | 引 `System.Memory` 4.5.5 NuGet（net48 可用，随包发布 4 个 dll） |
| `ClientWebSocket.SendAsync(byte[], ...)` | 改成 `ArraySegment<byte>`（两种框架都接受） |
| `ClientWebSocketOptions.RemoteCertificateValidationCallback` | 删掉（服务端本来就只有明文 `ws://`） |
| `UdpClient.ReceiveAsync(CancellationToken)` | Win7 分支用无参重载 |
| `ConcurrentDictionary.TryRemove(KeyValuePair)` | 改用 `ICollection.Remove(kvp)`（并发字典上同样线程安全） |
| `HttpContent.ReadAsStringAsync(ct)` | 去掉 `ct`（请求超时不受影响） |
| C# 9 `init;` | `IsExternalInit` 标记类型 |
| `ImplicitUsings` | `GlobalUsings.cs` 手工补齐，让共享源码在两个工程里看到同样的隐式 using |
| 单实例互斥体 / 样式表 pack URI | 用 `App.Flavor` 区分：`Watching.Win7.Server`、`Watching.Win7.Core;component/Themes/Styles.xaml`，这样同一台机器上现代版和 Win7 版不会互相顶掉 |

另外顺手修掉一个真 bug：`CommandLineOptions.Port` 原来默认就是 `8899`，
导致 `--config` 指定的配置里的端口被默认值覆盖（Win7/现代版都受影响）。

---

## 5. 实测记录（2026-11-01，本机 Windows 10 x64 + .NET Framework 4.8 运行时）

| 项 | 结果 |
| --- | --- |
| `Watching.Win7.Core` 编译 | 通过，0 错误（首次需要还原 `System.Memory`） |
| 服务端启动 / 监听 | 通过（`0.0.0.0:8899` 及自定义端口；托盘图标未单独截图确认，但托盘创建失败会直接退出） |
| `GET /health` | 200，`ok` |
| `GET /`（内嵌手机页面） | 200，2978 B —— 内嵌网页资源在 net48 程序集里也读得到 |
| `GET /api/info` | 200，JSON 由自写序列化生成，字段正确 |
| `GET /api/recordings` | 200，1085 B，7 段；PowerShell `ConvertFrom-Json` 能正常解析 |
| `GET /api/recordings/{file}/frame?i=N` | 200，83864 B，首字节 `FF D8` |
| 客户端连接（WebSocket 握手 + 鉴权字段） | 通过：服务端日志 `客户端接入 [pc]`，客户端日志 `客户端已连接` |
| 实时画面 | 通过：状态栏 `12 fps · 924 KB/s · 1366×768 · 增量 79%`（增量编码在 net48 下同样工作） |
| 录屏页 | 通过：7 段列表（帧数/大小/时长/回放帧率）、自动选中最新一段、首帧显示、▶ 播放推进到 `5 / 634`、进度条/保存帧/删除按钮均正常 |
| 发布包（zip） | 通过：`dist\WatchingWin7-Server\` 与 `-Client\` 直接运行，接口与界面同上 |

---

## 5.5 排障：勾了「自动录屏」但录屏目录里没文件

1. 托盘右键 → 先看菜单里那一行：**「自动录屏：录制中」** 还是 **「未开启」**；
   点它可以直接打开录屏文件夹，确认你找的目录对不对。
2. 托盘右键 → **「录屏自检（抓一张试试）」**，它会真的抓屏 + 编码 + 写盘，逐项告诉你哪一步失败：
   - 「自动录屏：未开启」→ 设置里没勾上（或没点「保存」）
   - 「抓屏取样：全黑」→ Win7 上 BitBlt 没拿到画面（远程桌面/会话 0/显卡驱动）
   - 「能写文件=False」→ 目录权限问题（换个录屏目录）
   - 全 ✓ 但没文件 → 把 `%AppData%\Watching\watching.log` 里 `[录屏]` 开头的行发出来
3. 也可以浏览器打开 `http://127.0.0.1:8899/api/selftest`（要访问密码）看同样内容。
## 6. 未验证 / 已知限制（如实标注）

- **没有真正的 Windows 7 机器**：以上是在 Windows 10 上运行 net48 构建验证的。
  .NET Framework 4.8 的 API 面在 Win7 上是一样的，但 Win7 的 WPF 渲染、托盘、DPI、
  防火墙提示等只能在真机上确认。**请在一台 Win7 上跑一次再对外发布。**
- Win7 没有系统级 emoji 字体：标签页上的 📼 会显示成小方块（不影响功能，可以后续换成纯文字）。
- Win7 的 `Graphics.CopyFromScreen` 抓屏在有 Aero 主题时正常；关闭 Aero（经典主题）没测。
- 远程控制（SendInput）在 Win7 上没实测键鼠注入；代码路径与 UIPI 相关的逻辑未改。
- 录屏（服务端自动录屏）在 Win7 上只验证了「接口能读、能播放」，没有让它持续录几小时看体积/CPU。
- 麦克风采集/监听用的是 winmm（waveIn/waveOut），Win7 原生支持，但**没在 Win7 上实测过声音**（本机是 Win10 + VB-Cable 环回验证的）。
- `Watching.Win7.Core` 没有做 IL 裁剪/混淆；包很小是因为不带运行时，不代表可以在 Win7 上省掉 .NET Framework。
