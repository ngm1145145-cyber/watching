# 自签名代码签名证书（#34）

> 目标：让 Windows 认为 Watching 的 exe 是「有名字的发布者」签的，不再显示「未知发布者」。
> 做法：自己签一张**代码签名证书**，签 exe，然后在每台机器上把它装进「受信任的根证书颁发机构」
> + 「受信任的发布者」。软件首次启动时会检测，没装就提权装一次（弹一次 UAC）。
>
> ⚠ **这张证书不参与任何网络通信**。它只用来标识别发布者，不加密流量、不做 HTTPS、
> 不改 `NetServer` —— 局域网里的画面/控制仍然是**明文 HTTP**（和以前完全一样）。

---

## 1. 这张证书是什么

| 项目 | 值 |
| --- | --- |
| 类型 | 自签名（Subject == Issuer），末端实体证书 |
| 主体名 | `CN=ngm1145145` |
| 基本约束 | `CA=false`（不能拿去签别的证书） |
| 密钥用法 | `DigitalSignature` |
| 增强密钥用法 | 代码签名 `1.3.6.1.5.5.7.3.3`（Authenticode 认的就是它） |
| 密钥 | RSA 2048 |
| 签名算法 | SHA-256 |
| 有效期 | 生成前 1 天 ~ **9999-01-01** |

没有用「根 CA + 叶证书」两层结构：只有一张自签名证书、只需要把它自己装进受信任根证书，
代码量和运维都少一半，Windows 验链时链到自己就结束，效果一样。
（真要做两层，`--install-cert` 那段校验代码要跟着改，不建议。）

### 文件在哪

```
%AppData%\Watching\certs\
├─ watching-codesign.pfx   带私钥（**只留在做签名的那台机器**）
├─ watching-codesign.cer   只有公钥（随程序分发，装信任用的就是它）
└─ key.txt                 pfx 的随机密码（32 位，不进日志、不上屏）
```

`.cer` 的查找顺序（程序里写死，不接受任何外部路径参数）：

1. `%AppData%\Watching\certs\watching-codesign.cer`
2. `<exe 同目录>\certs\watching-codesign.cer`
3. `<exe 同目录>\watching-codesign.cer`

---

## 2. 首次启动会发生什么

服务端 `Program.Main` 里两处挂钩（都在 `src/Watching.Server/Program.cs`）：

```csharp
// 单实例检查之前：处理 --install-cert
if (Watching.Server.CertificateSetup.TryHandleInstallCert(args)) return;

// 托盘起来之后：排进消息循环做检测
app.Dispatcher.BeginInvoke(new Action(Watching.Server.CertificateSetup.StartupCheck));
```

`CertificateSetup.StartupCheck()` 的判断顺序：

1. **找不到 `.cer`** → 只写一行日志，什么都不弹。
   （程序是没有证书的普通版本，照常运行。）
2. **`LocalMachine\Root` 和 `LocalMachine\TrustedPublisher` 里都有这张证书** → 写日志，结束。
3. **之前拒绝过安装**（`%AppData%\Watching\certs\install-skipped.txt` 里有这张证书的指纹）
   → 不弹窗，只写日志说明「可以手动重试」。
4. **当前进程已经是管理员** → 直接装，不弹 UAC。
5. 其它情况 → 弹一个「要不要现在安装」的确认框：
   - 选「否」→ 写日志 + 落跳过标记，以后不再问；
   - 选「是」→ 以管理员身份重新启动自己：

     ```
     WatchingServer.exe --install-cert      (ProcessStartInfo.Verb = "runas" → 弹 UAC)
     ```

提权后的那个进程会：

- 重新读那张 `.cer`，逐项校验（主体名 / 自签名 / 代码签名 EKU / RSA ≥ 2048 / 没过期 / 可选指纹锁定）；
- 如果**当前 exe 已经有 Authenticode 签名**，还要求「待装证书的公钥 == 当前 exe 签名者的公钥」
  （防止有人往 `%AppData%` 塞一张别的根证书骗提权安装）；
- 装进 `LocalMachine\Root` + `LocalMachine\TrustedPublisher`；
- 写日志：

  ```
  [证书] 已安装到受信任根证书：<指纹>
  [证书] 已安装到受信任的发布者：<指纹>
  ```

- 弹一个「安装完成」对话框，然后退出（不会启动第二个服务端）。

`--install-cert` 的硬边界：**只能装程序自带的那张证书**，路径写死；命令行不认任何路径参数。
否则等于开了一个「任意根证书安装」的后门。

### 手动重试的四种方式

```powershell
# 1) 托盘菜单：右键托盘图标 →「安装代码签名证书…」（没装时显示「需要管理员」，已装显示「已信任」）

# 2) 直接给 exe 传参数（会弹 UAC）
WatchingServer.exe --install-cert

# 3) 双击 / 右键管理员运行
tools\certs\install-cert.bat

# 4) 管理员 PowerShell 里跑脚本
powershell -ExecutionPolicy Bypass -File tools\certs\make-codesign-cert.ps1 -Install
```

托盘菜单那个入口对应 `TrayIcon.Rebuild()` 里的三行（`CertificateSetup.MenuLabel()` +
`CertificateSetup.InstallNow()`）：

```csharp
var certItem = new WinForms.ToolStripMenuItem(CertificateSetup.MenuLabel());
certItem.Click += (_, _) => CertificateSetup.InstallNow();
menu.Items.Add(certItem);
```

---

## 3. 手动脚本怎么用

三个脚本都在 `tools/certs/`，都是 **UTF-8 带 BOM**（改了请保留 BOM，否则 Windows PowerShell 5.1
会把中文读乱、直接语法报错）。

### 3.1 生成证书（一台机器做一次）

```powershell
# 生成（默认 %AppData%\Watching\certs，CN=ngm1145145，有效期到 9999-01-01）
powershell -ExecutionPolicy Bypass -File tools\certs\make-codesign-cert.ps1

# 生成 + 装进本机受信任根证书/受信任的发布者（需要管理员）
powershell -ExecutionPolicy Bypass -File tools\certs\make-codesign-cert.ps1 -Install

# 重新生成（换机器、私钥泄露、改主体名）
powershell -ExecutionPolicy Bypass -File tools\certs\make-codesign-cert.ps1 -Force -Install

# 生成的同时把 .cer 复制进发布目录（给别人用的那份）
powershell -ExecutionPolicy Bypass -File tools\certs\make-codesign-cert.ps1 -ExportCerTo dist\WatchingServer

# 卸载信任（加 -Force 连 pfx/cer/key.txt 一起删）
powershell -ExecutionPolicy Bypass -File tools\certs\make-codesign-cert.ps1 -Remove -Force
```

生成完会打印主体名、指纹、有效期、密钥位数、EKU、以及本机两个存储位置的安装状态。
私钥和 `key.txt` 的 ACL 会收紧到「当前用户 + SYSTEM」，并把继承来的 Everyone/Users 权限摘掉。

### 3.2 给 exe 签名

```powershell
# 签 dist 下的 Watching*.exe（递归；默认只签自己的 exe）
powershell -ExecutionPolicy Bypass -File tools\certs\sign-exe.ps1

# 连 dist 里的第三方 exe 一起签（会把 ffmpeg / 微软 createdump.exe 的原有签名覆盖掉，慎用）
powershell -ExecutionPolicy Bypass -File tools\certs\sign-exe.ps1 -All

# 只签编译输出目录
powershell -ExecutionPolicy Bypass -File tools\certs\sign-exe.ps1 -Path src\Watching.Server\bin\Release

# 只检查签名状态（不签名）
powershell -ExecutionPolicy Bypass -File tools\certs\sign-exe.ps1 -Verify

# 已经有签名的跳过 / 打时间戳
powershell -ExecutionPolicy Bypass -File tools\certs\sign-exe.ps1 -SkipSigned -TimestampServer http://timestamp.digicert.com
```

- 签名**不需要管理员**；脚本直接从 `.pfx` 拿私钥签，不往证书存储里塞东西。
- 默认过滤 `Watching*.exe`：`dist` 里混着 `ffmpeg.exe` 和 .NET 运行时的 `createdump.exe`，
  重签会把厂商原来的签名覆盖掉，所以默认不碰。
- 签正在运行的 exe 会失败（文件占用），脚本会跳过并最后汇总。
- **每次重新编译/发布后都要重签** —— 签名是文件的一部分，重新生成 exe 就把签名丢了。
  `build-*.ps1` 没有改动，所以签名是发布流程里单独的一步。

### 3.3 自检（排查「怎么还是未知发布者」）

```powershell
powershell -ExecutionPolicy Bypass -File tools\certs\check-cert.ps1

# 只看某几个 exe
powershell -ExecutionPolicy Bypass -File tools\certs\check-cert.ps1 -Exe dist\WatchingServer\WatchingServer.exe
```

只读，不改任何东西。打印：证书内容、四个存储位置（本机/当前用户 × 根证书/发布者）的安装状态、
exe 的签名状态和签名者指纹、以及和 `.cer` 是否对得上。

---

## 4. 发布流程（一次性 + 每次发版）

`make-codesign-cert.ps1` 输出的指纹建议填进 `src/Watching/Server/CertificateSetup.cs`：

```csharp
public const string PinnedThumbprint = "";   // 填上 40 位 SHA-1 指纹后，只允许装这一张
```

填了之后，即使有人替换掉 `%AppData%` 里的 `.cer`，提权进程也会拒绝安装。

```powershell
# 一次性
powershell -ExecutionPolicy Bypass -File tools\certs\make-codesign-cert.ps1 -Install
# 把指纹填进 PinnedThumbprint

# 每次发版
dotnet publish ...                                          # 先出包（build-*.ps1 不变）
powershell -ExecutionPolicy Bypass -File tools\certs\sign-exe.ps1
powershell -ExecutionPolicy Bypass -File tools\certs\sign-exe.ps1 -Verify
powershell -ExecutionPolicy Bypass -File tools\certs\make-codesign-cert.ps1 -ExportCerTo dist\WatchingServer
```

把 `watching-codesign.cer` 和 exe 放在同一个目录，别人拿到程序首次启动时程序自己就能找到并装信任。

---

## 5. 安全边界与风险（如实说）

**证书提供什么**

- 装了信任的机器上：`属性 → 数字签名` 显示「已验证的发布者」，UAC 弹窗显示发布者名字而不是「未知发布者」。
- 没装信任的机器：显示「未知发布者」，程序照常运行。

**证书不提供什么**

- **不加密任何网络流量**：服务端还是明文 HTTP，局域网里能看到明文画面和控制指令（本来就是这样，这是 #34 之外的议题）。
- **不解决 SmartScreen 信誉**：自签名证书没有微软的发布者信誉，从网上下载的 exe 仍可能弹
  「Windows 已保护你的电脑」。要让 SmartScreen 也不拦，只能买商业证书（普通 OV 即可，
  EV 更省事）并积累下载信誉 —— 这属于「省掉每台机器装一次」的便利，**不是必须**。
- 不是「一次签完所有机器都认」：**每台机器都要装一次**（这正是首次启动自动安装的原因）。

**私钥**

- `watching-codesign.pfx` + `key.txt` 泄露 = 别人能用 `CN=ngm1145145` 的名义签程序。
  两个文件已经在脚本里收紧 ACL（当前用户 + SYSTEM），**不要提交、不要打包、不要发给别人**。
- 泄露处理：`make-codesign-cert.ps1 -Force` 重新生成 → 每台机器 `-Remove` 旧证书再 `-Install` 新的 →
  重新签所有 exe → 更新 `PinnedThumbprint`。

**提权安装的防护**

- `--install-cert` 不认路径参数，证书位置写死（`%AppData%\Watching\certs` / exe 同目录）。
- 安装前校验主体名、自签名、代码签名 EKU、RSA 位数、是否过期、可选指纹锁定。
- 当前 exe 已有签名时，还要求待装证书公钥与签名者公钥完全一致。
- 装根证书本身是需要管理员的动作，安全软件可能会记录/告警，这属于预期行为。

**有效期 9999-01-01**

- 已实测：用 `CertificateRequest` 生成的证书，`.NET Framework 4.8` 读回来 `NotAfter` 就是 `9999-01-01`，
  导出/导入 pfx、`.cer` 都正常。
- 未实测：Windows 证书管理界面、`certutil`、其它工具在 9999 年这个值上的显示/兼容性；
  极少数老组件对 `GeneralizedTime` 的超长年份处理不好（生成时已按 ASN.1 规则编码）。
  日常使用只要「现在能验签」就行，这个有效期只是省得三年一换。

**其它已知限制**

- 双击 `.ps1` 可能被执行策略拦（用 `.bat`，或 `-ExecutionPolicy Bypass`）。
- 脚本必须保持 **UTF-8 带 BOM**，否则 PS 5.1 会把中文注释读成乱码并语法报错。
- Win7 版（`net48`）走同一套 `CertificateSetup.cs`（`#if WIN7 || NET48` 分支用
  `new X509Certificate2(path)`，现代版用 `X509CertificateLoader`），但**本轮没有编译验证**。
- 用户拒绝 UAC 后不会反复骚扰（跳过标记按证书指纹记录）。换证书后会自动重新检测。
- 卸载需要管理员才能删掉 `LocalMachine` 的那两份；非管理员只清当前用户存储。

---

## 6. 排错

| 现象 | 检查 |
| --- | --- |
| 属性里还是「未知发布者」 | `check-cert.ps1`：证书是否已装进两个位置？exe 是否用这张证书签的（指纹对得上）？ |
| 签名状态是 `UnknownError` | 签名在，但这台机器没信任这张证书（链断在不受信任的根）。装信任即可。 |
| 启动不弹安装提示 | 看 `%AppData%\Watching\watching.log` 的 `[证书]` 行：没找到 .cer / 已信任 / 之前拒绝过。 |
| UAC 之后没装上 | 日志里会有「拒绝安装：…」的原因（主体名、EKU、公钥不一致、指纹不匹配）。 |
| 装了信任但还是不显示发布者 | exe 是签名**之后**又被改过（重新编译/覆盖），重签一次。 |
| 换机器后要重新做 | 只把 `.cer` 放 exe 同目录即可；`--install-cert` 只能装已存在的那张。 |

日志里的关键行：

```
[证书] CN=ngm1145145，指纹 XXX，有效期至 9999-01-01，受信任根证书=未装，受信任的发布者=未装
[证书] 已请求管理员权限安装代码签名证书（--install-cert）
[证书] 已安装到受信任根证书：XXX
[证书] 已安装到受信任的发布者：XXX
```

---

## 7. 这次的改动范围

| 文件 | 说明 |
| --- | --- |
| `src/Watching/Server/CertificateSetup.cs` | 新增。检测 + 提权安装 + 校验 + 托盘/启动入口（net48 与 net10 共用） |
| `src/Watching.Server/Program.cs` | 加了 2 处调用（`--install-cert` 处理、启动检测） |
| `src/Watching/Server/TrayIcon.cs` | 加了 1 个托盘菜单项「安装代码签名证书…」 |
| `tools/certs/make-codesign-cert.ps1` | 新增。生成 / 安装 / 卸载 / 导出 `.cer` |
| `tools/certs/sign-exe.ps1` | 新增。批量签名 / `-Verify` |
| `tools/certs/check-cert.ps1` | 新增。只读自检 |
| `tools/certs/install-cert.bat` | 新增。自提权安装（右键管理员亦可） |
| `tools/certs/uninstall-cert.bat` | 新增。自提权卸载 |
| `docs/CERT.md` | 本文 |

没有动 `NetServer.cs`（不做 HTTPS）、没有动 `SettingsWindow` / `AppConfig` / `ServerHost` /
`ScreenRecorder` / `build-*.ps1`，没有引入 NuGet，没有改版本号。

**本轮没有编译**（按用户要求最后统一编译）。已实测的是三个 `.ps1` + 两个 `.bat`：
生成 → 导出 → 签名 → `Get-AuthenticodeSignature` 校验 → `-Remove` 全链路在本机跑通；
`CertificateSetup.cs` 用到的 API 在 .NET Framework 4.8 和 .NET 10 的参考程序集里都确认存在，
但**装进 `LocalMachine\Root` 后的 `Valid` 状态没有实测**（本环境不是管理员，无法写本机根证书存储）。
