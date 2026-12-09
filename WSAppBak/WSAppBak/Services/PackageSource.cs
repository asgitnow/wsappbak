using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using System.Linq;
using System.Runtime.InteropServices;
using WSAppBak.Models;

namespace WSAppBak.Services
{
    /// <summary>
    /// 包来源类型
    /// </summary>
    public enum PackageSourceType
    {
        InstalledApp,   // 已安装应用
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
            if (ext == ".msixvc" || ext == ".xvc")
                throw new InvalidOperationException(BuildXvcDiagnostic(filePath));

            progress?.Report($"Extracting package file: {Path.GetFileName(filePath)}");

            var packageName = Path.GetFileNameWithoutExtension(filePath);
            var workingDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WSAppBak", "Working", SanitizeFileName(packageName));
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
        /// 处理 bundle 文件：提取内层 .msix/.appx 并处理
        /// </summary>
        private static Task<PackageSource> FromBundleAsync(
            string bundlePath,
            IProgress<string> progress = null)
        {
            progress?.Report($"Extracting bundle: {Path.GetFileName(bundlePath)}");

            var bundleName = Path.GetFileNameWithoutExtension(bundlePath);
            var extractDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WSAppBak", "Working", SanitizeFileName(bundleName));
            Directory.CreateDirectory(extractDir);

            // 解 bundle
            using var archive = ZipFile.OpenRead(bundlePath);
            foreach (var entry in archive.Entries)
                ExtractEntry(entry, extractDir);

            // 找匹配当前 CPU 架构的 msix
            var arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X64 => "x64",
                Architecture.X86 => "x86",
                _ => "x64"
            };
            var innerMsix = Directory.GetFiles(extractDir, "*.msix")
                .Concat(Directory.GetFiles(extractDir, "*.appx"))
                .FirstOrDefault(f => f.Contains($"_{arch}", StringComparison.OrdinalIgnoreCase))
                ?? Directory.GetFiles(extractDir, "*.msix").FirstOrDefault()
                ?? Directory.GetFiles(extractDir, "*.appx").FirstOrDefault();

            if (innerMsix == null)
                throw new InvalidOperationException("No .msix or .appx found inside bundle.");

            progress?.Report($"Found inner package: {Path.GetFileName(innerMsix)}");

            // 解内层 msix 到最终工作目录
            var packageName = Path.GetFileNameWithoutExtension(innerMsix);
            var workingDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WSAppBak", "Working", SanitizeFileName(packageName));
            Directory.CreateDirectory(workingDir);

            using var innerArchive = ZipFile.OpenRead(innerMsix);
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

            return Task.FromResult(source);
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
        /// 对 .msixvc/.xvc（XVD 容器）生成诊断信息。
        /// MSIXVC 是微软商店游戏交付用的 XVD 虚拟磁盘格式（头部签名 "msft-xvd"），
        /// 不是 ZIP 结构的 .msix/.appx；数据区由商店许可体系加密，无法离线解包。
        /// </summary>
        private static string BuildXvcDiagnostic(string filePath)
        {
            try
            {
                using var fs = File.OpenRead(filePath);
                var header = new byte[0x400];
                int read = fs.Read(header, 0, header.Length);

                // MSIXVC 布局：前 0x200 字节为外层头部，0x200 起为 XVD 头（"msft-xvd"）
                bool isXvd = read >= 0x208 &&
                             header[0x200] == (byte)'m' && header[0x201] == (byte)'s' &&
                             header[0x202] == (byte)'f' && header[0x203] == (byte)'t' &&
                             header[0x204] == (byte)'-' && header[0x205] == (byte)'x' &&
                             header[0x206] == (byte)'v' && header[0x207] == (byte)'d';

                if (isXvd)
                {
                    return $"'{Path.GetFileName(filePath)}' is an MSIXVC/XVD container " +
                        "(signature 'msft-xvd' found at offset 0x200), not a ZIP-based .msix/.appx. " +
                        "Its data region is encrypted by the Microsoft Store licensing system and " +
                        "cannot be extracted offline. Install the app via Microsoft Store / Xbox app, " +
                        "then back it up with --installed instead.";
                }
            }
            catch { /* 诊断失败时回落到通用错误 */ }

            return $"'{Path.GetFileName(filePath)}' is an MSIXVC/XVC package (XVD container, " +
                "not ZIP-based .msix/.appx) and cannot be processed by this tool. " +
                "Use --installed to back up the app after installing it via Microsoft Store / Xbox app.";
        }

        private static string SanitizeFileName(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name.Trim();
        }
    }
}