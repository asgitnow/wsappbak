using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using WSAppBak.Services;

namespace WSAppBak.Tests
{
    public static class PathSafetyTests
    {
        public static void Run()
        {
            Console.WriteLine();
            Console.WriteLine("[Path safety / Zip Slip]");

            var root = TestDir.New("pathsafety");
            var zipPath = Path.Combine(root, "entries.zip");

            using (var fs = File.Create(zipPath))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, true))
            {
                foreach (var name in new[]
                {
                    "a/b/c.txt", "a\\b\\d.txt", "dir/", "../escape.txt",
                    "a/../../escape2.txt", "/absolute.txt", "C:/drive.txt",
                    "a/./dot.txt", "a//b.txt", "bad" + Path.GetInvalidFileNameChars()[0] + "name.txt"
                })
                {
                    if (name.EndsWith("/"))
                        archive.CreateEntry(name);
                    else
                    {
                        var entry = archive.CreateEntry(name);
                        using var writer = new StreamWriter(entry.Open());
                        writer.Write("payload");
                    }
                }
            }

            var dest = Path.Combine(root, "dest");
            Directory.CreateDirectory(dest);

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                var byName = archive.Entries.ToDictionary(e => e.FullName, e => e);

                PackageSource.ExtractEntry(byName["a/b/c.txt"], dest);
                Program.Check(File.Exists(Path.Combine(dest, "a", "b", "c.txt")), "normal nested path extracted");

                PackageSource.ExtractEntry(byName["a\\b\\d.txt"], dest);
                Program.Check(File.Exists(Path.Combine(dest, "a", "b", "d.txt")), "backslash path normalized");

                PackageSource.ExtractEntry(byName["dir/"], dest);
                Program.Check(Directory.Exists(Path.Combine(dest, "dir")), "directory entry created");

                Program.Throws<InvalidDataException>(() => PackageSource.ExtractEntry(byName["../escape.txt"], dest), "parent traversal rejected");
                Program.Throws<InvalidDataException>(() => PackageSource.ExtractEntry(byName["a/../../escape2.txt"], dest), "nested parent traversal rejected");
                Program.Throws<InvalidDataException>(() => PackageSource.ExtractEntry(byName["/absolute.txt"], dest), "absolute path rejected");
                Program.Throws<InvalidDataException>(() => PackageSource.ExtractEntry(byName["C:/drive.txt"], dest), "drive-qualified path rejected");
                Program.Throws<InvalidDataException>(() => PackageSource.ExtractEntry(byName["a/./dot.txt"], dest), "dot segment rejected");
                Program.Throws<InvalidDataException>(() => PackageSource.ExtractEntry(byName["a//b.txt"], dest), "empty path segment rejected");
                Program.Throws<InvalidDataException>(() => PackageSource.ExtractEntry(byName["bad" + Path.GetInvalidFileNameChars()[0] + "name.txt"], dest), "invalid filename char rejected");
            }

            Program.Check(!File.Exists(Path.Combine(root, "escape.txt")), "no file escaped destination");
            Program.Check(!File.Exists(Path.Combine(root, "escape2.txt")), "no nested file escaped destination");
        }
    }

    internal static class TestDir
    {
        public static string New(string prefix)
        {
            var path = Path.Combine(Path.GetTempPath(), $"WSAppBak_Tests_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return path;
        }
    }
}
