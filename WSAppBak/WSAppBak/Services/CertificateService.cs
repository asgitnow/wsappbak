using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Linq;

namespace WSAppBak.Services
{
    /// <summary>
    /// 证书服务 - 管理根证书和叶证书
    /// 架构：根证书(CA)安装到系统信任存储，每次签名使用叶证书
    /// </summary>
    public class CertificateService
    {
        private readonly string _baseDir;
        private readonly string _rootCaPath;
        private readonly string _leafCertDir;

        // 证书配置
        private const string RootCaSubject = "CN=WSAppBak Root CA, O=WSAppBak, C=CN";
        private const string LeafCertSubject = "CN=WSAppBak Signing Cert, O=WSAppBak, C=CN";
        private const int RootCaValidityYears = 20;
        private const int LeafCertValidityYears = 10;
        private const int KeySize = 2048;
        private const string CertPassword = "";

        /// <summary>
        /// 根 CA 是否已安装到 LocalMachine\Root。
        /// APPX 部署服务（AppXSvc）以 LocalSystem 运行，只使用机器信任存储，
        /// 仅装到 CurrentUser\Root 会导致重打包包安装失败 0x87EA0003 / 0x80073CF0。
        /// </summary>
        public bool IsRootCertificateMachineTrusted { get; private set; }

        /// <summary>当前进程是否已提升为管理员</summary>
        public bool IsAdministrator { get; private set; }

        public CertificateService()
        {
            _baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WSAppBak");
            _rootCaPath = Path.Combine(_baseDir, "WSAppBak_RootCA.pfx");
            _leafCertDir = Path.Combine(_baseDir, "LeafCerts");

            Directory.CreateDirectory(_baseDir);
            Directory.CreateDirectory(_leafCertDir);
        }

        public async Task InitializeAsync(IProgress<string> progress = null)
        {
            progress?.Report("Initializing certificate service...");

            if (!File.Exists(_rootCaPath))
            {
                progress?.Report("Creating root CA certificate...");
                await CreateRootCertificateAsync();
            }

            progress?.Report("Installing root certificate to trust store...");
            await EnsureRootCertificateInstalledAsync(progress);

            progress?.Report("Certificate service initialized.");
        }

        public async Task<string> GetLeafCertificateAsync(string appName = null, string publisherSubject = null, IProgress<string> progress = null)
        {
            var certName = string.IsNullOrEmpty(appName) ? "default" : SanitizeFileName(appName);
            var leafPath = Path.Combine(_leafCertDir, $"{certName}.pfx");

            if (File.Exists(leafPath))
            {
                progress?.Report($"Using existing leaf certificate: {certName}");
                return leafPath;
            }

            progress?.Report($"Creating new leaf certificate for: {certName}");
            return await CreateLeafCertificateAsync(certName, publisherSubject);
        }

        /// <summary>
        /// 删除当前用户证书库中由本工具生成/签发的证书（根 CA 与叶证书）。
        /// 仅操作 Windows 证书存储，不删除 %LOCALAPPDATA%\WSAppBak\ 下的 PFX。
        /// </summary>
        public int DeleteCertificatesFromUserStores()
        {
            var removed = 0;
            foreach (var name in new[] { "Root", "CA", "My", "TrustedPublisher" })
            {
                try
                {
                    using var store = new X509Store(name, StoreLocation.CurrentUser);
                    store.Open(OpenFlags.ReadWrite);
                    var matches = store.Certificates.Cast<X509Certificate2>()
                        .Where(c => IsWsAppBakCertificate(c))
                        .ToList();
                    foreach (var cert in matches)
                    {
                        store.Remove(cert);
                        removed++;
                    }
                }
                catch { /* 存储不存在或无权限时跳过 */ }
            }
            return removed;
        }

        /// <summary>
        /// 通过 UAC 提权删除本机（LocalMachine）证书库中本工具的根/叶证书。
        /// </summary>
        public Process RequestDeleteCertificatesFromMachineStores()
        {
            var script =
                "$s='" + RootCaSubject + "'; " +
                "foreach($n in 'Root','CA','My','TrustedPublisher'){ " +
                "$st=New-Object System.Security.Cryptography.X509Certificates.X509Store($n,'LocalMachine'); " +
                "$st.Open('ReadWrite'); " +
                "$found=@($st.Certificates | Where-Object { $_.Subject -eq $s -or $_.Issuer -eq $s }); " +
                "foreach($c in $found){ $st.Remove($c) }; " +
                "$st.Close() }";

            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"")
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            return Process.Start(psi);
        }

        private bool IsWsAppBakCertificate(X509Certificate2 cert)
        {
            return string.Equals(cert.Subject, RootCaSubject, StringComparison.OrdinalIgnoreCase)
                || string.Equals(cert.Issuer, RootCaSubject, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 导出证书为不含密码的 PFX（与原版 MakeCert+Pvk2Pfx 行为一致）
        /// </summary>
        private async Task ExportPfxAsync(X509Certificate2 certificate, RSA sourceRsa, string pfxPath)
        {
            var keyParams = sourceRsa.ExportParameters(true);
            using var exportableRsa = new RSACryptoServiceProvider();
            exportableRsa.ImportParameters(keyParams);

            var rawCert = certificate.Export(X509ContentType.Cert);
            using var certNoKey = new X509Certificate2(rawCert);
            using var certWithKey = certNoKey.CopyWithPrivateKey(exportableRsa);
            var pfxBytes = certWithKey.Export(X509ContentType.Pfx, ""); // 无密码
            await File.WriteAllBytesAsync(pfxPath, pfxBytes);
        }

        private async Task CreateRootCertificateAsync()
        {
            using var rsa = RSA.Create(KeySize);
            var request = new CertificateRequest(
                RootCaSubject,
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);

            request.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(
                    X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature,
                    true));
            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(
                    new OidCollection {
                        new Oid("1.3.6.1.5.5.7.3.3") // 代码签名，APPX 信任链需要
                    }, true));
            request.CertificateExtensions.Add(
                new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

            using var certificate = request.CreateSelfSigned(
                DateTimeOffset.Now.AddDays(-1),
                DateTimeOffset.Now.AddYears(RootCaValidityYears));

            await ExportPfxAsync(certificate, rsa, _rootCaPath);
        }

        private async Task<string> CreateLeafCertificateAsync(string certName, string publisherSubject = null)
        {
            using var rootCert = new X509Certificate2(_rootCaPath, CertPassword);

            using var rsa = RSA.Create(KeySize);
            // 证书主题名必须与清单的 Publisher 匹配（原版 MakeCert.exe -n "{Publisher}"）
            var subject = !string.IsNullOrEmpty(publisherSubject) 
                ? publisherSubject 
                : $"{LeafCertSubject}, CN={certName}";
            var request = new CertificateRequest(
                subject,
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);

            request.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(false, false, 0, false));
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(
                    X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                    true));
            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(
                    new OidCollection {
                        new Oid("1.3.6.1.5.5.7.3.3")
                    }, true));
            request.CertificateExtensions.Add(
                new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

            using var certificate = request.Create(
                rootCert,
                DateTimeOffset.Now.AddDays(-1),
                DateTimeOffset.Now.AddYears(LeafCertValidityYears),
                new byte[] { 1, 2, 3, 4 });

            var leafPath = Path.Combine(_leafCertDir, $"{certName}.pfx");
            await ExportPfxAsync(certificate, rsa, leafPath);
            return leafPath;
        }

        private async Task EnsureRootCertificateInstalledAsync(IProgress<string> progress = null)
        {
            using var rootCert = new X509Certificate2(_rootCaPath, CertPassword);

            // 只安装到 LocalMachine\Root：
            // AppXSvc 以 LocalSystem 运行，CurrentUser\Root 对它不可见，
            // 装到用户存储只会让 signtool verify 通过而实际安装失败，属于误导。
            // LocalMachine 级别（APPX 部署必须，需管理员权限）。
            // 这里不能静默吞掉失败：否则用户拿到一个"签名正常"的包，
            // 安装时却在 GetManifestReader 处报 0x87EA0003 / 0x80073CF0。
            IsAdministrator = IsRunningAsAdministrator();
            string machineError = null;

            if (!IsAdministrator)
            {
                machineError = "process is not elevated";
            }
            else
            {
                try
                {
                    using var machineStore = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
                    machineStore.Open(OpenFlags.ReadWrite);
                    var existing = machineStore.Certificates.Find(
                        X509FindType.FindByThumbprint, rootCert.Thumbprint, false);
                    if (existing.Count == 0)
                        machineStore.Add(rootCert);
                }
                catch (Exception ex)
                {
                    machineError = ex.Message;
                }
            }

            IsRootCertificateMachineTrusted = IsRootCertificateInstalledToLocalMachine();

            if (IsRootCertificateMachineTrusted)
            {
                progress?.Report("Root CA is trusted at machine level (LocalMachine\\Root).");
            }
            else
            {
                progress?.Report(
                    "Warning: root CA is not installed in LocalMachine\\Root (" +
                    (machineError ?? "unknown reason") +
                    "). Repackaged packages will fail to install with 0x87EA0003 / 0x80073CF0. " +
                    "Run install-rootca.ps1 as Administrator, or click \"Install machine trust (admin)\".");
            }

            await Task.CompletedTask;
        }

        /// <summary>
        /// 检查根 CA 是否已进入机器信任存储（只读，无需管理员权限）。
        /// </summary>
        public bool IsRootCertificateInstalledToLocalMachine()
        {
            try
            {
                using var rootCert = new X509Certificate2(_rootCaPath, CertPassword);
                using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
                store.Open(OpenFlags.ReadOnly);
                return store.Certificates.Find(
                    X509FindType.FindByThumbprint, rootCert.Thumbprint, false).Count > 0;
            }
            catch
            {
                return false;
            }
        }

        public void RefreshMachineTrustStatus()
        {
            IsRootCertificateMachineTrusted = IsRootCertificateInstalledToLocalMachine();
        }

        public static bool IsRunningAsAdministrator()
        {
            var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        /// <summary>
        /// 通过 UAC 提权把根 CA 安装到 LocalMachine\Root。
        /// 与仓库自带的 install-rootca.ps1 等价，但不依赖脚本路径。
        /// </summary>
        public Process RequestMachineTrustInstall()
        {
            var command =
                $"$c = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2('{_rootCaPath}', ''); " +
                "$s = New-Object System.Security.Cryptography.X509Certificates.X509Store('Root','LocalMachine'); " +
                "$s.Open('ReadWrite'); $s.Add($c); $s.Close();";

            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -Command \"{command}\"")
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            return Process.Start(psi);
        }

        public async Task RegenerateRootCertificateAsync(IProgress<string> progress = null)
        {
            progress?.Report("Regenerating root CA certificate...");
            if (File.Exists(_rootCaPath)) File.Delete(_rootCaPath);
            if (Directory.Exists(_leafCertDir))
            {
                Directory.Delete(_leafCertDir, true);
                Directory.CreateDirectory(_leafCertDir);
            }
            await InitializeAsync(progress);
        }

        public X509Certificate2 GetRootCertificateInfo()
        {
            if (!File.Exists(_rootCaPath)) return null;
            return new X509Certificate2(_rootCaPath, CertPassword);
        }

        public bool IsRootCertificateValid()
        {
            if (!File.Exists(_rootCaPath)) return false;
            try
            {
                var cert = new X509Certificate2(_rootCaPath, CertPassword);
                return cert.NotAfter > DateTime.Now;
            }
            catch { return false; }
        }

        private string SanitizeFileName(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name.Trim();
        }
    }
}