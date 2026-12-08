using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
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
            try
            {
                progress?.Report($"Processing package: {source.PackageName}");

                var appInfo = await ReadManifestAsync(source);
                Directory.CreateDirectory(options.OutputPath);
                appInfo.OutputPath = options.OutputPath;

                if (!string.IsNullOrEmpty(options.CustomPublisher))
                    appInfo.Publisher = options.CustomPublisher;
                if (!string.IsNullOrEmpty(options.CustomVersion))
                    appInfo.Version = options.CustomVersion;

                if (options.Repackage)
                {
                    progress?.Report("Repackaging...");
                    await _appPackageService.CreateAppxPackageAsync(appInfo, msg => progress?.Report(msg));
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

                var outputFilePath = GetOutputFilePath(appInfo);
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
                source.Cleanup();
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

            return appInfo;
        }

        private string GetOutputFilePath(WSAppInfo appInfo)
        {
            var outputDir = new DirectoryInfo(appInfo.OutputPath);
            if (!outputDir.Exists) return null;
            var appxFile = outputDir.GetFiles("*.appx").FirstOrDefault();
            return appxFile?.FullName;
        }

        public CertificateService CertificateService => _certificateService;
    }
}