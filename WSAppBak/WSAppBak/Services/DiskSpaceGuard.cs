using System;
using System.IO;
using System.Threading.Tasks;

namespace WSAppBak.Services
{
    /// <summary>
    /// 执行前的磁盘空间守卫：默认优先用系统盘（%LOCALAPPDATA% 所在盘），空间不足时
    /// 自动挑选剩余空间最大的固定盘，并通过 ConfirmDriveSwitchAsync 弹窗让用户确认
    /// 换盘（确定 / 取消）；所有盘都不够时直接失败。
    /// </summary>
    public static class DiskSpaceGuard
    {
        private const long MarginBytes = 512L * 1024 * 1024;

        /// <summary>
        /// 换盘确认对话框（GUI 设置；CLI/测试为 null 时自动换盘不弹窗）。
        /// 参数：请求信息，返回 true=确定换盘，false=取消（中止操作）。
        /// </summary>
        public static Func<DriveSwitchRequest, Task<bool>> ConfirmDriveSwitchAsync { get; set; }

        public sealed class DriveSwitchRequest
        {
            public string FromRoot { get; set; }
            public string TargetRoot { get; set; }
            public long RequiredBytes { get; set; }
            public long TargetFreeBytes { get; set; }
            public string Context { get; set; }
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):0.0} GB";
            if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):0.0} MB";
            return $"{bytes} B";
        }

        public static long GetDirectorySize(string directory)
        {
            long total = 0;
            try
            {
                foreach (var f in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
            }
            catch { }
            return total;
        }

        private static string DefaultRoot()
        {
            var dir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var root = Path.GetPathRoot(dir);
            return string.IsNullOrEmpty(root) ? "C:\\" : root;
        }

        private static long FreeOnRoot(string root)
        {
            try
            {
                var d = new DriveInfo(root);
                return d.IsReady ? d.AvailableFreeSpace : 0;
            }
            catch { return 0; }
        }

        private static string BestFixedRoot(long requiredBytes, out long bestFree)
        {
            string bestRoot = null;
            bestFree = -1;
            try
            {
                foreach (var d in DriveInfo.GetDrives())
                {
                    if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
                    if (d.AvailableFreeSpace > bestFree)
                    {
                        bestFree = d.AvailableFreeSpace;
                        bestRoot = d.RootDirectory.FullName;
                    }
                }
            }
            catch { }
            return bestRoot;
        }

        /// <summary>
        /// 为解包工作目录选盘并创建目录：
        ///   1) 默认盘空间足够 → 直接用；
        ///   2) 不够 → 找剩余空间最大的固定盘；仍不够 → 抛错（空间不足停止）；
        ///   3) 需要换盘 → 调 ConfirmDriveSwitchAsync 让用户确定/取消，取消则抛 OperationCanceledException。
        /// </summary>
        public static async Task<string> PickWorkingDirAsync(
            string leafName, long requiredBytes, string context, IProgress<string> progress = null)
        {
            var needed = requiredBytes + MarginBytes;
            var defaultRoot = DefaultRoot();
            var defaultFree = FreeOnRoot(defaultRoot);
            string chosenRoot;
            long chosenFree;

            if (defaultFree >= needed)
            {
                chosenRoot = defaultRoot;
                chosenFree = defaultFree;
            }
            else
            {
                var bestRoot = BestFixedRoot(needed, out var bestFree);
                if (string.IsNullOrEmpty(bestRoot) || bestFree < needed)
                {
                    throw new InvalidOperationException(
                        $"Not enough free disk space for {context}: need about {FormatBytes(needed)} " +
                        $"(including a {FormatBytes(MarginBytes)} margin), but the largest fixed drive " +
                        $"({bestRoot ?? "none"}) has only {(bestFree >= 0 ? FormatBytes(bestFree) : "0 B")} free. " +
                        "Free up space and try again.");
                }

                if (!string.Equals(Path.GetPathRoot(bestRoot), defaultRoot, StringComparison.OrdinalIgnoreCase))
                {
                    progress?.Report(
                        $"{defaultRoot.TrimEnd('\\')} has only {FormatBytes(defaultFree)} free; " +
                        $"switching working drive to {bestRoot.TrimEnd('\\')} ({FormatBytes(bestFree)} free)...");
                    var confirm = ConfirmDriveSwitchAsync;
                    if (confirm != null)
                    {
                        var ok = await confirm(new DriveSwitchRequest
                        {
                            FromRoot = defaultRoot,
                            TargetRoot = bestRoot,
                            RequiredBytes = needed,
                            TargetFreeBytes = bestFree,
                            Context = context
                        });
                        if (!ok)
                            throw new OperationCanceledException(
                                "Working drive switch cancelled. Free up space on " + defaultRoot.TrimEnd('\\') + " and try again.");
                    }
                }
                chosenRoot = bestRoot;
                chosenFree = bestFree;
            }

            string dir;
            if (string.Equals(chosenRoot, defaultRoot, StringComparison.OrdinalIgnoreCase))
            {
                // 默认盘够用：沿用原来的 %LOCALAPPDATA%\WSAppBak\Working，不污染盘根目录
                dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WSAppBak", "Working", leafName);
            }
            else
            {
                // 换到其它盘：落在 <Drive>:\WSAppBak\Working
                dir = Path.Combine(chosenRoot, "WSAppBak", "Working", leafName);
            }
            Directory.CreateDirectory(dir);
            progress?.Report($"Working directory: {dir} ({FormatBytes(chosenFree)} free on {chosenRoot.TrimEnd('\\')})");
            return dir;
        }

        /// <summary>
        /// 在已有路径所在卷上确认剩余空间（用于输出盘 / 缓存盘检查）；不足直接抛错停止。
        /// </summary>
        public static void EnsureFreeSpace(string path, long requiredBytes, string context)
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return;
            var available = FreeOnRoot(root);
            var needed = requiredBytes + MarginBytes;
            if (available < needed)
            {
                throw new InvalidOperationException(
                    $"Not enough free disk space on {root.TrimEnd('\\')} for {context}: need about {FormatBytes(needed)} " +
                    $"(including a {FormatBytes(MarginBytes)} margin), but only {FormatBytes(available)} free. " +
                    "Free up space or choose a different output drive.");
            }
        }
    }
}
