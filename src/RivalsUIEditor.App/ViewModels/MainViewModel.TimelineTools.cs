using System;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.App.ViewModels;

public sealed partial class MainViewModel
{
    public AnimationMixer Mixer { get; } = new();

    [ObservableProperty] private bool _mixerEnabled;
    [ObservableProperty] private string? _mixerAnimationName;
    [ObservableProperty] private double _mixerAlpha = 0.5;
    [ObservableProperty] private double _mixerSpeed = 1.0;
    [ObservableProperty] private int _mixerBlendIndex = 0; // 0=Replace, 1=Add, 2=First

    partial void OnMixerEnabledChanged(bool value) => SyncMixerTrack();
    partial void OnMixerAnimationNameChanged(string? value) => SyncMixerTrack();
    partial void OnMixerAlphaChanged(double value) => SyncMixerTrack();
    partial void OnMixerSpeedChanged(double value) => SyncMixerTrack();
    partial void OnMixerBlendIndexChanged(int value) => SyncMixerTrack();

    private void SyncMixerTrack()
    {
        if (Mixer.OverlayTracks.Count == 0) return;
        var tr = Mixer.OverlayTracks[0];
        tr.Enabled = MixerEnabled;
        tr.Alpha = (float)Math.Clamp(MixerAlpha, 0.0, 1.0);
        tr.Speed = (float)Math.Clamp(MixerSpeed, 0.1, 4.0);
        tr.Blend = MixerBlendIndex switch
        {
            1 => MixBlend.Add,
            2 => MixBlend.First,
            _ => MixBlend.Replace
        };
        tr.Animation = CurrentDocument != null && !string.IsNullOrEmpty(MixerAnimationName) && MixerAnimationName != "(Setup Pose)"
            ? CurrentDocument.FindAnimation(MixerAnimationName)
            : null;

        EvaluatePoseAtCurrentTime();
        ViewportRedrawRequested?.Invoke();
    }

    private void ResetMixerForDocument()
    {
        Mixer.ResetTimes();
        MixerEnabled = false;
        MixerAnimationName = CurrentDocument?.Animations.LastOrDefault()?.Name ?? "(Setup Pose)";
    }

    public bool ExportSpineJson(string outputPath)
    {
        if (CurrentDocument == null) return false;
        string json = SkelJsonWriter.Write(CurrentDocument, indented: true);
        File.WriteAllText(outputPath, json);
        StatusText = $"Exported Spine v4.0 JSON ({json.Length:N0} chars) to {outputPath}";
        return true;
    }

    [RelayCommand]
    public void CleanRedundantKeys()
    {
        if (_activeAnimation == null) return;
        var (removed, cmd) = AnimationCleanup.CleanRedundantBoneKeys(_activeAnimation);
        if (removed == 0 || cmd == null)
        {
            StatusText = "No redundant linear bone keyframes found to clean.";
            ShowToast("CLEAN KEYS", "No redundant linear keys found", ToastKind.Info, 1600);
            return;
        }
        UndoStack.Execute(cmd);
        AfterDocumentMutated($"Cleaned {removed} redundant bone keyframe(s) in '{_activeAnimation.Name}'.");
        ShowToast("CLEAN KEYS", $"Removed {removed} redundant key(s)", ToastKind.Success, 1800);
    }

    [RelayCommand]
    public void FreezeFrameZeroCleanStart()
    {
        if (CurrentDocument == null || _activeAnimation == null) return;
        var res = AnimationCleanup.BuildFreezeFrameZeroCommand(CurrentDocument, _activeAnimation);
        if (res.UndoCommand == null)
        {
            StatusText = $"'{_activeAnimation.Name}' is already cleanly frozen at Frame 0.";
            ShowToast("CLEAN START", "Already frozen at Frame 0", ToastKind.Info, 1700);
            return;
        }

        if (res.PreviousDuration > 0.01f)
            _workspaceScrubFloor = res.PreviousDuration;

        IsPlaying = false;
        UndoStack.Execute(res.UndoCommand);
        _suppressTimeApply = true;
        CurrentTime = 0.0;
        _exactAnimTime = 0.0;
        _suppressTimeApply = false;
        OnPropertyChanged(nameof(ScrubberDuration));

        string msg = $"Frozen {res.FrozenTracks} track(s) at Frame 0 (+{res.AddedFrameZeroKeys} added, -{res.RemovedKeys} cleared).";
        AfterDocumentMutated(msg);
        ShowToast("CLEAN START", $"Frozen {res.FrozenTracks} tracks at F0 (-{res.RemovedKeys} keys)", ToastKind.Success, 2500);
    }

    public void HandleDeformKeyCommitted(int slotIndex, MeshAttachment mesh, float[] frameVertices)
    {
        if (CurrentDocument == null || _activeAnimation == null) return;
        int skinIndex = 0;
        if (CurrentRigState?.ActiveSkin != null)
        {
            int idx = CurrentDocument.Skins.IndexOf(CurrentRigState.ActiveSkin);
            if (idx >= 0) skinIndex = idx;
        }

        float t = TimelineEditor.SnapToFrame((float)_exactAnimTime, CurrentDocument.Header.Fps);
        var cmd = DeformEditor.BuildUpsertDeformKeyCommand(CurrentDocument, _activeAnimation, skinIndex, slotIndex, mesh, t, frameVertices);
        UndoStack.Execute(cmd);
        AnimationDuration = _activeAnimation.Duration;
        EvaluatePoseAtCurrentTime();
        RefreshDiagnosticsAndFlipbooks();
        TimelineContextRefreshRequested?.Invoke();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Keyed mesh deform for '{mesh.Name}' at {t:F2}s.";
    }
}
