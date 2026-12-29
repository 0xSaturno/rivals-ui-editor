using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using RivalsUIEditor.App.ViewModels;

namespace RivalsUIEditor.App.Views;

public partial class UiTextureExportView : UserControl
{
    private UiTextureWorkspaceViewModel? _vm;

    public UiTextureExportView()
    {
        InitializeComponent();
        ExportPreviewControl.PlaybackTicked += (elapsed, frame, total) =>
        {
            _vm?.UpdatePlaybackFromControl(elapsed, frame, total);
        };
        ExportFlipbookPlayheadScrubber.ScrubStarted += () =>
        {
            if (_vm != null) _vm.IsPlaying = false;
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (_vm != null)
        {
            _vm.PreviewRefreshRequested -= RefreshPreview;
            _vm.SeekTimeRequested -= OnSeekTimeRequested;
        }

        base.OnDataContextChanged(e);
        _vm = DataContext as UiTextureWorkspaceViewModel;

        if (_vm != null)
        {
            _vm.PreviewRefreshRequested += RefreshPreview;
            _vm.SeekTimeRequested += OnSeekTimeRequested;
            RefreshPreview();
        }
    }

    private void OnSeekTimeRequested(double timeSeconds)
    {
        ExportPreviewControl.SetCurrentTime(timeSeconds);
    }

    private void RefreshPreview()
    {
        if (_vm == null) return;
        var doc = _vm.ActiveDocument;
        var slot = _vm.SelectedSlotRow?.Slot ?? doc?.PrimarySlot;

        if (doc == null || slot == null)
        {
            ExportPreviewControl.SetTexture(null, 0, 0, null, 0, 0, 1, 1, 1f);
            ExportPreviewControl.SetWidgetPreview(false, null, null);
            return;
        }

        ExportPreviewControl.SetTexture(
            slot.ActiveRgbaBytes, slot.Width, slot.Height,
            slot.OriginalRgbaBytes, slot.Width, slot.Height,
            Math.Max(1, slot.Columns), Math.Max(1, slot.Rows),
            doc.AnimLengthSeconds,
            forceSquareCells: doc.Entry.UsesSquareFlipbookCells, pixelAspect: slot.PixelAspect);

        ExportPreviewControl.SetDisplayOptions(
            showFullSheet: false,
            showGridOverlay: false,
            _vm.ShowOriginal,
            _vm.IsPlaying);

        var (widgetActive, widgetState, widgetCommon) = _vm.GetWidgetPreviewData(forExport: true);
        ExportPreviewControl.SetWidgetPreview(widgetActive, widgetState, widgetCommon);
    }

    private async void OnBrowseOutputDirClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;

        var startFolder = await TryGetSuggestedStartFolderAsync(top.StorageProvider, _vm.ExportOutputDirectory);
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Output Folder for Mod Files",
            AllowMultiple = false,
            SuggestedStartLocation = startFolder
        });

        string? path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            _vm.SetExportOutputDirectoryFromUser(path);
    }

    private async void OnExportModClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        if (string.IsNullOrWhiteSpace(_vm.ExportOutputDirectory))
        {
            var top = TopLevel.GetTopLevel(this);
            if (top == null) return;
            var startFolder = await TryGetSuggestedStartFolderAsync(top.StorageProvider, _vm.LastExportedDirectory);
            var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Output Folder for Patched .uasset/.uexp Mod Files",
                AllowMultiple = false,
                SuggestedStartLocation = startFolder
            });
            string? path = folders.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            _vm.SetExportOutputDirectoryFromUser(path);
        }

        await _vm.ExportModUAssetsAsync();
    }

    private static async System.Threading.Tasks.Task<IStorageFolder?> TryGetSuggestedStartFolderAsync(IStorageProvider provider, string? currentPath)
    {
        if (string.IsNullOrWhiteSpace(currentPath)) return null;
        string? probe = currentPath.Trim();
        while (!string.IsNullOrWhiteSpace(probe) && !Directory.Exists(probe))
            probe = Path.GetDirectoryName(probe);
        if (string.IsNullOrWhiteSpace(probe)) return null;
        try { return await provider.TryGetFolderFromPathAsync(probe); }
        catch { return null; }
    }

    private void OnOpenOutputFolderClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || string.IsNullOrWhiteSpace(_vm.LastExportedDirectory) || !Directory.Exists(_vm.LastExportedDirectory))
            return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _vm.LastExportedDirectory,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private async void OnExportWidgetPngClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.ActiveDocument == null) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save In-Game Nameplate Widget Preview PNG",
            SuggestedFileName = $"{_vm.ActiveDocument.Entry.Id}_widget.png",
            DefaultExtension = "png",
            FileTypeChoices = [new FilePickerFileType("PNG Image") { Patterns = new[] { "*.png" } }]
        });

        string? path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            _vm.SaveWidgetPreviewPng(path);
    }

    private async void OnExportFlipbookGifClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.ActiveDocument == null) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Animated GIF Preview",
            SuggestedFileName = $"{_vm.ActiveDocument.Entry.Id}.gif",
            DefaultExtension = "gif",
            FileTypeChoices = [new FilePickerFileType("Animated GIF") { Patterns = new[] { "*.gif" } }]
        });

        string? path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            _vm.SaveFlipbookGif(path);
    }
}
