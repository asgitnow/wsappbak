using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace WSAppBak.Services
{
    /// <summary>
    /// 离线 .msixvc 容器的 CIK 在线提取与解包。
    ///
    /// 软件内优雅解法（针对"设备票据数小时过期"）：
    ///   1. CIK 本身是 32 字节裸对称密钥、永久有效，按 keyId 缓存在
    ///      %LOCALAPPDATA%\WSAppBak\CikCache\Cik\&lt;keyId&gt;.cik —— 命中即零网络、零票据。
    ///   2. 仅缓存未命中时才在线拉：每次现取新鲜设备令牌（devicekey --fromdevice 现派生，
    ///      不复用过期 device.json），从账号 entitlement 现签 CIK。
    ///   3. 先读容器的 Encryption Key GUID（XvdTool info），与取到的 CIK keyId 精确比对；
    ///      对不上或许可服务不给该 ContentId → 明确提示"非当前版本，请用 Xbox 应用更新后重试"，
    ///      而不是让用户面对解出的乱码。
    ///
    /// 依赖随包分发的 GDKTools：StoreKeys.Cli.exe（在线取 CIK）+ XvdTool.Streaming.exe（解 XVD）。
    /// </summary>
    public class MsixvcCikService
    {
        private readonly string _toolsDir;
        private readonly string _cacheDir;

        public MsixvcCikService()
        {
            _toolsDir = Path.Combine(AppContext.BaseDirectory, "GDKTools");
            _cacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WSAppBak", "CikCache");
        }

        public sealed class Result
        {
            public bool Success;
            public string Message;
            public string WorkingDirectory;
            public bool NeedsLatestVersion;
            public List<string> ExtractedExes = new();
        }

        /// <summary>
        /// 校验是否为 XVD 容器并读取 VDUID（0x220）。
        /// </summary>
        public static bool TryReadXvdHeader(string path, out string vduid)
        {
            vduid = null;
            try
            {
                using var fs = File.OpenRead(path);
                var header = new byte[0x230];
                if (fs.Read(header, 0, header.Length) < 0x230) return false;
                if (Encoding.ASCII.GetString(header, 0x200, 8) != "msft-xvd") return false;
                var guid = new Guid(header.AsSpan(0x220, 16).ToArray());
                vduid = guid.ToString("D");
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 识别 MSIXVC2：ZIP 容器（PK\x03\x04）且含 XboxPackage.cbor；
        /// 原始 MSIXVC 则是 msft-xvd @0x200。两者共用 .msixvc 扩展名。
        /// </summary>
        public static bool TryDetectMsixvc2(string path)
        {
            try
            {
                using var archive = System.IO.Compression.ZipFile.OpenRead(path);
                return archive.GetEntry("XboxPackage.cbor") != null;
            }
            catch { return false; }
        }

        /// <summary>
        /// 主入口：从一个 .msixvc 得到明文工作目录（含 AppxManifest.xml）。
        /// </summary>
        public async Task<Result> ExtractAsync(string msixvcPath, IProgress<string> progress = null)
        {
            var res = new Result();
            if (!File.Exists(msixvcPath))
            {
                res.Message = "File not found: " + msixvcPath;
                return res;
            }
            if (TryDetectMsixvc2(msixvcPath))
                return await ExtractMsixvc2Async(msixvcPath, progress);
            if (!TryReadXvdHeader(msixvcPath, out var vduid))
            {
                res.Message = "Not an MSIXVC/XVD container ('msft-xvd' signature missing at offset 0x200).";
                return res;
            }
            progress?.Report($"MSIXVC container detected, VDUID={vduid}");

            var storeKeys = Path.Combine(_toolsDir, "StoreKeys.Cli.exe");
            var xvdTool = Path.Combine(_toolsDir, "XvdTool.Streaming.exe");
            if (!File.Exists(storeKeys) || !File.Exists(xvdTool))
            {
                res.Message = "GDKTools missing (StoreKeys.Cli.exe / XvdTool.Streaming.exe). " +
                              "Reinstall WSAppBak so GDKTools is present next to the executable.";
                return res;
            }

            Directory.CreateDirectory(_cacheDir);
            var cikDir = Path.Combine(_cacheDir, "Cik");
            Directory.CreateDirectory(cikDir);

            // 1) 读容器真正需要的 Encryption Key GUID（GetKeyId）
            var keyIds = await ReadContainerKeyIdsAsync(xvdTool, msixvcPath);
            if (keyIds.Count == 0)
            {
                res.Message = "Could not read encryption key IDs from the container.";
                return res;
            }
            progress?.Report($"Container requires keyId(s): {string.Join(", ", keyIds)}");

            // 2) 若缓存已含所需 keyId 的 CIK，直接离线解包，完全不碰网络/票据
            var needed = keyIds.Where(k => !File.Exists(Path.Combine(cikDir, k + ".cik"))).ToList();
            if (needed.Count == 0)
            {
                progress?.Report("CIK found in local cache; extracting offline (no network required).");
            }
            else
            {
                // 3) 缓存未命中：先确保 device.json 存在（设备密钥稳定，派生一次长期复用），
                //    再在线取 CIK —— 每次 cik 调用都会现铸新鲜设备/用户令牌，不复用过期票据。
                progress?.Report("Fetching fresh content key from your Microsoft account...");
                var deviceJson = Path.Combine(_cacheDir, "device.json");
                if (!File.Exists(deviceJson))
                {
                    // 优先用本机身份（需要管理员 reg save 读取许可库）；失败回退免提权的新注册身份
                    await RunToolAsync(storeKeys, "devicekey --fromdevice", _cacheDir);
                    if (!File.Exists(deviceJson))
                        await RunToolAsync(storeKeys, "devicekey --newdevice", _cacheDir);
                    if (!File.Exists(deviceJson))
                    {
                        res.Message = "Could not create a device credential (device.json). " +
                                      "Run WSAppBak once as Administrator, or verify your network connection.";
                        return res;
                    }
                }

                // 网络瞬时错误（connection timeout 等）重试 2 次；
                // 服务端明确答复（无 keys / 不在目录 / 401）立即停，不空转。
                string cikOut = "";
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    cikOut = await RunToolAsync(storeKeys, "cik \"" + msixvcPath + "\"", _cacheDir);
                    if (cikOut.Contains(".cik")) break;
                    var low = cikOut.ToLowerInvariant();
                    var definitive =
                        low.Contains("no keys") || low.Contains("contentidnotincatalog") ||
                        low.Contains("not entitled") || low.Contains("invaliddeviceauthorizationtoken") ||
                        cikOut.Contains("401");
                    if (definitive || attempt == 3) break;
                    await Task.Delay(1500 * attempt);
                }
                if (!cikOut.Contains(".cik"))
                {
                    if (cikOut.Contains("ContentIdNotInCatalog") ||
                        cikOut.Contains("no keys", StringComparison.OrdinalIgnoreCase) ||
                        cikOut.Contains("not entitled", StringComparison.OrdinalIgnoreCase))
                    {
                        res.NeedsLatestVersion = true;
                        res.Message = "No content key is issued for this package. It is likely NOT the current Store " +
                                      "version (old VDUID) or your account lacks entitlement. " +
                                      "Update/install the latest version via the Xbox app, then retry. " +
                                      $"Details: {cikOut.Trim()}";
                    }
                    else if (cikOut.Contains("InvalidDeviceAuthorizationToken") ||
                             cikOut.Contains("401"))
                    {
                        res.Message = "Device authorization token expired. Sign in to the Microsoft Store / Xbox app " +
                                      "to refresh the device token, then retry. Details: " + cikOut.Trim();
                    }
                    else
                    {
                        res.Message = "Failed to fetch content key: " + cikOut.Trim();
                    }
                    return res;
                }

                // StoreKeys 把 <keyId>.cik 写到 cwd\Cik\，已在 _cacheDir\Cik\
                progress?.Report("Content key acquired and cached for future offline use.");
            }

            // 4) 校验取到的 CIK keyId 是否覆盖容器需求（不匹配 = 非当前版本）
            var stillMissing = keyIds.Where(k => !File.Exists(Path.Combine(cikDir, k + ".cik"))).ToList();
            if (stillMissing.Count > 0)
            {
                res.NeedsLatestVersion = true;
                res.Message = "The acquired content key does not match this package's encryption key ID " +
                              $"({string.Join(", ", stillMissing)}). This package is not the current Store version; " +
                              "update it via the Xbox app and retry.";
                return res;
            }

            // 5) 执行前确认磁盘空间并选盘（容器大小作估算，装不下直接停止）
            var neededBytes = new FileInfo(msixvcPath).Length;
            var workingDir = await DiskSpaceGuard.PickWorkingDirAsync(
                "MSIXVC_" + Guid.NewGuid().ToString("N").Substring(0, 12),
                neededBytes, "extracting the MSIXVC container", progress);
            progress?.Report("Decrypting and extracting container...");
            var extractOut = await RunToolAsync(
                xvdTool, "extract \"" + msixvcPath + "\" -o \"" + workingDir + "\"", _cacheDir);
            if (!extractOut.Contains("Successfully extracted", StringComparison.OrdinalIgnoreCase))
            {
                try { Directory.Delete(workingDir, true); } catch { }
                res.Message = "Extraction failed: " + extractOut.Trim();
                return res;
            }

            var manifest = Path.Combine(workingDir, "AppxManifest.xml");
            if (!File.Exists(manifest))
            {
                try { Directory.Delete(workingDir, true); } catch { }
                res.Message = "Extracted container has no AppxManifest.xml.";
                return res;
            }

            // 6) 收集解出的 exe 列表
            var exes = Directory.GetFiles(workingDir, "*.exe", SearchOption.AllDirectories);
            foreach (var exe in exes)
                res.ExtractedExes.Add(Path.GetRelativePath(workingDir, exe));

            res.Success = true;
            res.WorkingDirectory = workingDir;
            res.Message = $"Extracted {exes.Length} exe(s) from MSIXVC container.";
            return res;
        }

        /// <summary>
        /// MSIXVC2 链路：ZIP 容器（XboxPackage.cbor），XvdTool 用 msixvc2 info/extract，
        /// CIK 由 StoreKeys 按 ContentId 在线签发并显式传给 --cik。
        /// </summary>
        private async Task<Result> ExtractMsixvc2Async(string msixvcPath, IProgress<string> progress)
        {
            var res = new Result();
            var storeKeys = Path.Combine(_toolsDir, "StoreKeys.Cli.exe");
            var xvdTool = Path.Combine(_toolsDir, "XvdTool.Streaming.exe");
            if (!File.Exists(storeKeys) || !File.Exists(xvdTool))
            {
                res.Message = "GDKTools missing (StoreKeys.Cli.exe / XvdTool.Streaming.exe). " +
                              "Reinstall WSAppBak so GDKTools is present next to the executable.";
                return res;
            }

            Directory.CreateDirectory(_cacheDir);
            var cikDir = Path.Combine(_cacheDir, "Cik");
            Directory.CreateDirectory(cikDir);
            var cik2Dir = Path.Combine(_cacheDir, "Cik2");
            Directory.CreateDirectory(cik2Dir);

            // 1) msixvc2 info 读 ContentId（StoreKeys 以 ContentId 取 CIK）
            var info = await RunToolAsync(xvdTool, "msixvc2 info \"" + msixvcPath + "\"", _cacheDir);
            var contentIdMatch = Regex.Match(info, @"ContentId:\s*([0-9a-fA-F-]{36})");
            if (!contentIdMatch.Success)
            {
                res.Message = "Could not read ContentId from MSIXVC2 info: " + info.Trim();
                return res;
            }
            var contentId = contentIdMatch.Groups[1].Value.ToLowerInvariant();
            progress?.Report($"MSIXVC2 container detected, ContentId={contentId}");

            // 2) 按 ContentId 缓存 CIK，命中则离线解包
            var cachedCik = Path.Combine(cik2Dir, contentId + ".cik");
            if (File.Exists(cachedCik))
            {
                progress?.Report("CIK found in local cache; extracting offline (no network required).");
            }
            else
            {
                progress?.Report("Fetching fresh content key from your Microsoft account...");
                var deviceJson = Path.Combine(_cacheDir, "device.json");
                if (!File.Exists(deviceJson))
                {
                    await RunToolAsync(storeKeys, "devicekey --fromdevice", _cacheDir);
                    if (!File.Exists(deviceJson))
                        await RunToolAsync(storeKeys, "devicekey --newdevice", _cacheDir);
                    if (!File.Exists(deviceJson))
                    {
                        res.Message = "Could not create a device credential (device.json). " +
                                      "Run WSAppBak once as Administrator, or verify your network connection.";
                        return res;
                    }
                }

                var before = Directory.GetFiles(cikDir, "*.cik").ToHashSet(StringComparer.OrdinalIgnoreCase);
                string cikOut = "";
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    cikOut = await RunToolAsync(storeKeys, "cik \"" + contentId + "\"", _cacheDir);
                    var fresh = Directory.GetFiles(cikDir, "*.cik")
                        .Where(f => !before.Contains(f)).ToList();
                    if (fresh.Count > 0 || cikOut.Contains(".cik")) break;
                    var low = cikOut.ToLowerInvariant();
                    var definitive =
                        low.Contains("no keys") || low.Contains("contentidnotincatalog") ||
                        low.Contains("not entitled") || low.Contains("invaliddeviceauthorizationtoken") ||
                        cikOut.Contains("401");
                    if (definitive || attempt == 3) break;
                    await Task.Delay(1500 * attempt);
                }

                var issued = Directory.GetFiles(cikDir, "*.cik")
                    .Where(f => !before.Contains(f))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (issued == null)
                {
                    res.NeedsLatestVersion =
                        cikOut.Contains("ContentIdNotInCatalog", StringComparison.OrdinalIgnoreCase) ||
                        cikOut.Contains("no keys", StringComparison.OrdinalIgnoreCase);
                    res.Message = res.NeedsLatestVersion
                        ? "No content key is issued for this MSIXVC2 package. It may not be the current Store " +
                          "version or your account lacks entitlement. Update via the Xbox app and retry. " +
                          $"Details: {cikOut.Trim()}"
                        : "Failed to fetch content key: " + cikOut.Trim();
                    return res;
                }
                File.Copy(issued, cachedCik, true);
                progress?.Report("Content key acquired and cached for future offline use.");
            }

            // 3) 选盘并解包（msixvc2 extract 需显式 --cik）
            var neededBytes = new FileInfo(msixvcPath).Length;
            var workingDir = await DiskSpaceGuard.PickWorkingDirAsync(
                "MSIXVC2_" + Guid.NewGuid().ToString("N").Substring(0, 12),
                neededBytes, "extracting the MSIXVC2 container", progress);
            progress?.Report("Decrypting and extracting MSIXVC2 container...");
            var extractOut = await RunToolAsync(
                xvdTool,
                "msixvc2 extract \"" + msixvcPath + "\" -o \"" + workingDir + "\" --cik \"" + cachedCik + "\"",
                _cacheDir);
            var manifest = Path.Combine(workingDir, "AppxManifest.xml");
            if (!File.Exists(manifest) || extractOut.Contains("Unhandled exception", StringComparison.OrdinalIgnoreCase))
            {
                try { Directory.Delete(workingDir, true); } catch { }
                res.Message = "Extraction failed: " + extractOut.Trim();
                return res;
            }

            var exes = Directory.GetFiles(workingDir, "*.exe", SearchOption.AllDirectories);
            foreach (var exe in exes)
                res.ExtractedExes.Add(Path.GetRelativePath(workingDir, exe));

            res.Success = true;
            res.WorkingDirectory = workingDir;
            res.Message = $"Extracted {exes.Length} exe(s) from MSIXVC2 container.";
            return res;
        }

        private async Task<List<string>> ReadContainerKeyIdsAsync(string xvdTool, string path)
        {
            var info = await RunToolAsync(xvdTool, "info \"" + path + "\"", _cacheDir);
            var ids = new List<string>();
            foreach (Match m in Regex.Matches(info, @"Encryption Key \d+ GUID:\s*([0-9a-fA-F-]{36})"))
                ids.Add(m.Groups[1].Value.ToLowerInvariant());
            return ids.Distinct().ToList();
        }

        // 去掉系统代理变量：StoreKeys 直连微软许可服务，代理常导致 502
        private static async Task<string> RunToolAsync(string exe, string args, string workingDir)
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    WorkingDirectory = workingDir,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    StandardErrorEncoding = System.Text.Encoding.UTF8,
                    CreateNoWindow = true
                }
            };
            foreach (var key in new[] { "http_proxy", "https_proxy", "HTTP_PROXY", "HTTPS_PROXY", "all_proxy", "ALL_PROXY" })
                p.StartInfo.Environment.Remove(key);

            p.Start();
            var so = p.StandardOutput.ReadToEndAsync();
            var se = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            return (await so) + Environment.NewLine + (await se);
        }
    }
}
