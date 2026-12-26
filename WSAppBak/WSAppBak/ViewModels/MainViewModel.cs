using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WSAppBak.Models;
using WSAppBak.Services;

namespace WSAppBak.ViewModels
{
    public class MainViewModel : INotifyPropertyChanged
    {
        private readonly AppRetrievalService _appRetrievalService;
        private readonly PackageProcessingService _processingService;
        private readonly CertificateService _certificateService;

        private List<InstalledApp> _allInstalledApps;
        private InstalledApp _selectedApp;
        private string _outputPath;
        private string _infoText;
        private bool _isBusy;
        private bool _isControlsEnabled = true;
        private string _certificateStatus;
        private bool _isCertificateReady;

        private bool _infoBarIsOpen;
        private InfoBarSeverity _infoBarSeverity = InfoBarSeverity.Informational;

        // 当前处理的包源（来自文件或文件夹）
        private PackageSource _externalPackageSource;

        public event PropertyChangedEventHandler PropertyChanged;

        public MainViewModel()
        {
            _appRetrievalService = new AppRetrievalService();
            _processingService = new PackageProcessingService();
            _certificateService = _processingService.CertificateService;

            StartCommand = new RelayCommand(async () => await StartProcessAsync(), CanStart);
            HelpCommand = new RelayCommand(OpenHelp);
            BrowseCommand = new RelayCommand(OpenFolderPicker);
            OpenPackageCommand = new RelayCommand(OpenPackageFile);
            OpenFolderCommand = new RelayCommand(OpenPackageFolder);
            RegenerateCertCommand = new RelayCommand(async () => await RegenerateCertificateAsync());
            DeleteCertCommand = new RelayCommand(async () => await DeleteCertificateAsync());
            InstallMachineTrustCommand = new RelayCommand(async () => await InstallMachineTrustAsync());

            // Set default output path
            OutputPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "WSAppBak");

            _ = InitializeAsync();
        }

        public RelayCommand StartCommand { get; }
        public RelayCommand HelpCommand { get; }
        public RelayCommand BrowseCommand { get; }
        public RelayCommand OpenPackageCommand { get; }
        public RelayCommand OpenFolderCommand { get; }
        public RelayCommand RegenerateCertCommand { get; }
        public RelayCommand DeleteCertCommand { get; }
        public RelayCommand InstallMachineTrustCommand { get; }

        private bool _isLoadingApps = true;

        public bool IsLoadingApps
        {
            get => _isLoadingApps;
            set { _isLoadingApps = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsContentVisible)); OnPropertyChanged(nameof(IsSplashVisible)); }
        }

        public bool IsContentVisible => !IsLoadingApps;
        public bool IsSplashVisible => IsLoadingApps;

        public List<InstalledApp> AllInstalledApps
        {
            get => _allInstalledApps;
            set { _allInstalledApps = value; OnPropertyChanged(); }
        }

        public InstalledApp SelectedApp
        {
            get => _selectedApp;
            set
            {
                _selectedApp = value;
                if (value != null && _externalPackageSource != null)
                {
                    _externalPackageSource.Cleanup();
                    _externalPackageSource = null;
                    OnPropertyChanged(nameof(HasExternalPackageSource));
                }
                OnPropertyChanged();
                StartCommand.RaiseCanExecuteChanged();
            }
        }

        public string OutputPath
        {
            get => _outputPath;
            set
            {
                _outputPath = value;
                OnPropertyChanged();
                StartCommand.RaiseCanExecuteChanged();
            }
        }

        public string InfoText
        {
            get => _infoText;
            set { _infoText = value; OnPropertyChanged(); }
        }

        public bool InfoBarIsOpen
        {
            get => _infoBarIsOpen;
            set { _infoBarIsOpen = value; OnPropertyChanged(); }
        }

        public InfoBarSeverity InfoBarSeverity
        {
            get => _infoBarSeverity;
            set { _infoBarSeverity = value; OnPropertyChanged(); }
        }

        public bool IsControlsEnabled
        {
            get => _isControlsEnabled;
            set { _isControlsEnabled = value; OnPropertyChanged(); }
        }

        public bool IsBusy
        {
            get => _isBusy;
            set { _isBusy = value; OnPropertyChanged(); }
        }

        public string CertificateStatus
        {
            get => _certificateStatus;
            set { _certificateStatus = value; OnPropertyChanged(); }
        }

        public bool IsCertificateReady
        {
            get => _isCertificateReady;
            set { _isCertificateReady = value; OnPropertyChanged(); }
        }

        /// <summary>
        /// 是否有外部包源（文件或文件夹）
        /// </summary>
        public bool HasExternalPackageSource => _externalPackageSource != null;

        private async Task InitializeAsync()
        {
            IsLoadingApps = true;
            IsControlsEnabled = false;

            try
            {
                // 初始化证书服务
                await _processingService.InitializeAsync(new Progress<string>(msg => InfoText = msg));
                UpdateCertificateStatus();

                // 加载已安装应用
                AllInstalledApps = await _appRetrievalService.GetInstalledAppsAsync();
            }
            catch (Exception ex)
            {
                IsCertificateReady = false;
                CertificateStatus = "Initialization failed";
                InfoText = $"Initialization failed: {ex.Message}";
                InfoBarSeverity = InfoBarSeverity.Error;
                InfoBarIsOpen = true;
            }
            finally
            {
                IsLoadingApps = false;
                IsControlsEnabled = true;
            }
        }

        private void UpdateCertificateStatus()
        {
            using var rootCert = _certificateService.GetRootCertificateInfo();
            _certificateService.RefreshMachineTrustStatus();
            if (rootCert != null)
            {
                var trust = _certificateService.IsRootCertificateMachineTrusted
                    ? "Machine trust: installed"
                    : "Machine trust: missing (use the button below)";
                CertificateStatus = $"Root CA: valid until {rootCert.NotAfter:yyyy-MM-dd} | {trust}";
                IsCertificateReady = true;
            }
            else
            {
                CertificateStatus = "Certificate not initialized";
                IsCertificateReady = false;
            }
        }

        private async Task InstallMachineTrustAsync()
        {
            try
            {
                var process = _certificateService.RequestMachineTrustInstall();
                InfoText = "Administrator privileges requested. Confirm the UAC prompt.";
                if (process != null)
                {
                    await process.WaitForExitAsync();
                    UpdateCertificateStatus();
                    InfoText = _certificateService.IsRootCertificateMachineTrusted
                        ? "Machine trust installed. Repackaged packages can now be installed."
                        : "Machine trust is still missing. Confirm the UAC prompt or run install-rootca.ps1 as Administrator.";
                }
            }
            catch (Exception ex)
            {
                InfoText = $"Could not request administrator privileges: {ex.Message}";
            }
        }

        private bool CanStart()
        {
            bool hasSource = SelectedApp != null || HasExternalPackageSource;
            return hasSource && !string.IsNullOrWhiteSpace(OutputPath) && !IsBusy;
        }

        private async Task StartProcessAsync()
        {
            IsBusy = true;
            IsControlsEnabled = false;
            StartCommand.RaiseCanExecuteChanged();
            InfoText = string.Empty;
            InfoBarIsOpen = false;

            try
            {
                PackageSource source;

                // 确定包源
                if (HasExternalPackageSource)
                {
                    source = _externalPackageSource;
                    _externalPackageSource = null;
                }
                else if (SelectedApp != null)
                {
                    // 自动判别 GDK / Game Pass 游戏：已安装目录含 MicrosoftGame.config。
                    // 无需用户开关——搜索/选中已安装应用这一条入口同时覆盖普通 UWP 与 GDK。
                    if (IsGdkInstalledApp(SelectedApp))
                        source = await PackageSource.FromInstalledGdkAppAsync(SelectedApp,
                            new Progress<string>(msg => InfoText = msg));
                    else
                        source = await PackageSource.FromInstalledAppAsync(SelectedApp,
                            new Progress<string>(msg => InfoText = msg));
                }
                else
                {
                    throw new InvalidOperationException("No package source selected.");
                }

                // 使用统一处理链路
                var options = new ProcessingOptions
                {
                    OutputPath = OutputPath.Trim('"'),
                    Repackage = true,
                    Sign = true
                };

                // GDK 输入（包身份提取或离线 .msixvc）自动启用清单改写：
                // 删 GDK-only 属性、改 Identity Name 防撞车、入口改指游戏本体、去 appLicensing。
                if (source.SourceType == PackageSourceType.GdkInstalled ||
                    source.SourceType == PackageSourceType.Msixvc)
                {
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
                        if (m.Success) options.EntryExecutable = m.Groups[1].Value;
                    }
                }

                var result = await _processingService.ProcessAsync(source, options,
                    new Progress<string>(msg => InfoText = msg));

                if (result.Success)
                {
                    InfoText = $"Success! Output: {result.OutputFilePath}";
                    InfoBarSeverity = InfoBarSeverity.Success;
                    InfoBarIsOpen = true;
                }
                else
                {
                    throw new Exception(result.Message);
                }
            }
            catch (Exception ex)
            {
                InfoText = $"Error: {ex}";
                InfoBarSeverity = InfoBarSeverity.Error;
                InfoBarIsOpen = true;
            }
            finally
            {
                IsBusy = false;
                IsControlsEnabled = true;
                StartCommand.RaiseCanExecuteChanged();
            }
        }

        private void OpenPackageFile()
        {
            RequestOpenPackageFile?.Invoke(this, EventArgs.Empty);
        }

        private void OpenPackageFolder()
        {
            RequestOpenPackageFolder?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// 已安装应用是否为 GDK / Game Pass 游戏：安装目录含 MicrosoftGame.config。
        /// </summary>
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
        /// 设置外部包源（文件）
        /// </summary>
        public void SetExternalPackageSource(PackageSource source)
        {
            // 替换输入时释放上一个源持有的工作目录，避免临时文件堆积。
            if (!ReferenceEquals(_externalPackageSource, source))
                _externalPackageSource?.Cleanup();
            _externalPackageSource = source;
            SelectedApp = null;
            OnPropertyChanged(nameof(HasExternalPackageSource));
            StartCommand.RaiseCanExecuteChanged();
        }

        /// <summary>
        /// 重新生成证书
        /// </summary>
        private async Task RegenerateCertificateAsync()
        {
            IsBusy = true;
            IsControlsEnabled = false;

            try
            {
                await _certificateService.RegenerateRootCertificateAsync(
                    new Progress<string>(msg => InfoText = msg));
                UpdateCertificateStatus();
                InfoText = "Certificate regenerated successfully.";
                InfoBarSeverity = InfoBarSeverity.Success;
                InfoBarIsOpen = true;
            }
            catch (Exception ex)
            {
                InfoText = $"Failed to regenerate certificate: {ex.Message}";
                InfoBarSeverity = InfoBarSeverity.Error;
                InfoBarIsOpen = true;
            }
            finally
            {
                IsBusy = false;
                IsControlsEnabled = true;
            }
        }

        /// <summary>
        /// 从系统证书库删除本工具的根/叶证书；软件目录中的 PFX 保留。
        /// </summary>
        private async Task DeleteCertificateAsync()
        {
            try
            {
                var userRemoved = _certificateService.DeleteCertificatesFromUserStores();
                var process = _certificateService.RequestDeleteCertificatesFromMachineStores();
                if (process != null)
                    await process.WaitForExitAsync();

                UpdateCertificateStatus();
                InfoText = $"Removed {userRemoved} certificate(s) from the user store. " +
                           "LocalMachine store cleanup was requested. PFX files in %LOCALAPPDATA% were kept.";
                InfoBarSeverity = InfoBarSeverity.Informational;
                InfoBarIsOpen = true;
            }
            catch (Exception ex)
            {
                InfoText = $"Failed to delete certificates: {ex.Message}";
                InfoBarSeverity = InfoBarSeverity.Error;
                InfoBarIsOpen = true;
            }
        }

        private void OpenHelp()
        {
            RequestOpenHelp?.Invoke(this, EventArgs.Empty);
        }

        private void OpenFolderPicker()
        {
            RequestFolderPicker?.Invoke(this, EventArgs.Empty);
        }

        public event EventHandler RequestOpenHelp;
        public event EventHandler RequestFolderPicker;
        public event EventHandler RequestOpenPackageFile;
        public event EventHandler RequestOpenPackageFolder;

        protected void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
