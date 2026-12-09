using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel;

namespace WSAppBak.Models
{
    public class InstalledApp
    {
        public string Name { get; set; }
        public string InstalledPath { get; set; }
        public string PackageFullName { get; set; }
        public string Publisher { get; set; }
        public string Version { get; set; }
        public string ProcessorArchitecture { get; set; }
        public string AppName { get; set; }
        public BitmapImage IconSource { get; set; }

        public override string ToString()
        {
            return Name;
        }

        internal static InstalledApp FromPackage(Package package)
        {
            var name = package.DisplayName;
            var installedLocation = package.InstalledLocation;
            var id = package.Id;
            var version = id?.Version;

            return new InstalledApp
            {
                Name = name,
                InstalledPath = installedLocation?.Path,
                PackageFullName = id?.FullName,
                Publisher = id?.Publisher,
                Version = version == null
                    ? null
                    : $"{version.Value.Major}.{version.Value.Minor}.{version.Value.Build}.{version.Value.Revision}",
                ProcessorArchitecture = id?.Architecture.ToString(),
                AppName = id?.Name
            };
        }
    }
}
