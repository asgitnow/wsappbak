using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using WSAppBak.Models;

namespace WSAppBak.Services
{
    /// <summary>
    /// 包来源类型
    /// </summary>
    public enum PackageSourceType
    {
        InstalledApp,   // 已安装应用（普通 UWP/MSIX）
        GdkInstalled,   // 已安装 GDK/Game Pass 游戏（包身份提明文 exe 后的工作副本）
        Msixvc,         // 离线 .msixvc 容器（在线取 CIK + XvdTool 解包后的工作副本）
        PackageFile,    // .appx/.msix 文件
        Folder          // 包含 AppxManifest.xml 的文件夹
    }

    /// <summary>
    /// 归一化包源 - 统一不同来源的包处理
    /// </summary>
    public class PackageSource : IDisposable
    {
        public string SourcePath { get; private set; }
        public string WorkingDirectory { get; private set; }
        public string ManifestPath => Path.Combine(WorkingDirectory, "AppxManifest.xml");
        public PackageSourceType SourceType { get; private set; }
        public string PackageName { get; private set; }

        // 预读取的元数据（对已安装应用无需再读受保护目录下的 XML 文件）
        public string ManifestAppName { get; private set; }
        public string ManifestPublisher { get; private set; }
        public string ManifestVersion { get; private set; }
        public string ManifestArchitecture { get; private set; }

        private bool _needCleanup;

        /// <summary>
        /// 从已安装应用创建包源 — 直接用原始路径，不复制。
        /// </summary>
        public static Task<PackageSource> FromInstalledAppAsync(
            InstalledApp app,
            IProgress<string> progress = null)
        {
            progress?.Report($"Preparing installed app: {app.Name}");

            var source = new PackageSource
            {
                SourcePath = app.InstalledPath,
                WorkingDirectory = app.InstalledPath,
                SourceType = PackageSourceType.InstalledApp,
                PackageName = app.Name,
                ManifestAppName = app.AppName,
                ManifestPublisher = app.Publisher,
                ManifestVersion = app.Version,
                ManifestArchitecture = app.ProcessorArchitecture,
                _needCleanup = false
            };

            return Task.FromResult(source);
        }

        /// <summary>
        /// 从已安装的 GDK / Game Pass 游戏创建包源：
        /// 借包身份把所有 *.exe 提成明文，其余文件普通拷贝，产出可打包的明文工作目录。
        /// 返回明文工作目录 + 查询到的 PFN/AppId（供诊断）。
        /// </summary>
        public static async Task<PackageSource> FromInstalledGdkAppAsync(
            InstalledApp app,
            IProgress<string> progress = null,
            bool autoSanitize = true)
        {
            if (app == null || string.IsNullOrWhiteSpace(app.InstalledPath))
                throw new InvalidOperationException("No installed path for this app.");

            progress?.Report($"Preparing GDK package: {app.Name}");
            var query = await GdkPayloadExtractor.QueryPackageAsync(
                app.PackageFullName, Path.Combine(app.InstalledPath, "AppxManifest.xml"), progress);

            // 执行前确认磁盘空间并选盘：源目录总大小 + 余量，装不下直接停止。
            var needed = DiskSpaceGuard.GetDirectorySize(query.InstallLocation);
            progress?.Report($"Source size: {DiskSpaceGuard.FormatBytes(needed)}; checking free disk space...");
            var workingDir = await DiskSpaceGuard.PickWorkingDirAsync(
                "GDK_" + SanitizeFileName(app.AppName ?? app.Name) + "_" + Guid.NewGuid().ToString("N").Substring(0, 8),
                needed, "extracting the installed GDK game", progress);

            var extractor = new GdkPayloadExtractor();
            var res = await extractor.ExtractAsync(query.Pfn, query.AppId, query.InstallLocation, workingDir, progress);
            if (!res.Success)
            {
                try { Directory.Delete(workingDir, true); } catch { }
                throw new InvalidOperationException(res.Message);
            }

            var manifestPath = Path.Combine(workingDir, "AppxManifest.xml");
            if (!File.Exists(manifestPath))
            {
                try { Directory.Delete(workingDir, true); } catch { }
                throw new InvalidOperationException("AppxManifest.xml not found in extracted GDK directory.");
            }

            return new PackageSource
            {
                SourcePath = app.InstalledPath,
                WorkingDirectory = workingDir,
                SourceType = PackageSourceType.GdkInstalled,
                PackageName = app.AppName ?? app.Name,
                _needCleanup = true
            };
        }

        /// <summary>
        /// 从 .appx/.msix 文件创建包源 — 解压到工作目录
        /// 对 .msixbundle/.appxbundle 自动提取当前架构的内层包
        /// </summary>
        public static Task<PackageSource> FromPackageFileAsync(
            string filePath,
            IProgress<string> progress = null)
        {
            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext == ".msixbundle" || ext == ".appxbundle")
                return FromBundleAsync(filePath, progress);
            if (ext == ".msixvc")
                return FromMsixvcAsync(filePath, progress);
            if (ext == ".xvc")
                throw new InvalidOperationException(BuildXvcDiagnostic(filePath));

            progress?.Report($"Extracting package file: {Path.GetFileName(filePath)}");

            var packageName = Path.GetFileNameWithoutExtension(filePath);
            var workingDir = NewWorkingDir(packageName);
            Directory.CreateDirectory(workingDir);

            using var archive = ZipFile.OpenRead(filePath);
            foreach (var entry in archive.Entries)
                ExtractEntry(entry, workingDir);

            var source = new PackageSource
            {
                SourcePath = filePath,
                WorkingDirectory = workingDir,
                SourceType = PackageSourceType.PackageFile,
                PackageName = packageName,
                _needCleanup = true
            };

            return Task.FromResult(source);
        }

        /// <summary>
        /// 从离线 .msixvc 容器创建包源：在线按账号取 CIK（含永久缓存与新鲜令牌）
        /// 并用 XvdTool 解出明文目录，再复用现有打包签名链路。
        /// </summary>
        public static async Task<PackageSource> FromMsixvcAsync(
            string filePath, IProgress<string> progress = null)
        {
            var result = await new MsixvcCikService().ExtractAsync(filePath, progress);
            if (!result.Success)
                throw new InvalidOperationException(result.Message);

            var packageName = Path.GetFileNameWithoutExtension(filePath);
            return new PackageSource
            {
                SourcePath = filePath,
                WorkingDirectory = result.WorkingDirectory,
                SourceType = PackageSourceType.Msixvc,
                PackageName = packageName,
                _needCleanup = true
            };
        }

        /// <summary>
        /// 处理 bundle 文件：按架构选出主应用包并解压到唯一工作目录，中间目录用后即删。
        /// </summary>
        private static Task<PackageSource> FromBundleAsync(
            string bundlePath,
            IProgress<string> progress = null)
        {
            progress?.Report($"Extracting bundle: {Path.GetFileName(bundlePath)}");

            var bundleName = Path.GetFileNameWithoutExtension(bundlePath);
            var extractDir = NewWorkingDir(bundleName + "_bundle");
            Directory.CreateDirectory(extractDir);

            string workingDir = null;
            try
            {
                using (var archive = ZipFile.OpenRead(bundlePath))
                    foreach (var entry in archive.Entries)
                        ExtractEntry(entry, extractDir);

                var innerMsix = SelectArchitecturePackage(extractDir, progress);
                progress?.Report($"Found inner package: {Path.GetFileName(innerMsix)}");

                var packageName = Path.GetFileNameWithoutExtension(innerMsix);
                workingDir = NewWorkingDir(packageName);
                Directory.CreateDirectory(workingDir);

                using (var innerArchive = ZipFile.OpenRead(innerMsix))
                    foreach (var entry in innerArchive.Entries)
                        ExtractEntry(entry, workingDir);

                var source = new PackageSource
                {
                    SourcePath = bundlePath,
                    WorkingDirectory = workingDir,
                    SourceType = PackageSourceType.PackageFile,
                    PackageName = packageName,
                    _needCleanup = true
                };
                workingDir = null; // 所有权已转交 source
                return Task.FromResult(source);
            }
            catch
            {
                if (workingDir != null)
                {
                    try { Directory.Delete(workingDir, true); } catch { }
                }
                throw;
            }
            finally
            {
                // 中间目录含全部架构的内层包，选包后即删，避免残留与下次同名导入污染。
                try { Directory.Delete(extractDir, true); } catch { }
            }
        }

        private static string[] PreferredArchitectures()
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => new[] { "arm64", "x64", "x86", "arm", "neutral" },
                Architecture.Arm => new[] { "arm", "x86", "neutral" },
                Architecture.X86 => new[] { "x86", "neutral" },
                _ => new[] { "x64", "x86", "neutral" }
            };
        }

        /// <summary>
        /// 从 bundle 解压目录选出与本机兼容的主应用包：
        /// 以 AppxBundleManifest.xml 的 Type/Architecture 为准，缺失时读内层 AppxManifest.xml；
        /// 排除资源包，按兼容优先序选择，无匹配则明确报错而非静默取第一个。
        /// </summary>
        private static string SelectArchitecturePackage(string extractDir, IProgress<string> progress)
        {
            var candidates = Directory.GetFiles(extractDir, "*.msix", SearchOption.AllDirectories)
                .Concat(Directory.GetFiles(extractDir, "*.appx", SearchOption.AllDirectories))
                .ToList();
            if (candidates.Count == 0)
                throw new InvalidOperationException("No .msix or .appx found inside bundle.");

            var manifestEntries = ReadBundleManifestEntries(extractDir);
            var apps = new List<(string Path, string Arch)>();
            foreach (var path in candidates)
            {
                var file = Path.GetFileName(path);
                string arch = null;
                var isResource = file.Contains("_rs_", StringComparison.OrdinalIgnoreCase);

                if (manifestEntries.TryGetValue(file, out var entry))
                {
                    isResource |= entry.Type != null &&
                                  entry.Type.Equals("Resource", StringComparison.OrdinalIgnoreCase);
                    arch = entry.Architecture;
                }

                if (string.IsNullOrEmpty(arch) || isResource)
                {
                    var inner = InspectInnerPackage(path);
                    if (string.IsNullOrEmpty(arch)) arch = inner.Architecture;
                    isResource |= inner.IsResource;
                }

                if (!isResource)
                    apps.Add((path, (arch ?? "neutral").Trim().ToLowerInvariant()));
            }

            if (apps.Count == 0)
                throw new InvalidOperationException("Bundle contains no application package (only resource packages).");

            foreach (var want in PreferredArchitectures())
            {
                var hit = apps.FirstOrDefault(a => a.Arch == want);
                if (hit.Path != null)
                    return hit.Path;
            }

            throw new InvalidOperationException(
                $"No application package in the bundle is compatible with {RuntimeInformation.ProcessArchitecture}; " +
                $"available architectures: {string.Join(", ", apps.Select(a => a.Arch).Distinct())}.");
        }

        private static Dictionary<string, (string Type, string Architecture)> ReadBundleManifestEntries(string extractDir)
        {
            var map = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
            var path = Path.Combine(extractDir, "AppxBundleManifest.xml");
            if (!File.Exists(path)) return map;
            foreach (Match m in Regex.Matches(File.ReadAllText(path), @"<Package\b([^>]*)/?>", RegexOptions.IgnoreCase))
            {
                var fileName = ReadXmlAttribute(m.Groups[1].Value, "FileName");
                if (!string.IsNullOrEmpty(fileName))
                    map[Path.GetFileName(fileName)] = (
                        ReadXmlAttribute(m.Groups[1].Value, "Type"),
                        ReadXmlAttribute(m.Groups[1].Value, "Architecture"));
            }
            return map;
        }

        private static (string Architecture, bool IsResource) InspectInnerPackage(string path)
        {
            try
            {
                using var zip = ZipFile.OpenRead(path);
                var entry = zip.GetEntry("AppxManifest.xml") ??
                            zip.Entries.FirstOrDefault(e =>
                                e.FullName.Equals("AppxManifest.xml", StringComparison.OrdinalIgnoreCase));
                if (entry == null) return (null, false);
                using var reader = new StreamReader(entry.Open());
                var text = reader.ReadToEnd();
                var identity = Regex.Match(text, @"<Identity\b[^>]*>", RegexOptions.IgnoreCase);
                var arch = identity.Success ? ReadXmlAttribute(identity.Value, "ProcessorArchitecture") : null;
                var isResource = Regex.IsMatch(
                    text, @"<(?:[A-Za-z0-9_]+:)?Resource\s+(?:Language|Scale|DXFeatureLevel)=",
                    RegexOptions.IgnoreCase);
                return (arch, isResource);
            }
            catch { return (null, false); }
        }

        private static string ReadXmlAttribute(string tag, string name)
        {
            var m = Regex.Match(tag, @"\b" + Regex.Escape(name) + @"\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        private static string NewWorkingDir(string prefix)
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WSAppBak", "Working",
                SanitizeFileName(prefix) + "_" + Guid.NewGuid().ToString("N").Substring(0, 12));
        }

        /// <summary>
        /// 安全解压单个 ZIP 条目：拒绝绝对路径、盘符、父目录跳转和非法文件名，
        /// 并在写入前再次校验规范化后的完整路径仍位于目标目录内（防止 Zip Slip）。
        /// </summary>
        internal static void ExtractEntry(ZipArchiveEntry entry, string destinationRoot)
        {
            var name = entry.FullName.Replace('\\', '/');
            var isDirectory = name.EndsWith("/", StringComparison.Ordinal);
            var segments = name.Split('/');
            var parts = new List<string>();

            for (var i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                if (segment.Length == 0 && i == segments.Length - 1)
                    continue; // 目录条目的结尾斜杠
                if (segment.Length == 0 || segment == "." || segment == ".." ||
                    segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidDataException($"Unsafe zip entry: {entry.FullName}");
                parts.Add(segment);
            }

            if (parts.Count == 0)
                throw new InvalidDataException($"Unsafe zip entry: {entry.FullName}");

            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationRoot));
            var rootPrefix = root + Path.DirectorySeparatorChar;
            var target = Path.GetFullPath(Path.Combine(root, Path.Combine(parts.ToArray())));

            if (!target.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unsafe zip entry: {entry.FullName}");

            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                return;
            }

            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            entry.ExtractToFile(target, true);
        }

        /// <summary>
        /// 从包含 AppxManifest.xml 的文件夹创建包源
        /// </summary>
        public static Task<PackageSource> FromFolderAsync(
            string folderPath,
            IProgress<string> progress = null)
        {
            progress?.Report($"Loading package from folder: {Path.GetFileName(folderPath)}");

            var manifestPath = Path.Combine(folderPath, "AppxManifest.xml");
            if (!File.Exists(manifestPath))
                throw new InvalidOperationException("AppxManifest.xml not found in the specified folder.");

            var source = new PackageSource
            {
                SourcePath = folderPath,
                WorkingDirectory = folderPath,
                SourceType = PackageSourceType.Folder,
                PackageName = new DirectoryInfo(folderPath).Name,
                _needCleanup = false
            };

            return Task.FromResult(source);
        }

        public void Dispose()
        {
            if (_needCleanup)
            {
                try { if (Directory.Exists(WorkingDirectory)) Directory.Delete(WorkingDirectory, true); }
                catch { }
            }
        }

        public void Cleanup() => Dispose();

        /// <summary>
        /// 对 .xvc（Xbox 主机 XVD 容器）生成拒绝诊断。
        /// .msixvc 已走在线 CIK 解包链路（FromMsixvcAsync）；.xvc 是主机格式，
        /// PC 身份被许可服务拒绝（DeviceNameNotHexBinary），不支持。
        /// </summary>
        private static string BuildXvcDiagnostic(string filePath)
        {
            try
            {
                using var fs = File.OpenRead(filePath);
                var header = new byte[0x400];
                int read = fs.Read(header, 0, header.Length);

                // XVD 布局：前 0x200 字节为外层头部，0x200 起为 XVD 头（"msft-xvd"）
                bool isXvd = read >= 0x208 &&
                             header[0x200] == (byte)'m' && header[0x201] == (byte)'s' &&
                             header[0x202] == (byte)'f' && header[0x203] == (byte)'t' &&
                             header[0x204] == (byte)'-' && header[0x205] == (byte)'x' &&
                             header[0x206] == (byte)'v' && header[0x207] == (byte)'d';

                if (isXvd)
                {
                    return $"'{Path.GetFileName(filePath)}' is an XVC (Xbox console) container " +
                        "(signature 'msft-xvd' found at offset 0x200), not a PC .msixvc package. " +
                        "Console XVC content keys are wrapped by console ODK keys and are not issued " +
                        "to a PC identity, so .xvc is not supported.";
                }
            }
            catch { /* 诊断失败时回落到通用错误 */ }

            return $"'{Path.GetFileName(filePath)}' is an XVC (Xbox console) container, " +
                "not a supported .msixvc package. .xvc is not supported.";
        }

        private static string SanitizeFileName(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name.Trim();
        }
    }
}