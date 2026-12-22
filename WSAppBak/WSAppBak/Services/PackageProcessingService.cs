using System;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using System.Xml.Linq;
using WSAppBak.Models;

namespace WSAppBak.Services
{
    public class ProcessingOptions
    {
        public string OutputPath { get; set; }
        public bool Repackage { get; set; } = true;
        public bool Sign { get; set; } = true;
        public string CustomPublisher { get; set; }
        public string CustomVersion { get; set; }

        // GDK / Store 清单改写开关（作用于工作目录中的 AppxManifest.xml）
        public bool RemoveGdkOnlyAttributes { get; set; }
        public string CustomPackageName { get; set; }
        public string EntryExecutable { get; set; }
        public bool RemoveAppLicensing { get; set; }
    }

    public class ProcessingResult
    {
        public bool Success { get; set; }
        public string OutputFilePath { get; set; }
        public string Message { get; set; }
    }

    public class PackageProcessingService
    {
        private readonly AppPackageService _appPackageService;
        private readonly CertificateService _certificateService;

        public PackageProcessingService()
        {
            _appPackageService = new AppPackageService();
            _certificateService = new CertificateService();
        }

        public async Task InitializeAsync(IProgress<string> progress = null)
        {
            await _certificateService.InitializeAsync(progress);
        }

        public async Task<ProcessingResult> ProcessAsync(
            PackageSource source,
            ProcessingOptions options,
            IProgress<string> progress = null)
        {
            // 入口校验必须在 try/finally 之前：否则 source 为 null 时
            // finally 里的 Cleanup() 会再次抛异常，覆盖本应返回的结果。
            if (source == null)
                return Failure("Package source is null.");
            if (options == null)
                return FailureAndCleanup(source, "Processing options are null.");
            if (string.IsNullOrWhiteSpace(options.OutputPath))
                return FailureAndCleanup(source, "Output path is empty.");

            string outputPath;
            try
            {
                outputPath = Path.GetFullPath(options.OutputPath);
            }
            catch (Exception ex)
            {
                return FailureAndCleanup(source, $"Invalid output path: {ex.Message}");
            }

            if (PathsConflict(outputPath, source.WorkingDirectory, out var conflict))
                return FailureAndCleanup(source, conflict);

            try
            {
                Directory.CreateDirectory(outputPath);
                if (!IsDirectoryWritable(outputPath, out var writeError))
                    return FailureAndCleanup(source, writeError);
            }
            catch (Exception ex)
            {
                return FailureAndCleanup(source, $"Output directory is not usable: {ex.Message}");
            }

            options.OutputPath = outputPath;

            try
            {
                progress?.Report($"Processing package: {source.PackageName}");

                var appInfo = await ReadManifestAsync(source);
                appInfo.OutputPath = outputPath;

                // GDK 清单改写（最小字符串级，落盘到工作目录；MakeAppx 读的是磁盘文件）。
                // 必须在打包前执行，且改了 Identity Name 后要同步 appInfo.Name 供输出校验。
                if (options.RemoveGdkOnlyAttributes ||
                    !string.IsNullOrWhiteSpace(options.CustomPackageName) ||
                    !string.IsNullOrWhiteSpace(options.EntryExecutable) ||
                    options.RemoveAppLicensing)
                {
                    progress?.Report("Sanitizing app manifest...");
                    var effectiveName = new ManifestSanitizerService().Sanitize(
                        source.WorkingDirectory,
                        new ManifestSanitizerService.Options
                        {
                            RemoveGdkOnlyAttributes = options.RemoveGdkOnlyAttributes,
                            CustomPackageName = options.CustomPackageName,
                            EntryExecutable = options.EntryExecutable,
                            RemoveAppLicensing = options.RemoveAppLicensing
                        });
                    if (!string.IsNullOrEmpty(effectiveName))
                        appInfo.Name = effectiveName;
                }

                if (!string.IsNullOrEmpty(options.CustomPublisher))
                    appInfo.Publisher = options.CustomPublisher;
                if (!string.IsNullOrEmpty(options.CustomVersion))
                    appInfo.Version = options.CustomVersion;

                string outputFilePath;
                if (options.Repackage)
                {
                    // 打包前确认输出盘剩余空间（appx 大小与工作目录同量级），装不下直接停止
                    var inputBytes = DiskSpaceGuard.GetDirectorySize(source.WorkingDirectory);
                    progress?.Report($"Checking output drive free space (need about {DiskSpaceGuard.FormatBytes(inputBytes)})...");
                    DiskSpaceGuard.EnsureFreeSpace(outputPath, inputBytes, "repackaging output");

                    progress?.Report("Repackaging...");
                    outputFilePath = await _appPackageService.CreateAppxPackageAsync(appInfo, msg => progress?.Report(msg));
                }
                else
                {
                    outputFilePath = Path.Combine(outputPath, $"{appInfo.FileName}.appx");
                    appInfo.OutputFilePath = outputFilePath;
                }

                if (options.Sign)
                {
                    progress?.Report("Signing package...");
                    var leafCertPath = await _certificateService.GetLeafCertificateAsync(appInfo.Name, appInfo.Publisher, progress);
                    var signingCertPath = _certificateService.MaterializeSigningCertificate(leafCertPath);
                    try
                    {
                        await _appPackageService.SignAppAsync(appInfo, signingCertPath, msg => progress?.Report(msg));
                    }
                    finally
                    {
                        _certificateService.CleanupSigningCertificate(signingCertPath);
                    }
                }

                VerifyOutputPackage(outputFilePath, appInfo, options);

                progress?.Report("Processing completed successfully.");

                return new ProcessingResult
                {
                    Success = true,
                    OutputFilePath = outputFilePath,
                    Message = "Package processed successfully."
                };
            }
            catch (Exception ex)
            {
                return new ProcessingResult
                {
                    Success = false,
                    Message = ex.ToString()
                };
            }
            finally
            {
                // 清理失败不能覆盖已得出的处理结果。
                try { source?.Cleanup(); }
                catch { }
            }
        }

        private static ProcessingResult Failure(string message)
        {
            return new ProcessingResult { Success = false, Message = message };
        }

        private static ProcessingResult FailureAndCleanup(PackageSource source, string message)
        {
            try { source?.Cleanup(); }
            catch { }
            return Failure(message);
        }

        private static bool PathsConflict(string outputPath, string workingDirectory, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(workingDirectory))
                return false;

            string working;
            try { working = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory)); }
            catch { return false; }

            var output = Path.TrimEndingDirectorySeparator(outputPath);
            if (string.Equals(output, working, StringComparison.OrdinalIgnoreCase))
            {
                error = "Output directory conflicts with the package working directory.";
                return true;
            }
            if (output.StartsWith(working + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                error = "Output directory is inside the package working directory.";
                return true;
            }
            if (working.StartsWith(output + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                error = "Package working directory is inside the output directory.";
                return true;
            }
            return false;
        }

        private static bool IsDirectoryWritable(string directory, out string error)
        {
            error = null;
            var probe = Path.Combine(directory, $".wsappbak_write_probe_{Guid.NewGuid():N}");
            try
            {
                File.WriteAllBytes(probe, Array.Empty<byte>());
                return true;
            }
            catch (Exception ex)
            {
                error = $"Output directory is not writable: {ex.Message}";
                return false;
            }
            finally
            {
                try { if (File.Exists(probe)) File.Delete(probe); }
                catch { }
            }
        }

        private async Task<WSAppInfo> ReadManifestAsync(PackageSource source)
        {
            var appInfo = new WSAppInfo
            {
                Path = source.WorkingDirectory,
                FileName = source.PackageName
            };

            if (source.ManifestAppName != null)
            {
                appInfo.Name = source.ManifestAppName;
                appInfo.Publisher = source.ManifestPublisher;
                appInfo.Version = source.ManifestVersion;
                appInfo.ProcessorArchitecture = source.ManifestArchitecture;
                ValidateManifestMetadata(appInfo);
                return appInfo;
            }

            var manifestPath = source.ManifestPath;
            if (!File.Exists(manifestPath))
                throw new InvalidOperationException("AppxManifest.xml not found in package source.");

            using var reader = System.Xml.XmlReader.Create(manifestPath, new System.Xml.XmlReaderSettings { Async = true });
            while (await reader.ReadAsync())
            {
                if (reader.IsStartElement() && reader.Name == "Identity")
                {
                    appInfo.Name = reader["Name"];
                    appInfo.Publisher = reader["Publisher"];
                    appInfo.Version = reader["Version"];
                    appInfo.ProcessorArchitecture = reader["ProcessorArchitecture"];
                    break;
                }
            }

            ValidateManifestMetadata(appInfo);
            return appInfo;
        }

        private static void VerifyOutputPackage(string path, WSAppInfo expected, ProcessingOptions options)
        {
            var file = new FileInfo(path);
            if (!file.Exists)
                throw new FileNotFoundException("Package output file was not created.", path);
            if (file.Length == 0)
                throw new InvalidDataException("Package output file is empty.");

            try
            {
                using var archive = ZipFile.OpenRead(path);
                if (archive.GetEntry("AppxManifest.xml") == null)
                    throw new InvalidDataException("Produced package has no AppxManifest.xml.");
                if (archive.GetEntry("AppxBlockMap.xml") == null)
                    throw new InvalidDataException("Produced package has no AppxBlockMap.xml.");
                if (options.Sign && archive.GetEntry("AppxSignature.p7x") == null)
                    throw new InvalidDataException("Produced package was not signed.");

                var manifestEntry = archive.GetEntry("AppxManifest.xml");
                using var stream = manifestEntry.Open();
                var document = XDocument.Load(stream);
                var ns = (XNamespace)"http://schemas.microsoft.com/appx/manifest/foundation/windows10";
                var identity = document.Root?.Element(ns + "Identity");
                if (identity == null)
                    throw new InvalidDataException("Produced package manifest has no <Identity>.");

                if (identity.Attribute("Name")?.Value != expected.Name)
                    throw new InvalidDataException("Produced package identity Name does not match the source manifest.");
                if (identity.Attribute("Version")?.Value != expected.Version)
                    throw new InvalidDataException("Produced package identity Version does not match the source manifest.");
                if (string.IsNullOrEmpty(options.CustomPublisher) &&
                    identity.Attribute("Publisher")?.Value != expected.Publisher)
                    throw new InvalidDataException("Produced package identity Publisher does not match the source manifest.");
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"Produced package is not a valid APPX: {ex.Message}", ex);
            }
        }

        private static void ValidateManifestMetadata(WSAppInfo appInfo)
        {
            if (string.IsNullOrWhiteSpace(appInfo.Name))
                throw new InvalidDataException("Manifest <Identity Name> is missing or empty.");
            if (string.IsNullOrWhiteSpace(appInfo.Publisher))
                throw new InvalidDataException("Manifest <Identity Publisher> is missing or empty.");
            if (string.IsNullOrWhiteSpace(appInfo.Version) || !System.Version.TryParse(appInfo.Version, out _))
                throw new InvalidDataException("Manifest <Identity Version> is missing or invalid.");

            var arch = appInfo.ProcessorArchitecture ?? string.Empty;
            var knownArchitecture =
                arch.Equals("x86", StringComparison.OrdinalIgnoreCase) ||
                arch.Equals("x64", StringComparison.OrdinalIgnoreCase) ||
                arch.Equals("arm", StringComparison.OrdinalIgnoreCase) ||
                arch.Equals("arm64", StringComparison.OrdinalIgnoreCase) ||
                arch.Equals("neutral", StringComparison.OrdinalIgnoreCase);
            if (!knownArchitecture)
                throw new InvalidDataException($"Manifest <Identity ProcessorArchitecture> is invalid: '{arch}'.");
        }

        public CertificateService CertificateService => _certificateService;
    }
}