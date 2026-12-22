using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Windowing;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using WSAppBak.ViewModels;
using WSAppBak.Models;
using WSAppBak.Services;
using Windows.Storage.Pickers;
using Windows.Storage;

namespace WSAppBak
{
    public sealed partial class MainWindow : Window
    {
        public MainViewModel ViewModel { get; }

        public MainWindow()
        {
            InitializeComponent();
            ViewModel = new MainViewModel();

            ViewModel.RequestOpenHelp += (s, e) =>
            {
                var window = new HelpWindow();
                window.Activate();
            };

            ViewModel.RequestFolderPicker += async (s, e) =>
            {
                var folderPicker = new FolderPicker();
                folderPicker.FileTypeFilter.Add("*");
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                WinRT.Interop.InitializeWithWindow.Initialize(folderPicker, hwnd);
                var folder = await folderPicker.PickSingleFolderAsync();
                if (folder != null)
                    ViewModel.OutputPath = folder.Path;
            };

            ViewModel.RequestOpenPackageFile += async (s, e) => await OpenPackageFileAsync();
            ViewModel.RequestOpenPackageFolder += async (s, e) => await OpenPackageFolderAsync();

            // 换盘确认：默认工作盘空间不足时，弹 OK / Cancel 对话框让用户确认是否换到其它盘。
            DiskSpaceGuard.ConfirmDriveSwitchAsync = async request =>
            {
                try
                {
                    var dialog = new ContentDialog
                    {
                        XamlRoot = Content.XamlRoot,
                        Title = "Switch working drive?",
                        Content = $"{request.FromRoot.TrimEnd('\\')} does not have enough free space " +
                                  $"for {request.Context} (needs about {DiskSpaceGuard.FormatBytes(request.RequiredBytes)}).\n\n" +
                                  $"Use {request.TargetRoot.TrimEnd('\\')} " +
                                  $"({DiskSpaceGuard.FormatBytes(request.TargetFreeBytes)} free) as the working drive instead?",
                        PrimaryButtonText = "OK",
                        CloseButtonText = "Cancel",
                        DefaultButton = ContentDialogButton.Primary
                    };
                    return await dialog.ShowAsync() == ContentDialogResult.Primary;
                }
                catch { return false; }
            };

            // Basic window setup
            var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowId = Win32Interop.GetWindowIdFromWindow(hWnd);
            var appWindow = AppWindow.GetFromWindowId(windowId);
            appWindow.Resize(new Windows.Graphics.SizeInt32 { Width = 820, Height = 860 });
            appWindow.Title = "WSAppBak - WinStore App Backup";

            // Set app icon
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(iconPath))
                appWindow.SetIcon(iconPath);
        }

        private async Task OpenPackageFileAsync()
        {
            var filePicker = new FileOpenPicker();
            filePicker.FileTypeFilter.Add(".appx");
            filePicker.FileTypeFilter.Add(".msix");
            filePicker.FileTypeFilter.Add(".appxbundle");
            filePicker.FileTypeFilter.Add(".msixbundle");
            filePicker.FileTypeFilter.Add(".msixvc");

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            WinRT.Interop.InitializeWithWindow.Initialize(filePicker, hwnd);

            var file = await filePicker.PickSingleFileAsync();
            if (file == null) return;

            try
            {
                var source = await PackageSource.FromPackageFileAsync(
                    file.Path, new Progress<string>(msg => ViewModel.InfoText = msg));

                ViewModel.SetExternalPackageSource(source);
                AppSearchBox.Text = source.PackageName;
                ViewModel.InfoText = $"Loaded package: {source.PackageName}";
            }
            catch (Exception ex)
            {
                ViewModel.InfoText = $"Failed to load package: {ex.Message}";
            }
        }

        private async Task OpenPackageFolderAsync()
        {
            var folderPicker = new FolderPicker();
            folderPicker.FileTypeFilter.Add("*");

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            WinRT.Interop.InitializeWithWindow.Initialize(folderPicker, hwnd);

            var folder = await folderPicker.PickSingleFolderAsync();
            if (folder == null) return;

            try
            {
                var source = await PackageSource.FromFolderAsync(
                    folder.Path, new Progress<string>(msg => ViewModel.InfoText = msg));

                ViewModel.SetExternalPackageSource(source);
                AppSearchBox.Text = source.PackageName;
                ViewModel.InfoText = $"Loaded package from folder: {source.PackageName}";
            }
            catch (Exception ex)
            {
                ViewModel.InfoText = $"Failed to load package: {ex.Message}";
            }
        }

        private void AppSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput && ViewModel.AllInstalledApps != null)
            {
                sender.ItemsSource = ViewModel.AllInstalledApps
                    .Where(app => app.Name.Contains(sender.Text, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
        }

        private void AppSearchBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
        {
            if (args.SelectedItem is InstalledApp selectedApp)
            {
                ViewModel.SelectedApp = selectedApp;
                sender.Text = selectedApp.Name;
            }
        }

        public Visibility BoolToVis(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
        public Visibility InverseBoolToVis(bool b) => b ? Visibility.Collapsed : Visibility.Visible;
    }
}