using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.VisualTree;
using Kari.UI;
using SkiaSharp;

namespace RivalsUIEditor.App.Services;

/// <summary>The theme's base colors for what the editor draws itself. XAML uses the Kari* resources instead.</summary>
public static class ThemeColors
{
    private static readonly ConcurrentDictionary<(SKColor, SKColor, int), SKPaint> Checkers = new();
    private static KariTheme? _theme; // kept here, because most drawing happens on the render thread

    public static KariTone Tone => _theme?.Tone ?? KariTone.Blue;

    public static void Initialize(KariTheme? theme, string savedTone)
    {
        _theme = theme;
        SetTone(Enum.TryParse<KariTone>(savedTone, ignoreCase: true, out var tone) ? tone : KariTone.Blue);
    }

    public static void SetTone(KariTone tone)
    {
        if (_theme == null || _theme.Tone == tone) return;
        _theme.Tone = tone;
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        foreach (var window in desktop.Windows)
            foreach (var visual in window.GetVisualDescendants())
                visual.InvalidateVisual(); // controls that draw themselves do not notice a new resource
    }

    /// <summary>A gray of the blue theme in the current one.</summary>
    public static SKColor Neutral(byte red, byte green, byte blue, byte alpha = 255)
    {
        if (_theme == null) return new SKColor(red, green, blue, alpha);
        var color = _theme.InTone(Color.FromArgb(alpha, red, green, blue));
        return new SKColor(color.R, color.G, color.B, color.A);
    }

    /// <summary>A checkerboard as one repeating shader, so a background is a single draw call. Shared, do not dispose it.</summary>
    public static SKPaint Checker(SKColor dark, SKColor light, int size) => Checkers.GetOrAdd((dark, light, size), static key =>
    {
        var (dark, light, size) = key;
        using var surface = SKSurface.Create(new SKImageInfo(size * 2, size * 2, SKColorType.Rgba8888, SKAlphaType.Opaque));
        surface.Canvas.Clear(dark);
        using var paint = new SKPaint { Color = light };
        surface.Canvas.DrawRect(size, 0, size, size, paint);
        surface.Canvas.DrawRect(0, size, size, size, paint);
        using var image = surface.Snapshot();
        return new SKPaint { Shader = image.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat) };
    });
}
