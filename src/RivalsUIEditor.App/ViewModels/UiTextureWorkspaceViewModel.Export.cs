using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Export;
using RivalsUIEditor.Core.Models;
using UAssetTool.Texture;

namespace RivalsUIEditor.App.ViewModels;

public sealed partial class UiTextureWorkspaceViewModel
{
    public ObservableCollection<UiTextureTargetRow> FilteredExportTargets { get; } = new();
    private readonly List<UiTextureTargetRow> _allExportTargets = new();

    // Export Page State
    [ObservableProperty] private bool _preserveContentHierarchy = true;
    [ObservableProperty] private string _exportTargetSearch = string.Empty;
    [ObservableProperty] private UiTextureTargetRow? _selectedExportTarget;
    [ObservableProperty] private string _exportOutputDirectory = string.Empty;
    [ObservableProperty] private string _exportStatusMessage = "Ready to export patched UE5.3 texture mod files.";
    [ObservableProperty] private string _lastExportedDirectory = string.Empty;

    public bool HasLastExportedDirectory => !string.IsNullOrWhiteSpace(LastExportedDirectory) && Directory.Exists(LastExportedDirectory);
    public bool IsRetargeted => ActiveDocument != null && SelectedExportTarget != null &&
                                !string.Equals(SelectedExportTarget.Id, ActiveDocument.Entry.Id, StringComparison.OrdinalIgnoreCase);
    public string ExportTargetSummary => SelectedExportTarget == null
        ? "No target selected"
        : (IsRetargeted
            ? $"Retargeting onto: {SelectedExportTarget.DisplayName} ({SelectedExportTarget.Id})"
            : $"Replacing original: {SelectedExportTarget.DisplayName} ({SelectedExportTarget.Id})");

    partial void OnExportTargetSearchChanged(string value) => FilterExportTargets();
    partial void OnSelectedExportTargetChanged(UiTextureTargetRow? value)
    {
        OnPropertyChanged(nameof(IsRetargeted));
        OnPropertyChanged(nameof(ExportTargetSummary));
        UpdateDefaultExportOutputDir();
    }
    partial void OnLastExportedDirectoryChanged(string value) => OnPropertyChanged(nameof(HasLastExportedDirectory));

    private void RebuildExportTargetsForDocument(UiTextureDocument doc)
    {
        _allExportTargets.Clear();
        var pool = doc.Entry.Kind switch
        {
            UiTextureAssetKind.StaticBanner => _allBanners,
            UiTextureAssetKind.Spray => _allSprays,
            UiTextureAssetKind.Emoji => _allEmojis,
            UiTextureAssetKind.ChampionIcon => _allChampionIcons,
            UiTextureAssetKind.VectorTexture => _allVectors,
            _ => _allBanners
        };

        var origRow = new UiTextureTargetRow(doc.Entry, isOriginal: true);
        _allExportTargets.Add(origRow);

        bool docAnimated = doc.Entry.IsAnimated;
        foreach (var card in pool)
        {
            if (string.Equals(card.Entry.Id, doc.Entry.Id, StringComparison.OrdinalIgnoreCase)) continue;
            // Only offer compatible retargets: static to static, animated to animated (and matching grid for sprays & champion icons)
            if (card.Entry.IsAnimated != docAnimated) continue;
            if (docAnimated && doc.Entry.Kind == UiTextureAssetKind.Spray &&
                (card.Entry.Columns != doc.Columns || card.Entry.Rows != doc.Rows))
                continue;
            if (doc.Entry.Kind == UiTextureAssetKind.ChampionIcon &&
                (card.Entry.Columns != doc.Columns || card.Entry.Rows != doc.Rows ||
                 card.Entry.SecondaryColumns != doc.Entry.SecondaryColumns ||
                 card.Entry.SecondaryRows != doc.Entry.SecondaryRows))
                continue;

            if (doc.Entry.Kind == UiTextureAssetKind.VectorTexture && card.Entry.HeroId > 0 != doc.Entry.HeroId > 0)
                continue; // the hero ones are drawings, the others ordinary pictures

            _allExportTargets.Add(new UiTextureTargetRow(card.Entry, isOriginal: false));
        }

        ExportTargetSearch = string.Empty;
        FilterExportTargets();
        SelectedExportTarget = origRow;
        ExportStatusMessage = $"Ready to export {doc.Slots.Count(s => s.IsIncludedInExport)} texture slot(s).";
    }

    private void FilterExportTargets()
    {
        string q = ExportTargetSearch.Trim();
        FilteredExportTargets.Clear();
        foreach (var row in _allExportTargets)
        {
            if (!string.IsNullOrEmpty(q) &&
                !row.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !row.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;
            FilteredExportTargets.Add(row);
        }
    }

    private void UpdateDefaultExportOutputDir()
    {
        string savedDir = _getSettings().LastExportDirectory;
        if (!string.IsNullOrWhiteSpace(savedDir))
        {
            ExportOutputDirectory = savedDir;
            return;
        }

        string targetId = SelectedExportTarget?.Id ?? ActiveDocument?.Entry.Id ?? "UiTextureMod";
        string baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "RivalsUIEditorExports");
        if (!string.IsNullOrWhiteSpace(LastExportedDirectory))
        {
            string? parent = Path.GetDirectoryName(LastExportedDirectory);
            if (!string.IsNullOrWhiteSpace(parent)) baseDir = parent;
        }
        ExportOutputDirectory = Path.Combine(baseDir, $"{targetId}_Mod");
    }

    public void SetExportOutputDirectoryFromUser(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string trimmed = path.Trim();
        ExportOutputDirectory = trimmed;
        var s = _getSettings();
        if (!string.Equals(s.LastExportDirectory, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            s.LastExportDirectory = trimmed;
            s.Save();
        }
    }

    [RelayCommand]
    public void ResetExportTargetToOriginal()
    {
        if (_allExportTargets.Count > 0)
            SelectedExportTarget = _allExportTargets[0];
    }

    public void SaveWidgetPreviewPng(string outputPath)
    {
        var slot = ActiveDocument?.PrimarySlot;
        var (_, state, common) = GetWidgetPreviewData(forExport: true, force: true);
        if (slot?.ActiveRgbaBytes == null || state == null || common == null) return;
        MediaExporter.ExportStaticBannerWidgetPng(slot.ActiveRgbaBytes, slot.Width, slot.Height, state, common, outputPath);
        _showToast("WIDGET PNG", $"Saved {Path.GetFileName(outputPath)}", ToastKind.Success, 2000);
    }

    public void SaveFlipbookGif(string outputPath)
    {
        var slot = SelectedSlotRow?.Slot ?? ActiveDocument?.PrimarySlot;
        if (ActiveDocument == null || slot?.ActiveRgbaBytes == null) return;
        var frames = SpriteSheetCompositor.SliceSheet(
            slot.ActiveRgbaBytes, slot.Width, slot.Height, Math.Max(1, slot.Columns), Math.Max(1, slot.Rows),
            normalizeToSquare: ActiveDocument.Entry.UsesSquareFlipbookCells);
        MediaExporter.ExportFlipbookGif(frames, ActiveDocument.AnimLengthSeconds, outputPath);
        _showToast("EXPORTED GIF", $"Saved {Path.GetFileName(outputPath)}", ToastKind.Success, 2000);
    }

    public async Task ExportModUAssetsAsync(string? outputDirectory = null)
    {
        var paks = _getPaksSource();
        if (ActiveDocument == null || paks == null)
        {
            _showToast("EXPORT", "Mount Game Paks and load an asset first.", ToastKind.Warning, 2500);
            return;
        }

        string outDir = string.IsNullOrWhiteSpace(outputDirectory) ? ExportOutputDirectory : outputDirectory;
        if (string.IsNullOrWhiteSpace(outDir))
        {
            UpdateDefaultExportOutputDir();
            outDir = ExportOutputDirectory;
        }

        var doc = ActiveDocument;
        int revision = _editRevision;
        IsBusy = true;
        ExportStatusMessage = "Encoding textures and writing UE5.3 .uasset/.uexp files...";
        try
        {
            var opts = new UiTextureExportOptions
            {
                PreserveContentHierarchy = PreserveContentHierarchy,
                TextureQuality = TextureEncodeQuality.BestQuality
            };
            var target = SelectedExportTarget?.Entry;
            var prog = new Progress<string>(msg =>
            {
                _setStatus(msg);
                ExportStatusMessage = msg;
            });
            var res = await Task.Run(() =>
                AssetExporter.ExportUiTextureBundleUAssets(doc, paks, outDir, opts, prog, targetOverride: target));
            if (res.Success)
            {
                LastExportedDirectory = outDir;
                var s = _getSettings();
                if (!string.Equals(s.LastExportDirectory, outDir, StringComparison.OrdinalIgnoreCase))
                {
                    s.LastExportDirectory = outDir;
                    s.Save();
                }
                ExportStatusMessage = $"Exported {res.WrittenFiles.Count} file(s) to {outDir}";
                if (res.SkippedTextures.Count > 0)
                {
                    ExportStatusMessage += string.Concat(res.SkippedTextures.Select(s => $"\nSkipped {s}"));
                    _showToast("EXPORT INCOMPLETE", $"{res.SkippedTextures.Count} texture(s) skipped. {res.SkippedTextures[0]}", ToastKind.Warning, 6000);
                }
                else
                {
                    if (ReferenceEquals(ActiveDocument, doc)) _exportedEditRevision = revision;
                    _showToast("EXPORT COMPLETE", $"Wrote {res.WrittenFiles.Count} UE texture file(s)", ToastKind.Success, 2800);
                }
                _setStatus(ExportStatusMessage);
            }
            else
            {
                ExportStatusMessage = res.ErrorMessage ?? "Export failed.";
                _setStatus(ExportStatusMessage);
                _showToast("EXPORT FAILED", ExportStatusMessage, ToastKind.Warning, 3500);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }
}
