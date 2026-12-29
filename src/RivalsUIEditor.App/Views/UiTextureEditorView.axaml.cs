using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Kari.UI.Controls;
using RivalsUIEditor.App.ViewModels;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Editing;

namespace RivalsUIEditor.App.Views;

public partial class UiTextureEditorView : UserControl
{
    private UiTextureWorkspaceViewModel? _vm;

    public UiTextureEditorView()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
        PreviewControl.PlaybackTicked += (elapsed, frame, total) =>
        {
            _vm?.UpdatePlaybackFromControl(elapsed, frame, total);
        };
        FlipbookPlayheadScrubber.ScrubStarted += () =>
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
            _vm.FfmpegInstallPromptRequested -= OnFfmpegInstallPromptRequested;
        }

        base.OnDataContextChanged(e);
        _vm = DataContext as UiTextureWorkspaceViewModel;

        if (_vm != null)
        {
            _vm.PreviewRefreshRequested += RefreshPreview;
            _vm.SeekTimeRequested += OnSeekTimeRequested;
            _vm.FfmpegInstallPromptRequested += OnFfmpegInstallPromptRequested;
            RefreshPreview();
        }
    }

    private void OnSeekTimeRequested(double timeSeconds)
    {
        PreviewControl.SetCurrentTime(timeSeconds);
    }

    private void RefreshPreview()
    {
        if (_vm == null) return;
        var doc = _vm.ActiveDocument;
        var slot = _vm.SelectedSlotRow?.Slot ?? doc?.PrimarySlot;

        if (doc == null || slot == null)
        {
            PreviewControl.SetTexture(null, 0, 0, null, 0, 0, 1, 1, 1f);
            PreviewControl.SetWidgetPreview(false, null, null);
            return;
        }

        var (picture, original, width, height) = (slot.ActiveRgbaBytes, slot.OriginalRgbaBytes, slot.Width, slot.Height);
        if (!_vm.ShowVectorPreview) picture = slot.PictureBeforeDrawing ?? picture;
        if ((_vm.ShowMask || _vm.ShowArtMask) && slot.OriginalDrawing != null)
        {
            if (_vm.ShowOriginal) original = original == null ? null : VectorSilhouette.WithMasksShown(original, width, slot.OriginalDrawing, _vm.ShowMask, _vm.ShowArtMask);
            else picture = picture == null ? null : VectorSilhouette.WithMasksShown(picture, width, slot.EditedDrawing ?? slot.OriginalDrawing, _vm.ShowMask, _vm.ShowArtMask);
        }
        float pixelAspect = slot.PixelAspect;
        if (_vm.ShowInGameView && slot.OriginalDrawing != null)
        {
            // Only the picture on show is needed
            if (_vm.ShowOriginal) original = original == null ? null : VectorSilhouette.OnHeroPage(original, width);
            else picture = picture == null ? null : VectorSilhouette.OnHeroPage(picture, width);
            (width, height, pixelAspect) = (VectorSilhouette.ScreenWidth, VectorSilhouette.ScreenHeight, 1f);
        }

        PreviewControl.SetTexture(
            picture, width, height,
            original, width, height,
            Math.Max(1, slot.Columns), Math.Max(1, slot.Rows),
            doc.AnimLengthSeconds,
            forceSquareCells: doc.Entry.UsesSquareFlipbookCells, pixelAspect: pixelAspect);
        VectorPreviewToggle.IsEnabled = slot.PictureBeforeDrawing != null && !_vm.ShowOriginal;

        PreviewControl.SetDisplayOptions(
            _vm.ShowFullSheet,
            _vm.ShowGridOverlay,
            _vm.ShowOriginal,
            _vm.IsPlaying);

        var (widgetActive, widgetState, widgetCommon) = _vm.GetWidgetPreviewData();
        PreviewControl.SetWidgetPreview(widgetActive, widgetState, widgetCommon);
    }

    private static bool IsSupportedStaticImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (AtlasTextureLoader.IsSupportedImageExtension(path)) return true;
        return Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSupportedFlipbookFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (IsSupportedStaticImage(path)) return true;
        return FfmpegVideoService.VideoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    }

    private bool ShouldReplaceSelectedSecondarySlot(string localPath)
    {
        if (_vm == null || _vm.SelectedSlotRow == null) return false;
        return !_vm.SelectedSlotRow.IsPrimary
            && !_vm.SelectedSlotRow.AutoGenerateFromPrimary
            && File.Exists(localPath)
            && IsSupportedStaticImage(localPath);
    }

    private string? TryGetValidDropPath(DragEventArgs e)
    {
        if (_vm == null || !_vm.HasActiveDocument) return null;
        var files = e.Data.GetFiles();
        if (files == null) return null;

        foreach (var item in files)
        {
            string? localPath = item.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(localPath)) continue;

            if (_vm.IsFlipbook)
            {
                if (Directory.Exists(localPath) || (File.Exists(localPath) && IsSupportedFlipbookFile(localPath)))
                    return localPath;
            }
            else
            {
                if (File.Exists(localPath) && IsSupportedStaticImage(localPath))
                    return localPath;
            }
        }
        return null;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        string? localPath = TryGetValidDropPath(e);
        if (localPath == null || _vm == null)
        {
            UiTextureDropOverlay.IsVisible = false;
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;

        string name = Path.GetFileName(localPath);
        if (Directory.Exists(localPath))
        {
            UiTextureDropLabel.Text = $"Drop folder '{name}' to import PNG frames";
            UiTextureDropSubLabel.Text = "Composes sequential frames into the sprite sheet";
        }
        else if (ShouldReplaceSelectedSecondarySlot(localPath))
        {
            string role = _vm.SelectedSlotRow!.Role;
            UiTextureDropLabel.Text = $"Drop '{name}' to replace {role}";
            UiTextureDropSubLabel.Text = $"Replaces only the selected {role} slot ({_vm.SelectedSlotRow.DimensionsText})";
        }
        else
        {
            string targetRole = _vm.ActiveDocument?.PrimarySlot?.Role ?? "texture";
            UiTextureDropLabel.Text = $"Drop '{name}' to replace {targetRole}";
            UiTextureDropSubLabel.Text = _vm.IsFlipbook
                ? "Resamples media into the target flipbook grid"
                : "Fits image to the target resolution with live framing controls";
        }

        UiTextureDropOverlay.IsVisible = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        UiTextureDropOverlay.IsVisible = false;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        UiTextureDropOverlay.IsVisible = false;
        if (_vm == null || !_vm.HasActiveDocument) return;

        string? localPath = TryGetValidDropPath(e);
        if (string.IsNullOrWhiteSpace(localPath)) return;

        e.Handled = true;
        if (Directory.Exists(localPath))
            await _vm.ImportPngFolderAsync(localPath);
        else if (ShouldReplaceSelectedSecondarySlot(localPath))
            _vm.ReplaceSelectedSlotImage(localPath);
        else if (File.Exists(localPath))
            await _vm.ImportMediaFileAsync(localPath);
    }

    private async void OnImportMediaClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;

        var patterns = _vm.IsFlipbook
            ? new[] { "*.gif", "*.mp4", "*.webm", "*.mov", "*.mkv", "*.avi", "*.png", "*.jpg", "*.jpeg", "*.webp" }
            : new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.gif" };

        var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = _vm.IsFlipbook ? "Import GIF, Video, or Image" : "Select Replacement Banner Image",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(_vm.IsFlipbook ? "Media Files" : "Image Files") { Patterns = patterns }
            ]
        });

        string? path = picked.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            await _vm.ImportMediaFileAsync(path);
    }

    private async void OnSwapSheetClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.ActiveDocument is not { } doc || TopLevel.GetTopLevel(this) is not { } top) return;
        var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Select a Finished {doc.Columns}×{doc.Rows} Sprite Sheet",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Images") { Patterns = AtlasTextureLoader.SupportedExtensions.Select(x => "*" + x).ToArray() }]
        });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) await _vm.SwapSheetAsync(path);
    }

    private async void OnImportPngFolderClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;

        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Folder Containing Sequential PNG Frames",
            AllowMultiple = false
        });

        string? path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            await _vm.ImportPngFolderAsync(path);
    }

    private async void OnReplaceSelectedSlotClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || _vm.SelectedSlotRow == null) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;

        var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Replace '{_vm.SelectedSlotRow.Role}' Texture",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Image Files") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp" } }
            ]
        });

        string? path = picked.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            _vm.ReplaceSelectedSlotImage(path);
    }

    private void OnImportMaskClick(object? sender, RoutedEventArgs e) => PickMask(forArt: false);

    private void OnImportArtMaskClick(object? sender, RoutedEventArgs e) => PickMask(forArt: true);

    private async void PickMask(bool forArt)
    {
        if (_vm == null || TopLevel.GetTopLevel(this) is not { } top) return;
        var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = forArt ? "Import Art Mask" : "Import Background Mask",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Image Files") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp" } }
            ]
        });

        string? path = picked.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path)) _vm.ImportMask(path, forArt);
    }

    private async void OnSavePngClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.ActiveDocument == null) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Texture as PNG",
            SuggestedFileName = $"{_vm.ActiveDocument.Entry.Id}.png",
            DefaultExtension = "png",
            FileTypeChoices = [new FilePickerFileType("PNG Image") { Patterns = new[] { "*.png" } }]
        });

        string? path = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            _vm.SaveCurrentTexturePng(path);
    }

    private async void OnUnpackFramesClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.ActiveDocument == null) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;

        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Output Folder for Unpacked Frame PNGs",
            AllowMultiple = false
        });

        string? path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            _vm.UnpackFramesToFolder(path);
    }

    private async void OnFfmpegInstallPromptRequested()
    {
        if (_vm == null) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner == null) return;

        var install = await KariDialog.ShowAsync(
            owner, "Install FFmpeg", "FFmpeg is required to import video files",
            "Needed for .mp4, .webm, .mov and .mkv. Install Gyan.FFmpeg automatically via WinGet now?",
            "Icon.Film", primaryText: "Install via WinGet");
        if (install == KariDialogResult.Primary)
            await _vm.InstallFfmpegViaWingetAsync();
        else
            _vm.DeclineFfmpegInstall();
    }
}
