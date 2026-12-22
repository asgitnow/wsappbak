using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.ApplicationModel.DynamicDependency;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WSAppBak.Models;
using WSAppBak.Services;

namespace WSAppBak
{
    public static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--cli")
            {
                // CLI mode: run processing pipeline without WinUI.
                // 失败必须以非零退出码结束，便于自动化/CI 判断。
                var success = RunCliAsync(args).GetAwaiter().GetResult();
                if (!success) Environment.ExitCode = 1;
                return;
            }

            // GUI mode
            try
            {
                Bootstrap.Initialize(0x20007);
            }
            catch (Exception ex)
            {
                LogCrash($"Bootstrap init failed: {ex.Message}");
            }

            WinRT.ComWrappersSupport.InitializeComWrappers();

            try
            {
                Application.Start((p) =>
                {
                    var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                    SynchronizationContext.SetSynchronizationContext(context);
                    new App();
                });
            }
            catch (Exception ex)
            {
                LogCrash($"App start failed: {ex}");
            }
        }

        static async Task<bool> RunCliAsync(string[] args)
        {
            try
            {
                Bootstrap.Initialize(0x20007);
                Console.WriteLine("[CLI] Bootstrap OK");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[CLI] Bootstrap warning: {ex.Message}");
            }

            WinRT.ComWrappersSupport.InitializeComWrappers();

            string outputPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                "WSAppBak_CLI_Test");

            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--output" && i + 1 < args.Length)
                    outputPath = args[++i];
            }

            Directory.CreateDirectory(outputPath);
            Console.WriteLine($"[CLI] Output: {outputPath}");

            var allSucceeded = true;
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--installed" && i + 1 < args.Length)
                {
                    var appName = args[++i];
                    Console.WriteLine($"[CLI] Processing installed app: {appName}");
                    allSucceeded &= await RunStepSafeAsync(() => ProcessInstalledAppAsync(appName, outputPath));
                }
                else if (args[i] == "--file" && i + 1 < args.Length)
                {
                    var filePath = args[++i];
                    Console.WriteLine($"[CLI] Processing file: {filePath}");
                    allSucceeded &= await RunStepSafeAsync(() => ProcessFileAsync(filePath, outputPath));
                }
                else if (args[i] == "--folder" && i + 1 < args.Length)
                {
                    var folderPath = args[++i];
                    Console.WriteLine($"[CLI] Processing folder: {folderPath}");
                    allSucceeded &= await RunStepSafeAsync(() => ProcessFolderAsync(folderPath, outputPath));
                }
            }

            Console.WriteLine("[CLI] Done");
            return allSucceeded;
        }

        /// <summary>
        /// 包装单个处理步骤：异常转为 [CLI] FAILED 输出，不中断后续步骤、不崩进程。
        /// </summary>
        static async Task<bool> RunStepSafeAsync(Func<Task> step)
        {
            try
            {
                await step();
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[CLI] FAILED: {ex.Message}");
                return false;
            }
        }

        static async Task ProcessInstalledAppAsync(string appName, string outputPath)
        {
            var retrieval = new AppRetrievalService();
            var apps = await retrieval.GetInstalledAppsAsync();
            var app = apps.FirstOrDefault(a =>
                a.Name.Contains(appName, StringComparison.OrdinalIgnoreCase) &&
                a.InstalledPath != null);

            if (app == null)
            {
                Console.WriteLine($"[CLI] Installed app '{appName}' not found. Available:");
                foreach (var a in apps.Where(x => x.InstalledPath != null).Take(20))
                    Console.WriteLine($"  - {a.Name}  [{a.InstalledPath}]");
                throw new InvalidOperationException($"Installed app '{appName}' not found.");
            }

            Console.WriteLine($"[CLI] Found: {app.Name}");
            Console.WriteLine($"[CLI] Path: {app.InstalledPath}");
            Console.WriteLine($"[CLI] Publisher: {app.Publisher}");
            Console.WriteLine($"[CLI] Version: {app.Version}");

            // Step 1: Create PackageSource（含 GDK 自动判定）
            Console.WriteLine("[CLI] Step 1: Creating PackageSource...");
            PackageSource source;
            if (IsGdkInstalledApp(app))
            {
                Console.WriteLine("[CLI] GDK / Game Pass game detected (MicrosoftGame.config present).");
                source = await PackageSource.FromInstalledGdkAppAsync(app,
                    new Progress<string>(m => Console.WriteLine($"  {m}")));
            }
            else
            {
                source = await PackageSource.FromInstalledAppAsync(app,
                    new Progress<string>(m => Console.WriteLine($"  {m}")));
            }
            Console.WriteLine($"[CLI]   WorkingDirectory: {source.WorkingDirectory}");
            Console.WriteLine($"[CLI]   ManifestPath: {source.ManifestPath}");
            Console.WriteLine($"[CLI]   Manifest exists: {File.Exists(source.ManifestPath)}");

            // Step 2: Process
            Console.WriteLine("[CLI] Step 2: Running processing pipeline...");
            var processing = new PackageProcessingService();
            await processing.InitializeAsync(new Progress<string>(m => Console.WriteLine($"  {m}")));

            var options = new ProcessingOptions
            {
                OutputPath = outputPath,
                Repackage = true,
                Sign = true
            };
            ApplyGdkOptionsIfNeeded(source, options);

            var result = await processing.ProcessAsync(source, options,
                new Progress<string>(m => Console.WriteLine($"  {m}")));

            if (result.Success)
                Console.WriteLine($"[CLI] SUCCESS: {result.OutputFilePath}");
            else
                Console.WriteLine($"[CLI] FAILED: {result.Message}");
        }

        static async Task ProcessFileAsync(string filePath, string outputPath)
        {
            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException("CLI input file not found.", filePath);
            }

            Console.WriteLine($"[CLI] File size: {new FileInfo(filePath).Length} bytes");

            Console.WriteLine("[CLI] Step 1: Creating PackageSource...");
            var source = await PackageSource.FromPackageFileAsync(filePath,
                new Progress<string>(m => Console.WriteLine($"  {m}")));
            Console.WriteLine($"[CLI]   WorkingDirectory: {source.WorkingDirectory}");
            Console.WriteLine($"[CLI]   ManifestPath: {source.ManifestPath}");
            Console.WriteLine($"[CLI]   Manifest exists: {File.Exists(source.ManifestPath)}");

            Console.WriteLine("[CLI] Step 2: Running processing pipeline...");
            var processing = new PackageProcessingService();
            await processing.InitializeAsync(new Progress<string>(m => Console.WriteLine($"  {m}")));

            var options = new ProcessingOptions
            {
                OutputPath = outputPath,
                Repackage = true,
                Sign = true
            };
            ApplyGdkOptionsIfNeeded(source, options);

            var result = await processing.ProcessAsync(source, options,
                new Progress<string>(m => Console.WriteLine($"  {m}")));

            if (result.Success)
                Console.WriteLine($"[CLI] SUCCESS: {result.OutputFilePath}");
            else
                Console.WriteLine($"[CLI] FAILED: {result.Message}");
        }

        static async Task ProcessFolderAsync(string folderPath, string outputPath)
        {
            if (!Directory.Exists(folderPath))
            {
                throw new DirectoryNotFoundException($"CLI input folder not found: {folderPath}");
            }

            Console.WriteLine("[CLI] Step 1: Creating PackageSource...");
            var source = await PackageSource.FromFolderAsync(folderPath,
                new Progress<string>(m => Console.WriteLine($"  {m}")));
            Console.WriteLine($"[CLI]   WorkingDirectory: {source.WorkingDirectory}");
            Console.WriteLine($"[CLI]   ManifestPath: {source.ManifestPath}");
            Console.WriteLine($"[CLI]   Manifest exists: {File.Exists(source.ManifestPath)}");

            Console.WriteLine("[CLI] Step 2: Running processing pipeline...");
            var processing = new PackageProcessingService();
            await processing.InitializeAsync(new Progress<string>(m => Console.WriteLine($"  {m}")));

            var options = new ProcessingOptions
            {
                OutputPath = outputPath,
                Repackage = true,
                Sign = true
            };
            ApplyGdkOptionsIfNeeded(source, options);

            var result = await processing.ProcessAsync(source, options,
                new Progress<string>(m => Console.WriteLine($"  {m}")));

            if (result.Success)
                Console.WriteLine($"[CLI] SUCCESS: {result.OutputFilePath}");
            else
                Console.WriteLine($"[CLI] FAILED: {result.Message}");
        }

        private static bool IsGdkInstalledApp(InstalledApp app)
        {
            try
            {
                return !string.IsNullOrWhiteSpace(app?.InstalledPath) &&
                       File.Exists(Path.Combine(app.InstalledPath, "MicrosoftGame.config"));
            }
            catch { return false; }
        }

        /// <summary>
        /// GDK / MSIXVC 输入自动套用清单改写：删 GDK-only 属性、改 Identity Name 防撞车、
        /// 入口改指游戏本体、去 appLicensing。
        /// </summary>
        private static void ApplyGdkOptionsIfNeeded(PackageSource source, ProcessingOptions options)
        {
            if (source.SourceType != PackageSourceType.GdkInstalled &&
                source.SourceType != PackageSourceType.Msixvc)
                return;

            options.RemoveGdkOnlyAttributes = true;
            options.RemoveAppLicensing = true;
            if (string.IsNullOrWhiteSpace(options.CustomPackageName))
                options.CustomPackageName = ManifestSanitizerService.BackupNameFor(
                    source.WorkingDirectory, source.PackageName);

            var gameConfig = Path.Combine(source.WorkingDirectory, "MicrosoftGame.config");
            if (File.Exists(gameConfig))
            {
                var m = System.Text.RegularExpressions.Regex.Match(
                    File.ReadAllText(gameConfig), @"<Executable\b[^>]*\bName=""([^""]+)""",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success)
                    options.EntryExecutable = m.Groups[1].Value;
            }
        }

        private static void LogCrash(string message)
        {
            try
            {
                string logPath = Path.Combine(Path.GetTempPath(), "WSAppBak_Crash.log");
                File.AppendAllText(logPath, $"[{DateTime.Now}] {message}\n");
            }
            catch { }
        }
    }
}