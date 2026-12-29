using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.App.ViewModels;

public sealed partial class GifClipRowViewModel : ObservableObject
{
    public GifMediaClip Clip { get; }
    public GifSourceAsset? Source { get; }

    public string Name => Clip.Name;
    public string Summary =>
        $"{Clip.TimelineStart:F2}s–{Clip.TimelineEnd:F2}s · {Clip.Speed:0.##}×" +
        (Clip.Loop ? " ↻" : "") +
        (Source != null ? $" · {Source.Width}×{Source.Height} ({Source.Frames.Count}f)" : "");

    public GifClipRowViewModel(GifMediaClip clip, GifSourceAsset? source)
    {
        Clip = clip;
        Source = source;
    }

    public void RefreshText()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Summary));
    }
}

public sealed partial class MainViewModel
{
    public ObservableCollection<GifClipRowViewModel> MediaClipsList { get; } = new();

    public event Action<GifMediaClip?>? SelectedMediaClipSyncRequested;

    private const string NoClipHint = "Import a GIF or video to add a Premiere-style media block to the timeline.";
    private bool _suppressClipInspectorSync;

    [ObservableProperty] private GifClipRowViewModel? _selectedMediaClipRow;
    [ObservableProperty] private bool _hasSelectedMediaClip;
    [ObservableProperty] private bool _hasAnyMediaClips;

    partial void OnHasAnyMediaClipsChanged(bool value) => OnPropertyChanged(nameof(ShowCompareButton));

    [ObservableProperty] private double _clipStart;
    [ObservableProperty] private double _clipDuration = 3.0;
    [ObservableProperty] private double _clipSourceIn;
    [ObservableProperty] private double _clipSourceOut = 3.0;
    [ObservableProperty] private double _clipSpeed = 1.0;
    [ObservableProperty] private bool _clipLoop = true;
    [ObservableProperty] private bool _clipEnabled = true;
    [ObservableProperty] private int _clipBlendIndex;
    [ObservableProperty] private double _clipTargetFps = 15.0;
    [ObservableProperty] private double _clipScalePercent = 100.0;
    [ObservableProperty] private string _clipInfoSummary = NoClipHint;

    public void RefreshMediaClipsList()
    {
        var prevClip = SelectedMediaClipRow?.Clip;
        MediaClipsList.Clear();

        if (CurrentDocument != null)
        {
            foreach (var clip in CurrentDocument.MediaClips)
            {
                var src = CurrentDocument.FindGifSource(clip.SourceId);
                MediaClipsList.Add(new GifClipRowViewModel(clip, src));
            }
        }

        HasAnyMediaClips = MediaClipsList.Count > 0;
        var nextSel = prevClip != null
            ? MediaClipsList.FirstOrDefault(r => ReferenceEquals(r.Clip, prevClip))
            : MediaClipsList.FirstOrDefault();

        SelectedMediaClipRow = nextSel;
        SyncSelectedClipInspector();
    }

    partial void OnSelectedMediaClipRowChanged(GifClipRowViewModel? value)
    {
        HasSelectedMediaClip = value != null;
        SyncSelectedClipInspector();
        SelectedMediaClipSyncRequested?.Invoke(value?.Clip);
        if (value != null && value.Clip.BoneIndex >= 0 && value.Clip.BoneIndex < Bones.Count)
            SelectedBone = Bones[value.Clip.BoneIndex];
    }

    public void SelectMediaClipFromTimeline(GifMediaClip? clip)
    {
        if (clip == null) return;
        var row = MediaClipsList.FirstOrDefault(r => ReferenceEquals(r.Clip, clip));
        if (row != null)
        {
            row.RefreshText();
            if (!ReferenceEquals(SelectedMediaClipRow, row))
                SelectedMediaClipRow = row;
            else
                SyncSelectedClipInspector();
        }
    }

    private void SyncSelectedClipInspector()
    {
        _suppressClipInspectorSync = true;
        try
        {
            var row = SelectedMediaClipRow;
            if (row == null || CurrentDocument == null)
            {
                HasSelectedMediaClip = false;
                ClipInfoSummary = NoClipHint;
                return;
            }

            HasSelectedMediaClip = true;
            var c = row.Clip;
            var src = row.Source;

            ClipStart = Math.Round(c.TimelineStart, 2);
            ClipDuration = Math.Round(c.TimelineDuration, 2);
            ClipSourceIn = Math.Round(c.SourceIn, 2);
            ClipSourceOut = Math.Round(c.SourceOut, 2);
            ClipSpeed = Math.Round(c.Speed, 2);
            ClipLoop = c.Loop;
            ClipEnabled = c.Enabled;
            ClipTargetFps = Math.Round(c.TargetFps, 0);
            ClipScalePercent = Math.Round(c.ResolutionScale * 100.0, 0);

            if (c.SlotIndex >= 0 && c.SlotIndex < CurrentDocument.Slots.Count)
                ClipBlendIndex = (int)CurrentDocument.Slots[c.SlotIndex].BlendMode;

            if (src != null)
            {
                int scaledW = Math.Max(4, (int)MathF.Round(src.Width * c.ResolutionScale));
                int scaledH = Math.Max(4, (int)MathF.Round(src.Height * c.ResolutionScale));
                ClipInfoSummary = $"{src.FileName} · Source {src.Width}×{src.Height} ({src.Frames.Count}f @ {src.NativeFps:F1}fps) · Export ~{scaledW}×{scaledH} @ {c.TargetFps:0}fps";
            }
            else
            {
                ClipInfoSummary = $"{c.Name} · {c.TimelineStart:F2}s–{c.TimelineEnd:F2}s";
            }
        }
        finally
        {
            _suppressClipInspectorSync = false;
        }
    }

    private void CommitClipInspectorEdit(string description)
    {
        if (_suppressClipInspectorSync || CurrentDocument == null || SelectedMediaClipRow == null) return;
        var clip = SelectedMediaClipRow.Clip;
        var src = SelectedMediaClipRow.Source;
        float maxSrc = src?.TotalDurationSec ?? 60f;

        var before = clip.Clone();
        var after = clip.Clone();
        after.TimelineStart = MathF.Max(0f, (float)ClipStart);
        after.TimelineDuration = MathF.Max(0.08f, (float)ClipDuration);
        after.SourceIn = Math.Clamp((float)ClipSourceIn, 0f, MathF.Max(0f, maxSrc - 0.02f));
        after.SourceOut = Math.Clamp((float)ClipSourceOut, after.SourceIn + 0.02f, MathF.Max(after.SourceIn + 0.02f, maxSrc));
        after.Speed = Math.Clamp((float)ClipSpeed, 0.1f, 8.0f);
        after.Loop = ClipLoop;
        after.Enabled = ClipEnabled;
        after.TargetFps = Math.Clamp((float)ClipTargetFps, 4f, 30f);
        after.ResolutionScale = Math.Clamp((float)(ClipScalePercent / 100.0), 0.15f, 1.0f);

        var cmd = GifClipManager.BuildEditClipCommand(description, clip, before, after);
        UndoStack.Execute(cmd);

        if (_activeAnimation != null && clip.TimelineEnd > _activeAnimation.Duration)
            _activeAnimation.Duration = clip.TimelineEnd;

        SelectedMediaClipRow.RefreshText();
        SyncSelectedClipInspector();
        AfterDocumentMutated(description);
    }

    partial void OnClipStartChanged(double value) => CommitClipInspectorEdit("Edit Clip Start");
    partial void OnClipDurationChanged(double value) => CommitClipInspectorEdit("Edit Clip Duration");
    partial void OnClipSourceInChanged(double value) => CommitClipInspectorEdit("Edit Clip Trim In");
    partial void OnClipSourceOutChanged(double value) => CommitClipInspectorEdit("Edit Clip Trim Out");
    partial void OnClipSpeedChanged(double value) => CommitClipInspectorEdit("Edit Clip Speed");
    partial void OnClipLoopChanged(bool value) => CommitClipInspectorEdit("Toggle Clip Loop");
    partial void OnClipEnabledChanged(bool value) => CommitClipInspectorEdit("Toggle Clip Enabled");
    partial void OnClipTargetFpsChanged(double value) => CommitClipInspectorEdit("Edit Clip Target FPS");
    partial void OnClipScalePercentChanged(double value) => CommitClipInspectorEdit("Edit Clip Scale");

    partial void OnClipBlendIndexChanged(int value)
    {
        if (_suppressClipInspectorSync || CurrentDocument == null || SelectedMediaClipRow == null) return;
        int sIdx = SelectedMediaClipRow.Clip.SlotIndex;
        if (sIdx < 0 || sIdx >= CurrentDocument.Slots.Count) return;
        var slot = CurrentDocument.Slots[sIdx];
        var newBlend = (SlotBlendMode)Math.Clamp(value, 0, 3);
        if (slot.BlendMode == newBlend) return;
        UndoStack.Execute(new EditSlotPropertiesCommand(slot, slot.Color, newBlend, slot.AttachmentName));
        AfterDocumentMutated($"Set Clip Blend Mode -> {newBlend}");
    }

    /// <summary>Adds GIFs and videos as timeline clips. Videos wait for FFmpeg when it has to be installed first.</summary>
    /// <returns>True when every file was added.</returns>
    public async Task<bool> ImportMediaClipsAsync(IReadOnlyList<string> paths)
    {
        var doc = CurrentDocument;
        var videos = paths.Where(FfmpegVideoService.IsVideoFile).ToList();
        bool all = true;
        foreach (string path in paths.Except(videos).Concat(videos))
        {
            if (doc == null || !ReferenceEquals(CurrentDocument, doc)) return false;
            if (path == videos.FirstOrDefault() && !UiTextures.EnsureFfmpeg(path,
                () => CanApplyImport(ReferenceEquals(CurrentDocument, doc)) ? ImportMediaClipsAsync(videos) : Task.CompletedTask)) return false;
            all &= await ImportMediaClipAsync(path);
        }
        return all;
    }

    private async Task<bool> ImportMediaClipAsync(string gifPath)
    {
        if (CurrentDocument == null || string.IsNullOrWhiteSpace(gifPath) || !File.Exists(gifPath))
            return false;

        // Ensure an active animation exists (create Anim_Loop if missing)
        var anim = _activeAnimation ?? CurrentDocument.FindAnimation("Anim_Loop") ?? CurrentDocument.Animations.FirstOrDefault();
        if (anim == null)
        {
            anim = new AnimationData { Name = "Anim_Loop", Duration = 3.0f };
            CurrentDocument.Animations.Add(anim);
            AnimationNames.Add(anim.Name);
            _activeAnimation = anim;
            SelectedAnimationName = anim.Name;
        }

        var doc = CurrentDocument;
        IsBusy = true;
        StatusText = $"Reading '{Path.GetFileName(gifPath)}'...";
        try
        {
            var source = await Task.Run(async () => FfmpegVideoService.IsVideoFile(gifPath)
                ? GifDecoder.Decode(await FfmpegVideoService.ConvertToAnimatedWebpAsync(gifPath), Path.GetFileName(gifPath))
                : GifDecoder.DecodeFile(gifPath));
            if (!CanApplyImport(ReferenceEquals(CurrentDocument, doc))) return false;
            UndoStack.Execute(GifClipManager.BuildAddGifLayerCommand(doc, anim.Name, source));
            var clip = doc.MediaClips[^1];

            RebuildFullRigAfterStructureEdit(
                clip.BoneIndex,
                $"Imported '{source.FileName}' ({source.Frames.Count}f · {source.Width}×{source.Height} · {source.TotalDurationSec:F2}s).");

            RefreshMediaClipsList();
            SelectedMediaClipRow = MediaClipsList.FirstOrDefault(r => ReferenceEquals(r.Clip, clip));
            SelectedInspectorTabIndex = 2; // Media tab
            SelectedMediaSubTabIndex = 0;  // GIF / Video Clips sub-view
            IsRigMode = false; // the clip only shows, and has a track, in Animate mode
            ShowTimelineDock = true;
            ShowToast(source.IsVideo ? "VIDEO IMPORTED" : "GIF IMPORTED", $"{source.FileName} ({source.Frames.Count}f @ {source.NativeFps:F0}fps)", ToastKind.Success, 2600);
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"Import failed: {ex.Message}";
            ShowToast("IMPORT FAILED", ex.Message, ToastKind.Warning, 3000);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void DeleteSelectedMediaClip()
    {
        if (SelectedMediaClipRow == null) return;
        DeleteMediaClip(SelectedMediaClipRow.Clip);
    }

    public void DeleteMediaClip(GifMediaClip clip)
    {
        if (CurrentDocument == null || clip == null) return;
        string name = clip.Name;
        var cmd = RigDeletionManager.BuildDeleteMediaClipCommand(CurrentDocument, clip);
        if (cmd == null) return;
        UndoStack.Execute(cmd);
        RebuildFullRigAfterStructureEdit(SelectedBone?.Index, $"Deleted clip '{name}'.");
        ShowToast("CLIP DELETED", name, ToastKind.Info, 1800);
    }
}
