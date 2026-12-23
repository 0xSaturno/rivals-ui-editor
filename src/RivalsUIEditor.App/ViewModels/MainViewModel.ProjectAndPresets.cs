using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RivalsUIEditor.App.Controls;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Export;
using RivalsUIEditor.Core.Models;
using Kari.UI.Controls;
using RivalsUIEditor.Core.Runtime;
using RivalsUIEditor.Core.Sources;

namespace RivalsUIEditor.App.ViewModels;

public enum ToastKind
{
    Info,
    Undo,
    Redo,
    Success,
    Warning
}

public sealed partial class CompositeLayerRowViewModel : ObservableObject
{
    private readonly Action _onVisibilityChanged;

    public string Role { get; }
    public string PackagePath { get; }
    public int SortOrder { get; }
    public bool IsBrokenLayer { get; }
    public bool IsActiveEditLayer { get; set; }
    public NameplateCatalogEntry? CatalogEntry { get; set; }
    public RigDocument? Document { get; set; }
    public RigState? RigState { get; set; }
    public AnimationData? ActiveAnimation { get; set; }

    [ObservableProperty] private bool _isVisible;
    [ObservableProperty] private string _statusBadge = "Idle";

    public string DisplayLabel => IsActiveEditLayer ? $"{Role} (Editing)" : Role;

    public CompositeLayerRowViewModel(
        string role,
        string packagePath,
        int sortOrder,
        bool isBrokenLayer,
        bool isActiveEditLayer,
        bool initialVisible,
        Action onVisibilityChanged)
    {
        Role = role;
        PackagePath = packagePath;
        SortOrder = sortOrder;
        IsBrokenLayer = isBrokenLayer;
        IsActiveEditLayer = isActiveEditLayer;
        _isVisible = initialVisible;
        _onVisibilityChanged = onVisibilityChanged;
    }

    partial void OnIsVisibleChanged(bool value) => _onVisibilityChanged();
}

public sealed partial class MainViewModel
{
    // =========================================================================
    // Global Floating Studio Toast Notification (Backed by Kari.UI KariToastHost)
    // =========================================================================

    public KariToastService ToastService { get; } = new();

    public void ShowToast(string badge, string message, ToastKind kind = ToastKind.Info, int durationMs = 2200)
    {
        var kariKind = kind switch
        {
            ToastKind.Undo => KariToastKind.Undo,
            ToastKind.Redo => KariToastKind.Redo,
            ToastKind.Success => KariToastKind.Success,
            ToastKind.Warning => KariToastKind.Warning,
            _ => KariToastKind.Info
        };
        ToastService.Show(badge, message, kariKind, durationMs);
    }

    // =========================================================================
    // Events to ViewportControl
    // =========================================================================

    public event Action<RigState?>? VanillaRigStateChanged;
    public event Action<ViewportCompareMode, float>? CompareStateChanged;
    public event Action<IReadOnlyList<(RigState Rig, bool BehindActive, bool IsBroken)>?>? CompositeLayersChanged;

    public bool IsActiveCompositeLayerBroken =>
        CompositeLayers.FirstOrDefault(l => l.IsActiveEditLayer)?.IsBrokenLayer ?? false;

    public IReadOnlyList<WidgetCompositeLayerExportInput> BuildWidgetCompositeExportInputs()
    {
        var list = new List<WidgetCompositeLayerExportInput>();
        foreach (var layer in CompositeLayers)
        {
            if (layer.IsActiveEditLayer || !layer.IsVisible || layer.RigState == null) continue;
            bool behind = layer.SortOrder < _activeCompositeSortOrder;
            list.Add(new WidgetCompositeLayerExportInput
            {
                Document = layer.RigState.Document,
                Animation = layer.RigState.Document.FindAnimation(SelectedAnimationName ?? "Anim_Loop")
                            ?? layer.RigState.Document.FindAnimation("Anim_Loop")
                            ?? layer.RigState.Document.Animations.FirstOrDefault(),
                BehindActive = behind,
                IsBroken = layer.IsBrokenLayer
            });
        }
        return list;
    }

    // =========================================================================
    // Feature 4: .ruiproj Project Workspaces + Live Vanilla vs. Edited Compare
    // =========================================================================

    private RigDocument? _vanillaDocument;
    private RigState? _vanillaRigState;

    [ObservableProperty] private string? _currentProjectPath;
    private bool _isSavingProject;

    public bool IsSavingProject => _isSavingProject;
    public bool HasUnsavedChanges => _isSavingProject || (CurrentDocument != null && UndoStack.IsDirty);

    /// <summary>Set by the window: asks to save unsaved changes, returns false to cancel the pending action.</summary>
    public Func<Task<bool>>? ConfirmUnsavedChanges { get; set; }

    private async Task<bool> CanReplaceDocumentAsync() =>
        !HasUnsavedChanges || ConfirmUnsavedChanges == null || await ConfirmUnsavedChanges();

    [ObservableProperty] private bool _hasVanillaSnapshot;
    [ObservableProperty] private int _compareModeIndex = 0; // 0=Off, 1=Split Wipe, 2=Onion Diff
    [ObservableProperty] private double _compareSplitRatio = 0.5;

    public bool IsCompareActive => CompareModeIndex != 0;
    public bool IsCompareSplit => CompareModeIndex == 1;
    public bool ShowCompareButton => HasVanillaSnapshot && (CanUndo || CanRedo || HasAnyMediaClips || IsCompareActive || !string.IsNullOrEmpty(CurrentProjectPath));
    public string CompareModeLabel => CompareModeIndex switch
    {
        1 => "Split",
        2 => "Onion",
        _ => "Compare"
    };

    partial void OnHasVanillaSnapshotChanged(bool value) => OnPropertyChanged(nameof(ShowCompareButton));
    partial void OnCurrentProjectPathChanged(string? value) => OnPropertyChanged(nameof(ShowCompareButton));

    partial void OnCompareModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsCompareActive));
        OnPropertyChanged(nameof(IsCompareSplit));
        OnPropertyChanged(nameof(ShowCompareButton));
        OnPropertyChanged(nameof(CompareModeLabel));
        PushCompareState();
        EvaluateVanillaAndCompositeAtCurrentTime(_exactAnimTime);
        ViewportRedrawRequested?.Invoke();
    }

    partial void OnCompareSplitRatioChanged(double value) => PushCompareState();

    private void PushCompareState()
    {
        var mode = CompareModeIndex switch
        {
            1 => ViewportCompareMode.SplitWipe,
            2 => ViewportCompareMode.OnionDiff,
            _ => ViewportCompareMode.Off
        };
        CompareStateChanged?.Invoke(mode, (float)Math.Clamp(CompareSplitRatio, 0.05, 0.95));
    }

    [RelayCommand]
    public void CycleCompareMode()
    {
        if (!HasVanillaSnapshot)
        {
            StatusText = "No vanilla reference snapshot available for comparison.";
            ShowToast("COMPARE", "No vanilla reference loaded", ToastKind.Warning, 2000);
            return;
        }
        CompareModeIndex = (CompareModeIndex + 1) % 3;
        StatusText = CompareModeIndex switch
        {
            1 => "Compare: Split Wipe — drag the cyan divider in the viewport to compare Vanilla vs. Edited.",
            2 => "Compare: Onion Diff — pink tint = Vanilla, full color = Edited.",
            _ => "Compare mode disabled."
        };
        ShowToast("COMPARE", CompareModeIndex switch
        {
            1 => "Split Wipe — drag cyan divider",
            2 => "Onion Diff — pink = Vanilla",
            _ => "Off"
        }, ToastKind.Info, 1800);
    }

    public void HandleViewportCompareSplitChanged(float ratio)
    {
        CompareSplitRatio = Math.Clamp(ratio, 0.05, 0.95);
    }

    private void SetVanillaSnapshot(RigDocument? vanillaDoc)
    {
        _vanillaDocument = vanillaDoc;
        _vanillaRigState = vanillaDoc != null ? new RigState(vanillaDoc) : null;
        HasVanillaSnapshot = _vanillaRigState != null;
        if (_vanillaRigState != null)
        {
            if (!string.IsNullOrEmpty(SelectedSkinName))
                _vanillaRigState.SetSkin(_vanillaDocument?.Skins.FirstOrDefault(s => s.Name == SelectedSkinName));
            EvaluateVanillaAtTime(_exactAnimTime);
        }
        VanillaRigStateChanged?.Invoke(_vanillaRigState);
        PushCompareState();
    }

    private void CaptureVanillaSnapshotAsync(RigDocument sourceDoc)
    {
        // Clone off the UI thread so switching assets stays instant
        _ = Task.Run(() =>
        {
            try
            {
                var cloned = ProjectWorkspace.CloneRigDocument(sourceDoc);
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(CurrentDocument, sourceDoc))
                        SetVanillaSnapshot(cloned);
                });
            }
            catch
            {
                // Non-fatal: compare simply stays unavailable
            }
        });
    }

    public async Task<bool> SaveProjectAsync(string filePath)
    {
        if (CurrentDocument == null)
        {
            StatusText = "Open an asset before saving a project.";
            return false;
        }
        if (_isSavingProject) return false;

        _isSavingProject = true;
        var doc = CurrentDocument;
        // Marked up front so edits made while the save is running still count as unsaved.
        UndoStack.MarkSaved();
        IsBusy = true;
        StatusText = $"Saving project {Path.GetFileName(filePath)}...";
        try
        {
            var state = new ProjectWorkspaceState
            {
                SelectedAnimationName = SelectedAnimationName,
                SelectedSkinName = SelectedSkinName,
                CurrentTime = _exactAnimTime,
                PlaybackSpeed = PlaybackSpeed,
                IsLooping = IsLooping,
                GhostingEnabled = GhostingEnabled,
                GhostBeforeCount = GhostBeforeCount,
                GhostAfterCount = GhostAfterCount,
                GhostStepFrames = GhostStepFrames
            };
            var vanilla = _vanillaDocument;
            // The user can keep editing while the file is written, so save a copy.
            var snapshot = ProjectWorkspace.CloneRigDocument(doc);
            await Task.Run(() => ProjectWorkspace.SaveProject(filePath, snapshot, vanilla, state));
            // Another document may have been opened while the save was running.
            if (ReferenceEquals(CurrentDocument, doc))
                CurrentProjectPath = filePath;
            StatusText = $"Saved project '{Path.GetFileName(filePath)}' (with{(vanilla != null ? "" : "out")} vanilla compare snapshot).";
            ShowToast("SAVED", Path.GetFileName(filePath), ToastKind.Success, 2600);
            return true;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(CurrentDocument, doc)) UndoStack.MarkDirty();
            StatusText = $"Project save failed: {ex.Message}";
            ShowToast("SAVE FAILED", ex.Message, ToastKind.Warning, 3200);
            return false;
        }
        finally
        {
            _isSavingProject = false;
            IsBusy = false;
        }
    }

    public async Task OpenProjectAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        int ticket = ++_openTicket;
        int revision = UndoStack.Revision;
        IsBusy = true;
        StatusText = $"Loading project {Path.GetFileName(filePath)}...";
        try
        {
            var loaded = await Task.Run(() => ProjectWorkspace.LoadProject(filePath));
            if (!await CanFinishOpenAsync(ticket, revision)) return;
            LoadDocumentIntoViewer(loaded.Document, providedVanilla: loaded.VanillaDocument);
            CurrentProjectPath = filePath;

            // Restore workspace playback & ghosting state
            if (!string.IsNullOrEmpty(loaded.State.SelectedSkinName) && SkinNames.Contains(loaded.State.SelectedSkinName))
                SelectedSkinName = loaded.State.SelectedSkinName;
            if (!string.IsNullOrEmpty(loaded.State.SelectedAnimationName) && AnimationNames.Contains(loaded.State.SelectedAnimationName))
                SelectedAnimationName = loaded.State.SelectedAnimationName;
            PlaybackSpeed = loaded.State.PlaybackSpeed > 0 ? loaded.State.PlaybackSpeed : 1.0;
            IsLooping = loaded.State.IsLooping;
            GhostingEnabled = loaded.State.GhostingEnabled;
            GhostBeforeCount = loaded.State.GhostBeforeCount;
            GhostAfterCount = loaded.State.GhostAfterCount;
            GhostStepFrames = loaded.State.GhostStepFrames;
            _exactAnimTime = Math.Clamp(loaded.State.CurrentTime, 0.0, AnimationDuration);
            _suppressTimeApply = true;
            CurrentTime = _exactAnimTime;
            _suppressTimeApply = false;
            EvaluatePoseAtCurrentTime();
            ViewportRedrawRequested?.Invoke();

            SelectedMainTabIndex = 1;
            StatusText = $"Opened project '{Path.GetFileName(filePath)}'.";
            ShowToast("OPENED", Path.GetFileName(filePath), ToastKind.Success, 2400);
        }
        catch (Exception ex)
        {
            StatusText = $"Failed to open project: {ex.Message}";
            ShowToast("OPEN FAILED", ex.Message, ToastKind.Warning, 3200);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // =========================================================================
    // Feature 5A: 3D Multi-Layer Composite Nameplate Preview
    // =========================================================================

    private CancellationTokenSource? _compositeLoadCts;
    private int _activeCompositeSortOrder = 10;

    public ObservableCollection<CompositeLayerRowViewModel> CompositeLayers { get; } = new();
    [ObservableProperty] private bool _hasCompositeGroup;
    [ObservableProperty] private string _compositeGroupTitle = string.Empty;
    [ObservableProperty] private bool _showBrokenCompositeLayer;

    partial void OnShowBrokenCompositeLayerChanged(bool value)
    {
        foreach (var layer in CompositeLayers)
        {
            if (layer.IsActiveEditLayer) continue;
            if (layer.IsBrokenLayer)
                layer.IsVisible = value;
            else if (layer.Role.StartsWith("Normal", StringComparison.OrdinalIgnoreCase))
                layer.IsVisible = !value;
        }
        PushCompositeLayersToViewport();
    }

    private void RefreshCompositeGroupForActiveDocument(RigDocument doc)
    {
        _compositeLoadCts?.Cancel();
        _compositeLoadCts = new CancellationTokenSource();
        CompositeLayers.Clear();
        HasCompositeGroup = false;
        CompositeGroupTitle = string.Empty;
        CompositeLayersChanged?.Invoke(null);

        string? activePkg = doc.UeMetadata?.SkeletonPackage;
        if (string.IsNullOrWhiteSpace(activePkg) || _activeSource is not GamePaksSource paksSource)
            return;

        var meta = paksSource.CatalogMetadata;
        var grp = meta?.TryGetCompositeGroupForPackage(activePkg, out _);
        if (grp == null || grp.Layers.Count < 2)
            return;

        HasCompositeGroup = true;
        CompositeGroupTitle = $"{grp.DisplayName} ({grp.Layers.Count} layers)";

        var byPkg = new Dictionary<string, NameplateCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _allCards)
            byPkg.TryAdd(c.Entry.SkeletonPath, c.Entry);

        // Deduplicate layers that share identical package paths (some 3D rows reuse Normal for Broken)
        var seenPkgs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeLayer = grp.Layers.FirstOrDefault(l => string.Equals(l.SkeletonPackagePath, activePkg, StringComparison.OrdinalIgnoreCase));
        _activeCompositeSortOrder = activeLayer?.SortOrder ?? 10;
        ShowBrokenCompositeLayer = activeLayer?.IsBrokenLayer ?? false;

        foreach (var layer in grp.Layers)
        {
            if (!seenPkgs.Add(layer.SkeletonPackagePath)) continue;
            bool isActive = string.Equals(layer.SkeletonPackagePath, activePkg, StringComparison.OrdinalIgnoreCase);
            bool initialVis = isActive || (!layer.IsBrokenLayer) || ShowBrokenCompositeLayer;
            if (!isActive && layer.IsBrokenLayer && !ShowBrokenCompositeLayer)
                initialVis = false;

            var row = new CompositeLayerRowViewModel(
                layer.Role,
                layer.SkeletonPackagePath,
                layer.SortOrder,
                layer.IsBrokenLayer,
                isActive,
                initialVis,
                PushCompositeLayersToViewport);

            if (byPkg.TryGetValue(layer.SkeletonPackagePath, out var entry))
                row.CatalogEntry = entry;
            row.StatusBadge = isActive ? "Active" : (row.CatalogEntry != null ? "Loading..." : "Missing");
            CompositeLayers.Add(row);
        }

        // Auto-load sibling layers asynchronously for immediate 3D composite preview
        var ct = _compositeLoadCts.Token;
        _ = LoadSiblingCompositeLayersAsync(paksSource, ct);
    }

    private async Task LoadSiblingCompositeLayersAsync(GamePaksSource source, CancellationToken ct)
    {
        var siblings = CompositeLayers.Where(l => !l.IsActiveEditLayer && l.CatalogEntry != null).ToList();
        foreach (var layer in siblings)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                var doc = await source.LoadNameplateAsync(layer.CatalogEntry!, maxTextureDimension: 0, ct);
                if (ct.IsCancellationRequested) return;
                var rigState = new RigState(doc);
                var anim = doc.Animations.FirstOrDefault(a => a.Name.Equals("Anim_Loop", StringComparison.OrdinalIgnoreCase))
                    ?? doc.Animations.FirstOrDefault();

                Dispatcher.UIThread.Post(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    layer.Document = doc;
                    layer.RigState = rigState;
                    layer.ActiveAnimation = anim;
                    layer.StatusBadge = "Ready";
                    EvaluateSingleCompositeLayer(layer, _exactAnimTime);
                    PushCompositeLayersToViewport();
                });
            }
            catch
            {
                Dispatcher.UIThread.Post(() => layer.StatusBadge = "Error");
            }
        }
    }

    private void PushCompositeLayersToViewport()
    {
        var list = new List<(RigState Rig, bool BehindActive, bool IsBroken)>();
        foreach (var layer in CompositeLayers)
        {
            if (layer.IsActiveEditLayer || !layer.IsVisible || layer.RigState == null) continue;
            bool behind = layer.SortOrder < _activeCompositeSortOrder;
            list.Add((layer.RigState, behind, layer.IsBrokenLayer));
        }
        CompositeLayersChanged?.Invoke(list);
        ViewportRedrawRequested?.Invoke();
    }

    [RelayCommand]
    public async Task SwitchCompositeEditLayerAsync(CompositeLayerRowViewModel? layer)
    {
        if (layer == null || layer.IsActiveEditLayer || layer.CatalogEntry == null) return;
        var card = _allCards.FirstOrDefault(c => string.Equals(c.Entry.SkeletonPath, layer.PackagePath, StringComparison.OrdinalIgnoreCase));
        if (card != null)
            await OpenCardAsync(card);
    }

    private void EvaluateVanillaAndCompositeAtCurrentTime(double timeSec)
    {
        if (CompareModeIndex != 0)
            EvaluateVanillaAtTime(timeSec);

        if (CompositeLayers.Count > 0)
        {
            foreach (var layer in CompositeLayers)
            {
                if (!layer.IsActiveEditLayer && layer.IsVisible && layer.RigState != null)
                    EvaluateSingleCompositeLayer(layer, timeSec);
            }
        }
    }

    private void EvaluateVanillaAtTime(double timeSec)
    {
        if (_vanillaRigState == null || _vanillaDocument == null) return;
        _vanillaRigState.SetToSetupPose();
        if (!IsRigMode)
        {
            var anim = !string.IsNullOrEmpty(SelectedAnimationName)
                ? _vanillaDocument.Animations.FirstOrDefault(a => string.Equals(a.Name, SelectedAnimationName, StringComparison.OrdinalIgnoreCase))
                : _vanillaDocument.Animations.FirstOrDefault();
            if (anim != null)
            {
                float fps = _vanillaDocument.Header.Fps > 0 ? _vanillaDocument.Header.Fps : 30f;
                float t = anim.Duration > 0.0001f ? (float)(timeSec % anim.Duration) : 0f;
                RigEvaluator.ApplyAnimation(_vanillaRigState, anim, t, stepped: IsSteppedPlayback, fps: fps);
            }
        }
        _vanillaRigState.UpdateWorldTransform(disableConstraints: DisableConstraints);
    }

    private void EvaluateSingleCompositeLayer(CompositeLayerRowViewModel layer, double timeSec)
    {
        if (layer.RigState == null) return;
        layer.RigState.SetToSetupPose();
        if (!IsRigMode && layer.ActiveAnimation != null)
        {
            float fps = layer.Document?.Header.Fps > 0 ? layer.Document.Header.Fps : 30f;
            float t = layer.ActiveAnimation.Duration > 0.0001f
                ? (float)(timeSec % layer.ActiveAnimation.Duration)
                : 0f;
            RigEvaluator.ApplyAnimation(layer.RigState, layer.ActiveAnimation, t, stepped: IsSteppedPlayback, fps: fps);
        }
        layer.RigState.UpdateWorldTransform(disableConstraints: DisableConstraints);
    }

    // =========================================================================
    // Feature 5B: Reusable Procedural Animation Presets
    // =========================================================================

    [ObservableProperty] private double _presetIntensity = 1.0;
    [ObservableProperty] private decimal? _presetCycles = 1m;
    [ObservableProperty] private bool _presetCascadeChildren = true;

    [RelayCommand]
    public void ApplyMotionPreset(string presetName)
    {
        if (CurrentDocument == null)
        {
            StatusText = "Open an asset before applying a motion preset.";
            return;
        }
        if (_activeAnimation == null)
        {
            _activeAnimation = CurrentDocument.Animations.FirstOrDefault();
            if (_activeAnimation == null)
            {
                _activeAnimation = new AnimationData { Name = "Anim_Loop", Duration = 3.0f };
                CurrentDocument.Animations.Add(_activeAnimation);
                AnimationNames.Add(_activeAnimation.Name);
                SelectedAnimationName = _activeAnimation.Name;
            }
        }
        if (!Enum.TryParse<MotionPresetKind>(presetName, ignoreCase: true, out var kind))
            return;

        if (IsRigMode) IsRigMode = false;

        var layer = AnimationPresets.CreateLayer(
            CurrentDocument,
            _activeAnimation,
            kind,
            SelectedBone?.Index ?? -1,
            SelectedSlot?.Index ?? -1,
            (float)PresetIntensity,
            (int)Math.Round(PresetCycles ?? 1m),
            PresetCascadeChildren,
            out string summary);

        if (layer == null)
        {
            StatusText = summary;
            ShowToast("PRESET", summary, ToastKind.Warning, 2400);
            return;
        }

        UndoStack.Execute(AnimationPresets.BuildAddLayerCommand(CurrentDocument, _activeAnimation, layer));
        AfterDocumentMutated(summary);
        SelectedMotionLayer = layer;
        ShowToast("PRESET", summary, ToastKind.Success, 2400);
    }

    // ---- Selected motion layer (edited from the timeline's motion track or the Tools panel) ----

    [ObservableProperty] private MotionLayer? _selectedMotionLayer;
    [ObservableProperty] private double _selectedLayerIntensity = 1.0;
    [ObservableProperty] private decimal? _selectedLayerCycles = 1m;
    [ObservableProperty] private bool _selectedLayerEnabled = true;
    [ObservableProperty] private bool _selectedLayerCascade = true;
    private bool _syncingMotionLayer;

    public bool HasSelectedMotionLayer => SelectedMotionLayer != null;
    public bool SelectedLayerIsSway => SelectedMotionLayer?.Kind == MotionPresetKind.HairCapeSway;
    public string SelectedMotionLayerTitle => SelectedMotionLayer is { } l && CurrentDocument != null
        ? $"{l.KindLabel} · {l.TargetName(CurrentDocument)}"
        : string.Empty;

    public event Action<MotionLayer?>? SelectedMotionLayerSyncRequested;

    partial void OnSelectedMotionLayerChanged(MotionLayer? value)
    {
        SyncSelectedMotionLayerFields();
        SelectedMotionLayerSyncRequested?.Invoke(value);
    }

    public void SelectMotionLayerFromTimeline(MotionLayer? layer)
    {
        if (ReferenceEquals(SelectedMotionLayer, layer)) SyncSelectedMotionLayerFields();
        else SelectedMotionLayer = layer;
    }

    /// <summary>Refreshes the editor fields from the layer (after undo, timeline drags, or selection).</summary>
    private void SyncSelectedMotionLayerFields()
    {
        if (SelectedMotionLayer != null && CurrentDocument?.MotionLayers.Contains(SelectedMotionLayer) != true)
        {
            SelectedMotionLayer = null; // re-enters through OnSelectedMotionLayerChanged
            return;
        }
        _syncingMotionLayer = true;
        if (SelectedMotionLayer is { } l)
        {
            SelectedLayerIntensity = l.Intensity;
            SelectedLayerCycles = l.Cycles;
            SelectedLayerEnabled = l.Enabled;
            SelectedLayerCascade = l.CascadeChildren;
        }
        _syncingMotionLayer = false;
        OnPropertyChanged(nameof(HasSelectedMotionLayer));
        OnPropertyChanged(nameof(SelectedLayerIsSway));
        OnPropertyChanged(nameof(SelectedMotionLayerTitle));
    }

    partial void OnSelectedLayerIntensityChanged(double value)
        => EditSelectedMotionLayer("Motion layer intensity", l => l.Intensity = (float)Math.Clamp(value, MotionLayer.MinIntensity, MotionLayer.MaxIntensity));

    partial void OnSelectedLayerCyclesChanged(decimal? value)
        => EditSelectedMotionLayer("Motion layer cycles", l => l.Cycles = Math.Clamp((int)Math.Round(value ?? 1m), 1, 64));

    partial void OnSelectedLayerEnabledChanged(bool value)
        => EditSelectedMotionLayer(value ? "Enable motion layer" : "Disable motion layer", l => l.Enabled = value);

    partial void OnSelectedLayerCascadeChanged(bool value)
        => EditSelectedMotionLayer("Motion layer cascade", l => l.CascadeChildren = value);

    private void EditSelectedMotionLayer(string description, Action<MotionLayer> apply)
    {
        if (_syncingMotionLayer || SelectedMotionLayer is not { } layer || CurrentDocument == null) return;
        var before = layer.Clone();
        apply(layer);
        UndoStack.Execute(AnimationPresets.BuildEditLayerCommand(description, _activeAnimation, layer, before), allowMerge: true);
        if (_activeAnimation != null) AnimationDuration = _activeAnimation.Duration;
        EvaluatePoseAtCurrentTime();
        ViewportRedrawRequested?.Invoke();
        TimelineContextRefreshRequested?.Invoke();
    }

    [RelayCommand]
    public void DeleteSelectedMotionLayer()
    {
        if (CurrentDocument == null || SelectedMotionLayer is not { } layer) return;
        UndoStack.Execute(AnimationPresets.BuildRemoveLayerCommand(CurrentDocument, _activeAnimation, layer));
        SelectedMotionLayer = null;
        AfterDocumentMutated($"Deleted {layer.KindLabel} motion layer.");
    }
}
