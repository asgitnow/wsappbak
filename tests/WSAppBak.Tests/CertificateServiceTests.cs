using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using WSAppBak.Services;

namespace WSAppBak.Tests
{
    public static class CertificateServiceTests
    {
        public static void Run()
        {
            Console.WriteLine();
            Console.WriteLine("[CertificateService]");
            BasicAndDpapi().GetAwaiter().GetResult();
            CacheValidation().GetAwaiter().GetResult();
            TamperProtection();
        }

        private static CertificateService NewService(out string baseDir)
        {
            baseDir = TestDir.New("certs");
            return new CertificateService(baseDir)
            {
                SkipTrustStoreInstallation = true
            };
        }

        private static async Task BasicAndDpapi()
        {
            var svc = NewService(out var baseDir);
            await svc.InitializeAsync();

            var rootPath = Path.Combine(baseDir, "WSAppBak_RootCA.pfx");
            Program.Check(File.Exists(rootPath), "root CA PFX created");
            Program.Check(File.ReadAllBytes(rootPath)[0] != 0x30, "root CA PFX is DPAPI protected");
            Program.Check(svc.IsRootCertificateValid(), "root CA validity check passes");

            var leafPath = await svc.GetLeafCertificateAsync("app1", "CN=Test Publisher");
            Program.Check(File.Exists(leafPath), "leaf certificate created");
            Program.Check(File.ReadAllBytes(leafPath)[0] != 0x30, "leaf certificate is DPAPI protected");

            var temp = svc.MaterializeSigningCertificate(leafPath);
            try
            {
                using var cert = X509CertificateLoader.LoadPkcs12(File.ReadAllBytes(temp), "");
                Program.Check(cert.Subject == "CN=Test Publisher", "leaf subject matches publisher");
            }
            finally
            {
                svc.CleanupSigningCertificate(temp);
            }
            Program.Check(!File.Exists(temp), "signing temp certificate deleted");
        }

        private static async Task CacheValidation()
        {
            var svc = NewService(out _);
            await svc.InitializeAsync();

            var messages = new System.Collections.Generic.List<string>();
            var progress = new Progress<string>(m => messages.Add(m));

            var first = await svc.GetLeafCertificateAsync("cacheapp", "CN=Publisher A", progress);
            var firstSerial = ReadSerial(svc, first);

            messages.Clear();
            var cached = await svc.GetLeafCertificateAsync("cacheapp", "CN=Publisher A", progress);
            Program.Check(cached == first && messages.Exists(m => m.StartsWith("Using existing")), "matching publisher reuses cached leaf");

            messages.Clear();
            var changed = await svc.GetLeafCertificateAsync("cacheapp", "CN=Publisher B", progress);
            var secondSerial = ReadSerial(svc, changed);
            Program.Check(messages.Exists(m => m.StartsWith("Creating new")), "publisher change invalidates cache");
            Program.Check(ReadSubject(svc, changed) == "CN=Publisher B", "regenerated leaf uses new publisher");
            Program.Check(!string.IsNullOrEmpty(firstSerial) && firstSerial != secondSerial, "leaf serial numbers are random");

            File.WriteAllBytes(first, new byte[] { 1, 2, 3 });
            messages.Clear();
            await svc.GetLeafCertificateAsync("cacheapp", "CN=Publisher B", progress);
            Program.Check(messages.Exists(m => m.StartsWith("Creating new")), "corrupt cache regenerated");
        }

        private static void TamperProtection()
        {
            var svc = NewService(out var baseDir);
            svc.InitializeAsync().GetAwaiter().GetResult();

            var path = Path.Combine(baseDir, "WSAppBak_RootCA.pfx");
            var original = File.ReadAllBytes(path);
            var tampered = (byte[])original.Clone();
            tampered[tampered.Length / 2] ^= 0xFF;
            File.WriteAllBytes(path, tampered);

            Program.Throws<Exception>(() => svc.GetRootCertificateInfo(), "tampered DPAPI blob rejected");
            var after = File.ReadAllBytes(path);
            Program.Check(after.Length == tampered.Length && after[tampered.Length / 2] == tampered[tampered.Length / 2],
                "tampered PFX not overwritten with garbage");
        }

        private static string ReadSubject(CertificateService svc, string path)
        {
            var temp = svc.MaterializeSigningCertificate(path);
            try
            {
                using var cert = X509CertificateLoader.LoadPkcs12(File.ReadAllBytes(temp), "");
                return cert.Subject;
            }
            finally
            {
                svc.CleanupSigningCertificate(temp);
            }
        }

        private static string ReadSerial(CertificateService svc, string path)
        {
            var temp = svc.MaterializeSigningCertificate(path);
            try
            {
                using var cert = X509CertificateLoader.LoadPkcs12(File.ReadAllBytes(temp), "");
                return cert.SerialNumber;
            }
            finally
            {
                svc.CleanupSigningCertificate(temp);
            }
        }
    }
}
