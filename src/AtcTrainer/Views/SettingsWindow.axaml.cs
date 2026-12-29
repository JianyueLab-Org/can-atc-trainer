using AtcTrainer.ViewModels;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace AtcTrainer.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow() => InitializeComponent();

    private void OnOk(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm && vm.Apply()) Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    private async void OnPickClient(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = L.T("选择 can-controller-client 目录") });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path && DataContext is SettingsViewModel vm) vm.ClientDirectory = path;
    }

    private async void OnOpenPluginFolder(object? sender, RoutedEventArgs e)
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Plugins"));
        await Launcher.LaunchDirectoryInfoAsync(directory);
    }
}
