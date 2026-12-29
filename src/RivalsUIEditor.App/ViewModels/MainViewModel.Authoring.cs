using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RivalsUIEditor.App.Controls;
using RivalsUIEditor.App.Services;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.App.ViewModels;

public sealed partial class HistoryStepViewModel : ObservableObject
{
    [ObservableProperty] private string _text = "";
    [ObservableProperty] private bool _isUndone;
}

public sealed partial class MainViewModel
{
    public CommandStack UndoStack { get; } = new();

    public event Action<EditorMode, ViewportTool, TransformSpace>? AuthoringStateChanged;
    public event Action<bool, int, float>? AutoIkStateChanged;
    public event Action? TimelineContextRefreshRequested;
    public event Action<float>? TimelineTimeSyncRequested;

    // =========================================================================
    // Mode, Tool Palette & Undo/Redo State
    // =========================================================================

    [ObservableProperty] private bool _isRigMode; // false = Animate Mode, true = Rig Mode (Bind Pose)
    [ObservableProperty] private ViewportTool _activeTool = ViewportTool.Select;
    [ObservableProperty] private int _selectedSpaceIndex = 0; // 0=Parent, 1=Local, 2=World
    [ObservableProperty] private bool _boneCompensation;
    [ObservableProperty] private bool _imageCompensation;
    [ObservableProperty] private bool _autoKey = true;
    [ObservableProperty] private bool _autoIkEnabled;
    [ObservableProperty] private double _autoIkChainLength = 3.0;
    [ObservableProperty] private double _autoIkTolerance = 0.65;

    [ObservableProperty] private bool _showTimelineDock = true;
    [ObservableProperty] private int _timelineViewModeIndex = 0; // 0=Dopesheet, 1=CurveGraph
    [ObservableProperty] private bool _filterTimelineToSelectedBone;
    [ObservableProperty] private float _activeFps = 30f;
    [ObservableProperty] private float[]? _activeAnimationKeyTimes;

    public bool IsDopesheetView => TimelineViewModeIndex == 0;
    public bool IsCurveGraphView => TimelineViewModeIndex == 1;

    partial void OnTimelineViewModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsDopesheetView));
        OnPropertyChanged(nameof(IsCurveGraphView));
    }

    [ObservableProperty] private bool _canUndo;
    [ObservableProperty] private bool _canRedo;
    [ObservableProperty] private string _undoTooltip = "Undo (Ctrl+Z)";
    [ObservableProperty] private string _redoTooltip = "Redo (Ctrl+Y)";

    public EditorMode CurrentEditorMode => IsRigMode ? EditorMode.Rig : EditorMode.Animate;
    public TransformSpace CurrentTransformSpace => (TransformSpace)Math.Clamp(SelectedSpaceIndex, 0, 2);
    public bool IsAnimateMode => !IsRigMode;
    public bool ShowAutoIkParameters => IsAnimateMode && AutoIkEnabled;

    public bool IsSelectTool => ActiveTool == ViewportTool.Select;
    public bool IsTranslateTool => ActiveTool == ViewportTool.Translate;
    public bool IsRotateTool => ActiveTool == ViewportTool.Rotate;
    public bool IsScaleTool => ActiveTool == ViewportTool.Scale;
    public bool IsTransformTool => ActiveTool == ViewportTool.Transform;
    public bool IsShearTool => ActiveTool == ViewportTool.Shear;
    public bool IsMeasureTool => ActiveTool == ViewportTool.Measure;

    // =========================================================================
    // Numeric Transform Bar (Selected Bone)
    // =========================================================================

    private bool _suppressNumericSync;
    private readonly Dictionary<int, BonePose> _uncommittedAnimatePoses = new();

    [ObservableProperty] private bool _hasSelectedBone;
    [ObservableProperty] private bool _hasNumericTarget;
    [ObservableProperty] private string _selectedBoneHeader = "No bone selected";
    [ObservableProperty] private string _selectedBoneName = string.Empty;
    public bool CanRenameSelectedBone => SelectedBone != null && SelectedBone.Index > 0;
    [ObservableProperty] private double _boneX;
    [ObservableProperty] private double _boneY;
    [ObservableProperty] private double _boneRotation;
    [ObservableProperty] private double _boneScaleX = 1.0;
    [ObservableProperty] private double _boneScaleY = 1.0;
    [ObservableProperty] private double _boneShearX;
    [ObservableProperty] private double _boneShearY;
    [ObservableProperty] private double _boneLength;
    [ObservableProperty] private int _selectedBoneTransformModeIndex;

    [ObservableProperty] private KeyframeDotState _rotDotState;
    [ObservableProperty] private KeyframeDotState _transDotState;
    [ObservableProperty] private KeyframeDotState _scaleDotState;
    [ObservableProperty] private KeyframeDotState _shearDotState;
    [ObservableProperty] private KeyframeDotState _slotAttachmentDotState;
    [ObservableProperty] private KeyframeDotState _slotAlphaDotState;
    [ObservableProperty] private string _slotAttachmentHint = string.Empty;
    [ObservableProperty] private string _slotAlphaHint = string.Empty;

    // =========================================================================
    // Slot & Constraint Inspector Editing
    // =========================================================================

    private bool _suppressSlotSync;
    [ObservableProperty] private SlotRowViewModel? _selectedSlot;
    public List<SlotRowViewModel> SelectedSlots { get; } = new();
    public int SelectedSlotsCount => SelectedSlots.Count;
    public bool HasMultiSlotSelection => SelectedSlots.Count > 1;
    public bool CanEditSingleSlotAttachment => SelectedSlots.Count <= 1;
    public string LayerPropertiesTitle => SelectedSlots.Count > 1
        ? $"Layer Properties ({SelectedSlots.Count})"
        : "Layer Properties";
    public bool HasAnyHiddenSlots => Slots.Any(s => !s.IsVisible);
    public event Action<IReadOnlyList<int>>? SelectedSlotsSyncRequested;

    [ObservableProperty] private bool _hasSelectedSlot;
    [ObservableProperty] private string _selectedSlotName = string.Empty;
    [ObservableProperty] private int _selectedSlotBlendIndex;
    [ObservableProperty] private double _selectedSlotAlpha = 1.0;
    [ObservableProperty] private string _selectedSlotColorHex = "#FFFFFFFF";
    [ObservableProperty] private string? _selectedSlotAttachmentName;
    public ObservableCollection<string> SelectedSlotAttachments { get; } = new();

    private bool _suppressConstraintSync;
    [ObservableProperty] private ConstraintRowViewModel? _selectedConstraint;
    [ObservableProperty] private bool _hasSelectedConstraint;
    [ObservableProperty] private double _selectedConstraintMix = 1.0;
    [ObservableProperty] private string _selectedConstraintEditLabel = "";

    // =========================================================================
    // VFX Flipbooks
    // =========================================================================

    public ObservableCollection<FlipbookSequenceInfo> Flipbooks { get; } = new();

    [ObservableProperty] private double _flipbookImportFps = 30.0;
    [ObservableProperty] private string _flipbookPrefix = "vfx_custom";
    [ObservableProperty] private int _flipbookBlendIndex = 1; // Additive default

    public AnimationData? ActiveAnimation => _activeAnimation;

    private void WireAuthoringHooks()
    {
        UndoStack.Changed += () =>
        {
            CanUndo = UndoStack.CanUndo;
            CanRedo = UndoStack.CanRedo;
            UndoTooltip = UndoStack.UndoDescription != null ? $"Undo: {UndoStack.UndoDescription} (Ctrl+Z)" : "Undo (Ctrl+Z)";
            RedoTooltip = UndoStack.RedoDescription != null ? $"Redo: {UndoStack.RedoDescription} (Ctrl+Y)" : "Redo (Ctrl+Y)";
            OnPropertyChanged(nameof(ShowCompareButton));
            RefreshHistory();
        };
    }

    [ObservableProperty] private bool _showHistory;

    /// <summary>The state before the first step, then every step that can be undone or redone.</summary>
    public ObservableCollection<HistoryStepViewModel> HistorySteps { get; } = [new() { Text = "Start" }];

    /// <summary>The step the document is at. Setting it undoes or redoes everything in between.</summary>
    public int HistoryIndex
    {
        get => UndoStack.UndoCount;
        set
        {
            if (value < 0 || value >= HistorySteps.Count || value == UndoStack.UndoCount) return;
            ClearRigLiveDragBaseline(restore: true);
            UndoStack.GoTo(value);
            AfterDocumentMutated($"History: {HistorySteps[value].Text}");
        }
    }

    // Updates the rows in place, so the list keeps its focus and scroll position
    private void RefreshHistory()
    {
        int count = 1;
        foreach (var step in UndoStack.Steps)
        {
            if (count == HistorySteps.Count) HistorySteps.Add(new());
            HistorySteps[count++].Text = step.Description;
        }
        while (HistorySteps.Count > count) HistorySteps.RemoveAt(HistorySteps.Count - 1);
        for (int i = 0; i < count; i++)
            HistorySteps[i].IsUndone = i > UndoStack.UndoCount;
        OnPropertyChanged(nameof(HistoryIndex));
    }

    private void InitializeAuthoringForDocument()
    {
        ClearRigLiveDragBaseline(restore: false);
        UndoStack.Clear();
        _uncommittedAnimatePoses.Clear();
        SelectedSlot = Slots.FirstOrDefault();
        SelectedBone = Bones.FirstOrDefault();
        SelectedConstraint = Constraints.FirstOrDefault();
        RefreshMediaClipsList();
        RefreshDiagnosticsAndFlipbooks();
        PushAuthoringState();
        TimelineContextRefreshRequested?.Invoke();
    }

    private void PushAuthoringState()
    {
        AuthoringStateChanged?.Invoke(CurrentEditorMode, ActiveTool, CurrentTransformSpace);
        AutoIkStateChanged?.Invoke(AutoIkEnabled, Math.Clamp((int)Math.Round(AutoIkChainLength), 1, 8), Math.Clamp((float)AutoIkTolerance, 0.05f, 1.0f));
    }

    partial void OnAutoIkEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowAutoIkParameters));
        if (value && !IsRigMode)
        {
            if (ActiveTool is not (ViewportTool.Translate or ViewportTool.Transform))
                ActiveTool = ViewportTool.Translate;
            if (!ShowBones)
                ShowBones = true;
        }
        PushAuthoringState();
        ViewportRedrawRequested?.Invoke();
        int depth = Math.Clamp((int)Math.Round(AutoIkChainLength), 1, 8);
        StatusText = value
            ? $"Auto-IK Chain Pose ON (Depth {depth}, Tolerance {AutoIkTolerance:0.00}) — drag any bone to pose its parent chain."
            : "Auto-IK Chain Pose OFF — single-bone transform active.";
        ShowToast("AUTO-IK", value ? $"Chain Pose ON (Depth {depth}, Tol {AutoIkTolerance:0.00})" : "Chain Pose OFF", ToastKind.Info, 1700);
    }

    partial void OnAutoIkChainLengthChanged(double value)
    {
        double clamped = Math.Clamp(Math.Round(value), 1.0, 8.0);
        if (Math.Abs(clamped - value) > 1e-6)
        {
            AutoIkChainLength = clamped;
            return;
        }
        PushAuthoringState();
        ViewportRedrawRequested?.Invoke();
    }

    partial void OnAutoIkToleranceChanged(double value)
    {
        double clamped = Math.Clamp(Math.Round(value, 2), 0.05, 1.0);
        if (Math.Abs(clamped - value) > 1e-6)
        {
            AutoIkTolerance = clamped;
            return;
        }
        PushAuthoringState();
        ViewportRedrawRequested?.Invoke();
    }

    [RelayCommand]
    public void ToggleAutoIk()
    {
        if (IsRigMode)
        {
            ShowToast("AUTO-IK", "Available in Animate Mode", ToastKind.Warning, 1600);
            return;
        }
        AutoIkEnabled = !AutoIkEnabled;
    }

    partial void OnBoneCompensationChanged(bool value)
    {
        ClearRigLiveDragBaseline(restore: true);
    }

    partial void OnImageCompensationChanged(bool value)
    {
        ClearRigLiveDragBaseline(restore: true);
        StatusText = value
            ? "Image Compensation ON — move, rotate, or scale bones in Rig Mode without moving attached images or meshes."
            : "Image Compensation OFF — attached images and meshes follow their bones normally.";
        ShowToast("IMAGE COMP", value ? "ON — artwork pinned in Rig Mode" : "OFF — artwork follows bones", ToastKind.Info, 1700);
    }

    partial void OnIsRigModeChanged(bool value)
    {
        ClearRigLiveDragBaseline(restore: true);
        if (SelectedBone == null) TargetSelectedImage();
        OnPropertyChanged(nameof(IsAnimateMode));
        OnPropertyChanged(nameof(ShowAutoIkParameters));
        UpdatePlateOutlineFits();
        _uncommittedAnimatePoses.Clear();
        if (value)
        {
            IsPlaying = false;
            ShowBones = true;
        }
        EvaluatePoseAtCurrentTime();
        SyncSelectedBoneInspector();
        PushAuthoringState();
        ViewportRedrawRequested?.Invoke();
        StatusText = value
            ? "Switched to RIG MODE — edits change the setup pose (Ctrl+Tab to return)."
            : "Switched to ANIMATE MODE — edits pose & keyframes at current time.";
        ShowToast("MODE", value ? "Rig Mode (Setup Pose)" : "Animate Mode", ToastKind.Info, 1700);
    }

    partial void OnActiveToolChanged(ViewportTool value)
    {
        OnPropertyChanged(nameof(IsSelectTool));
        OnPropertyChanged(nameof(IsTranslateTool));
        OnPropertyChanged(nameof(IsRotateTool));
        OnPropertyChanged(nameof(IsScaleTool));
        OnPropertyChanged(nameof(IsTransformTool));
        OnPropertyChanged(nameof(IsShearTool));
        OnPropertyChanged(nameof(IsMeasureTool));
        if (value == ViewportTool.Measure) StatusText = "Drag to measure. Hold Alt to snap to layers, Shift for 45° steps. Drag an end to adjust it. The line stays until you click its ×.";
        if (SelectedBone == null) TargetSelectedImage();
        NotifyMeshAndWeightToolFlags();
        if (value is ViewportTool.Translate or ViewportTool.Rotate or ViewportTool.Scale or ViewportTool.Transform or ViewportTool.Shear or ViewportTool.CreateBone && !ShowBones)
            ShowBones = true;
        PushAuthoringState();
    }

    partial void OnSelectedSpaceIndexChanged(int value) => PushAuthoringState();
    partial void OnFilterTimelineToSelectedBoneChanged(bool value) => TimelineContextRefreshRequested?.Invoke();

    [RelayCommand]
    public void ToggleEditorMode() => IsRigMode = !IsRigMode;

    [RelayCommand]
    public void SetEditorMode(string mode)
    {
        if (string.Equals(mode, "Rig", StringComparison.OrdinalIgnoreCase))
            IsRigMode = true;
        else if (string.Equals(mode, "Animate", StringComparison.OrdinalIgnoreCase))
            IsRigMode = false;
    }

    [RelayCommand]
    public void SetTool(string toolName)
    {
        if (Enum.TryParse<ViewportTool>(toolName, ignoreCase: true, out var tool))
        {
            if (ActiveTool == tool) NotifyMeshAndWeightToolFlags(); // picked again, maybe after leaving Rig mode
            ActiveTool = tool;
        }
    }

    [RelayCommand]
    public void Undo()
    {
        ClearRigLiveDragBaseline(restore: true);
        if (!UndoStack.Undo())
        {
            ShowToast("UNDO", "Nothing to undo", ToastKind.Info, 1400);
            return;
        }
        string desc = UndoStack.RedoDescription ?? "Last action";
        AfterDocumentMutated($"Undid: {desc}");
        ShowToast("UNDONE", desc, ToastKind.Undo, 2200);
    }

    [RelayCommand]
    public void Redo()
    {
        ClearRigLiveDragBaseline(restore: true);
        if (!UndoStack.Redo())
        {
            ShowToast("REDO", "Nothing to redo", ToastKind.Info, 1400);
            return;
        }
        string desc = UndoStack.UndoDescription ?? "Last action";
        AfterDocumentMutated($"Redid: {desc}");
        ShowToast("REDONE", desc, ToastKind.Redo, 2200);
    }

    private void AfterDocumentMutated(string status)
    {
        _uncommittedAnimatePoses.Clear();
        SyncSelectedMotionLayerFields();
        if (CurrentDocument != null)
        {
            bool slotOrderChanged = false;
            if (CurrentRigState != null && CurrentRigState.Slots.Length == CurrentDocument.Slots.Count)
            {
                for (int i = 0; i < CurrentDocument.Slots.Count; i++)
                {
                    if (!ReferenceEquals(CurrentRigState.Slots[i].Data, CurrentDocument.Slots[i]))
                    {
                        slotOrderChanged = true;
                        break;
                    }
                }
            }

            bool boneHierarchyChanged = false;
            if (CurrentRigState != null && CurrentRigState.Bones.Length == CurrentDocument.Bones.Count)
            {
                for (int i = 0; i < CurrentDocument.Bones.Count; i++)
                {
                    if (!ReferenceEquals(CurrentRigState.Bones[i].Data, CurrentDocument.Bones[i]) ||
                        (CurrentRigState.Bones[i].Parent?.Data.Index ?? -1) != CurrentDocument.Bones[i].ParentIndex)
                    {
                        boneHierarchyChanged = true;
                        break;
                    }
                }
            }

            bool structuralChange =
                CurrentRigState == null ||
                slotOrderChanged ||
                boneHierarchyChanged ||
                CurrentRigState.Bones.Length != CurrentDocument.Bones.Count ||
                CurrentRigState.Slots.Length != CurrentDocument.Slots.Count ||
                CurrentRigState.IkConstraints.Length != CurrentDocument.IkConstraints.Count ||
                CurrentRigState.TransformConstraints.Length != CurrentDocument.TransformConstraints.Count ||
                CurrentRigState.PathConstraints.Length != CurrentDocument.PathConstraints.Count ||
                (_activeAnimation != null && !CurrentDocument.Animations.Contains(_activeAnimation)) ||
                !AtlasRowsMatchDocument();

            if (structuralChange)
            {
                RebuildFullRigAfterStructureEdit(SelectedBone?.Index, status);
                return;
            }
            if (CurrentRigState != null)
            {
                foreach (var s in CurrentRigState.Slots)
                    s.Visible = !s.Data.IsHidden;
            }
            for (int i = 0; i < Bones.Count && i < CurrentDocument.Bones.Count; i++)
                Bones[i].RefreshName(CurrentDocument.Bones[i].Name);
            RebuildSlotsListPreservingSelection();
            foreach (var row in Slots)
                row.NotifyNameChanged();
            RebuildConstraintsSummary();
            AnimationDuration = _activeAnimation?.Duration ?? 0.0;
        }
        EvaluatePoseAtCurrentTime();
        SyncSelectedBoneInspector();
        SyncSelectedSlotInspector();
        SyncMeshAndWeightsInspector();
        RefreshAtlasPagesDisplay();
        RefreshMediaClipsList();
        RefreshDiagnosticsAndFlipbooks();
        TimelineContextRefreshRequested?.Invoke();
        ViewportRedrawRequested?.Invoke();
        StatusText = status;
    }

    // =========================================================================
    // Viewport Bone Picking & Live Gizmo Dragging
    // =========================================================================

    public void SelectBoneByIndex(int boneIndex)
    {
        if (boneIndex < 0 || boneIndex >= Bones.Count) return;
        SelectedBone = Bones[boneIndex];
    }

    private sealed class RigLiveDragBaseline
    {
        public RigDocument Document { get; }
        public BonePose[] StartBonePoses { get; }
        public RigState BeforeRig { get; }
        public RigState ScratchAfterRig { get; }
        public ImageCompensationDelta? ActiveImageDelta { get; set; }

        public RigLiveDragBaseline(RigDocument doc)
        {
            Document = doc;
            StartBonePoses = new BonePose[doc.Bones.Count];
            for (int i = 0; i < doc.Bones.Count; i++)
                StartBonePoses[i] = BonePose.FromData(doc.Bones[i]);

            BeforeRig = new RigState(doc);
            BeforeRig.SetToSetupPose();
            BeforeRig.UpdateWorldTransform(disableConstraints: true);

            ScratchAfterRig = new RigState(doc);
        }

        public void Restore()
        {
            ActiveImageDelta?.ApplyBefore();
            ActiveImageDelta = null;
            int count = Math.Min(StartBonePoses.Length, Document.Bones.Count);
            for (int i = 0; i < count; i++)
                StartBonePoses[i].ApplyToData(Document.Bones[i]);
        }
    }

    private RigLiveDragBaseline? _rigLiveDragBaseline;

    private void ClearRigLiveDragBaseline(bool restore)
    {
        if (_rigLiveDragBaseline == null) return;
        if (restore)
            _rigLiveDragBaseline.Restore();
        _rigLiveDragBaseline = null;
    }

    private RigLiveDragBaseline EnsureRigLiveDragBaseline(RigDocument doc)
    {
        if (_rigLiveDragBaseline == null ||
            !ReferenceEquals(_rigLiveDragBaseline.Document, doc) ||
            _rigLiveDragBaseline.StartBonePoses.Length != doc.Bones.Count)
        {
            _rigLiveDragBaseline = new RigLiveDragBaseline(doc);
        }
        return _rigLiveDragBaseline;
    }

    public void HandleViewportBoneDragUpdated(int boneIndex, BonePose newPose)
    {
        if (CurrentDocument == null || CurrentRigState == null) return;
        if (boneIndex < 0 || boneIndex >= CurrentRigState.Bones.Length) return;

        IsPlaying = false;
        if (IsRigMode)
        {
            if (BoneCompensation || ImageCompensation)
            {
                var baseline = EnsureRigLiveDragBaseline(CurrentDocument);
                baseline.Restore();

                var startPose = baseline.StartBonePoses[boneIndex];
                var entries = BoneCompensationHelper.ComputeBoneEditWithCompensation(
                    CurrentDocument, boneIndex, startPose, newPose, BoneCompensation);

                foreach (var (idx, _, after) in entries)
                    if (idx >= 0 && idx < CurrentDocument.Bones.Count)
                        after.ApplyToData(CurrentDocument.Bones[idx]);

                if (ImageCompensation)
                {
                    baseline.ScratchAfterRig.SetToSetupPose();
                    baseline.ScratchAfterRig.UpdateWorldTransform(disableConstraints: true);
                    var delta = ImageCompensationHelper.ComputeImageCompensation(
                        CurrentDocument, baseline.BeforeRig, baseline.ScratchAfterRig);
                    if (!delta.IsEmpty)
                    {
                        delta.ApplyAfter();
                        baseline.ActiveImageDelta = delta;
                    }
                }
            }
            else
            {
                ClearRigLiveDragBaseline(restore: false);
                newPose.ApplyToData(CurrentDocument.Bones[boneIndex]);
            }
            EvaluatePoseAtCurrentTime();
        }
        else
        {
            _uncommittedAnimatePoses[boneIndex] = newPose;
            ApplyUncommittedPosesAndUpdate();
        }

        if (SelectedBone?.Index == boneIndex)
            SyncSelectedBoneInspector();
        ViewportRedrawRequested?.Invoke();
    }

    public void HandleViewportBoneDragCommitted(int boneIndex, BonePose startPose, BonePose finalPose)
    {
        if (CurrentDocument == null || CurrentRigState == null) return;
        if (boneIndex < 0 || boneIndex >= CurrentDocument.Bones.Count) return;

        if (IsRigMode)
        {
            ClearRigLiveDragBaseline(restore: true);
            if (finalPose == startPose)
            {
                EvaluatePoseAtCurrentTime();
                SyncSelectedBoneInspector();
                ViewportRedrawRequested?.Invoke();
                return;
            }

            // Restore startPose before computing compensation delta cleanly
            startPose.ApplyToData(CurrentDocument.Bones[boneIndex]);
            var entries = BoneCompensationHelper.ComputeBoneEditWithCompensation(
                CurrentDocument, boneIndex, startPose, finalPose, BoneCompensation);
            var imgDelta = ImageCompensation
                ? ImageCompensationHelper.ComputeImageCompensation(CurrentDocument, entries)
                : null;
            var cmd = new EditBoneBindPoseCommand(
                $"Transform Bone '{CurrentDocument.Bones[boneIndex].Name}'",
                CurrentDocument,
                entries,
                imgDelta);
            UndoStack.Execute(cmd);
            EvaluatePoseAtCurrentTime();
            SyncSelectedBoneInspector();
            RefreshDiagnosticsAndFlipbooks();
            ViewportRedrawRequested?.Invoke();

            var compNotes = new List<string>(2);
            if (BoneCompensation && entries.Count > 1)
                compNotes.Add($"{entries.Count - 1} child bone(s)");
            if (imgDelta is { IsEmpty: false })
                compNotes.Add($"{imgDelta.TotalCount} attachment(s)");
            StatusText = $"Updated bind pose of '{CurrentDocument.Bones[boneIndex].Name}'" +
                         (compNotes.Count > 0 ? $" (compensated {string.Join(", ", compNotes)})." : ".");
        }
        else
        {
            if (finalPose == startPose) return;

            _uncommittedAnimatePoses[boneIndex] = finalPose;
            ApplyUncommittedPosesAndUpdate();

            if (AutoKey && _activeAnimation != null)
            {
                KeyBoneChangedChannels(boneIndex, startPose, finalPose);
            }
            else
            {
                SyncSelectedBoneInspector();
                StatusText = $"Posed '{CurrentDocument.Bones[boneIndex].Name}' (press K to key).";
            }
            ViewportRedrawRequested?.Invoke();
        }
    }

    public void HandleViewportMultiBoneDragUpdated(IReadOnlyDictionary<int, BonePose> poses)
    {
        if (CurrentDocument == null || CurrentRigState == null || poses.Count == 0) return;
        IsPlaying = false;

        if (IsRigMode)
        {
            if (BoneCompensation || ImageCompensation)
            {
                var baseline = EnsureRigLiveDragBaseline(CurrentDocument);
                baseline.Restore();

                var edits = new List<(int BoneIndex, BonePose Before, BonePose After)>(poses.Count);
                foreach (var kv in poses)
                {
                    if (kv.Key >= 0 && kv.Key < CurrentDocument.Bones.Count)
                        edits.Add((kv.Key, baseline.StartBonePoses[kv.Key], kv.Value));
                }

                var entries = BoneCompensationHelper.ComputeMultiBoneEditWithCompensation(
                    CurrentDocument, edits, BoneCompensation);
                foreach (var (idx, _, after) in entries)
                    if (idx >= 0 && idx < CurrentDocument.Bones.Count)
                        after.ApplyToData(CurrentDocument.Bones[idx]);

                if (ImageCompensation)
                {
                    baseline.ScratchAfterRig.SetToSetupPose();
                    baseline.ScratchAfterRig.UpdateWorldTransform(disableConstraints: true);
                    var delta = ImageCompensationHelper.ComputeImageCompensation(
                        CurrentDocument, baseline.BeforeRig, baseline.ScratchAfterRig);
                    if (!delta.IsEmpty)
                    {
                        delta.ApplyAfter();
                        baseline.ActiveImageDelta = delta;
                    }
                }
            }
            else
            {
                ClearRigLiveDragBaseline(restore: false);
                foreach (var kv in poses)
                {
                    if (kv.Key >= 0 && kv.Key < CurrentDocument.Bones.Count)
                        kv.Value.ApplyToData(CurrentDocument.Bones[kv.Key]);
                }
            }
            EvaluatePoseAtCurrentTime();
        }
        else
        {
            foreach (var kv in poses)
            {
                if (kv.Key >= 0 && kv.Key < CurrentRigState.Bones.Length)
                    _uncommittedAnimatePoses[kv.Key] = kv.Value;
            }
            ApplyUncommittedPosesAndUpdate();
        }

        SyncSelectedBoneInspector();
        ViewportRedrawRequested?.Invoke();
    }

    public void HandleViewportMultiBoneDragCommitted(
        IReadOnlyDictionary<int, BonePose> startPoses,
        IReadOnlyDictionary<int, BonePose> finalPoses,
        string actionLabel)
    {
        if (CurrentDocument == null || CurrentRigState == null || finalPoses.Count == 0)
        {
            ClearRigLiveDragBaseline(restore: true);
            return;
        }

        if (IsRigMode)
            ClearRigLiveDragBaseline(restore: true);

        var changedBones = new List<(int BoneIndex, BonePose Before, BonePose After)>();
        foreach (var kv in finalPoses)
        {
            if (kv.Key < 0 || kv.Key >= CurrentDocument.Bones.Count) continue;
            if (!startPoses.TryGetValue(kv.Key, out var before)) continue;
            if (kv.Value == before) continue;
            changedBones.Add((kv.Key, before, kv.Value));
        }

        if (changedBones.Count == 0)
        {
            if (IsRigMode)
            {
                EvaluatePoseAtCurrentTime();
                SyncSelectedBoneInspector();
                ViewportRedrawRequested?.Invoke();
            }
            return;
        }

        if (IsRigMode)
        {
            // Restore start poses cleanly before building the atomic bind-pose command
            foreach (var (bIdx, before, _) in changedBones)
                before.ApplyToData(CurrentDocument.Bones[bIdx]);

            var allEntries = BoneCompensationHelper.ComputeMultiBoneEditWithCompensation(
                CurrentDocument, changedBones, BoneCompensation);
            var imgDelta = ImageCompensation
                ? ImageCompensationHelper.ComputeImageCompensation(CurrentDocument, allEntries)
                : null;

            var cmd = new EditBoneBindPoseCommand(
                $"{actionLabel} ({changedBones.Count} bones)",
                CurrentDocument,
                allEntries,
                imgDelta);
            UndoStack.Execute(cmd);
            EvaluatePoseAtCurrentTime();
            SyncSelectedBoneInspector();
            RefreshDiagnosticsAndFlipbooks();
            ViewportRedrawRequested?.Invoke();

            var compNotes = new List<string>(2);
            if (BoneCompensation && allEntries.Count > changedBones.Count)
                compNotes.Add($"{allEntries.Count - changedBones.Count} child bone(s)");
            if (imgDelta is { IsEmpty: false })
                compNotes.Add($"{imgDelta.TotalCount} attachment(s)");
            StatusText = $"{actionLabel}: updated bind pose of {changedBones.Count} bone(s)" +
                         (compNotes.Count > 0 ? $" (compensated {string.Join(", ", compNotes)})." : ".");
        }
        else
        {
            foreach (var (bIdx, _, after) in changedBones)
                _uncommittedAnimatePoses[bIdx] = after;
            ApplyUncommittedPosesAndUpdate();

            if (AutoKey && _activeAnimation != null)
            {
                float t = TimelineEditor.SnapToFrame((float)_exactAnimTime, CurrentDocument.Header.Fps > 0 ? CurrentDocument.Header.Fps : 30f);
                var cmds = new List<IEditorCommand>();
                foreach (var (bIdx, before, after) in changedBones)
                {
                    var bone = CurrentRigState.Bones[bIdx];
                    if (MathF.Abs(after.Rotation - before.Rotation) > 1e-4f)
                        cmds.Add(BuildBoneKeyCommand(bone, BoneTimelineKind.Rotate, t));
                    if (MathF.Abs(after.X - before.X) > 1e-4f || MathF.Abs(after.Y - before.Y) > 1e-4f)
                        cmds.Add(BuildBoneKeyCommand(bone, BoneTimelineKind.Translate, t));
                    if (MathF.Abs(after.ScaleX - before.ScaleX) > 1e-4f || MathF.Abs(after.ScaleY - before.ScaleY) > 1e-4f)
                        cmds.Add(BuildBoneKeyCommand(bone, BoneTimelineKind.Scale, t));
                    if (MathF.Abs(after.ShearX - before.ShearX) > 1e-4f || MathF.Abs(after.ShearY - before.ShearY) > 1e-4f)
                        cmds.Add(BuildBoneKeyCommand(bone, BoneTimelineKind.Shear, t));
                }

                if (cmds.Count > 0)
                {
                    IEditorCommand batch = cmds.Count == 1
                        ? cmds[0]
                        : new CompositeCommand($"{actionLabel} at {t:F2}s", cmds);
                    UndoStack.Execute(batch);
                    foreach (var (bIdx, _, _) in changedBones)
                        _uncommittedAnimatePoses.Remove(bIdx);
                    AnimationDuration = _activeAnimation.Duration;
                    EvaluatePoseAtCurrentTime();
                    SyncSelectedBoneInspector();
                    RefreshDiagnosticsAndFlipbooks();
                    TimelineContextRefreshRequested?.Invoke();
                    StatusText = $"{actionLabel} & keyed {changedBones.Count} bone(s) at {t:F2}s.";
                }
            }
            else
            {
                SyncSelectedBoneInspector();
                StatusText = $"{actionLabel}: posed {changedBones.Count} bone(s) (press K to key).";
            }

            ViewportRedrawRequested?.Invoke();
        }
    }

    public void HandleViewportChainPoseUpdated(int effectorBoneIndex, IReadOnlyDictionary<int, BonePose> solvedPoses)
    {
        if (CurrentDocument == null || CurrentRigState == null || IsRigMode) return;
        IsPlaying = false;
        foreach (var kv in solvedPoses)
        {
            if (kv.Key >= 0 && kv.Key < CurrentRigState.Bones.Length)
                _uncommittedAnimatePoses[kv.Key] = kv.Value;
        }
        ApplyUncommittedPosesAndUpdate();
        SyncSelectedBoneInspector();
        ViewportRedrawRequested?.Invoke();
    }

    public void HandleViewportChainPoseCommitted(
        int effectorBoneIndex,
        IReadOnlyDictionary<int, BonePose> startPoses,
        IReadOnlyDictionary<int, BonePose> finalPoses)
    {
        if (CurrentDocument == null || CurrentRigState == null || IsRigMode) return;
        if (effectorBoneIndex < 0 || effectorBoneIndex >= CurrentRigState.Bones.Length) return;

        var changedIndices = new List<int>(finalPoses.Count);
        foreach (var kv in finalPoses)
        {
            if (kv.Key < 0 || kv.Key >= CurrentRigState.Bones.Length) continue;
            if (startPoses.TryGetValue(kv.Key, out var before) &&
                MathF.Abs(kv.Value.Rotation - before.Rotation) <= 1e-4f)
                continue;

            _uncommittedAnimatePoses[kv.Key] = kv.Value;
            changedIndices.Add(kv.Key);
        }

        if (changedIndices.Count == 0) return;

        ApplyUncommittedPosesAndUpdate();
        string effectorName = CurrentDocument.Bones[effectorBoneIndex].Name;

        if (AutoKey && _activeAnimation != null)
        {
            float t = TimelineEditor.SnapToFrame((float)_exactAnimTime, CurrentDocument.Header.Fps > 0 ? CurrentDocument.Header.Fps : 30f);
            var cmds = new List<IEditorCommand>(changedIndices.Count);
            foreach (int bIdx in changedIndices)
            {
                var bone = CurrentRigState.Bones[bIdx];
                cmds.Add(BuildBoneKeyCommand(bone, BoneTimelineKind.Rotate, t));
            }

            IEditorCommand batch = cmds.Count == 1
                ? cmds[0]
                : new CompositeCommand($"Auto-IK Pose '{effectorName}' ({cmds.Count} bones) at {t:F2}s", cmds);

            UndoStack.Execute(batch);
            foreach (int bIdx in changedIndices)
                _uncommittedAnimatePoses.Remove(bIdx);

            AnimationDuration = _activeAnimation.Duration;
            EvaluatePoseAtCurrentTime();
            SyncSelectedBoneInspector();
            RefreshDiagnosticsAndFlipbooks();
            TimelineContextRefreshRequested?.Invoke();
            StatusText = $"Auto-IK posed & keyed {cmds.Count} bone(s) via '{effectorName}' at {t:F2}s.";
            ShowToast("AUTO-IK", $"Posed & keyed {cmds.Count}-bone chain", ToastKind.Success, 1800);
        }
        else
        {
            SyncSelectedBoneInspector();
            StatusText = $"Auto-IK posed {changedIndices.Count} bone(s) via '{effectorName}' (press K to key).";
            ShowToast("AUTO-IK", $"Posed {changedIndices.Count}-bone chain (K to key)", ToastKind.Info, 1800);
        }

        ViewportRedrawRequested?.Invoke();
    }

    public void HandleTimelineMutationCommitted(
        BoneTimeline timeline,
        bool wasPresent,
        BoneTimelineSnapshot before,
        BoneTimelineSnapshot after,
        string description)
    {
        if (_activeAnimation == null) return;
        var cmd = new BoneTimelineMutationCommand(description, _activeAnimation, timeline, wasPresent, before, after);
        UndoStack.PushAlreadyExecuted(cmd);
        AnimationDuration = _activeAnimation.Duration;
        EvaluatePoseAtCurrentTime();
        SyncSelectedBoneInspector();
        SyncSelectedSlotInspector();
        RefreshDiagnosticsAndFlipbooks();
        ViewportRedrawRequested?.Invoke();
        StatusText = description;
    }

    public void HandleTimelineBatchMutationCommitted(IEditorCommand alreadyExecutedCommand, string description, bool toast = true)
    {
        if (_activeAnimation == null) return;
        UndoStack.PushAlreadyExecuted(alreadyExecutedCommand);
        AnimationDuration = _activeAnimation.Duration;
        EvaluatePoseAtCurrentTime();
        SyncSelectedBoneInspector();
        SyncSelectedSlotInspector();
        RefreshDiagnosticsAndFlipbooks();
        ViewportRedrawRequested?.Invoke();
        StatusText = description;
        if (toast) ShowToast("TIMELINE", description, ToastKind.Success, 1800);
    }

    public void HandleTimelineLiveUpdated()
    {
        if (_activeAnimation != null)
            AnimationDuration = _activeAnimation.Duration;
        EvaluatePoseAtCurrentTime();
        SyncSelectedBoneInspector();
        SyncSelectedSlotInspector();
        ViewportRedrawRequested?.Invoke();
    }

    public void HandleTimelinePlayheadScrubbed(float timeSec)
    {
        IsPlaying = false;
        _uncommittedAnimatePoses.Clear();
        CurrentTime = Math.Max(0.0, timeSec);
    }

    private void ApplyUncommittedPosesAndUpdate()
    {
        if (CurrentRigState == null) return;
        EvaluatePoseAt(_exactAnimTime, updateUiText: false, applyUncommitted: true);
    }

    // =========================================================================
    // Keying Commands (K / L / Ctrl+L / Setup Pose)
    // =========================================================================

    private void KeyBoneChangedChannels(int boneIndex, BonePose before, BonePose after)
    {
        if (_activeAnimation == null || CurrentRigState == null) return;
        var bone = CurrentRigState.Bones[boneIndex];
        float t = TimelineEditor.SnapToFrame((float)_exactAnimTime, CurrentDocument?.Header.Fps ?? 30f);

        var cmds = new List<IEditorCommand>();
        if (MathF.Abs(after.Rotation - before.Rotation) > 1e-4f)
            cmds.Add(BuildBoneKeyCommand(bone, BoneTimelineKind.Rotate, t));
        if (MathF.Abs(after.X - before.X) > 1e-4f || MathF.Abs(after.Y - before.Y) > 1e-4f)
            cmds.Add(BuildBoneKeyCommand(bone, BoneTimelineKind.Translate, t));
        if (MathF.Abs(after.ScaleX - before.ScaleX) > 1e-4f || MathF.Abs(after.ScaleY - before.ScaleY) > 1e-4f)
            cmds.Add(BuildBoneKeyCommand(bone, BoneTimelineKind.Scale, t));
        if (MathF.Abs(after.ShearX - before.ShearX) > 1e-4f || MathF.Abs(after.ShearY - before.ShearY) > 1e-4f)
            cmds.Add(BuildBoneKeyCommand(bone, BoneTimelineKind.Shear, t));

        if (cmds.Count == 0) return;

        IEditorCommand batch = cmds.Count == 1
            ? cmds[0]
            : new CompositeCommand($"Key '{bone.Data.Name}' at {t:F2}s", cmds);

        UndoStack.Execute(batch);
        _uncommittedAnimatePoses.Remove(boneIndex);
        AnimationDuration = _activeAnimation.Duration;
        EvaluatePoseAtCurrentTime();
        SyncSelectedBoneInspector();
        RefreshDiagnosticsAndFlipbooks();
        TimelineContextRefreshRequested?.Invoke();
        StatusText = $"Keyed '{bone.Data.Name}' at {t:F2}s.";
    }

    private BoneTimelineMutationCommand BuildBoneKeyCommand(BoneState bone, BoneTimelineKind kind, float time)
    {
        var anim = _activeAnimation!;
        var existing = TimelineEditor.FindBoneTimeline(anim, bone.Data.Index, kind);
        bool wasPresent = existing != null;
        var tl = existing ?? new BoneTimeline
        {
            BoneIndex = bone.Data.Index,
            Kind = kind,
            ChannelCount = TimelineEditor.GetChannelCount(kind)
        };
        var before = TimelineEditor.Snapshot(tl);
        var vals = TimelineEditor.ComputeBoneTimelineValues(bone, kind);

        // Compute 'after' snapshot on a temporary copy so Execute() applies it cleanly
        var tempTl = new BoneTimeline { BoneIndex = tl.BoneIndex, Kind = tl.Kind, ChannelCount = tl.ChannelCount };
        TimelineEditor.Restore(tempTl, before);
        TimelineEditor.UpsertBoneKey(tempTl, time, vals);
        var after = TimelineEditor.Snapshot(tempTl);

        return new BoneTimelineMutationCommand($"Key {bone.Data.Name}.{kind}", anim, tl, wasPresent, before, after);
    }

    [RelayCommand]
    public void KeyEdited()
    {
        if (IsRigMode || _activeAnimation == null || CurrentRigState == null) return;
        float t = TimelineEditor.SnapToFrame((float)_exactAnimTime, CurrentDocument?.Header.Fps ?? 30f);
        var cmds = new List<IEditorCommand>();

        var indices = _uncommittedAnimatePoses.Keys.ToList();
        if (indices.Count == 0 && SelectedBone != null)
            indices.Add(SelectedBone.Index);

        foreach (int idx in indices)
        {
            if (idx < 0 || idx >= CurrentRigState.Bones.Length) continue;
            var b = CurrentRigState.Bones[idx];
            if (TimelineEditor.GetBoneDotState(_activeAnimation, b, BoneTimelineKind.Rotate, t) == KeyframeDotState.Modified)
                cmds.Add(BuildBoneKeyCommand(b, BoneTimelineKind.Rotate, t));
            if (TimelineEditor.GetBoneDotState(_activeAnimation, b, BoneTimelineKind.Translate, t) == KeyframeDotState.Modified)
                cmds.Add(BuildBoneKeyCommand(b, BoneTimelineKind.Translate, t));
            if (TimelineEditor.GetBoneDotState(_activeAnimation, b, BoneTimelineKind.Scale, t) == KeyframeDotState.Modified)
                cmds.Add(BuildBoneKeyCommand(b, BoneTimelineKind.Scale, t));
            if (TimelineEditor.GetBoneDotState(_activeAnimation, b, BoneTimelineKind.Shear, t) == KeyframeDotState.Modified)
                cmds.Add(BuildBoneKeyCommand(b, BoneTimelineKind.Shear, t));
        }

        if (SelectedSlot != null)
        {
            var slot = SelectedSlot.Slot;
            if (TimelineEditor.GetSlotAttachmentDotState(_activeAnimation, slot, t) == KeyframeDotState.Modified)
                cmds.Add(BuildSlotAttachmentKeyCommand(slot, slot.Attachment?.Name, t));
            if (TimelineEditor.GetSlotAlphaDotState(_activeAnimation, slot, t) == KeyframeDotState.Modified)
                cmds.Add(BuildSlotAlphaKeyCommand(slot, slot.Color.A, t));
        }

        if (cmds.Count == 0 && SelectedBone != null)
        {
            KeyActiveTool();
            return;
        }
        if (cmds.Count == 0) return;

        UndoStack.Execute(cmds.Count == 1 ? cmds[0] : new CompositeCommand($"Key Edited at {t:F2}s", cmds));
        _uncommittedAnimatePoses.Clear();
        AnimationDuration = _activeAnimation.Duration;
        EvaluatePoseAtCurrentTime();
        SyncSelectedBoneInspector();
        SyncSelectedSlotInspector();
        RefreshDiagnosticsAndFlipbooks();
        TimelineContextRefreshRequested?.Invoke();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Keyed {cmds.Count} modified track(s) at {t:F2}s.";
    }

    [RelayCommand]
    public void KeyActiveTool()
    {
        if (IsRigMode || _activeAnimation == null || CurrentRigState == null || SelectedBone == null) return;
        var bone = CurrentRigState.Bones[SelectedBone.Index];
        float t = TimelineEditor.SnapToFrame((float)_exactAnimTime, CurrentDocument?.Header.Fps ?? 30f);
        BoneTimelineKind[] kinds = ActiveTool switch
        {
            ViewportTool.Rotate => [BoneTimelineKind.Rotate],
            ViewportTool.Scale => [BoneTimelineKind.Scale],
            ViewportTool.Shear => [BoneTimelineKind.Shear],
            ViewportTool.Transform => [BoneTimelineKind.Translate, BoneTimelineKind.Rotate, BoneTimelineKind.Scale],
            _ => [BoneTimelineKind.Translate]
        };
        string what = $"{bone.Data.Name}.{string.Join(" + ", kinds)}";

        var cmds = kinds.Select(kind => BuildBoneKeyCommand(bone, kind, t)).ToList();
        UndoStack.Execute(cmds.Count == 1 ? cmds[0] : new CompositeCommand($"Key {what} at {t:F2}s", cmds));
        _uncommittedAnimatePoses.Remove(SelectedBone.Index);
        AnimationDuration = _activeAnimation.Duration;
        EvaluatePoseAtCurrentTime();
        SyncSelectedBoneInspector();
        RefreshDiagnosticsAndFlipbooks();
        TimelineContextRefreshRequested?.Invoke();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Keyed {what} at {t:F2}s.";
    }

    [RelayCommand]
    public void KeyBoneChannel(string channelKind)
    {
        if (IsRigMode || _activeAnimation == null || CurrentRigState == null || SelectedBone == null) return;
        if (!Enum.TryParse<BoneTimelineKind>(channelKind, ignoreCase: true, out var kind)) return;
        var bone = CurrentRigState.Bones[SelectedBone.Index];
        float t = TimelineEditor.SnapToFrame((float)_exactAnimTime, CurrentDocument?.Header.Fps ?? 30f);
        UndoStack.Execute(BuildBoneKeyCommand(bone, kind, t));
        _uncommittedAnimatePoses.Remove(SelectedBone.Index);
        AnimationDuration = _activeAnimation.Duration;
        EvaluatePoseAtCurrentTime();
        SyncSelectedBoneInspector();
        RefreshDiagnosticsAndFlipbooks();
        TimelineContextRefreshRequested?.Invoke();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Keyed {bone.Data.Name}.{kind} at {t:F2}s.";
    }

    [RelayCommand]
    public void ResetSelectedBoneToSetupPose()
    {
        if (CurrentRigState == null || SelectedBone == null) return;
        int idx = SelectedBone.Index;
        var b = CurrentRigState.Bones[idx];
        var setup = BonePose.FromData(b.Data);
        if (IsRigMode)
        {
            var zero = new BonePose(0, 0, 0, 1, 1, 0, 0);
            HandleViewportBoneDragCommitted(idx, setup, zero);
        }
        else
        {
            var cur = BonePose.FromState(b);
            HandleViewportBoneDragCommitted(idx, cur, setup);
        }
    }

    [RelayCommand]
    public void FlipBoneScaleX() => EditNumericTarget(p => p with { ScaleX = -p.ScaleX });

    [RelayCommand]
    public void FlipBoneScaleY() => EditNumericTarget(p => p with { ScaleY = -p.ScaleY });

    /// <summary>Rig mode: moves the picked images in world space and leaves every bone where it is.</summary>
    public void MoveSelectedImages(Matrix3x2 move, string action, bool commit)
    {
        if (CurrentDocument == null || CurrentRigState == null || !IsRigMode) return;
        var baseline = EnsureRigLiveDragBaseline(CurrentDocument);
        baseline.Restore();
        var layers = GetActiveTargetSlots();
        var delta = ImageCompensationHelper.MoveImages(CurrentRigState, layers.Select(r => r.Index), move);
        if (!commit)
        {
            delta.ApplyAfter();
            baseline.ActiveImageDelta = delta;
        }
        else
        {
            ClearRigLiveDragBaseline(restore: false);
            if (!delta.IsEmpty)
            {
                StatusText = layers.Count == 1 ? $"{action} image '{layers[0].Name}'" : $"{action} {layers.Count} images";
                UndoStack.Execute(new EditBoneBindPoseCommand(StatusText, CurrentDocument, new(), delta));
                RefreshDiagnosticsAndFlipbooks();
            }
        }
        EvaluatePoseAtCurrentTime();
        ViewportRedrawRequested?.Invoke();
    }

    public void NudgeSelection(float dx, float dy)
    {
        if (CurrentRigState == null) return;
        if (SelectedBone == null)
        {
            MoveSelectedImages(Matrix3x2.CreateTranslation(dx, dy), "Move", commit: true);
            return;
        }
        int idx = SelectedBone.Index;
        var cur = IsRigMode ? BonePose.FromData(CurrentDocument!.Bones[idx]) : BonePose.FromState(CurrentRigState.Bones[idx]);
        HandleViewportBoneDragCommitted(idx, cur, cur with { X = cur.X + dx, Y = cur.Y + dy });
    }

    // =========================================================================
    // Numeric Transform Bar Synchronization
    // =========================================================================

    /// <summary>What the number boxes show and edit: the selected bone, or the one picked image when no bone is.</summary>
    private BonePose? NumericTarget()
    {
        if (CurrentRigState == null || CurrentDocument == null) return null;
        if (SelectedBone is not { } bone)
            return PicksImages && GetActiveTargetSlots() is [var layer] ? ImageCompensationHelper.ImagePose(CurrentRigState, layer.Index) : null;
        if (bone.Index >= CurrentRigState.Bones.Length) return null;
        return IsRigMode ? BonePose.FromData(CurrentDocument.Bones[bone.Index]) : BonePose.FromState(CurrentRigState.Bones[bone.Index]);
    }

    private void SyncSelectedBoneInspector()
    {
        _suppressNumericSync = true;
        try
        {
            var target = NumericTarget();
            HasNumericTarget = target != null;
            if (target is { } pose)
            {
                BoneX = Math.Round(pose.X, 2);
                BoneY = Math.Round(pose.Y, 2);
                BoneRotation = Math.Round(pose.Rotation, 2);
                BoneScaleX = Math.Round(pose.ScaleX, 3);
                BoneScaleY = Math.Round(pose.ScaleY, 3);
                BoneShearX = Math.Round(pose.ShearX, 2);
                BoneShearY = Math.Round(pose.ShearY, 2);
            }

            if (target == null || SelectedBone == null)
            {
                HasSelectedBone = false;
                SelectedBoneHeader = target == null ? "No bone selected" : GetActiveTargetSlots()[0].Name;
                SelectedBoneName = string.Empty;
                OnPropertyChanged(nameof(CanRenameSelectedBone));
                RotDotState = TransDotState = ScaleDotState = ShearDotState = KeyframeDotState.Unkeyed;
                return;
            }

            HasSelectedBone = true;
            var bs = CurrentRigState!.Bones[SelectedBone.Index];
            var bd = bs.Data;
            SelectedBoneHeader = $"{bd.Name}  (#{bd.Index})";
            SelectedBoneName = bd.Name;
            OnPropertyChanged(nameof(CanRenameSelectedBone));

            BoneLength = Math.Round(bd.Length, 1);
            SelectedBoneTransformModeIndex = (int)bd.TransformMode;

            if (IsRigMode || _activeAnimation == null)
            {
                RotDotState = TransDotState = ScaleDotState = ShearDotState = KeyframeDotState.Unkeyed;
            }
            else
            {
                float t = (float)_exactAnimTime;
                RotDotState = TimelineEditor.GetBoneDotState(_activeAnimation, bs, BoneTimelineKind.Rotate, t);
                TransDotState = TimelineEditor.GetBoneDotState(_activeAnimation, bs, BoneTimelineKind.Translate, t);
                ScaleDotState = TimelineEditor.GetBoneDotState(_activeAnimation, bs, BoneTimelineKind.Scale, t);
                ShearDotState = TimelineEditor.GetBoneDotState(_activeAnimation, bs, BoneTimelineKind.Shear, t);
            }
        }
        finally
        {
            _suppressNumericSync = false;
        }
    }

    private void CommitNumericBoneEdit()
    {
        if (_suppressNumericSync) return;
        // The boxes show rounded numbers, so a value nobody typed keeps its exact one.
        static float Typed(double box, float exact, int digits) => box == Math.Round(exact, digits) ? exact : (float)box;
        EditNumericTarget(p => new BonePose(
            Typed(BoneX, p.X, 2), Typed(BoneY, p.Y, 2), Typed(BoneRotation, p.Rotation, 2),
            Typed(BoneScaleX, p.ScaleX, 3), Typed(BoneScaleY, p.ScaleY, 3),
            Typed(BoneShearX, p.ShearX, 2), Typed(BoneShearY, p.ShearY, 2)));
    }

    private void EditNumericTarget(Func<BonePose, BonePose> edit)
    {
        if (NumericTarget() is not { } before) return;
        var after = edit(before);
        if (after == before) return;
        if (SelectedBone != null)
            HandleViewportBoneDragCommitted(SelectedBone.Index, before, after);
        else if (Matrix3x2.Invert(ImageCompensationHelper.PoseMatrix(before), out var back))
            MoveSelectedImages(back * ImageCompensationHelper.PoseMatrix(after),
                after.Rotation != before.Rotation ? "Rotate" : (after.X, after.Y) != (before.X, before.Y) ? "Move" : "Scale", commit: true);
    }

    partial void OnBoneXChanged(double value) => CommitNumericBoneEdit();
    partial void OnBoneYChanged(double value) => CommitNumericBoneEdit();
    partial void OnBoneRotationChanged(double value) => CommitNumericBoneEdit();
    partial void OnBoneScaleXChanged(double value) => CommitNumericBoneEdit();
    partial void OnBoneScaleYChanged(double value) => CommitNumericBoneEdit();
    partial void OnBoneShearXChanged(double value) => CommitNumericBoneEdit();
    partial void OnBoneShearYChanged(double value) => CommitNumericBoneEdit();

    partial void OnBoneLengthChanged(double value)
    {
        if (_suppressNumericSync || CurrentDocument == null || SelectedBone == null) return;
        var bd = CurrentDocument.Bones[SelectedBone.Index];
        float len = MathF.Max(0f, (float)value);
        if (MathF.Abs(bd.Length - len) < 0.01f) return;
        UndoStack.Execute(new EditBonePropertiesCommand(bd, bd.Name, len, bd.TransformMode));
        ViewportRedrawRequested?.Invoke();
    }

    partial void OnSelectedBoneTransformModeIndexChanged(int value)
    {
        if (_suppressNumericSync || CurrentDocument == null || SelectedBone == null) return;
        var bd = CurrentDocument.Bones[SelectedBone.Index];
        var mode = (TransformMode)Math.Clamp(value, 0, 4);
        if (bd.TransformMode == mode) return;
        UndoStack.Execute(new EditBonePropertiesCommand(bd, bd.Name, bd.Length, mode));
        EvaluatePoseAtCurrentTime();
        ViewportRedrawRequested?.Invoke();
    }

    public bool CommitSelectedBoneRename(string? rawName)
    {
        if (CurrentDocument == null || SelectedBone == null || SelectedBone.Index <= 0 || SelectedBone.Index >= CurrentDocument.Bones.Count)
            return false;

        var bd = CurrentDocument.Bones[SelectedBone.Index];
        string trimmed = (rawName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, bd.Name, StringComparison.Ordinal))
        {
            SelectedBoneName = bd.Name;
            return false;
        }

        if (CurrentDocument.Bones.Any(b => !ReferenceEquals(b, bd) && string.Equals(b.Name, trimmed, StringComparison.Ordinal)))
        {
            SelectedBoneName = bd.Name;
            ShowToast("RENAME FAILED", $"A bone named '{trimmed}' already exists.", ToastKind.Warning, 2400);
            return false;
        }

        string oldName = bd.Name;
        UndoStack.Execute(new EditBonePropertiesCommand(bd, trimmed, bd.Length, bd.TransformMode));
        AfterDocumentMutated($"Renamed bone '{oldName}' → '{trimmed}'.");
        ShowToast("RENAMED", $"{oldName} → {trimmed}", ToastKind.Success, 1600);
        return true;
    }

    public bool CommitSelectedSlotRename(string? rawName)
    {
        if (CurrentDocument == null || SelectedSlot == null)
            return false;

        var sd = SelectedSlot.Slot.Data;
        string trimmed = (rawName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, sd.Name, StringComparison.Ordinal))
        {
            SelectedSlotName = sd.Name;
            return false;
        }

        if (CurrentDocument.Slots.Any(s => !ReferenceEquals(s, sd) && string.Equals(s.Name, trimmed, StringComparison.Ordinal)))
        {
            SelectedSlotName = sd.Name;
            ShowToast("RENAME FAILED", $"A layer named '{trimmed}' already exists.", ToastKind.Warning, 2400);
            return false;
        }

        string oldName = sd.Name;
        UndoStack.Execute(new RenameSlotCommand(sd, trimmed));
        AfterDocumentMutated($"Renamed layer '{oldName}' → '{trimmed}'.");
        ShowToast("RENAMED", $"{oldName} → {trimmed}", ToastKind.Success, 1600);
        return true;
    }

    // =========================================================================
    // Slot & Draw Order + Constraint Inspector Editing
    // =========================================================================

    partial void OnSelectedSlotChanged(SlotRowViewModel? value)
    {
        SyncSelectedSlotInspector();
        SyncMeshAndWeightsInspector();
        SyncAtlasRegionForSelectedSlot();
        if (SelectedBone == null && ActiveTool == ViewportTool.CreateBone) TargetSelectedImage(); // the new bone goes under the picked image's bone
        if (SelectedBone == null) SyncSelectedBoneInspector();
        PushRenderOptions();
    }

    private void SyncSelectedSlotInspector()
    {
        _suppressSlotSync = true;
        try
        {
            SelectedSlotAttachments.Clear();
            if (SelectedSlot == null || CurrentDocument == null)
            {
                HasSelectedSlot = false;
                SelectedSlotName = string.Empty;
                SlotAttachmentDotState = KeyframeDotState.Unkeyed;
                SlotAlphaDotState = KeyframeDotState.Unkeyed;
                return;
            }
            HasSelectedSlot = true;
            var slot = SelectedSlot.Slot;
            var sd = slot.Data;
            SelectedSlotName = sd.Name;
            SelectedSlotBlendIndex = (int)sd.BlendMode;

            bool animateLive = !IsRigMode && _activeAnimation != null;
            var displayColor = animateLive ? slot.Color : sd.Color;
            string? displayAtt = animateLive ? slot.Attachment?.Name : sd.AttachmentName;

            SelectedSlotAlpha = Math.Round(displayColor.A, 2);
            SelectedSlotColorHex = $"#{(int)(displayColor.A * 255):X2}{(int)(displayColor.R * 255):X2}{(int)(displayColor.G * 255):X2}{(int)(displayColor.B * 255):X2}";

            SelectedSlotAttachments.Add("(none)");
            var skin = CurrentRigState?.ActiveSkin ?? CurrentDocument.DefaultSkin;
            if (skin != null && skin.Attachments.TryGetValue(sd.Index, out var attMap))
            {
                foreach (var k in attMap.Keys.OrderBy(k => k, StringComparer.Ordinal))
                    SelectedSlotAttachments.Add(k);
            }
            SelectedSlotAttachmentName = string.IsNullOrEmpty(displayAtt) ? "(none)" : displayAtt;
            var hidingAnim = IsRigMode ? _activeAnimation : null;
            SlotAttachmentHint = OverrideHint(hidingAnim != null ? TimelineEditor.FindSlotAttachmentTimeline(hidingAnim, sd.Index)?.Times : null);
            SlotAlphaHint = OverrideHint(hidingAnim != null ? TimelineEditor.FindSlotAlphaTimeline(hidingAnim, sd.Index)?.Times : null);

            if (animateLive)
            {
                float t = TimelineEditor.SnapToFrame((float)_exactAnimTime, CurrentDocument.Header.Fps > 0 ? CurrentDocument.Header.Fps : 30f);
                SlotAttachmentDotState = TimelineEditor.GetSlotAttachmentDotState(_activeAnimation, slot, t);
                SlotAlphaDotState = TimelineEditor.GetSlotAlphaDotState(_activeAnimation, slot, t);
            }
            else
            {
                SlotAttachmentDotState = KeyframeDotState.Unkeyed;
                SlotAlphaDotState = KeyframeDotState.Unkeyed;
            }
        }
        finally
        {
            _suppressSlotSync = false;
        }
    }

    /// <summary>Unlike bone keys, image and opacity keys replace the setup value, so a Rig mode edit would seem to do nothing.</summary>
    private string OverrideHint(float[]? times) => times is { Length: > 0 }
        ? $"Animated from frame {times[0] * (CurrentDocument?.Header.Fps > 0 ? CurrentDocument.Header.Fps : 30f):0}: change it in Animate mode"
        : string.Empty;

    partial void OnSelectedSlotBlendIndexChanged(int value) => CommitSlotBlendEdit();
    partial void OnSelectedSlotAlphaChanged(double value) => CommitSlotAlphaEdit();
    partial void OnSelectedSlotAttachmentNameChanged(string? value) => CommitSlotAttachmentEdit();

    private void CommitSlotBlendEdit()
    {
        if (_suppressSlotSync || SelectedSlot == null || CurrentDocument == null) return;
        var targets = GetActiveTargetSlots();
        if (targets.Count == 0) return;

        var newBlend = (SlotBlendMode)Math.Clamp(SelectedSlotBlendIndex, 0, 3);
        var cmds = new List<IEditorCommand>();
        foreach (var row in targets)
        {
            var sd = row.Slot.Data;
            if (sd.BlendMode == newBlend) continue;
            cmds.Add(new EditSlotPropertiesCommand(sd, sd.Color, newBlend, sd.AttachmentName));
        }
        if (cmds.Count == 0) return;

        IEditorCommand cmd = cmds.Count == 1 ? cmds[0] : new CompositeCommand($"Edit Blend ({cmds.Count} layers)", cmds);
        UndoStack.Execute(cmd);
        EvaluatePoseAtCurrentTime();
        foreach (var row in targets) row.SyncFromState();
        ViewportRedrawRequested?.Invoke();
        StatusText = cmds.Count == 1
            ? $"Updated layer '{targets[0].Slot.Data.Name}' blend ({newBlend})."
            : $"Updated {cmds.Count} layer(s) blend ({newBlend}).";
    }

    private void CommitSlotAlphaEdit()
    {
        if (_suppressSlotSync || SelectedSlot == null || CurrentDocument == null) return;
        var targets = GetActiveTargetSlots();
        if (targets.Count == 0) return;

        float newAlpha = Math.Clamp((float)SelectedSlotAlpha, 0f, 1f);

        if (!IsRigMode && _activeAnimation != null && CurrentRigState != null)
        {
            float t = TimelineEditor.SnapToFrame((float)_exactAnimTime, CurrentDocument.Header.Fps > 0 ? CurrentDocument.Header.Fps : 30f);
            if (AutoKey)
            {
                var cmds = new List<IEditorCommand>();
                foreach (var row in targets)
                    cmds.Add(BuildSlotAlphaKeyCommand(row.Slot, newAlpha, t));

                IEditorCommand cmd = cmds.Count == 1 ? cmds[0] : new CompositeCommand($"Key Opacity ({cmds.Count} layers) at {t:F2}s", cmds);
                UndoStack.Execute(cmd);
                AnimationDuration = _activeAnimation.Duration;
                EvaluatePoseAtCurrentTime();
                SyncSelectedSlotInspector();
                RefreshDiagnosticsAndFlipbooks();
                TimelineContextRefreshRequested?.Invoke();
                ViewportRedrawRequested?.Invoke();
                StatusText = $"Keyed opacity ({Math.Round(newAlpha * 100):0}%) at {t:F2}s.";
            }
            else
            {
                foreach (var row in targets)
                    row.Slot.Color = row.Slot.Color with { A = newAlpha };
                SlotAlphaDotState = TimelineEditor.GetSlotAlphaDotState(_activeAnimation, SelectedSlot.Slot, t);
                ViewportRedrawRequested?.Invoke();
                StatusText = $"Preview opacity {Math.Round(newAlpha * 100):0}% (click key dot or press K to keyframe).";
            }
            return;
        }

        var setupCmds = new List<IEditorCommand>();
        foreach (var row in targets)
        {
            var sd = row.Slot.Data;
            var newColor = sd.Color with { A = newAlpha };
            if (sd.Color == newColor) continue;
            setupCmds.Add(new EditSlotPropertiesCommand(sd, newColor, sd.BlendMode, sd.AttachmentName));
        }
        if (setupCmds.Count == 0) return;

        IEditorCommand batch = setupCmds.Count == 1 ? setupCmds[0] : new CompositeCommand($"Edit Opacity ({setupCmds.Count} layers)", setupCmds);
        UndoStack.Execute(batch);
        EvaluatePoseAtCurrentTime();
        foreach (var row in targets) row.SyncFromState();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Updated setup opacity ({Math.Round(newAlpha * 100):0}%).";
    }

    private void CommitSlotAttachmentEdit()
    {
        if (_suppressSlotSync || SelectedSlot == null || CurrentDocument == null) return;
        var targets = GetActiveTargetSlots();
        if (targets.Count != 1) return;

        var slot = targets[0].Slot;
        var sd = slot.Data;
        string? newAtt = string.IsNullOrEmpty(SelectedSlotAttachmentName) || SelectedSlotAttachmentName == "(none)"
            ? null
            : SelectedSlotAttachmentName;

        if (!IsRigMode && _activeAnimation != null && CurrentRigState != null)
        {
            float t = TimelineEditor.SnapToFrame((float)_exactAnimTime, CurrentDocument.Header.Fps > 0 ? CurrentDocument.Header.Fps : 30f);
            if (AutoKey)
            {
                UndoStack.Execute(BuildSlotAttachmentKeyCommand(slot, newAtt, t));
                AnimationDuration = _activeAnimation.Duration;
                EvaluatePoseAtCurrentTime();
                SyncSelectedSlotInspector();
                RefreshDiagnosticsAndFlipbooks();
                TimelineContextRefreshRequested?.Invoke();
                ViewportRedrawRequested?.Invoke();
                StatusText = newAtt == null
                    ? $"Keyed '{sd.Name}' hidden at {t:F2}s."
                    : $"Keyed '{sd.Name}' attachment '{newAtt}' at {t:F2}s.";
            }
            else
            {
                slot.Attachment = CurrentRigState.GetAttachment(sd.Index, newAtt);
                SlotAttachmentDotState = TimelineEditor.GetSlotAttachmentDotState(_activeAnimation, slot, t);
                ViewportRedrawRequested?.Invoke();
                StatusText = newAtt == null
                    ? $"Preview '{sd.Name}' hidden (click key dot or press K to keyframe)."
                    : $"Preview '{sd.Name}' attachment '{newAtt}' (click key dot or press K to keyframe).";
            }
            return;
        }

        if (sd.AttachmentName == newAtt) return;
        UndoStack.Execute(new EditSlotPropertiesCommand(sd, sd.Color, sd.BlendMode, newAtt));
        CurrentRigState?.SetSkin(CurrentRigState.ActiveSkin ?? CurrentDocument.DefaultSkin);
        EvaluatePoseAtCurrentTime();
        var thumb = CurrentRigState != null ? _layerThumbnailService.GetSlotThumbnail(CurrentDocument, CurrentRigState, slot) : null;
        targets[0].SyncFromState(thumb, updateThumbnail: true);
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Updated layer '{sd.Name}' setup attachment ({newAtt ?? "none"}).";
    }

    private SlotAttachmentTimelineMutationCommand BuildSlotAttachmentKeyCommand(SlotState slot, string? attachmentName, float time)
    {
        var anim = _activeAnimation!;
        var existing = TimelineEditor.FindSlotAttachmentTimeline(anim, slot.Data.Index);
        bool wasPresent = existing != null;
        var tl = existing ?? new SlotAttachmentTimeline { SlotIndex = slot.Data.Index };
        var before = TimelineEditor.Snapshot(tl);

        var tempTl = new SlotAttachmentTimeline { SlotIndex = tl.SlotIndex };
        TimelineEditor.Restore(tempTl, before);
        TimelineEditor.UpsertSlotAttachmentKey(tempTl, time, attachmentName);
        var after = TimelineEditor.Snapshot(tempTl);

        string desc = attachmentName == null
            ? $"Key Hide '{slot.Data.Name}'"
            : $"Key Attachment '{slot.Data.Name}'";
        return new SlotAttachmentTimelineMutationCommand(desc, anim, tl, wasPresent, before, after);
    }

    private SlotColorTimelineMutationCommand BuildSlotAlphaKeyCommand(SlotState slot, float alpha, float time)
    {
        var anim = _activeAnimation!;
        var existing = TimelineEditor.FindSlotAlphaTimeline(anim, slot.Data.Index);
        bool wasPresent = existing != null;
        var tl = existing ?? new SlotColorTimeline
        {
            SlotIndex = slot.Data.Index,
            Kind = SlotColorTimelineKind.Alpha,
            ChannelCount = 1
        };
        var before = TimelineEditor.Snapshot(tl);

        var tempTl = new SlotColorTimeline { SlotIndex = tl.SlotIndex, Kind = tl.Kind, ChannelCount = tl.ChannelCount };
        TimelineEditor.Restore(tempTl, before);
        TimelineEditor.UpsertSlotAlphaKey(tempTl, time, alpha, slot.Data.Color, slot.Data.DarkColor);
        var after = TimelineEditor.Snapshot(tempTl);

        return new SlotColorTimelineMutationCommand($"Key Opacity '{slot.Data.Name}'", anim, tl, wasPresent, before, after);
    }

    [RelayCommand]
    public void KeySlotAttachment()
    {
        if (IsRigMode || _activeAnimation == null || CurrentRigState == null || SelectedSlot == null) return;
        float t = TimelineEditor.SnapToFrame((float)_exactAnimTime, CurrentDocument?.Header.Fps ?? 30f);
        var slot = SelectedSlot.Slot;
        string? att = string.IsNullOrEmpty(SelectedSlotAttachmentName) || SelectedSlotAttachmentName == "(none)"
            ? null
            : SelectedSlotAttachmentName;

        UndoStack.Execute(BuildSlotAttachmentKeyCommand(slot, att, t));
        AnimationDuration = _activeAnimation.Duration;
        EvaluatePoseAtCurrentTime();
        SyncSelectedSlotInspector();
        RefreshDiagnosticsAndFlipbooks();
        TimelineContextRefreshRequested?.Invoke();
        ViewportRedrawRequested?.Invoke();
        StatusText = att == null
            ? $"Keyed '{slot.Data.Name}' hidden at {t:F2}s."
            : $"Keyed '{slot.Data.Name}' attachment '{att}' at {t:F2}s.";
    }

    [RelayCommand]
    public void KeySlotAlpha()
    {
        if (IsRigMode || _activeAnimation == null || CurrentRigState == null || SelectedSlot == null) return;
        var targets = GetActiveTargetSlots();
        if (targets.Count == 0) return;

        float t = TimelineEditor.SnapToFrame((float)_exactAnimTime, CurrentDocument?.Header.Fps ?? 30f);
        float alpha = Math.Clamp((float)SelectedSlotAlpha, 0f, 1f);
        var cmds = targets.Select(r => (IEditorCommand)BuildSlotAlphaKeyCommand(r.Slot, alpha, t)).ToList();
        IEditorCommand batch = cmds.Count == 1 ? cmds[0] : new CompositeCommand($"Key Opacity ({cmds.Count} layers)", cmds);

        UndoStack.Execute(batch);
        AnimationDuration = _activeAnimation.Duration;
        EvaluatePoseAtCurrentTime();
        SyncSelectedSlotInspector();
        RefreshDiagnosticsAndFlipbooks();
        TimelineContextRefreshRequested?.Invoke();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Keyed opacity ({Math.Round(alpha * 100):0}%) at {t:F2}s.";
    }

    [RelayCommand]
    public void KeySlotVisibilityToggle(bool visible)
    {
        if (IsRigMode || _activeAnimation == null || CurrentRigState == null || CurrentDocument == null) return;
        var targets = GetActiveTargetSlots();
        if (targets.Count == 0) return;

        float t = TimelineEditor.SnapToFrame((float)_exactAnimTime, CurrentDocument.Header.Fps > 0 ? CurrentDocument.Header.Fps : 30f);
        var skin = CurrentRigState.ActiveSkin ?? CurrentDocument.DefaultSkin;
        var cmds = new List<IEditorCommand>();

        foreach (var row in targets)
        {
            var slot = row.Slot;
            string? targetAtt = null;
            if (visible)
            {
                targetAtt = slot.Data.AttachmentName;
                if (string.IsNullOrEmpty(targetAtt) && skin != null &&
                    skin.Attachments.TryGetValue(slot.Data.Index, out var attMap) && attMap.Count > 0)
                {
                    targetAtt = attMap.Keys.First();
                }
            }
            cmds.Add(BuildSlotAttachmentKeyCommand(slot, targetAtt, t));
        }

        if (cmds.Count == 0) return;
        string desc = visible
            ? (cmds.Count == 1 ? $"Key Show '{targets[0].Name}' at {t:F2}s" : $"Key Show {cmds.Count} layers at {t:F2}s")
            : (cmds.Count == 1 ? $"Key Hide '{targets[0].Name}' at {t:F2}s" : $"Key Hide {cmds.Count} layers at {t:F2}s");
        IEditorCommand batch = cmds.Count == 1 ? cmds[0] : new CompositeCommand(desc, cmds);

        UndoStack.Execute(batch);
        AnimationDuration = _activeAnimation.Duration;
        EvaluatePoseAtCurrentTime();
        SyncSelectedSlotInspector();
        RefreshDiagnosticsAndFlipbooks();
        TimelineContextRefreshRequested?.Invoke();
        ViewportRedrawRequested?.Invoke();
        StatusText = desc;
        ShowToast("KEYFRAME", desc, ToastKind.Success, 1600);
    }

    public SlotRowViewModel? FindSlotRow(int slotIndex) =>
        Slots.FirstOrDefault(s => s.Index == slotIndex);

    public IReadOnlyList<SlotRowViewModel> GetActiveTargetSlots()
    {
        if (SelectedSlots.Count > 0) return SelectedSlots;
        if (SelectedSlot != null) return new[] { SelectedSlot };
        return Array.Empty<SlotRowViewModel>();
    }

    public void UpdateSelectedSlots(IEnumerable<SlotRowViewModel> rows)
    {
        SelectedSlots.Clear();
        SelectedSlots.AddRange(rows);
        OnPropertyChanged(nameof(SelectedSlotsCount));
        OnPropertyChanged(nameof(HasMultiSlotSelection));
        OnPropertyChanged(nameof(CanEditSingleSlotAttachment));
        OnPropertyChanged(nameof(LayerPropertiesTitle));
        if (SelectedBone == null) SyncSelectedBoneInspector();
    }

    public void ToggleSlotVisibility(SlotRowViewModel clickedRow, bool altSolo)
    {
        if (CurrentDocument == null) return;

        if (altSolo)
        {
            SoloSlot(clickedRow);
            return;
        }

        bool newHidden = clickedRow.IsVisible; // flip current visible state
        var targets = SelectedSlots.Count > 1 && SelectedSlots.Contains(clickedRow)
            ? (IReadOnlyList<SlotRowViewModel>)SelectedSlots
            : new[] { clickedRow };

        var changes = new List<(int, bool, bool)>();
        foreach (var r in targets)
        {
            if (r.Slot.Data.IsHidden != newHidden)
                changes.Add((r.Index, r.Slot.Data.IsHidden, newHidden));
        }
        if (changes.Count == 0) return;

        string desc = changes.Count == 1
            ? $"{(newHidden ? "Hide" : "Show")} '{clickedRow.Name}'"
            : $"{(newHidden ? "Hide" : "Show")} {changes.Count} layers";
        UndoStack.Execute(new SetSlotsHiddenCommand(CurrentDocument, changes, desc));
        SyncSlotRowsVisibilityFromDocument();
        StatusText = desc;
    }

    public void SoloSlot(SlotRowViewModel? target)
    {
        if (CurrentDocument == null || target == null) return;
        int visibleCount = CurrentDocument.Slots.Count(s => !s.IsHidden);
        bool alreadySolo = visibleCount == 1 && !target.Slot.Data.IsHidden;

        var changes = new List<(int, bool, bool)>();
        for (int i = 0; i < CurrentDocument.Slots.Count; i++)
        {
            bool desiredHidden = alreadySolo ? false : i != target.Index;
            if (CurrentDocument.Slots[i].IsHidden != desiredHidden)
                changes.Add((i, CurrentDocument.Slots[i].IsHidden, desiredHidden));
        }
        if (changes.Count == 0) return;

        string desc = alreadySolo ? "Show All Layers" : $"Solo '{target.Name}'";
        UndoStack.Execute(new SetSlotsHiddenCommand(CurrentDocument, changes, desc));
        SyncSlotRowsVisibilityFromDocument();
        ShowToast("LAYERS", desc, ToastKind.Info, 1500);
    }

    public void SetSelectedSlotsVisibility(bool visible)
    {
        if (CurrentDocument == null) return;
        bool newHidden = !visible;
        var targets = GetActiveTargetSlots();
        var changes = new List<(int, bool, bool)>();
        foreach (var r in targets)
        {
            if (r.Slot.Data.IsHidden != newHidden)
                changes.Add((r.Index, r.Slot.Data.IsHidden, newHidden));
        }
        if (changes.Count == 0) return;

        string desc = $"{(visible ? "Show" : "Hide")} {changes.Count} layer(s)";
        UndoStack.Execute(new SetSlotsHiddenCommand(CurrentDocument, changes, desc));
        SyncSlotRowsVisibilityFromDocument();
        StatusText = desc;
    }

    public void PreviewEyePaintVisibility(SlotRowViewModel row, bool visible)
    {
        if (row.Slot.Data.IsHidden == !visible) return;
        row.Slot.Data.IsHidden = !visible;
        row.IsVisible = visible;
        OnPropertyChanged(nameof(HasAnyHiddenSlots));
        ViewportRedrawRequested?.Invoke();
    }

    public void CommitEyePaintBatch(List<(int SlotIndex, bool OldHidden, bool NewHidden)> changes)
    {
        if (CurrentDocument == null || changes.Count == 0) return;
        // Revert to old first so UndoStack.Execute cleanly applies NewHidden once
        foreach (var (idx, oldHidden, _) in changes)
            if (idx >= 0 && idx < CurrentDocument.Slots.Count)
                CurrentDocument.Slots[idx].IsHidden = oldHidden;

        string desc = changes.Count == 1
            ? $"{(changes[0].NewHidden ? "Hide" : "Show")} '{CurrentDocument.Slots[changes[0].SlotIndex].Name}'"
            : $"Toggle visibility ({changes.Count} layers)";
        UndoStack.Execute(new SetSlotsHiddenCommand(CurrentDocument, changes, desc));
        SyncSlotRowsVisibilityFromDocument();
    }

    internal void SyncSlotRowsVisibilityFromDocument()
    {
        if (CurrentDocument == null || CurrentRigState == null) return;
        for (int i = 0; i < CurrentRigState.Slots.Length; i++)
            CurrentRigState.Slots[i].Visible = !CurrentRigState.Slots[i].Data.IsHidden;
        foreach (var row in Slots)
            row.IsVisible = !row.Slot.Data.IsHidden;
        OnPropertyChanged(nameof(HasAnyHiddenSlots));
        ViewportRedrawRequested?.Invoke();
    }

    [RelayCommand]
    public void MoveSlotUp()
    {
        if (CurrentDocument == null) return;
        var indices = GetActiveTargetSlots().Select(s => s.Index).Distinct().OrderBy(i => i).ToList();
        if (indices.Count == 0) return;
        int count = CurrentDocument.Slots.Count;
        if (indices[^1] >= count - 1) return;

        // Move each selected slot +1 toward front (higher Spine index = higher in Photoshop list)
        var order = Enumerable.Range(0, count).ToList();
        var movingSet = new HashSet<int>(indices);
        for (int i = count - 2; i >= 0; i--)
        {
            if (movingSet.Contains(order[i]) && !movingSet.Contains(order[i + 1]))
                (order[i], order[i + 1]) = (order[i + 1], order[i]);
        }

        ExecuteSlotOrderPermutation(order, indices, indices.Count == 1 ? $"Move '{CurrentDocument.Slots[indices[0]].Name}' Forward" : $"Move {indices.Count} Layers Forward");
    }

    [RelayCommand]
    public void MoveSlotDown()
    {
        if (CurrentDocument == null) return;
        var indices = GetActiveTargetSlots().Select(s => s.Index).Distinct().OrderBy(i => i).ToList();
        if (indices.Count == 0) return;
        int count = CurrentDocument.Slots.Count;
        if (indices[0] <= 0) return;

        // Move each selected slot -1 toward back (lower Spine index = lower in Photoshop list)
        var order = Enumerable.Range(0, count).ToList();
        var movingSet = new HashSet<int>(indices);
        for (int i = 1; i < count; i++)
        {
            if (movingSet.Contains(order[i]) && !movingSet.Contains(order[i - 1]))
                (order[i], order[i - 1]) = (order[i - 1], order[i]);
        }

        ExecuteSlotOrderPermutation(order, indices, indices.Count == 1 ? $"Move '{CurrentDocument.Slots[indices[0]].Name}' Backward" : $"Move {indices.Count} Layers Backward");
    }

    /// <summary>
    /// Reorders one or more slots via drag-and-drop in the Photoshop-ordered Layers list
    /// (displayInsertIndex 0 = very top / front-most, Slots.Count = very bottom / back-most).
    /// </summary>
    public void ReorderSlotsByDrag(IReadOnlyList<int> movingSlotIndices, int displayInsertIndex)
    {
        if (CurrentDocument == null || movingSlotIndices.Count == 0) return;
        int count = CurrentDocument.Slots.Count;
        if (count < 2) return;

        var movingSet = new HashSet<int>(movingSlotIndices.Where(i => i >= 0 && i < count));
        if (movingSet.Count == 0 || movingSet.Count == count) return;

        // Work in display order (top = count-1, bottom = 0)
        int clampedInsert = Math.Clamp(displayInsertIndex, 0, count);
        var displayOrder = new List<int>(count);
        for (int i = count - 1; i >= 0; i--) displayOrder.Add(i);

        // Count how many moving items were above the insertion point so we adjust the target index cleanly
        int removedAbove = 0;
        for (int d = 0; d < clampedInsert; d++)
            if (movingSet.Contains(displayOrder[d])) removedAbove++;

        var movingInDisplayOrder = displayOrder.Where(movingSet.Contains).ToList();
        var remaining = displayOrder.Where(i => !movingSet.Contains(i)).ToList();

        int adjustedInsert = Math.Clamp(clampedInsert - removedAbove, 0, remaining.Count);
        remaining.InsertRange(adjustedInsert, movingInDisplayOrder);

        // Check if order actually changed
        bool changed = false;
        for (int d = 0; d < count; d++)
        {
            if (remaining[d] != displayOrder[d]) { changed = true; break; }
        }
        if (!changed) return;

        // Convert back from display order (top -> bottom) to Spine draw order (0 -> count-1)
        remaining.Reverse();
        string desc = movingInDisplayOrder.Count == 1
            ? $"Reorder '{CurrentDocument.Slots[movingInDisplayOrder[0]].Name}'"
            : $"Reorder {movingInDisplayOrder.Count} layers";
        ExecuteSlotOrderPermutation(remaining, movingInDisplayOrder, desc);
    }

    private void ExecuteSlotOrderPermutation(List<int> newSpineOrder, IReadOnlyList<int> selectedOldIndices, string description)
    {
        if (CurrentDocument == null) return;
        int count = CurrentDocument.Slots.Count;
        var oldToNew = new int[count];
        for (int newIdx = 0; newIdx < count; newIdx++)
            oldToNew[newSpineOrder[newIdx]] = newIdx;

        UndoStack.Execute(new ReorderSlotsCommand(CurrentDocument, oldToNew, description));

        var newSelected = selectedOldIndices.Select(old => oldToNew[old]).ToList();
        int primaryNew = SelectedSlot != null && SelectedSlot.Index >= 0 && SelectedSlot.Index < count
            ? oldToNew[SelectedSlot.Index]
            : newSelected[0];

        RebuildRigStatePreservingView(primaryNew, newSelected);
        StatusText = description;
    }

    public void SelectDrivingBoneForSlot(SlotRowViewModel? row)
    {
        if (row == null || CurrentRigState == null) return;
        int boneIdx = FindPrimaryBoneForSlot(row.Slot);
        if (boneIdx >= 0 && boneIdx < Bones.Count)
        {
            SelectedBone = Bones[boneIdx];
            SelectedInspectorTabIndex = 0;
            SelectedOutlinerTabIndex = 1;
            StatusText = $"Selected bone '{Bones[boneIdx].Name}' for layer '{row.Name}'.";
        }
    }

    public List<int> GetBoundSlotIndicesForBone(int boneIndex)
    {
        var result = new List<int>();
        if (CurrentRigState == null || CurrentDocument == null || boneIndex < 0 || boneIndex >= CurrentRigState.Bones.Length)
            return result;

        var skin = CurrentRigState.ActiveSkin ?? CurrentDocument.DefaultSkin;
        for (int i = CurrentRigState.Slots.Length - 1; i >= 0; i--)
        {
            var slot = CurrentRigState.Slots[i];
            bool isBound = slot.Data.BoneIndex == boneIndex;

            if (!isBound && slot.Attachment is MeshAttachment liveMesh &&
                WeightEditor.GetBoundBoneIndices(liveMesh).Contains(boneIndex))
            {
                isBound = true;
            }

            if (!isBound && skin != null && skin.Attachments.TryGetValue(slot.Data.Index, out var attMap))
            {
                foreach (var att in attMap.Values)
                {
                    if (att is MeshAttachment skinMesh && WeightEditor.GetBoundBoneIndices(skinMesh).Contains(boneIndex))
                    {
                        isBound = true;
                        break;
                    }
                }
            }

            if (isBound)
                result.Add(slot.Data.Index);
        }
        return result;
    }

    [RelayCommand]
    public void SelectBoundLayersForSelectedBone()
    {
        if (SelectedBone == null || CurrentRigState == null) return;
        var boneName = SelectedBone.Name;
        var boundIndices = GetBoundSlotIndicesForBone(SelectedBone.Index);
        if (boundIndices.Count == 0)
        {
            StatusText = $"No layers are bound to bone '{boneName}'.";
            ShowToast("BONES", $"No layers bound to '{boneName}'", ToastKind.Info, 1600);
            return;
        }

        SelectedInspectorTabIndex = 0;
        SelectedOutlinerTabIndex = 0;
        SelectedSlot = FindSlotRow(boundIndices[0]);
        SelectedSlotsSyncRequested?.Invoke(boundIndices);
        string msg = boundIndices.Count == 1
            ? $"Selected 1 bound layer for bone '{boneName}'."
            : $"Selected {boundIndices.Count} bound layers for bone '{boneName}'.";
        StatusText = msg;
    }

    public AtlasRegion? GetAtlasRegionForSlot(SlotRowViewModel? row)
    {
        if (row == null || CurrentDocument == null || CurrentRigState == null) return null;
        return LayerThumbnailService.ResolveBestRegionForSlot(CurrentDocument, CurrentRigState, row.Slot);
    }

    private void RebuildRigStatePreservingView(int selectSlotIndex, IReadOnlyList<int>? multiSelectIndices = null)
    {
        if (CurrentDocument == null) return;
        var prevSkin = CurrentRigState?.ActiveSkin;
        CurrentRigState = new RigState(CurrentDocument);
        if (prevSkin != null) CurrentRigState.SetSkin(prevSkin);
        EvaluatePoseAtCurrentTime();
        RebuildSlotsListPreservingSelection(selectSlotIndex, multiSelectIndices);
        RigStateChanged?.Invoke(CurrentRigState, false);
        ViewportRedrawRequested?.Invoke();
    }

    internal void PopulateSlotsListInPhotoshopOrder()
    {
        Slots.Clear();
        if (CurrentDocument == null || CurrentRigState == null) return;
        for (int i = CurrentRigState.Slots.Length - 1; i >= 0; i--)
        {
            var s = CurrentRigState.Slots[i];
            var thumb = _layerThumbnailService.GetSlotThumbnail(CurrentDocument, CurrentRigState, s);
            Slots.Add(new SlotRowViewModel(s, thumb));
        }
        OnPropertyChanged(nameof(HasAnyHiddenSlots));
    }

    private void RebuildSlotsListPreservingSelection(int? forceIndex = null, IReadOnlyList<int>? multiSelectIndices = null)
    {
        if (CurrentRigState == null) return;
        int prevIdx = forceIndex ?? SelectedSlot?.Index ?? -1;
        PopulateSlotsListInPhotoshopOrder();
        var primaryRow = FindSlotRow(prevIdx) ?? Slots.FirstOrDefault();
        SelectedSlot = primaryRow;
        if (multiSelectIndices != null && multiSelectIndices.Count > 0)
            SelectedSlotsSyncRequested?.Invoke(multiSelectIndices);
        else if (primaryRow != null)
            SelectedSlotsSyncRequested?.Invoke(new[] { primaryRow.Index });
    }

    partial void OnSelectedConstraintChanged(ConstraintRowViewModel? value)
    {
        _suppressConstraintSync = true;
        try
        {
            if (value == null || CurrentDocument == null)
            {
                HasSelectedConstraint = false;
                return;
            }
            HasSelectedConstraint = true;
            if (value.Kind == "IK")
            {
                var ik = CurrentDocument.IkConstraints.FirstOrDefault(c => c.Name == value.Name);
                SelectedConstraintMix = ik?.Mix ?? 1.0;
                SelectedConstraintEditLabel = $"IK Mix ({value.Name})";
            }
            else if (value.Kind == "Transform")
            {
                var tc = CurrentDocument.TransformConstraints.FirstOrDefault(c => c.Name == value.Name);
                SelectedConstraintMix = tc?.MixRotate ?? 0.0;
                SelectedConstraintEditLabel = $"Transform MixRotate ({value.Name})";
            }
            else
            {
                HasSelectedConstraint = false;
            }
        }
        finally
        {
            _suppressConstraintSync = false;
        }
    }

    partial void OnSelectedConstraintMixChanged(double value)
    {
        if (_suppressConstraintSync || SelectedConstraint == null || CurrentDocument == null) return;
        float v = (float)value;
        if (SelectedConstraint.Kind == "IK")
        {
            var ik = CurrentDocument.IkConstraints.FirstOrDefault(c => c.Name == SelectedConstraint.Name);
            if (ik != null && MathF.Abs(ik.Mix - v) > 0.005f)
            {
                UndoStack.Execute(new EditIkConstraintCommand(ik, Math.Clamp(v, 0f, 1f), ik.Softness, ik.BendDirection, ik.Compress, ik.Stretch));
                EvaluatePoseAtCurrentTime();
                ViewportRedrawRequested?.Invoke();
            }
        }
        else if (SelectedConstraint.Kind == "Transform")
        {
            var tc = CurrentDocument.TransformConstraints.FirstOrDefault(c => c.Name == SelectedConstraint.Name);
            if (tc != null && MathF.Abs(tc.MixRotate - v) > 0.005f)
            {
                UndoStack.Execute(new EditTransformConstraintCommand(tc, v, tc.MixX, tc.MixY, tc.MixScaleX, tc.MixScaleY, tc.MixShearY));
                EvaluatePoseAtCurrentTime();
                ViewportRedrawRequested?.Invoke();
            }
        }
    }

    private void RebuildConstraintsSummary()
    {
        if (CurrentDocument == null) return;
        var doc = CurrentDocument;
        string? prevName = SelectedConstraint?.Name;
        Constraints.Clear();
        var cList = new List<ConstraintRowViewModel>();
        foreach (var ik in doc.IkConstraints)
            cList.Add(new ConstraintRowViewModel { Order = ik.Order, Kind = "IK", Name = ik.Name, Summary = $"{ik.BoneIndices.Count}-bone → {doc.Bones[ik.TargetBoneIndex].Name} (mix={ik.Mix:0.##})" });
        foreach (var tc in doc.TransformConstraints)
            cList.Add(new ConstraintRowViewModel { Order = tc.Order, Kind = "Transform", Name = tc.Name, Summary = $"{tc.BoneIndices.Count} bone(s) → {doc.Bones[tc.TargetBoneIndex].Name} (rot={tc.MixRotate:0.##}, x={tc.MixX:0.##}, y={tc.MixY:0.##})" });
        foreach (var pc in doc.PathConstraints)
            cList.Add(new ConstraintRowViewModel { Order = pc.Order, Kind = "Path", Name = pc.Name, Summary = $"{pc.BoneIndices.Count} bone(s) → {doc.Slots[pc.TargetSlotIndex].Name}" });
        foreach (var item in cList.OrderBy(c => c.Order))
            Constraints.Add(item);
        if (prevName != null)
            SelectedConstraint = Constraints.FirstOrDefault(c => c.Name == prevName);
    }

    // =========================================================================
    // Timeline Keyframe Sync & VFX Flipbook Detection
    // =========================================================================

    public void RefreshDiagnosticsAndFlipbooks()
    {
        Flipbooks.Clear();
        if (CurrentDocument == null)
        {
            ActiveAnimationKeyTimes = null;
            return;
        }

        ActiveFps = CurrentDocument.Header.Fps > 0 ? CurrentDocument.Header.Fps : 30f;
        ActiveAnimationKeyTimes = _activeAnimation != null ? TimelineEditor.GetAllKeyTimes(_activeAnimation) : null;

        foreach (var fb in FlipbookManager.DetectFlipbooks(CurrentDocument, _activeAnimation))
            Flipbooks.Add(fb);
    }

    public async Task<bool> ImportFlipbookFolderAsync(string folderPath)
    {
        if (CurrentDocument == null || _activeAnimation == null || SelectedSlot == null)
        {
            StatusText = "Select a target Slot in the Outliner (with an active animation) before importing a flipbook.";
            return false;
        }

        var opts = new FlipbookImportOptions
        {
            SlotIndex = SelectedSlot.Index,
            RegionPrefix = string.IsNullOrWhiteSpace(FlipbookPrefix) ? $"vfx_{SelectedSlot.Name}" : FlipbookPrefix,
            Fps = (float)Math.Clamp(FlipbookImportFps, 1.0, 120.0),
            BlendMode = (SlotBlendMode)Math.Clamp(FlipbookBlendIndex, 0, 3),
            LoopToAnimationDuration = true
        };

        var doc = CurrentDocument;
        string animationName = _activeAnimation.Name;
        string slotName = SelectedSlot.Name;
        int revision = UndoStack.Revision;
        IsBusy = true;
        StatusText = $"Importing PNG flipbook onto slot '{SelectedSlot.Name}' & repacking atlas...";
        try
        {
            int count = 0;
            var cmd = await Task.Run(() =>
                FlipbookManager.BuildImportPngSequenceCommand(doc, animationName, folderPath, opts, out count));
            if (!CanApplyImport(UndoStack.Revision == revision)) return false;

            UndoStack.Execute(cmd);
            AfterDocumentMutated($"Imported {count}-frame VFX flipbook onto '{slotName}' ({opts.Fps:0} FPS, {opts.BlendMode}).");
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"Flipbook import failed: {ex.Message}";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public bool CanAcceptSpinePngLayerDrop => HasLoadedRig && IsSpineEditorView;

    public async Task<bool> ImportPngLayersAsync(IReadOnlyList<string> imagePaths)
    {
        if (CurrentDocument == null || imagePaths == null || imagePaths.Count == 0)
            return false;

        var valid = imagePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) && AtlasTextureLoader.IsSupportedImageExtension(p))
            .ToList();
        if (valid.Count == 0)
            return false;

        IsBusy = true;
        StatusText = valid.Count == 1
            ? $"Adding image layer '{Path.GetFileName(valid[0])}' & repacking atlas..."
            : $"Adding {valid.Count} image layers & repacking atlas...";
        try
        {
            var doc = CurrentDocument;
            int revision = UndoStack.Revision;
            var cmd = await Task.Run(() => PngLayerImporter.PrepareAddImageLayers(doc, valid, SlotBlendMode.Normal));
            if (!CanApplyImport(UndoStack.Revision == revision)) return false;

            UndoStack.Execute(cmd);
            string msg = cmd.Entries.Count == 1
                ? $"Added image layer '{cmd.Entries[0].Slot.Name}' ({cmd.Entries[0].Attachment.Width:0}×{cmd.Entries[0].Attachment.Height:0})."
                : $"Added {cmd.Entries.Count} image layers to Scene.";
            AfterDocumentMutated(msg);
            SelectedInspectorTabIndex = 0; // show the new layer, whatever was open
            SelectedOutlinerTabIndex = 0;

            var last = cmd.Entries[^1];
            var addedSlotRow = FindSlotRow(last.Slot.Index);
            if (addedSlotRow != null)
            {
                UpdateSelectedSlots(new[] { addedSlotRow });
                SelectedSlotsSyncRequested?.Invoke(new[] { last.Slot.Index });
            }
            if (last.Bone.Index >= 0 && last.Bone.Index < Bones.Count)
            {
                SelectedBone = Bones[last.Bone.Index];
            }

            ShowToast(
                cmd.Entries.Count == 1 ? "LAYER ADDED" : "LAYERS ADDED",
                cmd.Entries.Count == 1 ? last.Slot.Name : $"{cmd.Entries.Count} PNG layers added",
                ToastKind.Success,
                2000);
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"Image layer import failed: {ex.Message}";
            ShowToast("LAYER IMPORT FAILED", ex.Message, ToastKind.Warning, 3000);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
