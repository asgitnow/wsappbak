using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using WSAppBak.Services;

namespace WSAppBak.Tests
{
    public static class PackageSourceTests
    {
        public static void Run()
        {
            Console.WriteLine();
            Console.WriteLine("[PackageSource]");

            SafeExtraction().GetAwaiter().GetResult();
            RepeatedImportFreshDirectory().GetAwaiter().GetResult();
            MaliciousExtraction();
            BundleArchitecture().GetAwaiter().GetResult();
            FolderSource();
            XvcDiagnostic();
            Msixvc2Detection();
        }

        private const string Manifest =
            "<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\">" +
            "<Identity Name=\"Test.App\" Publisher=\"CN=Test\" Version=\"1.0.0.0\" ProcessorArchitecture=\"x64\" />" +
            "</Package>";

        private static string CreateZip(string path, params (string Name, string Content)[] entries)
        {
            using var fs = File.Create(path);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create, true);
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
            return path;
        }

        private static async Task SafeExtraction()
        {
            var root = TestDir.New("safe");
            var name = "pkg_safe_" + Guid.NewGuid().ToString("N");
            var path = Path.Combine(root, name + ".msix");
            CreateZip(path, ("AppxManifest.xml", Manifest), ("SketchBookPro/data.txt", "payload"));

            var source = await PackageSource.FromPackageFileAsync(path);
            Program.Check(File.Exists(Path.Combine(source.WorkingDirectory, "AppxManifest.xml")), "manifest extracted from package");
            Program.Check(File.Exists(Path.Combine(source.WorkingDirectory, "SketchBookPro", "data.txt")), "nested payload extracted from package");
            Program.Check(source.SourceType == PackageSourceType.PackageFile, "source type is PackageFile");

            var dir = source.WorkingDirectory;
            source.Cleanup();
            Program.Check(!Directory.Exists(dir), "working directory removed by Cleanup");
        }

        private static void MaliciousExtraction()
        {
            var root = TestDir.New("malicious");
            var name = "pkg_bad_" + Guid.NewGuid().ToString("N");
            var escapeName = "escape_" + Guid.NewGuid().ToString("N") + ".txt";
            var path = Path.Combine(root, name + ".msix");
            CreateZip(path, ("AppxManifest.xml", Manifest), ("../" + escapeName, "pwned"));

            Program.Throws<InvalidDataException>(
                () => PackageSource.FromPackageFileAsync(path).GetAwaiter().GetResult(),
                "malicious package rejected");
            Program.Check(!File.Exists(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WSAppBak", "Working", escapeName)), "no file written outside working directory");
        }

        private static string ManifestFor(string arch) => Manifest.Replace(
            "ProcessorArchitecture=\"x64\"", $"ProcessorArchitecture=\"{arch}\"");

        private static async Task RepeatedImportFreshDirectory()
        {
            var root = TestDir.New("reuse");
            var name = "same_name_" + Guid.NewGuid().ToString("N");
            var path = Path.Combine(root, name + ".msix");
            CreateZip(path, ("AppxManifest.xml", Manifest));

            var first = await PackageSource.FromPackageFileAsync(path);
            File.WriteAllText(Path.Combine(first.WorkingDirectory, "stale.txt"), "leftover");
            var firstDir = first.WorkingDirectory;

            var second = await PackageSource.FromPackageFileAsync(path);
            Program.Check(!string.Equals(firstDir, second.WorkingDirectory, StringComparison.OrdinalIgnoreCase),
                "same-name import gets a fresh working directory");
            Program.Check(!File.Exists(Path.Combine(second.WorkingDirectory, "stale.txt")),
                "stale files from previous import are not reused");

            first.Cleanup();
            second.Cleanup();
        }

        private static async Task BundleArchitecture()
        {
            var root = TestDir.New("bundle");
            var innerDir = Path.Combine(root, "inner");
            Directory.CreateDirectory(innerDir);
            var workRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WSAppBak", "Working");

            foreach (var arch in new[] { "x64", "arm64" })
                CreateZip(Path.Combine(innerDir, $"bundle_{arch}.msix"), ("AppxManifest.xml", ManifestFor(arch)));
            // 资源包：架构 neutral，含 <Resource Language=...>，必须被排除
            CreateZip(Path.Combine(innerDir, "bundle_rs.msix"),
                ("AppxManifest.xml", ManifestFor("neutral").Replace(
                    "</Package>", "<Properties><Resource Language=\"en-us\" /></Properties></Package>")));

            var bundlePath = Path.Combine(root, "bundle_test.msixbundle");
            using (var fs = File.Create(bundlePath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, true))
            {
                foreach (var arch in new[] { "x64", "arm64" })
                    zip.CreateEntryFromFile(Path.Combine(innerDir, $"bundle_{arch}.msix"), $"bundle_{arch}.msix");
                zip.CreateEntryFromFile(Path.Combine(innerDir, "bundle_rs.msix"), "bundle_rs.msix");
            }

            var before = Directory.Exists(workRoot)
                ? Directory.GetDirectories(workRoot, "*bundle_test*").Length : 0;

            var source = await PackageSource.FromPackageFileAsync(bundlePath);
            var expected = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "bundle_arm64" : "bundle_x64";
            Program.Check(source.PackageName == expected, $"architecture match selected ({expected})");
            Program.Check(File.Exists(Path.Combine(source.WorkingDirectory, "AppxManifest.xml")), "inner package extracted");
            Program.Check(!source.PackageName.Contains("_rs"), "resource package excluded");

            var after = Directory.Exists(workRoot)
                ? Directory.GetDirectories(workRoot, "*bundle_test*").Length : 0;
            Program.Check(after == before, "bundle intermediate directory removed");
            source.Cleanup();
        }

        private static void FolderSource()
        {
            var folder = TestDir.New("folder");
            File.WriteAllText(Path.Combine(folder, "AppxManifest.xml"), Manifest);

            var source = PackageSource.FromFolderAsync(folder).GetAwaiter().GetResult();
            Program.Check(source.ManifestPath == Path.Combine(folder, "AppxManifest.xml"), "folder manifest path resolved");
            Program.Check(source.SourceType == PackageSourceType.Folder, "source type is Folder");
            source.Cleanup();
            Program.Check(Directory.Exists(folder), "Cleanup keeps user-supplied folder");
        }

        private static void Msixvc2Detection()
        {
            var root = TestDir.New("msixvc2");

            var v2 = Path.Combine(root, "game.msixvc");
            CreateZip(v2, ("XboxPackage.cbor", "cbor"), ("AppxManifest.xml", Manifest));
            Program.Check(MsixvcCikService.TryDetectMsixvc2(v2), "MSIXVC2 detected via XboxPackage.cbor");

            var v1 = Path.Combine(root, "old.msixvc");
            var bytes = new byte[0x230];
            bytes[0x200] = (byte)'m'; bytes[0x201] = (byte)'s'; bytes[0x202] = (byte)'f'; bytes[0x203] = (byte)'t';
            bytes[0x204] = (byte)'-'; bytes[0x205] = (byte)'x'; bytes[0x206] = (byte)'v'; bytes[0x207] = (byte)'d';
            File.WriteAllBytes(v1, bytes);
            Program.Check(!MsixvcCikService.TryDetectMsixvc2(v1), "original MSIXVC not mistaken for MSIXVC2");
        }

        private static void XvcDiagnostic()
        {
            var root = TestDir.New("xvc");
            var xvdPath = Path.Combine(root, "game.msixvc");
            var bytes = new byte[0x208];
            bytes[0x200] = (byte)'m'; bytes[0x201] = (byte)'s'; bytes[0x202] = (byte)'f'; bytes[0x203] = (byte)'t';
            bytes[0x204] = (byte)'-'; bytes[0x205] = (byte)'x'; bytes[0x206] = (byte)'v'; bytes[0x207] = (byte)'d';
            File.WriteAllBytes(xvdPath, bytes);

            try
            {
                PackageSource.FromPackageFileAsync(xvdPath).GetAwaiter().GetResult();
                Program.Check(false, "XVD container rejected");
            }
            catch (InvalidOperationException ex)
            {
                Program.Check(ex.Message.Contains("Not an MSIXVC/XVD container") ||
                              ex.Message.Contains("Could not read encryption key IDs"),
                    "XVD container rejected without CIK tools / malformed header");
            }

            var genericPath = Path.Combine(root, "unknown.xvc");
            File.WriteAllText(genericPath, "not an xvd");
            try
            {
                PackageSource.FromPackageFileAsync(genericPath).GetAwaiter().GetResult();
                Program.Check(false, "non-XVC container rejected");
            }
            catch (InvalidOperationException ex)
            {
                Program.Check(ex.Message.Contains("XVC"), "generic XVC diagnostic emitted");
            }
        }
    }
}
