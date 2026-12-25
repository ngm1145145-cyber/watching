using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Windows;
using MessageBox = System.Windows.MessageBox;
using Watching.Common;

namespace Watching.Server;

/// <summary>
/// #34 自签名「代码签名」证书：检测本机是否信任 + 首次启动时提权安装。
///
/// 这张证书只用来告诉 Windows「这个 exe 的发布者是谁」，让文件属性里显示「已验证的发布者」，
/// 不参与任何网络通信，也不加密局域网传输（服务端仍然走明文 HTTP）。
///
/// 「已信任」= 两个位置都装上了（都是 LocalMachine，需要管理员）：
///   1. 受信任的根证书颁发机构（Root）      —— 让证书链能验到底，签名才会是 Valid
///   2. 受信任的发布者（TrustedPublisher）   —— 让发布者名字直接显示成可信主体
///
/// 证书从哪来（顺序写死，不接受任何外部路径参数）：
///   1. **exe 内嵌资源** <c>Watching.Assets.certs.watching-codesign.cer</c>
///      —— 构建期签名脚本把 .cer 复制进 Assets\certs\ 后由 csproj 嵌进来，换机器不用单独放文件
///   2. %AppData%\Watching\certs\watching-codesign.cer（脚本默认生成处）
///   3. &lt;exe 同目录&gt;\certs\watching-codesign.cer
///   4. &lt;exe 同目录&gt;\watching-codesign.cer
/// 内嵌的**只有公钥**：私钥（pfx + key.txt）永远不进仓库、不进安装包。
///
/// 安全边界（重要，改代码前先读）：
///   * --install-cert 只装「本程序自带的那张证书」：优先内嵌资源，其次上面三个固定路径，
///     不接受任何命令行路径参数 —— 否则等于给了一个「任意根证书安装」的后门。
///   * 装之前逐项校验：主体名、自签名、代码签名 EKU、RSA 位数、是否过期、可选指纹锁定。
///   * 当前 exe 若已有 Authenticode 签名，额外要求「待装证书的公钥 == 当前程序签名者的公钥」，
///     这样有人往 %AppData% 塞一张别的根证书也装不进去。
///   * 用户拒绝 UAC 后只写日志 + 落一个跳过标记，不再每次启动都弹；想装走托盘菜单。
/// </summary>
public static class CertificateSetup
{
    /// <summary>证书主体名。证书是自签名的，所以 Subject == Issuer == 这个值。</summary>
    public const string ExpectedSubject = "CN=ngm1145145";

    /// <summary>代码签名增强密钥用法 OID（Authenticode 认的就是它）。</summary>
    public const string CodeSigningEkuOid = "1.3.6.1.5.5.7.3.3";

    /// <summary>公钥证书文件名（只有公钥，可以随程序一起分发）。</summary>
    public const string CerFileName = "watching-codesign.cer";

    /// <summary>
    /// 内嵌公钥证书的逻辑名。服务端两个 exe 工程（Watching.Server / Watching.Win7.Server）和
    /// 客户端两个 exe 工程都嵌同一份、用同一个名字，所以四个 exe 都能直接读到。
    /// </summary>
    public const string EmbeddedCerName = "Watching.Assets.certs." + CerFileName;

    /// <summary>内嵌资源的后缀兜底（万一以后改了逻辑名前缀，也还能按后缀找到）。</summary>
    private const string EmbeddedCerSuffix = "certs." + CerFileName;

    /// <summary>带私钥的 pfx 文件名（只在做签名的那台机器上，别外传）。</summary>
    public const string PfxFileName = "watching-codesign.pfx";

    /// <summary>提权安装证书用的命令行开关。</summary>
    public const string InstallCertSwitch = "--install-cert";

    /// <summary>用户拒绝过 UAC 的标记文件名（和证书放同一个目录）。</summary>
    public const string SkippedMarkerName = "install-skipped.txt";

    /// <summary>
    /// 期望的证书指纹（SHA-1，40 个十六进制字符）。留空 = 不锁指纹。
    /// 发布前把 tools\certs\make-codesign-cert.ps1 打出来的指纹填在这里，
    /// 就能把「允许安装的证书」唯一固定成这一张（更严格，推荐发布版填上）。
    /// </summary>
    public const string PinnedThumbprint = "";

    /// <summary>证书目录：%AppData%\Watching\certs（和服务端的其它状态文件同级）。</summary>
    public static string CertsDir
    {
        get
        {
            try
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Watching", "certs");
            }
            catch
            {
                return "certs";
            }
        }
    }

    // ---------------- 对外入口 ----------------

    /// <summary>
    /// 处理命令行里的 --install-cert：在提权后的子进程里安装本程序自带的证书。
    /// 返回 true 表示「这个参数我处理完了，主流程直接退出」。
    ///
    /// 必须在「单实例检查」之前调用 —— 提权进程是同一个 exe，如果先做单实例检查，
    /// 它会撞上「服务端已经在运行」直接退出，证书就装不上。
    /// </summary>
    public static bool TryHandleInstallCert(string[] args)
    { using (Watching.Common.Trace.Enter("CertificateSetup.TryHandleInstallCert")) {
        if (args == null) return false;

        bool wanted = false;
        foreach (var raw in args)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            var a = raw.Trim();
            if (string.Equals(a, InstallCertSwitch, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "-install-cert", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "/install-cert", StringComparison.OrdinalIgnoreCase))
            {
                wanted = true;
                break;
            }
        }
        if (!wanted) return false;

        Log.Write("[证书] 收到 " + InstallCertSwitch + "，安装本程序自带的代码签名证书（管理员=" +
                  (IsElevated() ? "是" : "否") + "）");
        InstallFromBundledFile(true);
        return true;
    } }

    /// <summary>
    /// 启动时的检测（在 UI 线程调用，会弹窗/弹 UAC）。
    /// 已信任什么都不做；没信任且没被跳过过就连 UAC 一起引导安装。
    /// 任何异常都不影响程序启动。
    /// </summary>
    public static void StartupCheck()
    { using (Watching.Common.Trace.Enter("CertificateSetup.StartupCheck")) {
        try
        {
            var status = GetStatus();

            if (!status.CerFound)
            {
                Log.Write("[证书] 没有可用的证书（exe 里没内嵌 " + EmbeddedCerName + "，磁盘上也没有 " +
                          status.CerPath + "），跳过发布者信任检测；程序照常运行");
                return;
            }

            Log.Write("[证书] " + status.Describe());

            if (status.Trusted) return;

            if (WasSkipped(status.Thumbprint))
            {
                Log.Write("[证书] 这台电脑之前拒绝过安装证书（托盘菜单「安装代码签名证书…」可以重试）");
                return;
            }

            // 程序本身已经是管理员（比如用户直接「以管理员身份运行」）：直接装，不弹 UAC
            if (IsElevated())
            {
                InstallFromBundledFile(true);
                return;
            }

            var answer = MessageBox.Show(
                "Watching 用的是自签名代码签名证书。\n\n" +
                "这台电脑还没有信任这张证书，所以 Windows 会把程序显示成「未知发布者」。现在就安装吗？\n\n" +
                "· 安装只需要一次，会弹出一次 UAC 管理员确认\n" +
                "· 证书装进「受信任的根证书颁发机构」和「受信任的发布者」\n" +
                "· 证书只用来标识发布者，不加密任何网络传输（局域网仍然是明文 HTTP）\n" +
                "· 选「否」也不影响使用，只是程序会继续显示「未知发布者」",
                "Watching · 安装代码签名证书",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (answer != MessageBoxResult.Yes)
            {
                MarkSkipped(status.Thumbprint);
                Log.Write("[证书] 用户选择不安装证书（已记下，以后不再提示）");
                return;
            }

            if (!RequestElevatedInstall())
            {
                MarkSkipped(status.Thumbprint);
                Log.Write("[证书] 提权安装没能启动（多半是 UAC 被取消），已记下不再提示");
            }
        }
        catch (Exception ex)
        {
            Log.Error("[证书] 启动检测失败（忽略，不影响使用）", ex);
        }
    } }

    /// <summary>托盘菜单入口：手动重试安装（会弹 UAC）。</summary>
    public static void InstallNow()
    { using (Watching.Common.Trace.Enter("CertificateSetup.InstallNow")) {
        try
        {
            var status = GetStatus();

            if (!status.CerFound)
            {
                ShowWarn(
                    "没有可用的证书：exe 里没有内嵌证书，磁盘上也没有\n" + status.CerPath + "\n\n" +
                    "用构建脚本打包（build-split.ps1 / build-win7.ps1 会自动生成证书并把公钥嵌进 exe），\n" +
                    "或者把 " + CerFileName + " 放到程序目录（或 %AppData%\\Watching\\certs）。");
                return;
            }

            if (status.Trusted)
            {
                ShowInfo("这台电脑已经信任 Watching 的代码签名证书了。\n\n" + status.Describe());
                return;
            }

            if (IsElevated())
            {
                InstallFromBundledFile(true);
                return;
            }

            var answer = MessageBox.Show(
                "要把 Watching 的代码签名证书装到这台电脑吗？\n\n" +
                "会弹出一次 UAC 管理员确认，然后装进「受信任的根证书颁发机构」和「受信任的发布者」。\n" +
                "这个操作可以撤销（tools\\certs\\uninstall-cert.bat）。\n\n" +
                "证书：\n" + status.Describe(),
                "Watching · 安装代码签名证书",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (answer != MessageBoxResult.Yes) return;

            ClearSkipped();
            if (!RequestElevatedInstall())
                ShowWarn("没能启动提权安装（UAC 可能被取消了）。\n\n可以手动跑：\n右键 tools\\certs\\install-cert.bat →「以管理员身份运行」。");
        }
        catch (Exception ex)
        {
            Log.Error("[证书] 手动安装失败", ex);
            ShowWarn("安装证书失败：" + ex.Message);
        }
    } }

    /// <summary>托盘菜单文字（打开菜单时调用，不弹窗）。</summary>
    public static string MenuLabel()
    { using (Watching.Common.Trace.Enter("CertificateSetup.MenuLabel")) {
        try
        {
            var status = GetStatus();
            if (!status.CerFound) return "安装代码签名证书…（没找到证书）";
            return status.Trusted ? "代码签名证书：已信任" : "安装代码签名证书…（需要管理员）";
        }
        catch
        {
            return "安装代码签名证书…";
        }
    } }

    /// <summary>读取当前证书与本机信任状态（不弹窗、不改任何东西）。</summary>
    public static CertStatus GetStatus()
    { using (Watching.Common.Trace.Enter("CertificateSetup.GetStatus")) {
        var status = new CertStatus { CerPath = FirstCerCandidate() };

        // 1) 优先用 exe 里内嵌的那张公钥证书：构建期签名脚本把 .cer 复制进 Assets\certs\ 后嵌进来，
        //    别的机器上不用再单独放一份 .cer 文件（发布包里那份额外附带的也能用）。
        try
        {
            using var embedded = TryLoadEmbeddedCer();
            if (embedded != null)
            {
                FillStatus(status, embedded, "内嵌资源 " + EmbeddedCerName);
                return status;
            }
        }
        catch (Exception ex)
        {
            Log.Write("[证书] 读内嵌证书失败（接着找磁盘上的）：" + ex.Message);
        }

        // 2) 退回文件查找：%AppData%\Watching\certs → <exe 同目录>\certs → <exe 同目录>。
        string path = FindCerFile();
        if (string.IsNullOrEmpty(path)) return status;

        try
        {
            using var cert = LoadCertificate(path);
            FillStatus(status, cert, path);
        }
        catch (Exception ex)
        {
            status.CerFound = true;
            status.CerPath = path;
            status.Error = ex.GetType().Name + ": " + ex.Message;
        }

        return status;
    } }

    /// <summary>把读到的证书信息填进状态对象（读字段失败只记 Error，不抛异常、不影响启动）。</summary>
    private static void FillStatus(CertStatus status, X509Certificate2 cert, string source)
    { using (Watching.Common.Trace.Enter("CertificateSetup.FillStatus")) {
        status.CerFound = true;
        status.CerPath = source;

        try
        {
            status.Subject = cert.Subject;
            status.Thumbprint = cert.Thumbprint;
            status.NotBefore = cert.NotBefore;
            status.NotAfter = cert.NotAfter;
            status.KeySize = GetKeySize(cert);
            status.InTrustedRoot = IsInStore(cert, StoreName.Root);
            status.InTrustedPublisher = IsInStore(cert, StoreName.TrustedPublisher);
        }
        catch (Exception ex)
        {
            status.Error = ex.GetType().Name + ": " + ex.Message;
        }
    } }

    // ---------------- 安装 ----------------

    /// <summary>把本程序自带的这张证书装进两个受信任位置（需要管理员）。</summary>
    private static void InstallFromBundledFile(bool showResult)
    { using (Watching.Common.Trace.Enter("CertificateSetup.InstallFromBundledFile")) {
        try
        {
            var status = GetStatus();

            if (!status.CerFound)
            {
                Log.Write("[证书] 没找到可安装的证书（内嵌资源 / 文件都没有），期望位置：" + status.CerPath);
                if (showResult)
                    ShowWarn("没找到可安装的证书：程序里没有内嵌证书，磁盘上也没有\n" + status.CerPath +
                             "\n\n先用 tools\\certs\\make-codesign-cert.ps1 生成证书并重新打包（构建脚本会自动内嵌公钥证书）。");
                return;
            }

            if (!IsElevated())
            {
                Log.Write("[证书] 安装证书需要管理员权限，当前进程不是管理员");
                if (showResult) ShowWarn("安装证书需要管理员权限，请通过程序里的提权入口或 install-cert.bat 再试。");
                return;
            }

            // 内嵌资源优先，其次磁盘上的固定位置；null 时 using 不会 Dispose（也就不用判空两遍）。
            using var cert = LoadBundledCertificate();

            if (cert == null)
            {
                Log.Write("[证书] 证书文件读不出来：" + status.CerPath);
                if (showResult) ShowWarn("读不出证书文件：\n" + status.CerPath);
                return;
            }

            if (!IsAcceptableForInstall(cert, out var reason))
            {
                Log.Write("[证书] 拒绝安装：" + reason);
                if (showResult) ShowWarn("这张证书不符合要求，已拒绝安装：\n\n" + reason);
                return;
            }

            if (!SignerKeyMatches(cert, out var signerReason))
            {
                Log.Write("[证书] 拒绝安装：" + signerReason);
                if (showResult) ShowWarn("拒绝安装：\n\n" + signerReason);
                return;
            }

            bool rootOk = AddToStore(cert, StoreName.Root, out var rootError);
            if (rootOk)
                Log.Write((status.InTrustedRoot ? "[证书] 受信任根证书里本来就有这张证书：" : "[证书] 已安装到受信任根证书：") + cert.Thumbprint);
            else Log.Write("[证书] 装到受信任的根证书颁发机构失败：" + (rootError ?? "未知原因"));

            bool pubOk = AddToStore(cert, StoreName.TrustedPublisher, out var pubError);
            if (pubOk)
                Log.Write((status.InTrustedPublisher ? "[证书] 受信任的发布者里本来就有这张证书：" : "[证书] 已安装到受信任的发布者：") + cert.Thumbprint);
            else Log.Write("[证书] 装到受信任的发布者失败：" + (pubError ?? "未知原因"));

            bool ok = rootOk && pubOk;
            if (ok) ClearSkipped();

            if (showResult)
            {
                if (ok)
                {
                    ShowInfo(
                        "✅ 代码签名证书安装完成。\n\n" +
                        "证书：" + cert.Subject + "\n" +
                        "指纹：" + cert.Thumbprint + "\n" +
                        "有效期至：" + cert.NotAfter.ToString("yyyy-MM-dd") + "\n\n" +
                        "已装到「受信任的根证书颁发机构」和「受信任的发布者」。\n" +
                        "这台电脑以后不会再把它显示成「未知发布者」。");
                }
                else
                {
                    ShowWarn(
                        "证书没能全部装上。\n\n" +
                        (rootOk ? "受信任的根证书颁发机构：已装\n" : "受信任的根证书颁发机构：失败（" + rootError + "）\n") +
                        (pubOk ? "受信任的发布者：已装\n" : "受信任的发布者：失败（" + pubError + "）\n") +
                        "\n详细信息见 %AppData%\\Watching\\watching.log。");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("[证书] 安装证书失败", ex);
            if (showResult) ShowWarn("安装证书失败：" + ex.Message);
        }
    } }

    /// <summary>UAC 提权：以管理员身份重新启动自身并带上 --install-cert。</summary>
    private static bool RequestElevatedInstall()
    { using (Watching.Common.Trace.Enter("CertificateSetup.RequestElevatedInstall")) {
        var exe = CurrentExePath();
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            Log.Write("[证书] 拿不到自身 exe 路径，没法提权安装");
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = InstallCertSwitch,
                UseShellExecute = true,
                Verb = "runas",       // runas 会自动弹 UAC
                WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty
            };
            Process.Start(psi);
            Log.Write("[证书] 已请求管理员权限安装代码签名证书（" + InstallCertSwitch + "）");
            return true;
        }
        catch (Win32Exception ex)
        {
            // 1223 = ERROR_CANCELLED：用户在 UAC 对话框点了「否」
            if (ex.NativeErrorCode == 1223) Log.Write("[证书] 用户在 UAC 对话框里取消了提权");
            else Log.Write("[证书] 提权安装失败（Win32 " + ex.NativeErrorCode + "）：" + ex.Message);
            return false;
        }
        catch (Exception ex)
        {
            Log.Error("[证书] 提权安装失败", ex);
            return false;
        }
    } }

    /// <summary>把证书加进指定存储；已经存在就当成功（幂等）。</summary>
    private static bool AddToStore(X509Certificate2 cert, StoreName name, out string error)
    { using (Watching.Common.Trace.Enter("CertificateSetup.AddToStore")) {
        error = null;
        try
        {
            using var store = new X509Store(name, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            if (store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false).Count == 0)
                store.Add(cert);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    } }

    // ---------------- 校验 ----------------

    /// <summary>
    /// 待装证书是否是我们认的那一张。任何一项不过都拒绝安装 —— 这是 --install-cert 的安全闸门。
    /// </summary>
    private static bool IsAcceptableForInstall(X509Certificate2 cert, out string reason)
    {
        reason = null;

        if (cert == null) { reason = "证书为空"; return false; }

        var subject = Normalize(cert.Subject);
        if (subject.IndexOf(ExpectedSubject, StringComparison.OrdinalIgnoreCase) < 0)
        {
            reason = "主体名不是 " + ExpectedSubject + "（实际：" + cert.Subject + "）";
            return false;
        }

        if (!string.Equals(subject, Normalize(cert.Issuer), StringComparison.OrdinalIgnoreCase))
        {
            reason = "不是自签名证书（Issuer 与 Subject 不一致）";
            return false;
        }

        if (!HasCodeSigningEku(cert))
        {
            reason = "缺少代码签名增强密钥用法（" + CodeSigningEkuOid + "）";
            return false;
        }

        int size = GetKeySize(cert);
        if (size > 0 && size < 2048)
        {
            reason = "RSA 密钥只有 " + size + " 位（至少 2048）";
            return false;
        }

        if (cert.NotAfter <= DateTime.Now)
        {
            reason = "证书已经过期（" + cert.NotAfter.ToString("yyyy-MM-dd") + "）";
            return false;
        }

        if (!string.IsNullOrEmpty(PinnedThumbprint))
        {
            var pinned = PinnedThumbprint.Replace(" ", "").Replace(":", "");
            if (!string.Equals(pinned, cert.Thumbprint, StringComparison.OrdinalIgnoreCase))
            {
                reason = "指纹和代码里锁定的值不一致（锁定 " + pinned + "，实际 " + cert.Thumbprint + "）";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 当前 exe 已有 Authenticode 签名时，要求待装证书的公钥和签名者一模一样。
    /// 未签名的开发版（没有 Authenticode 签名）不做这层限制。
    /// </summary>
    private static bool SignerKeyMatches(X509Certificate2 target, out string reason)
    { using (Watching.Common.Trace.Enter("CertificateSetup.SignerKeyMatches")) {
        reason = null;

        var exe = CurrentExePath();
        if (string.IsNullOrEmpty(exe)) return true;

        byte[] signerKey;
        try
        {
            var signed = X509Certificate.CreateFromSignedFile(exe);
            if (signed == null) return true;
            signerKey = signed.GetPublicKey();
        }
        catch
        {
            // 没有签名 / 读不出来：当作未签名的开发版，放行
            return true;
        }

        if (signerKey == null || signerKey.Length == 0) return true;

        byte[] targetKey;
        try { targetKey = target.GetPublicKey(); }
        catch (Exception ex)
        {
            reason = "读不出待安装证书的公钥：" + ex.Message;
            return false;
        }

        if (!BytesEqual(signerKey, targetKey))
        {
            reason = "待安装证书的公钥和当前程序的签名者不一致（证书文件被换过？）";
            return false;
        }

        return true;
    } }

    private static bool HasCodeSigningEku(X509Certificate2 cert)
    { using (Watching.Common.Trace.Enter("CertificateSetup.HasCodeSigningEku")) {
        try
        {
            foreach (var extension in cert.Extensions)
            {
                if (!(extension is X509EnhancedKeyUsageExtension eku)) continue;

                foreach (var oid in eku.EnhancedKeyUsages)
                {
                    if (string.Equals(oid.Value, CodeSigningEkuOid, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
        }
        catch { }

        return false;
    } }

    private static int GetKeySize(X509Certificate2 cert)
    { using (Watching.Common.Trace.Enter("CertificateSetup.GetKeySize")) {
        try
        {
            using var rsa = cert.GetRSAPublicKey();
            return rsa == null ? 0 : rsa.KeySize;
        }
        catch
        {
            return 0;
        }
    } }

    private static bool BytesEqual(byte[] a, byte[] b)
    { using (Watching.Common.Trace.Enter("CertificateSetup.BytesEqual")) {
        if (a == null || b == null) return false;
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    } }

    private static string Normalize(string value)
    { using (Watching.Common.Trace.Enter("CertificateSetup.Normalize")) {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Replace(" ", string.Empty).Trim();
    } }

    // ---------------- 证书文件位置 / 读取 ----------------

    /// <summary>
    /// 证书的可能位置，按优先级：
    ///   0. **exe 内嵌资源**（<see cref="EmbeddedCerName"/>）—— 见 <see cref="TryLoadEmbeddedCer"/>，
    ///      构建期签名脚本会把 .cer 复制进 Assets\certs\ 再嵌进 exe，这一条不需要任何磁盘文件
    ///   1. %AppData%\Watching\certs\watching-codesign.cer（脚本默认生成处）
    ///   2. &lt;exe 同目录&gt;\certs\watching-codesign.cer（绿色版 / 发布包里带上）
    ///   3. &lt;exe 同目录&gt;\watching-codesign.cer
    /// 顺序固定写死，不接受外部输入。
    /// </summary>
    private static IEnumerable<string> CerCandidates()
    { using (Watching.Common.Trace.Enter("CertificateSetup.CerCandidates")) {
        var list = new List<string>();

        try { list.Add(Path.Combine(CertsDir, CerFileName)); } catch { }

        var exeDir = ExeDir();
        if (!string.IsNullOrEmpty(exeDir))
        {
            try { list.Add(Path.Combine(exeDir, "certs", CerFileName)); } catch { }
            try { list.Add(Path.Combine(exeDir, CerFileName)); } catch { }
        }

        return list;
    } }

    /// <summary>磁盘上第一个存在的证书文件；都没有返回 null。</summary>
    private static string FindCerFile()
    { using (Watching.Common.Trace.Enter("CertificateSetup.FindCerFile")) {
        foreach (var candidate in CerCandidates())
        {
            try
            {
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    } }

    /// <summary>
    /// 读「本程序自带的那张证书」：优先内嵌资源，其次磁盘上的固定三处。
    /// 找不到返回 null（调用方自己决定提示什么）。**不接受任何外部路径参数。**
    /// </summary>
    private static X509Certificate2 LoadBundledCertificate()
    { using (Watching.Common.Trace.Enter("CertificateSetup.LoadBundledCertificate")) {
        var embedded = TryLoadEmbeddedCer();
        if (embedded != null) return embedded;

        string path = FindCerFile();
        if (string.IsNullOrEmpty(path)) return null;
        return LoadCertificate(path);
    } }

    /// <summary>
    /// 从 exe 的内嵌资源里读公钥证书。找不到（老版本 / 没证书的构建）返回 null。
    ///
    /// 先按完整逻辑名 <c>Watching.Assets.certs.watching-codesign.cer</c> 精确找，
    /// 再按后缀 <c>certs.watching-codesign.cer</c> 兜底 —— 本文件编在共享库 Watching.Core /
    /// Watching.Win7.Core 里，资源却嵌在四个 exe 工程里，所以入口程序集和已加载程序集都要扫。
    /// </summary>
    private static X509Certificate2 TryLoadEmbeddedCer()
    { using (Watching.Common.Trace.Enter("CertificateSetup.TryLoadEmbeddedCer")) {
        foreach (var assembly in CandidateAssemblies())
        {
            try
            {
                Stream hit = assembly.GetManifestResourceStream(EmbeddedCerName);
                if (hit != null)
                {
                    using (hit) return LoadCertificateFromStream(hit);
                }

                foreach (string name in assembly.GetManifestResourceNames())
                {
                    // 链接进工程的资源，名字里的目录分隔符可能是反斜杠，统一成点再比。
                    string flat = name.Replace('\\', '.').Replace('/', '.');
                    if (!flat.EndsWith(EmbeddedCerSuffix, StringComparison.OrdinalIgnoreCase)) continue;

                    using Stream stream = assembly.GetManifestResourceStream(name);
                    if (stream != null) return LoadCertificateFromStream(stream);
                }
            }
            catch
            {
                // 动态程序集之类拿不到资源清单，跳过继续找下一个。
            }
        }

        return null;
    } }

    /// <summary>入口 exe（资源在那里）→ 本程序集 → 已加载的程序集。</summary>
    private static IEnumerable<Assembly> CandidateAssemblies()
    { using (Watching.Common.Trace.Enter("CertificateSetup.CandidateAssemblies")) {
        Assembly entry = null;
        try { entry = Assembly.GetEntryAssembly(); } catch { }
        if (entry != null) yield return entry;

        Assembly self = typeof(CertificateSetup).Assembly;
        if (self != null && self != entry) yield return self;

        Assembly[] loaded;
        try { loaded = AppDomain.CurrentDomain.GetAssemblies(); }
        catch { loaded = new Assembly[0]; }

        foreach (var assembly in loaded)
            if (assembly != null && assembly != entry && assembly != self) yield return assembly;
    } }

    private static X509Certificate2 LoadCertificateFromStream(Stream stream)
    { using (Watching.Common.Trace.Enter("CertificateSetup.LoadCertificateFromStream")) {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return LoadCertificateFromBytes(buffer.ToArray());
    } }

    private static X509Certificate2 LoadCertificateFromBytes(byte[] bytes)
    { using (Watching.Common.Trace.Enter("CertificateSetup.LoadCertificateFromBytes")) {
#if WIN7 || NET48
        return new X509Certificate2(bytes);
#else
        return X509CertificateLoader.LoadCertificate(bytes);
#endif
    } }

    private static string FirstCerCandidate()
    { using (Watching.Common.Trace.Enter("CertificateSetup.FirstCerCandidate")) {
        foreach (var candidate in CerCandidates())
        {
            try { return candidate; } catch { }
        }
        return Path.Combine(CertsDir, CerFileName);
    } }

    private static string ExeDir()
    { using (Watching.Common.Trace.Enter("CertificateSetup.ExeDir")) {
        try
        {
            var exe = CurrentExePath();
            if (string.IsNullOrEmpty(exe)) return null;
            return Path.GetDirectoryName(exe);
        }
        catch
        {
            return null;
        }
    } }

    private static string CurrentExePath()
    { using (Watching.Common.Trace.Enter("CertificateSetup.CurrentExePath")) {
#if WIN7 || NET48
        try
        {
            var module = Process.GetCurrentProcess().MainModule;
            return module == null ? null : module.FileName;
        }
        catch
        {
            return null;
        }
#else
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path)) return path;

            var module = Process.GetCurrentProcess().MainModule;
            return module == null ? null : module.FileName;
        }
        catch
        {
            return null;
        }
#endif
    } }

    private static X509Certificate2 LoadCertificate(string path)
    { using (Watching.Common.Trace.Enter("CertificateSetup.LoadCertificate")) {
#if WIN7 || NET48
        return new X509Certificate2(path);
#else
        return X509CertificateLoader.LoadCertificateFromFile(path);
#endif
    } }

    private static bool IsInStore(X509Certificate2 cert, StoreName name)
    { using (Watching.Common.Trace.Enter("CertificateSetup.IsInStore")) {
        try
        {
            using var store = new X509Store(name, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            return store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false).Count > 0;
        }
        catch (Exception ex)
        {
            Log.Write("[证书] 读证书存储失败（LocalMachine\\" + name + "）：" + ex.Message);
            return false;
        }
    } }

    // ---------------- 跳过标记 ----------------

    private static string MarkerPath()
    { using (Watching.Common.Trace.Enter("CertificateSetup.MarkerPath")) {
        var dir = CertsDir;
        try { Directory.CreateDirectory(dir); } catch { }
        return Path.Combine(dir, SkippedMarkerName);
    } }

    private static bool WasSkipped(string thumbprint)
    { using (Watching.Common.Trace.Enter("CertificateSetup.WasSkipped")) {
        if (string.IsNullOrEmpty(thumbprint)) return false;

        try
        {
            var path = MarkerPath();
            if (!File.Exists(path)) return false;

            foreach (var line in File.ReadAllLines(path))
            {
                if (line.IndexOf(thumbprint, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
        }
        catch { }

        return false;
    } }

    private static void MarkSkipped(string thumbprint)
    { using (Watching.Common.Trace.Enter("CertificateSetup.MarkSkipped")) {
        if (string.IsNullOrEmpty(thumbprint)) return;

        try
        {
            File.WriteAllText(MarkerPath(),
                thumbprint + " skipped " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + Environment.NewLine);
        }
        catch (Exception ex)
        {
            Log.Write("[证书] 写跳过标记失败：" + ex.Message);
        }
    } }

    private static void ClearSkipped()
    { using (Watching.Common.Trace.Enter("CertificateSetup.ClearSkipped")) {
        try
        {
            var path = MarkerPath();
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    } }

    // ---------------- 杂项 ----------------

    /// <summary>当前进程是否管理员（提权安装的前提）。</summary>
    public static bool IsElevated()
    { using (Watching.Common.Trace.Enter("CertificateSetup.IsElevated")) {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    } }

    private static void ShowInfo(string message)
    { using (Watching.Common.Trace.Enter("CertificateSetup.ShowInfo")) {
        MessageBox.Show(message, "Watching · 代码签名证书", MessageBoxButton.OK, MessageBoxImage.Information);
    } }

    private static void ShowWarn(string message)
    { using (Watching.Common.Trace.Enter("CertificateSetup.ShowWarn")) {
        MessageBox.Show(message, "Watching · 代码签名证书", MessageBoxButton.OK, MessageBoxImage.Warning);
    } }

    // ---------------- 状态对象 ----------------

    /// <summary>证书文件 + 本机信任状态（只读快照）。</summary>
    public sealed class CertStatus
    {
        /// <summary>是否找到了证书文件。</summary>
        public bool CerFound { get; set; }

        /// <summary>证书文件路径（找不到时是「期望的位置」，用于提示）。</summary>
        public string CerPath { get; set; }

        public string Subject { get; set; }
        public string Thumbprint { get; set; }
        public DateTime NotBefore { get; set; }
        public DateTime NotAfter { get; set; }
        public int KeySize { get; set; }

        /// <summary>是否在「受信任的根证书颁发机构」里（LocalMachine）。</summary>
        public bool InTrustedRoot { get; set; }

        /// <summary>是否在「受信任的发布者」里（LocalMachine）。</summary>
        public bool InTrustedPublisher { get; set; }

        /// <summary>读取证书时的错误（没找到文件或文件坏了）。</summary>
        public string Error { get; set; }

        /// <summary>两个受信任位置都装了才算已信任。</summary>
        public bool Trusted => InTrustedRoot && InTrustedPublisher;

        /// <summary>一行摘要，写日志/弹窗都用它。</summary>
        public string Describe()
        { using (Watching.Common.Trace.Enter("CertificateSetup.Describe")) {
            if (!CerFound)
                return "没找到证书文件：" + CerPath + (string.IsNullOrEmpty(Error) ? "" : "（" + Error + "）");

            var text = Subject + "，指纹 " + Thumbprint + "，有效期至 " + NotAfter.ToString("yyyy-MM-dd") +
                       "，受信任根证书=" + (InTrustedRoot ? "已装" : "未装") +
                       "，受信任的发布者=" + (InTrustedPublisher ? "已装" : "未装");

            if (!string.IsNullOrEmpty(Error)) text += "（" + Error + "）";
            return text;
        } }
    }
}

// TracePatch:done
