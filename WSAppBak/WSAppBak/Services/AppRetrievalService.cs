using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml;
using Windows.ApplicationModel;
using Windows.Foundation.Metadata;
using Windows.Management.Deployment;
using Windows.Storage;
using Windows.Storage.Streams;
using Microsoft.UI.Xaml.Media.Imaging;
using WSAppBak.Models;

namespace WSAppBak.Services
{
    public class AppRetrievalService
    {
        private static readonly ConcurrentDictionary<string, BitmapImage> IconCache =
            new ConcurrentDictionary<string, BitmapImage>();

        private static readonly HashSet<string> SystemAppPrefixes = new HashSet<string>
        {
            "1527c705-839a-4832-9118-54d4Bd6a0c89",
            "c5e2524a-ea46-4f67-841f-6a9465d9d515",
            "EightSecure.Firewall",
            "E2A4F912-2574-4A75-9BB0-0D023378592B",
            "F46D4000-FD22-4DB4-AC8E-4E1DDDE828FE",
            "Microsoft.AAD.BrokerPlugin",
            "Microsoft.AccountsControl",
            "Microsoft.AsyncTextService",
            "Microsoft.BioEnrollment",
            "Microsoft.CredDialogHost",
            "Microsoft.ECApp",
            "Microsoft.LockApp",
            "Microsoft.MicrosoftEdge",
            "Microsoft.MicrosoftEdgeDevToolsClient",
            "Microsoft.Win32WebViewHost",
            "Microsoft.Windows.",
            "windows.immersivecontrolpanel",
            "Windows.ContactSupport",
            "Windows.PrintDialog",
            "Microsoft.Net",
            "Microsoft.VCLibs",
            "Microsoft.UI.Xaml",
            "Microsoft.DirectX",
            "Microsoft.WebpImageExtension",
            "Microsoft.VP9VideoExtensions",
            "Microsoft.ScreenSketch",
            "Microsoft.Services.Store.Engagement",
            "Microsoft.XboxGameCallableUI",
            "Microsoft.XboxIdentityProvider",
            "Microsoft.YourPhone",
            "Microsoft.WindowsAppRuntime",
            "Microsoft.DesktopAppInstaller",
            "Microsoft.Store",
        };

        public async Task<List<InstalledApp>> GetInstalledAppsAsync()
        {
            var packageManager = new PackageManager();
            // Ensure we are running with enough privileges or handle access denied, though for current user it should be fine.
            var packages = packageManager.FindPackagesForUser(string.Empty);

            var candidates = new List<(InstalledApp App, Package Package)>();

            foreach (var package in packages)
            {
                try
                {
                    if (IsSystemOrDependencyApp(package)) continue;
                    if (package.InstalledLocation == null) continue;

                    candidates.Add((InstalledApp.FromPackage(package), package));
                }
                catch (Exception)
                {
                    // Skip packages that we can't access
                }
            }

            // 图标读取是 IO 密集操作；并发加载而不是逐个 await。
            await Task.WhenAll(candidates.Select(async item =>
            {
                try { item.App.IconSource = await GetAppIconAsync(item.Package); }
                catch { /* 单个应用图标失败不影响列表 */ }
            }));

            return candidates.Select(item => item.App).OrderBy(app => app.Name).ToList();
        }

        private bool IsSystemOrDependencyApp(Package package)
        {
            try
            {
                // Filter out system apps, empty or generic names, known system app prefixes, framework packages, and resource packages
                return package.SignatureKind == PackageSignatureKind.System
                    || string.IsNullOrWhiteSpace(package.DisplayName)
                    || package.DisplayName == "App"
                    || package.DisplayName == "Application"
                    || SystemAppPrefixes.Any(prefix =>
                        (package.Id?.FullName ?? string.Empty).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    || package.IsFramework
                    || package.IsResourcePackage;
            }
            catch
            {
                return true; // If we can't check, assume it's safe to skip
            }
        }

        private async Task<BitmapImage> GetAppIconAsync(Package package)
        {
            var key = package.Id?.FullName ?? package.DisplayName ?? "unknown";
            if (IconCache.TryGetValue(key, out var cached))
                return cached;

            try
            {
                var appListEntries = await package.GetAppListEntriesAsync();
                var entry = appListEntries.FirstOrDefault();
                if (entry != null)
                {
                    var logoStreamRef = entry.DisplayInfo.GetLogo(new Windows.Foundation.Size(50, 50));
                    if (logoStreamRef != null)
                        return IconCache.GetOrAdd(key, await ToBitmapAsync(logoStreamRef));
                }

                // Fallback to package logo if AppListEntries is empty.
                // The Size overload requires 10.0.19041; on older supported OS
                // versions there is no usable projection here, so return null.
                if (ApiInformation.IsMethodPresent(
                        "Windows.ApplicationModel.Package",
                        "GetLogoAsRandomAccessStreamReference", 1))
                {
#pragma warning disable CA1416 // runtime-guarded by ApiInformation.IsMethodPresent above
                    var packageLogoStreamRef = package.GetLogoAsRandomAccessStreamReference(
                        new Windows.Foundation.Size(50, 50));
#pragma warning restore CA1416
                    if (packageLogoStreamRef != null)
                        return IconCache.GetOrAdd(key, await ToBitmapAsync(packageLogoStreamRef));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error getting app logo: {ex.Message}");
            }

            return null;
        }

        private static async Task<BitmapImage> ToBitmapAsync(IRandomAccessStreamReference reference)
        {
            using var stream = await reference.OpenReadAsync();
            // 在解码阶段就缩到显示尺寸，避免把原始大图完整解码进内存。
            var bitmap = new BitmapImage { DecodePixelWidth = 50, DecodePixelHeight = 50 };
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
    }
}
