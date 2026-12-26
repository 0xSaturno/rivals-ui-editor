using System;
using Avalonia;
using Avalonia.Media;

namespace RivalsUIEditor.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
        // The usual Linux system fonts are wider than the Windows one and cut text off.
        return OperatingSystem.IsLinux()
            ? builder.With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" })
            : builder;
    }
}
