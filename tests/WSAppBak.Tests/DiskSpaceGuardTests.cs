using System;
using System.IO;
using WSAppBak.Services;

namespace WSAppBak.Tests
{
    public static class DiskSpaceGuardTests
    {
        public static void Run()
        {
            Console.WriteLine();
            Console.WriteLine("[DiskSpaceGuard]");

            Program.Check(DiskSpaceGuard.FormatBytes(2L * 1024 * 1024 * 1024) == "2.0 GB", "GB formatting");
            Program.Check(DiskSpaceGuard.FormatBytes(1024 * 1024) == "1.0 MB", "MB formatting");

            var dir = TestDir.New("diskspace");
            File.WriteAllBytes(Path.Combine(dir, "a.bin"), new byte[1024]);
            Program.Check(DiskSpaceGuard.GetDirectorySize(dir) == 1024, "directory size measured");

            var output = Path.Combine(dir, "out");
            Directory.CreateDirectory(output);

            try
            {
                DiskSpaceGuard.EnsureFreeSpace(output, long.MaxValue / 4, "test output");
                Program.Check(false, "insufficient output space rejected");
            }
            catch (InvalidOperationException ex)
            {
                Program.Check(ex.Message.Contains("Not enough free disk space"), "insufficient output space rejected");
            }

            // 极小需求应直接通过（默认盘空间足够）
            DiskSpaceGuard.EnsureFreeSpace(output, 0, "small test output");
            Program.Check(true, "small requirement passes");

            // 取消换盘应中止
            var prev = DiskSpaceGuard.ConfirmDriveSwitchAsync;
            try
            {
                DiskSpaceGuard.ConfirmDriveSwitchAsync = _ => System.Threading.Tasks.Task.FromResult(false);
                try
                {
                    var t = DiskSpaceGuard.PickWorkingDirAsync("test_cancel", long.MaxValue / 4, "test");
                    t.GetAwaiter().GetResult();
                    // 如果所有盘都装不下会先抛空间不足；否则换盘确认会抛取消
                    Program.Check(false, "huge requirement rejected or cancelled");
                }
                catch (InvalidOperationException)
                {
                    Program.Check(true, "huge requirement rejected by disk check");
                }
                catch (OperationCanceledException)
                {
                    Program.Check(true, "huge requirement rejected by disk check");
                }
            }
            finally
            {
                DiskSpaceGuard.ConfirmDriveSwitchAsync = prev;
            }
        }
    }
}
