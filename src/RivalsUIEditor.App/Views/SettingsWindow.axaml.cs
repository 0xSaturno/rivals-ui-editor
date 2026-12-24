using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Kari.UI;
using Kari.UI.Controls;
using RivalsUIEditor.App.Services;
using RivalsUIEditor.Core.Sources;

namespace RivalsUIEditor.App.Views;

public partial class SettingsWindow : KariWindow
{
    private readonly EditorSettings _settings;
    private readonly KariAccent _initialAccent;
    private readonly Color? _initialCustomAccent;
    private readonly KariTone _initialTone;
    private readonly string _initialPaksPath;
    private readonly string _initialUsmapPath;
    private readonly bool _initialAutoFetch;

    public bool Saved { get; private set; }
    public bool RequiresReload { get; private set; }

    public SettingsWindow() : this(new EditorSettings()) { }

    public SettingsWindow(EditorSettings settings)
    {
        InitializeComponent();

        _settings = settings;
        _initialPaksPath = settings.GamePaksPath ?? string.Empty;
        _initialUsmapPath = settings.UsmapPath ?? string.Empty;
        _initialAutoFetch = settings.AutoFetchRemoteUsmap;

        PaksPathBox.Text = _initialPaksPath;
        UsmapPathBox.Text = _initialUsmapPath;
        AutoFetchUsmapCheck.IsChecked = _initialAutoFetch;

        var theme = KariTheme.TryGetCurrent();
        _initialAccent = theme?.Accent ?? KariAccent.Sky;
        _initialCustomAccent = theme?.CustomAccentColor;
        AccentPicker.SyncFromTheme(theme);
        _initialTone = theme?.Tone ?? KariTone.Blue;
        ToneList.ItemsSource = Enum.GetValues<KariTone>();
        ToneList.SelectedItem = _initialTone;
        ToneList.SelectionChanged += (_, _) => ThemeColors.SetTone((KariTone)ToneList.SelectedItem!);

        Closed += (_, _) =>
        {
            if (!Saved)
                RevertThemePreview();
        };

        RefreshCacheInfo();
    }

    private void RevertThemePreview()
    {
        ThemeColors.SetTone(_initialTone);
        var theme = KariTheme.TryGetCurrent();
        if (theme == null) return;
        if (_initialCustomAccent is { } custom)
            theme.CustomAccentColor = custom;
        else
            theme.Accent = _initialAccent;
    }

    private static string GetThumbnailCacheDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RivalsUIEditor", "thumbcache_v3");

    private static string GetConfigDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RivalsUIEditor");

    private void RefreshCacheInfo()
    {
        try
        {
            string dir = GetThumbnailCacheDir();
            if (!Directory.Exists(dir))
            {
                CacheInfoText.Text = "Empty (0 cached thumbnails)";
                ClearCacheBtn.IsEnabled = false;
                return;
            }

            var files = Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly);
            long totalBytes = 0;
            foreach (var f in files)
            {
                try { totalBytes += new FileInfo(f).Length; } catch { }
            }

            if (files.Length == 0)
            {
                CacheInfoText.Text = "Empty (0 cached thumbnails)";
                ClearCacheBtn.IsEnabled = false;
            }
            else
            {
                string sizeStr = totalBytes >= 1024 * 1024
                    ? $"{totalBytes / (1024.0 * 1024.0):0.0} MB"
                    : $"{totalBytes / 1024.0:0} KB";
                CacheInfoText.Text = $"{files.Length:N0} cached thumbnail(s) · {sizeStr}";
                ClearCacheBtn.IsEnabled = true;
            }
        }
        catch
        {
            CacheInfoText.Text = "Cache status unavailable";
        }
    }

    private void OnAutoDetectPaksClick(object? sender, RoutedEventArgs e)
    {
        PaksFeedbackBox.IsVisible = true;
        if (EditorSettings.TryDetectGamePaksDirectory(out string detectedPath, out string source))
        {
            PaksPathBox.Text = detectedPath;
            PaksStatusText.Text = $"Detected via {source}: {detectedPath}";
            PaksStatusText.Foreground = new SolidColorBrush(Color.Parse("#86EFAC"));
        }
        else
        {
            PaksStatusText.Text = "Could not auto-detect Game install folder. Use Browse... to select your Paks folder.";
            PaksStatusText.Foreground = new SolidColorBrush(Color.Parse("#FCD34D"));
        }
    }

    private async void OnBrowsePaksClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Game Paks Folder",
            AllowMultiple = false
        });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
        {
            PaksPathBox.Text = path;
            PaksFeedbackBox.IsVisible = false;
        }
    }

    private async void OnFetchUsmapClick(object? sender, RoutedEventArgs e)
    {
        FetchUsmapBtn.IsEnabled = false;
        FetchUsmapIcon.IsVisible = false;
        FetchUsmapSpinner.IsVisible = true;
        FetchUsmapSpinner.IsActive = true;
        UsmapFeedbackBox.IsVisible = true;
        UsmapStatusText.Foreground = (IBrush)this.FindResource("KariTextSecondary")!;
        UsmapStatusText.Text = "Checking remote repository for latest .usmap...";
        try
        {
            var progress = new Progress<string>(msg => UsmapStatusText.Text = msg);
            var res = await UsmapRemoteFetcher.FetchLatestUsmapAsync(progress);
            if (res.Success && !string.IsNullOrEmpty(res.LocalPath))
            {
                UsmapPathBox.Text = res.LocalPath;
                UsmapStatusText.Foreground = new SolidColorBrush(Color.Parse("#86EFAC"));
                UsmapStatusText.Text = res.Downloaded
                    ? $"Downloaded latest mappings: {res.FileName}"
                    : $"Already up to date (cached): {res.FileName}";
            }
            else
            {
                UsmapStatusText.Foreground = new SolidColorBrush(Color.Parse("#FCA5A5"));
                UsmapStatusText.Text = res.ErrorMessage ?? "Failed to fetch mappings.";
            }
        }
        finally
        {
            FetchUsmapSpinner.IsActive = false;
            FetchUsmapSpinner.IsVisible = false;
            FetchUsmapIcon.IsVisible = true;
            FetchUsmapBtn.IsEnabled = true;
        }
    }

    private async void OnBrowseUsmapClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select .usmap Mappings File",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Unreal Mappings") { Patterns = new[] { "*.usmap" } },
                FilePickerFileTypes.All
            }
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
        {
            UsmapPathBox.Text = path;
            UsmapFeedbackBox.IsVisible = false;
        }
    }

    private void OnClearCacheClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            string dir = GetThumbnailCacheDir();
            if (Directory.Exists(dir))
            {
                foreach (var file in Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch { }

        RefreshCacheInfo();
    }

    private void OnOpenConfigFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            string dir = GetConfigDir();
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Saved = false;
        Close();
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        string nextPaks = PaksPathBox.Text?.Trim() ?? string.Empty;
        string nextUsmap = UsmapPathBox.Text?.Trim() ?? string.Empty;
        bool nextAutoFetch = AutoFetchUsmapCheck.IsChecked ?? true;

        RequiresReload =
            !string.Equals(nextPaks, _initialPaksPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(nextUsmap, _initialUsmapPath, StringComparison.OrdinalIgnoreCase) ||
            nextAutoFetch != _initialAutoFetch;

        _settings.GamePaksPath = nextPaks;
        _settings.UsmapPath = nextUsmap;
        _settings.AutoFetchRemoteUsmap = nextAutoFetch;

        if (AccentPicker.CustomColor is { } customColor)
        {
            _settings.ThemeAccent = "Custom";
            _settings.ThemeCustomAccentHex = KariAccentPicker.FormatHex(customColor);
        }
        else
        {
            _settings.ThemeAccent = AccentPicker.SelectedAccent.ToString();
            _settings.ThemeCustomAccentHex = string.Empty;
        }

        _settings.ThemeTone = ToneList.SelectedItem!.ToString()!;

        _settings.Save();
        Saved = true;
        Close();
    }
}
