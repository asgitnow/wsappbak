using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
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
        private const string RootEntropyText = "WSAppBak.RootCA.v1";
        private const string LeafEntropyText = "WSAppBak.LeafCert.v1";
        private static readonly byte[] RootEntropy = System.Text.Encoding.UTF8.GetBytes(RootEntropyText);
        private static readonly byte[] LeafEntropy = System.Text.Encoding.UTF8.GetBytes(LeafEntropyText);

        /// <summary>
        /// 根 CA 是否已安装到 LocalMachine\Root。
        /// APPX 部署服务（AppXSvc）以 LocalSystem 运行，只使用机器信任存储，
        /// 仅装到 CurrentUser\Root 会导致重打包包安装失败 0x87EA0003 / 0x80073CF0。
        /// </summary>
        public bool IsRootCertificateMachineTrusted { get; private set; }

        /// <summary>当前进程是否已提升为管理员</summary>
        public bool IsAdministrator { get; private set; }

        /// <summary>仅供单元测试：跳过系统证书存储的安装/删除，避免污染测试机。</summary>
        public bool SkipTrustStoreInstallation { get; set; }

        public CertificateService() : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WSAppBak"))
        {
        }

        public CertificateService(string baseDir)
        {
            _baseDir = baseDir;
            _rootCaPath = Path.Combine(_baseDir, "WSAppBak_RootCA.pfx");
            _leafCertDir = Path.Combine(_baseDir, "LeafCerts");

            Directory.CreateDirectory(_baseDir);
            Directory.CreateDirectory(_leafCertDir);
        }

        /// <summary>
        /// 以 DPAPI（CurrentUser）保护根 CA PFX。旧版明文 PFX 会在首次读取时自动迁移。
        /// </summary>
        private X509Certificate2 LoadRootCertificate()
        {
            var pfx = ReadProtectedPfx(_rootCaPath, RootEntropy);
            try
            {
                return X509CertificateLoader.LoadPkcs12(pfx, CertPassword);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
            }
        }

        /// <summary>
        /// 读取 DPAPI 保护的 PFX；遇到旧版明文 PFX 时先加密写回再返回。
        /// 解密失败直接抛出，绝不当作明文覆盖，否则会丢失私钥。
        /// </summary>
        private static byte[] ReadProtectedPfx(string path, byte[] entropy)
        {
            var raw = File.ReadAllBytes(path);
            if (raw.Length > 0 && raw[0] == 0x30)
            {
                File.WriteAllBytes(path, DpapiProtect(raw, entropy));
                return raw;
            }
            return DpapiUnprotect(raw, entropy);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int cbData;
            public IntPtr pbData;
        }

        private const int CryptProtectUiForbidden = 0x1;

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DataBlob pDataIn, string szDataDescr, ref DataBlob pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DataBlob pDataIn, IntPtr ppszDataDescr, ref DataBlob pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static byte[] DpapiProtected(bool protect, byte[] data, byte[] entropyBytes)
        {
            var input = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
            var entropy = new DataBlob { cbData = entropyBytes.Length, pbData = Marshal.AllocHGlobal(entropyBytes.Length) };
            Marshal.Copy(data, 0, input.pbData, data.Length);
            Marshal.Copy(entropyBytes, 0, entropy.pbData, entropyBytes.Length);
            try
            {
                DataBlob output;
                var ok = protect
                    ? CryptProtectData(ref input, "WSAppBak", ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output);
                if (!ok)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    var result = new byte[output.cbData];
                    Marshal.Copy(output.pbData, result, 0, output.cbData);
                    return result;
                }
                finally
                {
                    ZeroUnmanaged(output.pbData, output.cbData);
                    LocalFree(output.pbData);
                }
            }
            finally
            {
                ZeroUnmanaged(input.pbData, data.Length);
                ZeroUnmanaged(entropy.pbData, entropyBytes.Length);
                Marshal.FreeHGlobal(input.pbData);
                Marshal.FreeHGlobal(entropy.pbData);
            }
        }

        private static void ZeroUnmanaged(IntPtr pointer, int length)
        {
            for (var i = 0; i < length; i++)
                Marshal.WriteByte(pointer, i, 0);
        }

        private static byte[] DpapiProtect(byte[] data, byte[] entropy) => DpapiProtected(true, data, entropy);

        private static byte[] DpapiUnprotect(byte[] data, byte[] entropy) => DpapiProtected(false, data, entropy);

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
                try
                {
                    var pfx = ReadProtectedPfx(leafPath, LeafEntropy);
                    try
                    {
                        using var cached = X509CertificateLoader.LoadPkcs12(pfx, CertPassword);
                        using var root = LoadRootCertificate();
                        var subjectOk = string.IsNullOrEmpty(publisherSubject) ||
                            string.Equals(cached.Subject, publisherSubject, StringComparison.OrdinalIgnoreCase);
                        var issuerOk = string.Equals(cached.Issuer, root.Subject, StringComparison.OrdinalIgnoreCase);
                        var validityOk = cached.NotBefore <= DateTime.Now && cached.NotAfter > DateTime.Now;

                        if (subjectOk && issuerOk && validityOk)
                        {
                            progress?.Report($"Using existing leaf certificate: {certName}");
                            return leafPath;
                        }
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(pfx);
                    }
                }
                catch { /* 损坏或无法读取的缓存视为失效 */ }

                try { File.Delete(leafPath); } catch { }
            }

            progress?.Report($"Creating new leaf certificate for: {certName}");
            return await CreateLeafCertificateAsync(certName, publisherSubject);
        }

        /// <summary>
        /// SignTool 只能读取普通 PFX 文件，因此签名前把 DPAPI 保护的叶证书解密到临时文件。
        /// 调用方必须在签名结束后调用 <see cref="CleanupSigningCertificate"/>。
        /// </summary>
        public string MaterializeSigningCertificate(string leafPath)
        {
            var pfx = ReadProtectedPfx(leafPath, LeafEntropy);
            var tempPath = Path.Combine(Path.GetTempPath(), $"WSAppBak_Sign_{Guid.NewGuid():N}.pfx");
            try
            {
                File.WriteAllBytes(tempPath, pfx);
                return tempPath;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
            }
        }

        public void CleanupSigningCertificate(string tempPath)
        {
            try
            {
                if (string.IsNullOrEmpty(tempPath) || !File.Exists(tempPath)) return;

                // 就地覆写并刷盘，避免重建文件留下原明文数据块。
                using (var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Write, FileShare.None))
                {
                    var zeros = new byte[fs.Length];
                    fs.Write(zeros, 0, zeros.Length);
                    fs.Flush(true);
                    CryptographicOperations.ZeroMemory(zeros);
                }
                File.Delete(tempPath);
            }
            catch { }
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
                        try { store.Remove(cert); removed++; }
                        finally { cert.Dispose(); }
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
            ZeroRsaParameters(keyParams);

            var rawCert = certificate.Export(X509ContentType.Cert);
            using var certNoKey = X509CertificateLoader.LoadCertificate(rawCert);
            using var certWithKey = certNoKey.CopyWithPrivateKey(exportableRsa);
            var pfxBytes = certWithKey.Export(X509ContentType.Pfx, ""); // 无密码
            try
            {
                await File.WriteAllBytesAsync(pfxPath, pfxBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfxBytes);
            }
        }

        private static void ZeroRsaParameters(RSAParameters parameters)
        {
            foreach (var buffer in new[]
            {
                parameters.D, parameters.P, parameters.Q,
                parameters.DP, parameters.DQ, parameters.InverseQ
            })
            {
                if (buffer != null)
                    CryptographicOperations.ZeroMemory(buffer);
            }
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
            var raw = File.ReadAllBytes(_rootCaPath);
            File.WriteAllBytes(_rootCaPath, DpapiProtect(raw, RootEntropy));
        }

        private async Task<string> CreateLeafCertificateAsync(string certName, string publisherSubject = null)
        {
            using var rootCert = LoadRootCertificate();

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

            // 同一 CA 下签发的证书序列号必须唯一，不能用固定值。
            var serialNumber = new byte[16];
            RandomNumberGenerator.Fill(serialNumber);
            serialNumber[0] &= 0x7F;
            if (serialNumber[0] == 0) serialNumber[0] = 1;

            using var certificate = request.Create(
                rootCert,
                DateTimeOffset.Now.AddDays(-1),
                DateTimeOffset.Now.AddYears(LeafCertValidityYears),
                serialNumber);

            var leafPath = Path.Combine(_leafCertDir, $"{certName}.pfx");
            await ExportPfxAsync(certificate, rsa, leafPath);
            File.WriteAllBytes(leafPath, DpapiProtect(File.ReadAllBytes(leafPath), LeafEntropy));
            return leafPath;
        }

        private async Task EnsureRootCertificateInstalledAsync(IProgress<string> progress = null)
        {
            if (SkipTrustStoreInstallation)
            {
                IsRootCertificateMachineTrusted = false;
                return;
            }

            using var rootCert = LoadRootCertificate();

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
                    try
                    {
                        if (existing.Count == 0)
                            machineStore.Add(rootCert);
                    }
                    finally
                    {
                        foreach (X509Certificate2 cert in existing) cert.Dispose();
                    }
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
                using var rootCert = LoadRootCertificate();
                using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
                store.Open(OpenFlags.ReadOnly);
                var found = store.Certificates.Find(
                    X509FindType.FindByThumbprint, rootCert.Thumbprint, false);
                try { return found.Count > 0; }
                finally { foreach (X509Certificate2 cert in found) cert.Dispose(); }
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
            // 根 CA PFX 已由 DPAPI 保护，提权后的进程无法解密，
            // 因此先把公钥证书导出成临时 .cer，再交给管理员进程导入。
            var tempCer = Path.Combine(Path.GetTempPath(), $"WSAppBak_RootCA_{Guid.NewGuid():N}.cer");
            using (var root = LoadRootCertificate())
                File.WriteAllBytes(tempCer, root.Export(X509ContentType.Cert));

            try
            {
                var command =
                    $"$c = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2('{tempCer}'); " +
                    "$s = New-Object System.Security.Cryptography.X509Certificates.X509Store('Root','LocalMachine'); " +
                    "$s.Open('ReadWrite'); $s.Add($c); $s.Close(); " +
                    $"Remove-Item -LiteralPath '{tempCer}' -Force";

                var psi = new ProcessStartInfo("powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -Command \"{command}\"")
                {
                    UseShellExecute = true,
                    Verb = "runas"
                };
                return Process.Start(psi);
            }
            catch
            {
                try { File.Delete(tempCer); } catch { }
                throw;
            }
        }

        public async Task RegenerateRootCertificateAsync(IProgress<string> progress = null)
        {
            progress?.Report("Regenerating root CA certificate...");

            // 先记下旧根证书：新根生成后必须把旧的从系统信任存储中移除，
            // 否则机器/用户存储会不断累积已废弃的 CA。
            var oldRoots = FindWsAppBakRootThumbprints();

            if (File.Exists(_rootCaPath)) File.Delete(_rootCaPath);
            if (Directory.Exists(_leafCertDir))
            {
                Directory.Delete(_leafCertDir, true);
                Directory.CreateDirectory(_leafCertDir);
            }

            await InitializeAsync(progress);
            await RemoveOldRootsAsync(oldRoots, progress);
            RefreshMachineTrustStatus();
        }

        private static List<(StoreLocation Location, string Thumbprint)> FindWsAppBakRootThumbprints()
        {
            var result = new List<(StoreLocation, string)>();
            foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
            {
                try
                {
                    using var store = new X509Store(StoreName.Root, location);
                    store.Open(OpenFlags.ReadOnly);
                    foreach (var cert in store.Certificates.Cast<X509Certificate2>())
                    {
                        try
                        {
                            if (string.Equals(cert.Subject, RootCaSubject, StringComparison.OrdinalIgnoreCase))
                                result.Add((location, cert.Thumbprint));
                        }
                        finally { cert.Dispose(); }
                    }
                }
                catch { }
            }
            return result.Distinct().ToList();
        }

        private async Task RemoveOldRootsAsync(
            List<(StoreLocation Location, string Thumbprint)> oldRoots,
            IProgress<string> progress)
        {
            foreach (var (location, thumbprint) in oldRoots.Where(r => r.Location == StoreLocation.CurrentUser))
            {
                try
                {
                    using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
                    store.Open(OpenFlags.ReadWrite);
                    var found = store.Certificates.Find(
                        X509FindType.FindByThumbprint, thumbprint, false);
                    try
                    {
                        foreach (X509Certificate2 cert in found)
                            store.Remove(cert);
                    }
                    finally { foreach (X509Certificate2 cert in found) cert.Dispose(); }
                }
                catch (Exception ex)
                {
                    progress?.Report($"Warning: could not remove old root CA from CurrentUser\\Root: {ex.Message}");
                }
            }

            var machineThumbprints = oldRoots
                .Where(r => r.Location == StoreLocation.LocalMachine)
                .Select(r => r.Thumbprint)
                .Distinct()
                .ToList();
            if (machineThumbprints.Count == 0) return;

            if (!IsAdministrator)
            {
                progress?.Report("Removing the old root CA from LocalMachine\\Root requires elevation.");
                var list = string.Join(",", machineThumbprints.Select(t => $"'{t}'"));
                var script =
                    $"$t=@({list}); " +
                    "$s=New-Object System.Security.Cryptography.X509Certificates.X509Store('Root','LocalMachine'); " +
                    "$s.Open('ReadWrite'); " +
                    "$f=@($s.Certificates | Where-Object { $t -contains $_.Thumbprint }); " +
                    "foreach($c in $f){ $s.Remove($c) }; $s.Close()";
                var psi = new ProcessStartInfo("powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"")
                {
                    UseShellExecute = true,
                    Verb = "runas"
                };
                using var process = Process.Start(psi);
                if (process != null)
                    await process.WaitForExitAsync();
                return;
            }

            using (var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine))
            {
                store.Open(OpenFlags.ReadWrite);
                foreach (var thumbprint in machineThumbprints)
                {
                    var found = store.Certificates.Find(
                        X509FindType.FindByThumbprint, thumbprint, false);
                    try
                    {
                        foreach (X509Certificate2 cert in found)
                            store.Remove(cert);
                    }
                    finally { foreach (X509Certificate2 cert in found) cert.Dispose(); }
                }
            }
        }

        public X509Certificate2 GetRootCertificateInfo()
        {
            if (!File.Exists(_rootCaPath)) return null;
            return LoadRootCertificate();
        }

        public bool IsRootCertificateValid()
        {
            if (!File.Exists(_rootCaPath)) return false;
            try
            {
                using var cert = LoadRootCertificate();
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