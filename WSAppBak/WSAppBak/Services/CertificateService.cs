using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
            await EnsureRootCertificateInstalledAsync();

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

        private async Task EnsureRootCertificateInstalledAsync()
        {
            using var rootCert = new X509Certificate2(_rootCaPath, CertPassword);

            // CurrentUser 级别（无管理员权限要求）
            using (var userStore = new X509Store(StoreName.Root, StoreLocation.CurrentUser))
            {
                userStore.Open(OpenFlags.ReadWrite);
                var existing = userStore.Certificates.Find(
                    X509FindType.FindByThumbprint, rootCert.Thumbprint, false);
                if (existing.Count == 0)
                    userStore.Add(rootCert);
                userStore.Close();
            }

            // LocalMachine 级别（APPX 部署需要，需管理员权限）
            try
            {
                using (var machineStore = new X509Store(StoreName.Root, StoreLocation.LocalMachine))
                {
                    machineStore.Open(OpenFlags.ReadWrite);
                    var existing = machineStore.Certificates.Find(
                        X509FindType.FindByThumbprint, rootCert.Thumbprint, false);
                    if (existing.Count == 0)
                        machineStore.Add(rootCert);
                    machineStore.Close();
                }
            }
            catch
            {
                // 无管理员权限时静默失败；用户可用 install-rootca.ps1 手动安装
            }

            await Task.CompletedTask;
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