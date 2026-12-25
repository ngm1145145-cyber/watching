using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Watching.Common;

namespace Watching.Server
{
    /// <summary>
    /// #HTTPS：自签 CA + TLS 叶证书（与「代码签名证书」是两套，不能混用）。
    ///
    ///  * CA 根证书：CN=Watching Local CA，装进 LocalMachine\Root（需管理员，静默提权后具备）
    ///  * TLS 叶证书：CN=本机名，EKU=Server Authentication，
    ///    SAN 含 localhost / 本机名 / &lt;本机名&gt;.local / 127.0.0.1 / ::1 / 所有活动网卡 IPv4
    ///
    /// 产物放 %AppData%\Watching\certs\：watching-tls.pfx（叶证书+私钥）、watching-ca.cer（公钥）。
    /// 证书只在第一次生成，之后复用（否则每台机器都要重新信任 CA）。
    /// 生成/加载/安装失败一律只记日志、绝不抛，由调用方自动降级回 HTTP。
    /// </summary>
    public static class HttpsCertificate
    {
        private const string CaSubject = "CN=Watching Local CA";

        private static string CertDir
        {
            get
            {
                string d = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Watching", "certs");
                try { Directory.CreateDirectory(d); } catch { }
                return d;
            }
        }

        public static string PfxPath => Path.Combine(CertDir, "watching-tls.pfx");
        public static string CaCerPath => Path.Combine(CertDir, "watching-ca.cer");

        /// <summary>确保 CA + TLS 证书存在；返回叶证书（带私钥），失败返回 null。</summary>
        public static X509Certificate2 Ensure()
        {
            try
            {
                if (File.Exists(PfxPath) && File.Exists(CaCerPath))
                {
                    var existing = Load();
                    if (existing != null) return existing;
                }
                return Generate();
            }
            catch (Exception ex)
            {
                Log.Write("[HTTPS] 证书准备失败，将降级为 HTTP：" + ex.Message);
                return null;
            }
        }

        private static X509Certificate2 Load()
        {
            try { return new X509Certificate2(PfxPath, (string)null, X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.Exportable); }
            catch (Exception ex) { Log.Write("[HTTPS] 读取 TLS 证书失败：" + ex.Message); return null; }
        }

        private static X509Certificate2 Generate()
        {
            string host = Environment.MachineName;

            using (var caKey = RSA.Create(2048))
            {
                var caReq = new CertificateRequest(CaSubject, caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                caReq.CertificateExtensions.Add(new X509KeyUsageExtension(
                    X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
                caReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caReq.PublicKey, false));

                var ca = caReq.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(20));
                string caPfx = Path.Combine(CertDir, "watching-ca.pfx");
                File.WriteAllBytes(caPfx, ca.Export(X509ContentType.Pkcs12));
                File.WriteAllBytes(CaCerPath, ca.Export(X509ContentType.Cert));

                using (var leafKey = RSA.Create(2048))
                {
                    var leafReq = new CertificateRequest("CN=" + host, leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    leafReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
                    leafReq.CertificateExtensions.Add(new X509KeyUsageExtension(
                        X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));

                    var eku = new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") };   // Server Authentication
                    leafReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, false));

                    var san = new SubjectAlternativeNameBuilder();
                    san.AddDnsName("localhost");
                    san.AddDnsName(host);
                    san.AddDnsName(host + ".local");
                    san.AddIpAddress(IPAddress.Parse("127.0.0.1"));
                    san.AddIpAddress(IPAddress.Parse("::1"));
                    foreach (var ip in LocalIPv4s()) san.AddIpAddress(ip);
                    leafReq.CertificateExtensions.Add(san.Build());

                    // 用 CA 签发（CA 证书带私钥）
                    var caWithKey = ca.CopyWithPrivateKey(caKey);
                    var leaf = leafReq.Create(caWithKey, DateTimeOffset.Now.AddDays(-1),
                        DateTimeOffset.Now.AddYears(10), Compat.RandomBytes(16));
                    var leafWithKey = leaf.CopyWithPrivateKey(leafKey);

                    File.WriteAllBytes(PfxPath, leafWithKey.Export(X509ContentType.Pkcs12));
                    Log.Write("[HTTPS] 已生成 CA 与 TLS 证书（" + host + "，SAN 含本机所有 IP）");
                    return new X509Certificate2(leafWithKey.Export(X509ContentType.Pkcs12), (string)null,
                        X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.Exportable);
                }
            }
        }

        private static List<IPAddress> LocalIPv4s()
        {
            var list = new List<IPAddress>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !list.Contains(ua.Address))
                            list.Add(ua.Address);
                }
            }
            catch { }
            return list;
        }

        /// <summary>把 CA 公钥装进 LocalMachine\Root（静默提权后才有权限）。</summary>
        public static bool InstallCa()
        {
            try
            {
                if (!File.Exists(CaCerPath)) return false;
                using (var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine))
                {
                    store.Open(OpenFlags.ReadWrite);
                    var ca = new X509Certificate2(CaCerPath);
                    bool found = false;
                    foreach (var c in store.Certificates)
                        if (string.Equals(c.Thumbprint, ca.Thumbprint, StringComparison.OrdinalIgnoreCase)) { found = true; break; }
                    if (!found) { store.Add(ca); Log.Write("[HTTPS] CA 已装入受信任的根证书：" + ca.Thumbprint); }
                    store.Close();
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("[HTTPS] CA 安装失败（可能需要管理员）：" + ex.Message);
                return false;
            }
        }
    }
}
