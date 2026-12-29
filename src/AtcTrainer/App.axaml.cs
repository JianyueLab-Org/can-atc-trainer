using AtcTrainer.Core.Settings;
using AtcTrainer.Core.Util;
using AtcTrainer.ViewModels;
using AtcTrainer.Views;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace AtcTrainer;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Log.Setup(AppPaths.DataDirectory, false);
            var settings = AppSettings.Load();
            L.English = settings.Language == "en";
            var main = new MainViewModel(settings);
            desktop.MainWindow = new MainWindow { DataContext = main };
            desktop.Exit += (_, _) => main.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
