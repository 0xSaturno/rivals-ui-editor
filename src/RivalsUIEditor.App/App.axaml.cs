using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Kari.UI;
using RivalsUIEditor.App.Services;
using RivalsUIEditor.App.ViewModels;
using RivalsUIEditor.App.Views;

namespace RivalsUIEditor.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainViewModel();
            var theme = KariTheme.TryGetCurrent(this);
            theme?.ApplySavedAccent(vm.Settings.ThemeAccent, vm.Settings.ThemeCustomAccentHex);
            ThemeColors.Initialize(theme, vm.Settings.ThemeTone);
            desktop.MainWindow = new MainWindow
            {
                DataContext = vm
            };
            // Button handlers are "async void": without this, saving to a locked or read-only file closes the app
            // and takes the unsaved work with it. Other errors still end the app; only file problems are expected.
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                if (e.Exception is not (IOException or UnauthorizedAccessException or InvalidDataException)) return;
                e.Handled = true;
                vm.StatusText = $"File error: {e.Exception.Message}";
                vm.ShowToast("FILE ERROR", e.Exception.Message, ToastKind.Warning, 5000);
            };
            // Not ShutdownRequested: that fires before the window can ask about unsaved changes.
            desktop.Exit += (_, _) => vm.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
