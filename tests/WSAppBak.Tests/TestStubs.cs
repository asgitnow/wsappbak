// Minimal stand-in for the WinUI-dependent model so PackageSource can be tested
// without pulling Windows App SDK into the test project.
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

        public override string ToString() => Name;
    }
}
