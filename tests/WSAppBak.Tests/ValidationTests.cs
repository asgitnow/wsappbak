using System;
using System.IO;
using System.Threading.Tasks;
using WSAppBak.Services;

namespace WSAppBak.Tests
{
    public static class ValidationTests
    {
        public static void Run()
        {
            Console.WriteLine();
            Console.WriteLine("[ProcessAsync validation]");

            NullSource();
            NullOptions();
            EmptyOutputPath();
            ConflictingOutputPaths();
            UnusableOutputDirectory();
            MissingOutputFile();
            ManifestMetadata();
        }

        private const string Manifest =
            "<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\">" +
            "<Identity Name=\"Test.App\" Publisher=\"CN=Test\" Version=\"1.0.0.0\" ProcessorArchitecture=\"x64\" />" +
            "</Package>";

        private static PackageSource FolderSource()
        {
            var folder = TestDir.New("validation");
            File.WriteAllText(Path.Combine(folder, "AppxManifest.xml"), Manifest);
            return PackageSource.FromFolderAsync(folder).GetAwaiter().GetResult();
        }

        private static void CheckFailure(Task<ProcessingResult> task, string fragment, string name)
        {
            try
            {
                var result = task.GetAwaiter().GetResult();
                Program.Check(!result.Success && result.Message != null &&
                              result.Message.Contains(fragment, StringComparison.OrdinalIgnoreCase),
                    name);
            }
            catch (Exception ex)
            {
                Program.Check(false, $"{name} (threw {ex.GetType().Name})");
            }
        }

        private static void NullSource()
        {
            var service = new PackageProcessingService();
            CheckFailure(service.ProcessAsync(null, new ProcessingOptions { OutputPath = TestDir.New("nullsrc") }),
                "source is null", "null source returns a failure result without throwing");
        }

        private static void NullOptions()
        {
            var service = new PackageProcessingService();
            var source = FolderSource();
            CheckFailure(service.ProcessAsync(source, null), "options are null", "null options rejected");
        }

        private static void EmptyOutputPath()
        {
            var service = new PackageProcessingService();
            var source = FolderSource();
            CheckFailure(service.ProcessAsync(source, new ProcessingOptions { OutputPath = "   " }),
                "output path is empty", "blank output path rejected");
        }

        private static void ConflictingOutputPaths()
        {
            var service = new PackageProcessingService();

            var same = FolderSource();
            CheckFailure(service.ProcessAsync(same, new ProcessingOptions { OutputPath = same.WorkingDirectory }),
                "conflicts", "output equal to working directory rejected");

            var parent = FolderSource();
            CheckFailure(service.ProcessAsync(parent,
                new ProcessingOptions { OutputPath = Path.Combine(parent.WorkingDirectory, "out") }),
                "inside", "output inside working directory rejected");

            var outer = TestDir.New("outer");
            var nested = Path.Combine(outer, "nested");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(nested, "AppxManifest.xml"), Manifest);
            var child = PackageSource.FromFolderAsync(nested).GetAwaiter().GetResult();
            CheckFailure(service.ProcessAsync(child, new ProcessingOptions { OutputPath = outer }),
                "inside the output", "working directory inside output directory rejected");
        }

        private static void UnusableOutputDirectory()
        {
            var root = TestDir.New("badout");
            var file = Path.Combine(root, "not-a-directory");
            File.WriteAllText(file, "x");
            var source = FolderSource();
            CheckFailure(
                new PackageProcessingService().ProcessAsync(source, new ProcessingOptions { OutputPath = file }),
                "not usable", "existing file as output directory rejected");
        }

        private static void ManifestMetadata()
        {
            var service = new PackageProcessingService();
            var cases = new (string Manifest, string Fragment, string Name)[]
            {
                ("<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\"><Identity Publisher=\"CN=Test\" Version=\"1.0.0.0\" ProcessorArchitecture=\"x64\" /></Package>",
                    "Name", "missing Identity Name rejected"),
                ("<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\"><Identity Name=\"Test.App\" Version=\"1.0.0.0\" ProcessorArchitecture=\"x64\" /></Package>",
                    "Publisher", "missing Identity Publisher rejected"),
                ("<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\"><Identity Name=\"Test.App\" Publisher=\"CN=Test\" Version=\"x\" ProcessorArchitecture=\"x64\" /></Package>",
                    "Version", "invalid Identity Version rejected"),
                ("<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\"><Identity Name=\"Test.App\" Publisher=\"CN=Test\" Version=\"1.0.0.0\" ProcessorArchitecture=\"mips\" /></Package>",
                    "ProcessorArchitecture", "invalid architecture rejected"),
            };

            foreach (var (manifest, fragment, name) in cases)
            {
                var folder = TestDir.New("manifest");
                File.WriteAllText(Path.Combine(folder, "AppxManifest.xml"), manifest);
                var source = PackageSource.FromFolderAsync(folder).GetAwaiter().GetResult();
                CheckFailure(service.ProcessAsync(source, new ProcessingOptions
                {
                    OutputPath = TestDir.New("manifestout"),
                    Repackage = false,
                    Sign = false
                }), fragment, name);
            }
        }

        private static void MissingOutputFile()
        {
            var output = TestDir.New("missingout");
            var source = FolderSource();
            CheckFailure(
                new PackageProcessingService().ProcessAsync(source, new ProcessingOptions
                {
                    OutputPath = output,
                    Repackage = false,
                    Sign = false
                }),
                "not created", "missing package output detected");
        }
    }
}
