using System;
using System.IO;
using WSAppBak.Services;

namespace WSAppBak.Tests
{
    public static class ManifestSanitizerTests
    {
        private const string Sample =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n" +
            "<Package xmlns:uap=\"http://schemas.microsoft.com/appx/manifest/uap/windows10\" " +
            "xmlns:rescap=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities\" " +
            "IgnorableNamespaces=\"uap rescap\" " +
            "xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\">\r\n" +
            "  <Identity Name=\"Test.App\" Publisher=\"CN=Test\" Version=\"1.0.0.0\" ProcessorArchitecture=\"x64\" />\r\n" +
            "  <Applications>\r\n" +
            "    <Application Id=\"Game\" Executable=\"GameLaunchHelper.exe\" EntryPoint=\"Windows.FullTrustApplication\">\r\n" +
            "      <uap:VisualElements DisplayName=\"Test\" Square150x150Logo=\"Logo.png\" Square44x44Logo=\"Logo.png\" " +
            "Description=\"Test\" ForegroundText=\"light\" BackgroundColor=\"transparent\">\r\n" +
            "        <uap:SplashScreen Image=\"Splash.png\" />\r\n" +
            "      </uap:VisualElements>\r\n" +
            "    </Application>\r\n" +
            "  </Applications>\r\n" +
            "  <Capabilities>\r\n" +
            "    <Capability Name=\"internetClient\" />\r\n" +
            "    <rescap:Capability Name=\"appLicensing\" />\r\n" +
            "    <rescap:Capability Name=\"runFullTrust\" />\r\n" +
            "  </Capabilities>\r\n" +
            "</Package>";

        public static void Run()
        {
            Console.WriteLine();
            Console.WriteLine("[ManifestSanitizer]");

            RemoveGdkAttributes();
            ReplaceIdentityName();
            ReplaceExecutable();
            RemoveAppLicensing();
            SanitizeOnDisk();
        }

        private static void RemoveGdkAttributes()
        {
            var cleaned = ManifestSanitizerService.RemoveIllegalVisualElementsAttributes(Sample);
            Program.Check(!cleaned.Contains("ForegroundText"),
                "ForegroundText removed from uap:VisualElements");
            Program.Check(cleaned.Contains("DisplayName=\"Test\"") &&
                          cleaned.Contains("Square150x150Logo=\"Logo.png\"") &&
                          cleaned.Contains("BackgroundColor=\"transparent\""),
                "allowed VisualElements attributes preserved");
            Program.Check(cleaned.Contains("<uap:SplashScreen Image=\"Splash.png\" />"),
                "SplashScreen child preserved");
            Program.Check(cleaned.Contains("xmlns:uap=") && cleaned.Contains("xmlns:rescap="),
                "namespace prefixes preserved (no DOM reserialization)");
        }

        private static void ReplaceIdentityName()
        {
            var updated = ManifestSanitizerService.ReplaceIdentityName(Sample, "Test.App.Backup");
            Program.Check(updated.Contains("Name=\"Test.App.Backup\""),
                "Identity Name replaced");
            Program.Check(updated.Contains("Name=\"Test.App\"") == false,
                "old Identity Name gone");
            Program.Check(ManifestSanitizerService.ExtractIdentityName(updated) == "Test.App.Backup",
                "ExtractIdentityName returns new name");
        }

        private static void ReplaceExecutable()
        {
            var updated = ManifestSanitizerService.ReplaceApplicationExecutable(Sample, "Game.exe");
            Program.Check(updated.Contains("Executable=\"Game.exe\""),
                "Application Executable replaced");
            Program.Check(updated.Contains("EntryPoint=\"Windows.FullTrustApplication\""),
                "EntryPoint untouched");
        }

        private static void RemoveAppLicensing()
        {
            var updated = ManifestSanitizerService.RemoveAppLicensingCapability(Sample);
            Program.Check(!updated.Contains("appLicensing"),
                "appLicensing capability removed");
            Program.Check(updated.Contains("Name=\"runFullTrust\""),
                "runFullTrust capability preserved");
            Program.Check(updated.Contains("Name=\"internetClient\""),
                "internetClient capability preserved");
        }

        private static void SanitizeOnDisk()
        {
            var dir = TestDir.New("manifest");
            var manifestPath = Path.Combine(dir, "AppxManifest.xml");
            var configPath = Path.Combine(dir, "MicrosoftGame.config");
            File.WriteAllText(manifestPath, Sample);
            File.WriteAllText(configPath,
                "<Game><Identity Name=\"Test.App\" Publisher=\"CN=Test\" Version=\"1.0.0.0\" /></Game>");

            var effective = new ManifestSanitizerService().Sanitize(dir,
                new ManifestSanitizerService.Options
                {
                    RemoveGdkOnlyAttributes = true,
                    CustomPackageName = "Test.App.Backup",
                    EntryExecutable = "Game.exe",
                    RemoveAppLicensing = true
                });

            var written = File.ReadAllText(manifestPath);
            Program.Check(effective == "Test.App.Backup", "effective name returned");
            Program.Check(!written.Contains("ForegroundText"), "manifest cleaned on disk");
            Program.Check(written.Contains("Name=\"Test.App.Backup\""), "identity name written on disk");
            Program.Check(written.Contains("Executable=\"Game.exe\""), "executable written on disk");
            Program.Check(!written.Contains("appLicensing"), "appLicensing removed on disk");
            var config = File.ReadAllText(configPath);
            Program.Check(config.Contains("Name=\"Test.App.Backup\""),
                "MicrosoftGame.config Identity synced");
        }
    }
}
