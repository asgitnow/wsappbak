using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using WSAppBak.Models;

namespace WSAppBak.Services
{
    /// <summary>
    /// 应用包服务 - 负责打包和签名
    /// 注意：证书管理已移至 CertificateService
    /// </summary>
    public class AppPackageService
    {
        private readonly string _appCurrentDir;

        public AppPackageService()
        {
            _appCurrentDir = AppContext.BaseDirectory;
        }

        /// <summary>
        /// 创建 Appx 包
        /// </summary>
        public async Task CreateAppxPackageAsync(WSAppInfo appInfo, Action<string> statusCallback)
        {
            statusCallback?.Invoke("Creating Appx File...");
            var makeAppxPath = Path.Combine(_appCurrentDir, "WSTools", "MakeAppx.exe");
            var outputAppxPath = Path.Combine(appInfo.OutputPath, $"{appInfo.FileName}.appx");

            if (!File.Exists(makeAppxPath))
            {
                throw new FileNotFoundException("Can't create '.appx' file. 'MakeAppx.exe' file not found!");
            }

            if (File.Exists(outputAppxPath))
            {
                File.Delete(outputAppxPath);
            }

            var args = $"pack -d \"{appInfo.Path}\" -p \"{outputAppxPath}\" -l";
            var result = await RunProcessAsync(makeAppxPath, args);

            if (!result.ToLower().Contains("succeeded"))
            {
                throw new Exception($"Failed to create '{appInfo.FileName}.appx'. Output: {result}");
            }

            statusCallback?.Invoke($"'{appInfo.FileName}.appx' Created.");
        }

        /// <summary>
        /// 签名应用包（使用外部提供的证书路径）
        /// </summary>
        public async Task SignAppAsync(WSAppInfo appInfo, string certificatePath, Action<string> statusCallback)
        {
            statusCallback?.Invoke("Signing Application...");
            var signToolPath = Path.Combine(_appCurrentDir, "WSTools", "SignTool.exe");
            if (!File.Exists(signToolPath))
            {
                throw new FileNotFoundException("Can't Sign the Package. 'SignTool.exe' file not found!");
            }

            var appxPath = Path.Combine(appInfo.OutputPath, $"{appInfo.FileName}.appx");

            // 直接用指定的 PFX 文件签名；不加 -a 避免自动选根CA
            var args = $"sign -fd SHA256 -f \"{certificatePath}\" \"{appxPath}\"";
            var result = await RunProcessAsync(signToolPath, args);

            if (!result.ToLower().Contains("successfully signed"))
            {
                throw new Exception($"Failed to sign the Package! Output: {result}");
            }

            statusCallback?.Invoke("Package signed successfully.");
        }

        /// <summary>
        /// 运行外部进程
        /// </summary>
        private async Task<string> RunProcessAsync(string fileName, string args)
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = args,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };

            process.Start();
            
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            await process.WaitForExitAsync();

            var output = await outputTask;
            var error = await errorTask;
            
            if (!string.IsNullOrWhiteSpace(error))
            {
                output += Environment.NewLine + error;
            }

            return output;
        }
    }
}
