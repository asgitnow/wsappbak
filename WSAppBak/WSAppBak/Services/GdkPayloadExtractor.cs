using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace WSAppBak.Services
{
    /// <summary>
    /// 通过 Windows 包身份（Invoke-CommandInDesktopPackage）提取 GDK/MSIXVC 游戏目录中的门控 exe。
    ///
    /// 原理：借系统授予的包身份，让 OS 对加密 exe 透明解密；helper 只做一次普通文件拷贝，
    /// 没有任何解密算法。实测（BlazBlue / Stardew）证明：
    ///   - 门控只发生在 *.exe，其它文件均为明文（Flat File Install）；
    ///   - 加密范围不能靠 MicrosoftGame.config 的 ExecutableList 推断
    ///     （UnityCrashHandler64.exe / createdump.exe 不在清单却同样门控）；
    ///   - 包身份进程对明文 exe 也透明可读，拷贝字节一致。
    /// 因此策略为「枚举所有 *.exe → 全部经包身份拷贝，其余文件普通拷贝」，
    /// 不试读分类、不依赖清单。熵/PE 校验只作提取后的完整性检查。
    /// </summary>
    public class GdkPayloadExtractor
    {
        // 在包身份内运行：OS 已为加密 exe 提供明文视图，一次会话拷贝全部 exe。
        // 无论成败都写 done，避免外层白等满超时。
        private const string CopyHelperScript = @"
param([string]$SrcRoot, [string]$DstRoot, [string]$ListFile, [string]$Log, [string]$Done)
$ErrorActionPreference = 'Stop'
function Log([string]$m) { try { Add-Content -LiteralPath $Log -Value $m -Encoding UTF8 } catch { } }
try {
    $id = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    Log (""identity="" + $id.Name)
    $lines = [System.IO.File]::ReadAllLines($ListFile)
    foreach ($rel in $lines) {
        if ([string]::IsNullOrWhiteSpace($rel)) { continue }
        $src = Join-Path $SrcRoot $rel
        $dst = Join-Path $DstRoot $rel
        try {
            $dstDir = Split-Path -Parent $dst
            if (-not [System.IO.Directory]::Exists($dstDir)) {
                [System.IO.Directory]::CreateDirectory($dstDir) | Out-Null
            }
            [System.IO.File]::Copy($src, $dst, $true)
            Log (""OK: "" + $rel + "" ("" + (Get-Item -LiteralPath $dst).Length + "" bytes)"")
        } catch {
            Log (""FAIL: "" + $rel + "" -> "" + $_.Exception.GetType().FullName + "": "" + $_.Exception.Message)
            try { if (Test-Path -LiteralPath $dst) { Remove-Item -LiteralPath $dst -Force } } catch { }
        }
    }
} catch {
    Log (""FATAL: "" + $_.Exception.GetType().FullName + "": "" + $_.Exception.Message)
}
try { New-Item -ItemType File -Path $Done -Force | Out-Null } catch { }
exit 0
";

        // 在包外运行：派发 Invoke-CommandInDesktopPackage。
        private const string LauncherScript = @"
param([string]$Pfn, [string]$AppId, [string]$Cmd, [string]$ArgsLine)
$ErrorActionPreference = 'Stop'
try {
    Import-Module Appx -ErrorAction SilentlyContinue
    Invoke-CommandInDesktopPackage -PackageFamilyName $Pfn -AppId $AppId `
        -Command $Cmd -Args $ArgsLine -ErrorAction Stop
    Write-Output ""dispatch returned""
} catch {
    Write-Output (""LAUNCHER-ERROR: "" + $_.Exception.GetType().FullName + "": "" + $_.Exception.Message)
    exit 1
}
exit 0
";

        public sealed class ExtractResult
        {
            public bool Success;
            public string Message;
            public List<string> ExtractedExes = new();
            public List<string> FailedExes = new();
        }

        /// <summary>
        /// 查询已安装包的 PFN 与真实安装位置（PFN 必须由系统查询，不能由 Publisher 推算）。
        /// </summary>
        public static async Task<(string Pfn, string InstallLocation, string AppId)> QueryPackageAsync(
            string packageFullName, string manifestPath, IProgress<string> progress = null)
        {
            var ps = "$p = Get-AppxPackage | Where-Object { $_.PackageFullName -eq '" +
                     packageFullName.Replace("'", "''") + "' } | Select-Object -First 1; " +
                     "if ($p) { Write-Output ('PFN=' + $p.PackageFamilyName); " +
                     "Write-Output ('LOC=' + $p.InstallLocation) }";
            var output = await RunPowerShellAsync(ps);
            var pfn = ParseLine(output, "PFN=");
            var loc = ParseLine(output, "LOC=");
            if (string.IsNullOrEmpty(pfn) || string.IsNullOrEmpty(loc))
                throw new InvalidOperationException(
                    "Could not query package identity from the system. " +
                    "Make sure the app is installed and registered. Details: " + output.Trim());

            var appId = ReadFirstApplicationId(manifestPath);
            if (string.IsNullOrEmpty(appId))
                throw new InvalidOperationException("Could not read Application/@Id from AppxManifest.xml.");

            progress?.Report($"Package identity: {pfn} (AppId={appId})");
            return (pfn, loc, appId);
        }

        /// <summary>
        /// 把安装目录复制到明文工作目录：所有文件普通拷贝，所有 *.exe 经单次包身份会话拷贝。
        /// </summary>
        public async Task<ExtractResult> ExtractAsync(
            string pfn, string appId, string installLocation, string workingDirectory,
            IProgress<string> progress = null, int timeoutSeconds = 180)
        {
            var result = new ExtractResult();
            Directory.CreateDirectory(workingDirectory);

            // 1) 枚举安装目录内所有文件，普通拷贝非 exe；收集 exe 相对路径
            var allFiles = Directory.GetFiles(installLocation, "*", SearchOption.AllDirectories);
            var exeRelPaths = new List<string>();
            foreach (var src in allFiles)
            {
                var rel = Path.GetRelativePath(installLocation, src);
                var dst = Path.Combine(workingDirectory, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                if (src.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    exeRelPaths.Add(rel);
                }
                else
                {
                    try { File.Copy(src, dst, true); }
                    catch (Exception ex)
                    {
                        result.Message = $"Failed to copy '{rel}': {ex.Message}";
                        return result;
                    }
                }
            }
            progress?.Report($"Copied {allFiles.Length - exeRelPaths.Count} plain files; {exeRelPaths.Count} exe(s) via package identity.");

            if (exeRelPaths.Count == 0)
            {
                result.Success = true;
                result.Message = "No executables found; directory copied as-is.";
                return result;
            }

            // 2) 写 exe 列表与 helper 脚本到临时目录
            var temp = Path.Combine(Path.GetTempPath(), "wsappbak_gdk_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            var listFile = Path.Combine(temp, "exes.txt");
            var helper = Path.Combine(temp, "copy_helper.ps1");
            var launcher = Path.Combine(temp, "launch.ps1");
            var logFile = Path.Combine(temp, "copy.log");
            var doneFile = Path.Combine(temp, "copy.done");
            File.WriteAllLines(listFile, exeRelPaths, new UTF8Encoding(false));
            File.WriteAllText(helper, CopyHelperScript, new UTF8Encoding(true));
            File.WriteAllText(launcher, LauncherScript, new UTF8Encoding(true));

            try
            {
                // 3) 派发包身份（复刻 pkg_exe_extractor.py 的已验证调用形态）：
                //    launcher 由外层 PowerShell 运行；-Cmd 是包内要启动的 powershell 绝对路径；
                //    -ArgsLine 是传给包内进程的完整命令行（首个参数组为 -File <helper> ...）。
                //    每个路径用双引号包裹并去掉尾部反斜杠（CRT 会把 \\" 当转义引号）。
                var ps = PowerShellPath;
                var argsLine = string.Join(" ",
                    Q("-NoProfile"), Q("-NonInteractive"), Q("-ExecutionPolicy"), Q("Bypass"),
                    Q("-File"), Q(helper), Q(installLocation), Q(workingDirectory),
                    Q(listFile), Q(logFile), Q(doneFile));
                progress?.Report("Launching package-identity copy helper...");
                var launcherArgs = new[]
                {
                    "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                    "-File", launcher,
                    "-Pfn", pfn,
                    "-AppId", appId,
                    "-Cmd", ps,
                    "-ArgsLine", argsLine
                };
                var dispatch = await RunPowerShellFileAsync(launcher, launcherArgs);
                if (dispatch.Contains("LAUNCHER-ERROR"))
                    throw new InvalidOperationException(dispatch.Trim());

                // 4) 不能靠退出码判成败（包内进程与外层不同步），轮询 done 标记
                var sw = Stopwatch.StartNew();
                while (!File.Exists(doneFile) && sw.Elapsed.TotalSeconds < timeoutSeconds)
                    await Task.Delay(150);
                if (!File.Exists(doneFile))
                    throw new TimeoutException($"Package-identity helper did not finish within {timeoutSeconds}s.");

                // 5) 校验每个 exe：存在 + MZ 头 + 头部熵 < 7.5（密文接近 8.0）
                foreach (var rel in exeRelPaths)
                {
                    var dst = Path.Combine(workingDirectory, rel);
                    if (File.Exists(dst) && LooksLikePlainPe(dst))
                        result.ExtractedExes.Add(rel);
                    else
                        result.FailedExes.Add(rel);
                }

                if (result.FailedExes.Count > 0)
                {
                    result.Message = $"{result.FailedExes.Count} exe(s) failed or encrypted: " +
                                     string.Join(", ", result.FailedExes);
                    return result;
                }

                result.Success = true;
                result.Message = $"Extracted {result.ExtractedExes.Count} exe(s) via package identity.";
                return result;
            }
            finally
            {
                try { Directory.Delete(temp, true); } catch { }
            }
        }

        private static bool LooksLikePlainPe(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                var head = new byte[4096];
                int n = fs.Read(head, 0, head.Length);
                if (n < 2 || head[0] != (byte)'M' || head[1] != (byte)'Z') return false;
                return ShannonEntropy(head, n) < 7.5;
            }
            catch { return false; }
        }

        private static double ShannonEntropy(byte[] data, int count)
        {
            var freq = new int[256];
            for (int i = 0; i < count; i++) freq[data[i]]++;
            double entropy = 0;
            foreach (var f in freq)
            {
                if (f == 0) continue;
                double p = (double)f / count;
                entropy -= p * Math.Log2(p);
            }
            return entropy;
        }

        public static string ReadFirstApplicationId(string manifestPath)
        {
            var text = File.ReadAllText(manifestPath);
            var m = System.Text.RegularExpressions.Regex.Match(
                text, @"<Application\b[^>]*\bId=""([^""]+)""",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        private static string ParseLine(string output, string prefix)
        {
            foreach (var line in output.Split('\n'))
            {
                var t = line.Trim();
                if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return t.Substring(prefix.Length).Trim();
            }
            return null;
        }

        private static string PowerShellPath =>
            Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows",
                "System32", "WindowsPowerShell", "v1.0", "powershell.exe");

        private static string Q(string value) => "\"" + (value ?? string.Empty).TrimEnd('\\') + "\"";

        private static Task<string> RunPowerShellAsync(string command)
        {
            return RunProcessAsync(PowerShellPath, new[]
            {
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command
            });
        }

        private static Task<string> RunPowerShellFileAsync(string file, params string[] args)
        {
            var all = new List<string> { "-File", file };
            all.AddRange(args);
            return RunProcessAsync(PowerShellPath, all);
        }

        private static async Task<string> RunProcessAsync(string fileName, string arguments)
        {
            return await RunProcessAsync(fileName,
                new[] { arguments });
        }

        private static async Task<string> RunProcessAsync(string fileName, IEnumerable<string> arguments)
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            foreach (var a in arguments)
                p.StartInfo.ArgumentList.Add(a);
            p.Start();
            var so = p.StandardOutput.ReadToEndAsync();
            var se = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            return (await so) + Environment.NewLine + (await se);
        }
    }
}
