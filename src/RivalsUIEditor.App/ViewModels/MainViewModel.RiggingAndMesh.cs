using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RivalsUIEditor.App.Controls;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Export;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.App.ViewModels;

public sealed partial class MainViewModel
{
    public event Action<WeightBrushMode, float, float>? WeightBrushChanged;
    public event Action<AnimationData?, float>? GhostContextChanged;

    // =========================================================================
    // Ghosting / Onion Skinning
    // =========================================================================

    [ObservableProperty] private bool _ghostingEnabled;
    [ObservableProperty] private int _ghostBeforeCount = 3;
    [ObservableProperty] private int _ghostAfterCount = 3;
    [ObservableProperty] private int _ghostStepFrames = 3;

    partial void OnGhostingEnabledChanged(bool value) { PushRenderOptions(); PushGhostContext(); }
    partial void OnGhostBeforeCountChanged(int value) => PushRenderOptions();
    partial void OnGhostAfterCountChanged(int value) => PushRenderOptions();
    partial void OnGhostStepFramesChanged(int value) => PushRenderOptions();

    private void PushGhostContext() => GhostContextChanged?.Invoke(_activeAnimation, (float)_exactAnimTime);

    // =========================================================================
    // Phase 4 Tool Palette Flags & Weight Brush State
    // =========================================================================

    public bool IsEditMeshTool => ActiveTool == ViewportTool.EditMesh;
    public bool IsWeightsTool => ActiveTool == ViewportTool.Weights;
    public bool IsWeightBrushActive => IsWeightsTool && WeightBrushModeIndex != 2; // Direct mode has no brush
    public bool IsCreateBoneTool => ActiveTool == ViewportTool.CreateBone;

    [ObservableProperty] private int _selectedInspectorTabIndex = 0; // 0=Scene, 1=Atlas, 2=Media, 3=Mesh, 4=Tools
    [ObservableProperty] private int _selectedOutlinerTabIndex = 0;  // 0=Layers(Slots), 1=Bones, 2=Constraints
    [ObservableProperty] private int _selectedMediaSubTabIndex = 0;  // 0=GIF Clips, 1=Flipbooks

    public bool IsInspectorScene => SelectedInspectorTabIndex == 0;
    public bool IsInspectorAtlas => SelectedInspectorTabIndex == 1;
    public bool IsInspectorMedia => SelectedInspectorTabIndex == 2;
    public bool IsInspectorMesh => SelectedInspectorTabIndex == 3;
    public bool IsInspectorTools => SelectedInspectorTabIndex == 4;

    public bool IsSceneLayers => SelectedOutlinerTabIndex == 0;
    public bool IsSceneBones => SelectedOutlinerTabIndex == 1;
    public bool IsSceneConstraints => SelectedOutlinerTabIndex == 2;

    public bool IsMediaGif => SelectedMediaSubTabIndex == 0;
    public bool IsMediaFlipbooks => SelectedMediaSubTabIndex == 1;

    partial void OnSelectedInspectorTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsInspectorScene));
        OnPropertyChanged(nameof(IsInspectorAtlas));
        OnPropertyChanged(nameof(IsInspectorMedia));
        OnPropertyChanged(nameof(IsInspectorMesh));
        OnPropertyChanged(nameof(IsInspectorTools));
    }

    partial void OnSelectedOutlinerTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsSceneLayers));
        OnPropertyChanged(nameof(IsSceneBones));
        OnPropertyChanged(nameof(IsSceneConstraints));
    }

    partial void OnSelectedMediaSubTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsMediaGif));
        OnPropertyChanged(nameof(IsMediaFlipbooks));
    }

    [RelayCommand]
    public void SetInspectorTab(string indexStr)
    {
        if (int.TryParse(indexStr, out int idx))
            SelectedInspectorTabIndex = Math.Clamp(idx, 0, 4);
    }

    [RelayCommand]
    public void SetSceneSubTab(string indexStr)
    {
        if (int.TryParse(indexStr, out int idx))
            SelectedOutlinerTabIndex = Math.Clamp(idx, 0, 2);
    }

    [RelayCommand]
    public void SetMediaSubTab(string indexStr)
    {
        if (int.TryParse(indexStr, out int idx))
            SelectedMediaSubTabIndex = Math.Clamp(idx, 0, 1);
    }
    [ObservableProperty] private int _weightBrushModeIndex = 0; // 0=Add, 1=Remove, 2=Direct
    [ObservableProperty] private double _weightBrushRadius = 46.0;
    [ObservableProperty] private double _weightBrushStrength = 0.25;

    [ObservableProperty] private bool _hasSelectedMesh;
    [ObservableProperty] private bool _selectedMeshIsWeighted;
    [ObservableProperty] private bool _canConvertSelectedSlotToMesh;
    [ObservableProperty] private string _selectedMeshSummary = "Select a slot with a Mesh or Region attachment";
    [ObservableProperty] private double _traceAlphaThreshold = 24.0;
    [ObservableProperty] private double _traceSimplifyEpsilon = 6.0;
    [ObservableProperty] private int _interiorGridDivisions = 3;

    private int _weightVertex = -1;
    private SlotData? _weightVertexSlot;
    private (MeshAttachment Mesh, MeshSnapshot Before)? _weightEdit; // open while a weight is being dragged or typed
    private double _weightDragFrom;
    [ObservableProperty] private string _weightVertexLabel = string.Empty;
    public ObservableCollection<WeightBoneRowViewModel> BoundMeshBones { get; } = new();
    public WeightBoneRowViewModel? SelectedWeightBone
    {
        get => BoundMeshBones.FirstOrDefault(r => r.Index == SelectedBone?.Index);
        set { if (value != null) SelectBoneByIndex(value.Index); }
    }

    partial void OnWeightBrushModeIndexChanged(int value) { OnPropertyChanged(nameof(IsWeightBrushActive)); PushWeightBrush(); RefreshVertexWeights(); }
    partial void OnWeightBrushRadiusChanged(double value) => PushWeightBrush();
    partial void OnWeightBrushStrengthChanged(double value) => PushWeightBrush();

    private void PushWeightBrush()
    {
        var mode = WeightBrushModeIndex switch { 1 => WeightBrushMode.Remove, 2 => WeightBrushMode.Direct, _ => WeightBrushMode.Add };
        WeightBrushChanged?.Invoke(mode, (float)WeightBrushRadius, (float)WeightBrushStrength);
    }

    public void SelectSlotByIndex(int slotIndex)
    {
        var row = FindSlotRow(slotIndex);
        if (row != null) SelectedSlot = row;
    }

    /// <summary>In Rig mode these tools work on the picked image itself. Everywhere else only a bone can be edited.</summary>
    public bool PicksImages => IsRigMode && ActiveTool is ViewportTool.Select or ViewportTool.Translate or ViewportTool.Rotate or ViewportTool.Scale or ViewportTool.Transform or ViewportTool.EditMesh or ViewportTool.Measure;

    /// <summary>Lets go of the bone so the image can be edited alone, or takes the bone that drives it where only bones can be edited.</summary>
    private void TargetSelectedImage()
    {
        int bone = PicksImages || SelectedSlot == null ? -1 : FindPrimaryBoneForSlot(SelectedSlot.Slot);
        SelectedBone = bone >= 0 && bone < Bones.Count ? Bones[bone] : null;
    }

    /// <summary>
    /// Called when the user clicks a visible mesh or region part directly in the viewport.
    /// Synchronizes Outliner Slots, Outliner Bones, and Textures &amp; Atlas selection.
    /// </summary>
    public void SelectSlotFromViewport(int slotIndex)
    {
        if (CurrentRigState == null || slotIndex < 0 || slotIndex >= CurrentRigState.Slots.Length) return;
        var row = FindSlotRow(slotIndex);
        if (row == null) return;
        SelectedSlot = row;
        SelectedSlotsSyncRequested?.Invoke(new[] { slotIndex });

        // In Weights mode the brush bone stays pinned
        if (ActiveTool != ViewportTool.Weights) TargetSelectedImage();

        if (SelectedInspectorTabIndex == 0)
            SelectedOutlinerTabIndex = 0; // Focus Layers (Slots) list when Scene tab is open

        if (slotIndex < CurrentRigState.Slots.Length)
        {
            var s = CurrentRigState.Slots[slotIndex];
            string attName = s.Attachment?.Name ?? "(empty)";
            StatusText = PicksImages
                ? $"Selected image '{s.Data.Name}' ({attName}). Move, rotate and scale leave its bones alone; click a bone to edit the bone."
                : $"Selected layer '{s.Data.Name}' ({attName}) · Bone: {SelectedBone?.Name ?? s.Bone.Data.Name}";
        }
    }

    /// <summary>
    /// Ctrl+Click in the viewport toggles a layer in/out of the multi-layer selection
    /// so the user can move, rotate, or scale multiple layers around their median anchor.
    /// </summary>
    public void ToggleSlotSelectionFromViewport(int slotIndex)
    {
        if (CurrentRigState == null || slotIndex < 0 || slotIndex >= CurrentRigState.Slots.Length) return;
        var row = FindSlotRow(slotIndex);
        if (row == null) return;

        var currentIndices = SelectedSlots.Select(r => r.Index).ToList();
        if (currentIndices.Count == 0 && SelectedSlot != null)
            currentIndices.Add(SelectedSlot.Index);

        if (currentIndices.Contains(slotIndex))
        {
            if (currentIndices.Count > 1)
                currentIndices.Remove(slotIndex);
        }
        else
        {
            currentIndices.Add(slotIndex);
        }

        var rows = currentIndices
            .Select(FindSlotRow)
            .Where(r => r != null)
            .Cast<SlotRowViewModel>()
            .ToList();
        UpdateSelectedSlots(rows);
        SelectedSlot = rows.LastOrDefault();
        SelectedSlotsSyncRequested?.Invoke(currentIndices);
        if (PicksImages) SelectedBone = null;

        if (SelectedInspectorTabIndex == 0)
            SelectedOutlinerTabIndex = 0;

        StatusText = rows.Count > 1
            ? $"Selected {rows.Count} layers (Median Point Anchor ready)"
            : $"Selected layer '{row.Name}'";
    }

    public bool CanReparentBone(int boneIndex, int newParentIndex)
    {
        if (CurrentDocument == null) return false;
        if (boneIndex <= 0 || boneIndex >= CurrentDocument.Bones.Count) return false;
        if (newParentIndex < 0 || newParentIndex >= CurrentDocument.Bones.Count) return false;
        if (CurrentDocument.Bones[boneIndex].ParentIndex == newParentIndex) return false;
        return !RigDeletionManager.IsBoneSelfOrDescendant(CurrentDocument, newParentIndex, boneIndex);
    }

    public bool ReparentBone(int boneIndex, int newParentIndex)
    {
        if (CurrentDocument == null) return false;
        if (!CanReparentBone(boneIndex, newParentIndex))
        {
            if (boneIndex <= 0)
                ShowToast("REPARENT", "Root bone cannot be reparented.", ToastKind.Warning, 2000);
            else if (RigDeletionManager.IsBoneSelfOrDescendant(CurrentDocument, newParentIndex, boneIndex))
                ShowToast("REPARENT", "Cannot parent a bone under itself or its own child.", ToastKind.Warning, 2200);
            return false;
        }

        string boneName = CurrentDocument.Bones[boneIndex].Name;
        string parentName = CurrentDocument.Bones[newParentIndex].Name;
        var cmd = RigDeletionManager.BuildReparentBoneCommand(CurrentDocument, boneIndex, newParentIndex, out int newBoneIdx);
        if (cmd == null) return false;

        UndoStack.Execute(cmd);
        RebuildFullRigAfterStructureEdit(newBoneIdx, $"Reparented bone '{boneName}' → '{parentName}'.");
        ShowToast("REPARENTED", $"{boneName} → {parentName}", ToastKind.Success, 1800);
        return true;
    }

    /// <summary>
    /// Called when the user clicks a bone directly in the viewport.
    /// Synchronizes Outliner Bones, primary attached Slot, and Textures &amp; Atlas selection.
    /// </summary>
    public void SelectBoneFromViewport(int boneIndex)
    {
        if (boneIndex < 0 || boneIndex >= Bones.Count) return;
        SelectedBone = Bones[boneIndex];

        // Unless painting weights on the active mesh, also sync the top-most visible slot driven by this bone
        if (ActiveTool != ViewportTool.Weights && CurrentRigState != null)
        {
            int slotIdx = FindPrimarySlotForBone(boneIndex);
            var row = FindSlotRow(slotIdx);
            if (row != null)
            {
                SelectedSlot = row;
                SelectedSlotsSyncRequested?.Invoke(new[] { slotIdx });
            }
        }

        if (SelectedInspectorTabIndex == 0)
            SelectedOutlinerTabIndex = 1; // Focus Bones list when Scene tab is open
    }

    private static int FindPrimaryBoneForSlot(SlotState slot)
    {
        int directBone = slot.Bone.Data.Index;
        if (slot.Attachment is MeshAttachment mesh && mesh.VertexData.IsWeighted)
        {
            // Pick the highest total-weight bone (preferring non-root when weighted)
            var table = WeightEditor.ExtractWeightTable(mesh, directBone);
            var sums = new System.Collections.Generic.Dictionary<int, float>();
            for (int i = 0; i < table.Length; i++)
            {
                foreach (var kv in table[i])
                    sums[kv.Key] = sums.GetValueOrDefault(kv.Key) + kv.Value;
            }
            int bestBone = directBone;
            float bestWeight = -1f;
            foreach (var kv in sums)
            {
                float score = kv.Key == 0 ? kv.Value * 0.25f : kv.Value;
                if (score > bestWeight) { bestWeight = score; bestBone = kv.Key; }
            }
            return bestBone;
        }
        return directBone;
    }

    private int FindPrimarySlotForBone(int boneIndex)
    {
        if (CurrentRigState == null) return -1;
        // 1. Top-most visible slot directly attached to this bone
        for (int i = CurrentRigState.DrawOrder.Length - 1; i >= 0; i--)
        {
            var s = CurrentRigState.DrawOrder[i];
            if (s.Visible && s.Color.A > 0.01f && s.Bone.Data.Index == boneIndex && s.Attachment is MeshAttachment or RegionAttachment)
                return s.Data.Index;
        }
        // 2. Top-most visible weighted mesh influenced by this bone
        for (int i = CurrentRigState.DrawOrder.Length - 1; i >= 0; i--)
        {
            var s = CurrentRigState.DrawOrder[i];
            if (s.Visible && s.Color.A > 0.01f && s.Attachment is MeshAttachment m && WeightEditor.GetBoundBoneIndices(m).Contains(boneIndex))
                return s.Data.Index;
        }
        return -1;
    }

    internal void SyncAtlasRegionForSelectedSlot()
    {
        if (SelectedSlot == null || CurrentRigState == null) return;
        int idx = SelectedSlot.Index;
        if (idx < 0 || idx >= CurrentRigState.Slots.Length) return;
        var att = CurrentRigState.Slots[idx].Attachment;
        AtlasRegion? region = att switch
        {
            MeshAttachment m => m.Region,
            RegionAttachment r => r.Region,
            _ => null
        };
        if (region == null) return;

        // Switch atlas page if needed
        if (region.PageIndex >= 0 && region.PageIndex < AtlasPages.Count)
        {
            var targetPage = AtlasPages[region.PageIndex];
            if (SelectedAtlasPage != targetPage)
                SelectedAtlasPage = targetPage;
        }

        // Clear region search filter if it would hide the picked region
        if (!FilteredAtlasRegions.Contains(region) && !string.IsNullOrEmpty(RegionSearchQuery))
            RegionSearchQuery = string.Empty;

        if (FilteredAtlasRegions.Contains(region))
            SelectedAtlasRegion = region;
    }

    private void EnsureMeshSlotSelected()
    {
        if (CurrentRigState == null || Slots.Count == 0) return;

        // Keep current slot if it already has a MeshAttachment
        if (SelectedSlot != null && SelectedSlot.Index >= 0 && SelectedSlot.Index < CurrentRigState.Slots.Length &&
            CurrentRigState.Slots[SelectedSlot.Index].Attachment is MeshAttachment)
            return;

        // 1. Prefer a visible mesh slot attached to or weighted to the currently selected bone
        int selBone = SelectedBone?.Index ?? -1;
        if (selBone >= 0)
        {
            for (int i = CurrentRigState.DrawOrder.Length - 1; i >= 0; i--)
            {
                var slot = CurrentRigState.DrawOrder[i];
                if (slot.Color.A <= 0.01f || slot.Attachment is not MeshAttachment m) continue;
                if (slot.Bone.Data.Index == selBone || WeightEditor.GetBoundBoneIndices(m).Contains(selBone))
                {
                    SelectSlotByIndex(slot.Data.Index);
                    return;
                }
            }
        }

        // 2. Otherwise pick the top-most visible MeshAttachment slot
        for (int i = CurrentRigState.DrawOrder.Length - 1; i >= 0; i--)
        {
            var slot = CurrentRigState.DrawOrder[i];
            if (slot.Color.A > 0.01f && slot.Attachment is MeshAttachment)
            {
                SelectSlotByIndex(slot.Data.Index);
                return;
            }
        }

        // 3. Fallback: any MeshAttachment slot even if hidden at current frame
        for (int i = 0; i < CurrentRigState.Slots.Length; i++)
        {
            if (CurrentRigState.Slots[i].Attachment is MeshAttachment)
            {
                SelectSlotByIndex(i);
                return;
            }
        }
    }

    private void NotifyMeshAndWeightToolFlags()
    {
        OnPropertyChanged(nameof(IsEditMeshTool));
        OnPropertyChanged(nameof(IsWeightsTool));
        OnPropertyChanged(nameof(IsWeightBrushActive));
        OnPropertyChanged(nameof(IsCreateBoneTool));
        if (ActiveTool is ViewportTool.CreateBone or ViewportTool.EditMesh)
            IsRigMode = true; // Edit Mesh can go back to Animate, where dragging a vertex bends the picture and keys a deform

        if (ActiveTool is ViewportTool.EditMesh or ViewportTool.Weights)
        {
            EnsureMeshSlotSelected();
            SelectedInspectorTabIndex = 3; // Open "Mesh" inspector tab automatically

            if (ActiveTool == ViewportTool.Weights)
            {
                if (!ShowBones) ShowBones = true;
                PushWeightBrush();
            }

            var (slot, mesh) = GetSelectedSlotMesh();
            if (slot != null && mesh != null)
            {
                StatusText = ActiveTool == ViewportTool.EditMesh
                    ? $"Edit Mesh: '{mesh.Name}' ({mesh.VertexData.WorldVerticesLength / 2} verts) — Ctrl+click adds a vertex, Alt+click deletes one. Dragging one keeps the picture in place, with Shift it follows an edge."
                    : $"Paint Weights: '{mesh.Name}' → " + (SelectedBone == null
                        ? "no bone selected, click one to paint its weights."
                        : $"bone '{SelectedBone.Name}' — paint vertices in viewport, click a bone or mesh to switch.");
            }
            else
            {
                StatusText = "No MeshAttachment slot found on this rig — select a Region slot in Outliner and click 'Convert to Mesh' in Mesh & Weights.";
            }
        }
    }

    private (SlotState? Slot, MeshAttachment? Mesh) GetSelectedSlotMesh()
    {
        if (CurrentRigState == null || SelectedSlot == null) return (null, null);
        int idx = SelectedSlot.Index;
        if (idx < 0 || idx >= CurrentRigState.Slots.Length) return (null, null);
        var slot = CurrentRigState.Slots[idx];
        return (slot, slot.Attachment as MeshAttachment);
    }

    private void SyncMeshAndWeightsInspector()
    {
        if (CurrentRigState == null || SelectedSlot == null || CurrentDocument == null)
        {
            BoundMeshBones.Clear();
            HasSelectedMesh = false;
            CanConvertSelectedSlotToMesh = false;
            SelectedMeshSummary = "Select a slot in Outliner";
            return;
        }

        var slot = CurrentRigState.Slots[SelectedSlot.Index];
        if (slot.Attachment is MeshAttachment mesh)
        {
            HasSelectedMesh = true;
            SelectedMeshIsWeighted = mesh.VertexData.IsWeighted;
            CanConvertSelectedSlotToMesh = false;
            int verts = mesh.VertexData.WorldVerticesLength / 2;
            var bound = WeightEditor.GetBoundBoneIndices(mesh);
            SelectedMeshSummary = $"{mesh.Name}: {verts} vertices, {(mesh.VertexData.IsWeighted ? $"weighted to {bound.Count} {(bound.Count == 1 ? "bone" : "bones")}" : "no weights")}";
            if (!mesh.VertexData.IsWeighted) bound.Add(slot.Bone.Data.Index); // every vertex follows the layer's bone
            var rows = bound.Select(bIdx => new WeightBoneRowViewModel
            {
                Index = bIdx,
                Label = $"#{bIdx}  {(bIdx >= 0 && bIdx < CurrentDocument.Bones.Count ? CurrentDocument.Bones[bIdx].Name : $"bone#{bIdx}")}",
                Edited = EditVertexWeight
            }).ToList();
            if (!rows.Select(r => r.Label).SequenceEqual(BoundMeshBones.Select(r => r.Label))) // an unchanged list keeps its scroll position
            {
                BoundMeshBones.Clear();
                foreach (var row in rows) BoundMeshBones.Add(row);
            }
            RefreshVertexWeights();
        }
        else if (slot.Attachment is RegionAttachment reg)
        {
            HasSelectedMesh = false;
            CanConvertSelectedSlotToMesh = true;
            SelectedMeshSummary = $"Quad Region '{reg.Name}' ({reg.Width:0}×{reg.Height:0}). Convert to Mesh to edit vertices and weights.";
        }
        else
        {
            HasSelectedMesh = false;
            CanConvertSelectedSlotToMesh = false;
            SelectedMeshSummary = $"Slot '{slot.Data.Name}' has {(slot.Attachment?.Type.ToString() ?? "no")} attachment.";
        }
    }

    public void HandleWeightVertexPicked(int vertex)
    {
        (_weightVertex, _weightVertexSlot) = (vertex, GetSelectedSlotMesh().Slot?.Data);
        RefreshVertexWeights();
        if (WeightBrushModeIndex != 2) return;
        SelectedWeightBone ??= BoundMeshBones.MaxBy(r => r.Percent); // the selected bone doesn't move this mesh: take the vertex's strongest
        StatusText = $"Vertex #{vertex}: drag it up or down to change '{SelectedBone?.Name}', or pick another bone in Bound Bones.";
    }

    /// <summary>Changes the selected bone's share of the held vertex by this many percent since the drag began.</summary>
    public void HandleWeightVertexDragged(double percent)
    {
        if (SelectedWeightBone is not { } row) return;
        if (_weightEdit == null) _weightDragFrom = row.Percent;
        row.Percent = Math.Clamp(_weightDragFrom + percent, 0, 100);
    }

    private void EditVertexWeight(WeightBoneRowViewModel row, double percent)
    {
        var (slot, mesh) = GetSelectedSlotMesh();
        if (CurrentDocument == null || CurrentRigState == null || slot == null || mesh == null) return;
        // Every step of a drag starts from the original weights, so dragging to 100% and back keeps the other bones' proportions.
        if (_weightEdit is { } edit) MeshEditor.RestoreSnapshot(edit.Mesh, edit.Before, CurrentDocument.Atlas);
        else _weightEdit = (mesh, MeshEditor.TakeSnapshot(mesh, CurrentDocument));

        if (!WeightEditor.SetVertexWeight(CurrentRigState, slot, mesh, _weightVertex, row.Index, (float)(percent / 100.0)))
            StatusText = $"Vertex #{_weightVertex} follows only this bone. Raise another bone's weight instead (Bind Bone adds one).";
        RefreshVertexWeights();
        ViewportRedrawRequested?.Invoke();
    }

    public void CommitVertexWeight()
    {
        if (_weightEdit is not { } edit || CurrentDocument == null) return;
        _weightEdit = null;
        if (edit.Before.Vertices.SequenceEqual(edit.Mesh.VertexData.Vertices)) RefreshVertexWeights(); // refused or dragged back
        else HandleMeshEditCommitted(edit.Mesh, edit.Before, MeshEditor.TakeSnapshot(edit.Mesh, CurrentDocument), $"Set Weights of Vertex #{_weightVertex}");
    }

    private void RefreshVertexWeights()
    {
        var (slot, mesh) = GetSelectedSlotMesh();
        var table = slot != null && mesh != null ? WeightEditor.ExtractWeightTable(mesh, slot.Bone.Data.Index) : null;
        var weights = _weightVertexSlot == slot?.Data ? table?.ElementAtOrDefault(_weightVertex) : null;
        bool direct = WeightBrushModeIndex == 2;
        WeightVertexLabel = weights != null ? $"Vertex #{_weightVertex}" : $"Weights tool (G): {(direct ? "click" : "hover")} a vertex";
        for (int i = 0; i < BoundMeshBones.Count; i++)
        {
            var row = BoundMeshBones[i];
            var c = NameplateViewportControl.WeightColor(i);
            row.Swatch = new SolidColorBrush(Color.FromRgb(c.Red, c.Green, c.Blue));
            row.HasVertex = weights != null;
            row.CanEdit = direct;
            row.Show(Math.Round((weights?.GetValueOrDefault(row.Index) ?? 0f) * 100.0, 1));
        }
        OnPropertyChanged(nameof(SelectedWeightBone));
    }

    // =========================================================================
    // Mesh Authoring Commands
    // =========================================================================

    [RelayCommand]
    public void ConvertSelectedSlotToMesh()
    {
        if (CurrentDocument == null || CurrentRigState == null || SelectedSlot == null) return;
        var slot = CurrentRigState.Slots[SelectedSlot.Index];
        if (slot.Attachment is not RegionAttachment reg) return;
        var skin = CurrentRigState.ActiveSkin ?? CurrentDocument.DefaultSkin;
        if (skin == null) return;

        string key = slot.Data.AttachmentName ?? reg.Name;
        int nextId = CurrentDocument.Skins.SelectMany(s => s.Attachments.Values).SelectMany(d => d.Values)
            .OfType<VertexAttachment>().Select(v => v.Id).DefaultIfEmpty(0).Max() + 1;

        var mesh = MeshEditor.CreateMeshFromRegion(reg, CurrentDocument.Atlas, nextId);
        UndoStack.Execute(new ConvertRegionToMeshCommand(skin, slot.Data.Index, key, reg, mesh));
        CurrentRigState.SetSkin(skin);
        EvaluatePoseAtCurrentTime();
        SyncMeshAndWeightsInspector();
        PushRenderOptions();
        ViewportRedrawRequested?.Invoke();
        SelectedSlot.SyncFromState(); // shows its MESH badge
        StatusText = $"Converted '{key}' to 4-vertex MeshAttachment.";
    }

    [RelayCommand]
    public void TraceAlphaHull()
    {
        if (CurrentDocument?.Atlas == null) return;
        var (slot, mesh) = GetSelectedSlotMesh();
        if (slot == null || mesh == null) return;

        var before = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        int hullVerts = MeshEditor.TraceAlphaHull(CurrentRigState!, slot, CurrentDocument.Atlas, mesh, (byte)Math.Clamp(TraceAlphaThreshold, 1, 250), (float)TraceSimplifyEpsilon);
        if (hullVerts < 3)
        {
            StatusText = "Auto-Trace could not find an opaque contour for this mesh's region.";
            return;
        }
        var after = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        UndoStack.PushAlreadyExecuted(new EditMeshCommand($"Auto-Trace '{mesh.Name}'", mesh, CurrentDocument.Atlas, before, after));
        EvaluatePoseAtCurrentTime();
        SyncMeshAndWeightsInspector();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Auto-Traced '{mesh.Name}': {hullVerts} outline vertices around the art, {mesh.RegionUVs.Length / 2 - hullVerts} inner vertices kept.";
    }

    [RelayCommand]
    public void GenerateMeshInterior()
    {
        if (CurrentDocument == null) return;
        var (slot, mesh) = GetSelectedSlotMesh();
        if (slot == null || mesh == null) return;

        var before = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        int added = MeshEditor.GenerateInteriorVertices(CurrentRigState!, slot, mesh, CurrentDocument.Atlas, InteriorGridDivisions);
        if (added == 0)
        {
            StatusText = "No new interior vertices fit inside the hull at this grid spacing.";
            return;
        }
        var after = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        UndoStack.PushAlreadyExecuted(new EditMeshCommand($"Generate Interior ({added} verts)", mesh, CurrentDocument.Atlas, before, after));
        EvaluatePoseAtCurrentTime();
        SyncMeshAndWeightsInspector();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Added {added} interior vertices -> {mesh.Triangles.Length / 3} triangles.";
    }

    [RelayCommand]
    public void ResetMeshToQuad()
    {
        if (CurrentDocument == null) return;
        var (slot, mesh) = GetSelectedSlotMesh();
        if (slot == null || mesh == null) return;

        var before = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        MeshEditor.ResetToQuad(CurrentRigState!, slot, mesh);
        var after = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        UndoStack.PushAlreadyExecuted(new EditMeshCommand($"Reset '{mesh.Name}' to Quad", mesh, CurrentDocument.Atlas, before, after));
        EvaluatePoseAtCurrentTime();
        SyncMeshAndWeightsInspector();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Reset '{mesh.Name}' to a 4-vertex rectangle without weights or deform.";
    }

    public void HandleMeshEditCommitted(MeshAttachment mesh, MeshSnapshot before, MeshSnapshot after, string description)
    {
        if (CurrentDocument == null) return;
        UndoStack.PushAlreadyExecuted(new EditMeshCommand(description, mesh, CurrentDocument.Atlas, before, after));
        SyncMeshAndWeightsInspector();
        RefreshDiagnosticsAndFlipbooks();
        ViewportRedrawRequested?.Invoke();
        StatusText = description;
    }

    // =========================================================================
    // Weight Painting & Skinning Commands
    // =========================================================================

    [RelayCommand]
    public void BindSelectedBoneToMesh()
    {
        if (CurrentDocument == null || CurrentRigState == null || SelectedBone == null) return;
        var (slot, mesh) = GetSelectedSlotMesh();
        if (slot == null || mesh == null) return;

        var before = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        WeightEditor.BindBone(CurrentRigState, slot, mesh, SelectedBone.Index, autoWeight: true);
        var after = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        UndoStack.PushAlreadyExecuted(new EditMeshCommand($"Bind '{SelectedBone.Name}' -> '{mesh.Name}'", mesh, CurrentDocument.Atlas, before, after));
        SyncMeshAndWeightsInspector();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Bound bone '{SelectedBone.Name}' to mesh '{mesh.Name}' with auto-weights.";
    }

    [RelayCommand]
    public void UnbindSelectedBoneFromMesh()
    {
        if (CurrentDocument == null || CurrentRigState == null || SelectedBone == null) return;
        var (slot, mesh) = GetSelectedSlotMesh();
        if (slot == null || mesh == null) return;

        var before = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        if (!WeightEditor.RemoveBone(CurrentRigState, slot, mesh, SelectedBone.Index))
        {
            StatusText = $"Bone '{SelectedBone.Name}' is not bound to '{mesh.Name}'.";
            return;
        }
        var after = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        UndoStack.PushAlreadyExecuted(new EditMeshCommand($"Unbind '{SelectedBone.Name}'", mesh, CurrentDocument.Atlas, before, after));
        SyncMeshAndWeightsInspector();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Unbound bone '{SelectedBone.Name}' from '{mesh.Name}'.";
    }

    [RelayCommand]
    public void AutoWeightMesh()
    {
        if (CurrentDocument == null || CurrentRigState == null) return;
        var (slot, mesh) = GetSelectedSlotMesh();
        if (slot == null || mesh == null) return;

        var before = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        WeightEditor.AutoWeight(CurrentRigState, slot, mesh);
        var after = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        UndoStack.PushAlreadyExecuted(new EditMeshCommand($"Auto-Weight '{mesh.Name}'", mesh, CurrentDocument.Atlas, before, after));
        SyncMeshAndWeightsInspector();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Computed smooth auto-weights for '{mesh.Name}'.";
    }

    [RelayCommand]
    public void SmoothMeshWeights()
    {
        if (CurrentDocument == null || CurrentRigState == null) return;
        var (slot, mesh) = GetSelectedSlotMesh();
        if (slot == null || mesh == null) return;

        var before = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        WeightEditor.SmoothWeights(CurrentRigState, slot, mesh, iterations: 2, factor: 0.5f);
        var after = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        UndoStack.PushAlreadyExecuted(new EditMeshCommand($"Smooth Weights '{mesh.Name}'", mesh, CurrentDocument.Atlas, before, after));
        SyncMeshAndWeightsInspector();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Smoothed weights across mesh edges for '{mesh.Name}'.";
    }

    [RelayCommand]
    public void PruneMeshWeights()
    {
        if (CurrentDocument == null || CurrentRigState == null) return;
        var (slot, mesh) = GetSelectedSlotMesh();
        if (slot == null || mesh == null) return;

        var before = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        int pruned = WeightEditor.PruneWeights(CurrentRigState, slot, mesh, 0.01f);
        if (pruned == 0) { StatusText = "No weights below 1% found to prune."; return; }
        var after = MeshEditor.TakeSnapshot(mesh, CurrentDocument);
        UndoStack.PushAlreadyExecuted(new EditMeshCommand($"Prune {pruned} Weight(s)", mesh, CurrentDocument.Atlas, before, after));
        SyncMeshAndWeightsInspector();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Pruned {pruned} tiny weight influence(s) (< 1%) and renormalized.";
    }

    // =========================================================================
    // Structural Rigging: Create Bone & Batch Find/Replace
    // =========================================================================

    [RelayCommand]
    public void CreateChildBone()
    {
        if (CurrentDocument == null) return;
        int parentIdx = SelectedBone?.Index ?? (SelectedSlot != null ? FindPrimaryBoneForSlot(SelectedSlot.Slot) : 0);
        // From the parent's tip and as long as the parent: a fixed length came out huge under scaled-up bones
        float length = CurrentDocument.Bones[parentIdx].Length, scale = CurrentRigState?.Bones[parentIdx].WorldScaleX ?? 1f;
        HandleCreateBoneCommitted(parentIdx, length, 0f, 0f, length > 0f ? length : 50f / (scale > 0.01f ? scale : 1f));
    }

    public void HandleCreateBoneCommitted(int parentIdx, float lx, float ly, float rotation, float length)
    {
        if (CurrentDocument == null) return;
        var cmd = new CreateBoneCommand(CurrentDocument, parentIdx, "bone_new", lx, ly, rotation, length);
        UndoStack.Execute(cmd);
        RebuildFullRigAfterStructureEdit(selectBoneIndex: cmd.CreatedBone.Index, $"Created bone '{cmd.CreatedBone.Name}' under '{CurrentDocument.Bones[parentIdx].Name}'.");
    }

    [RelayCommand]
    public void DeleteSelectedSlot()
    {
        if (CurrentDocument == null) return;
        var targets = GetActiveTargetSlots()
            .Select(r => (r.Index, r.Name))
            .Distinct()
            .OrderByDescending(x => x.Index)
            .ToList();
        if (targets.Count == 0) return;

        if (targets.Count == 1)
        {
            var (idx, name) = targets[0];
            var cmd = RigDeletionManager.BuildDeleteSlotCommand(CurrentDocument, idx);
            if (cmd == null) return;
            UndoStack.Execute(cmd);
            RebuildFullRigAfterStructureEdit(SelectedBone?.Index, $"Deleted layer '{name}'.");
            ShowToast("LAYER DELETED", name, ToastKind.Info, 1800);
            return;
        }

        // Delete multiple layers in descending index order inside one atomic undoable command
        var cmds = new List<IEditorCommand>();
        var executed = new List<IEditorCommand>();
        foreach (var (idx, _) in targets)
        {
            var cmd = RigDeletionManager.BuildDeleteSlotCommand(CurrentDocument, idx);
            if (cmd == null) continue;
            cmd.Execute();
            executed.Add(cmd);
            cmds.Add(cmd);
        }
        // Revert temporarily so UndoStack.Execute applies the whole composite cleanly once
        for (int i = executed.Count - 1; i >= 0; i--)
            executed[i].Undo();

        if (cmds.Count == 0) return;
        var batch = new CompositeCommand($"Delete {cmds.Count} layers", cmds);
        UndoStack.Execute(batch);
        RebuildFullRigAfterStructureEdit(SelectedBone?.Index, $"Deleted {cmds.Count} layers.");
        ShowToast("LAYERS DELETED", $"{cmds.Count} layers removed", ToastKind.Info, 1800);
    }

    [RelayCommand]
    public void DeleteSelectedBone()
    {
        if (CurrentDocument == null || SelectedBone == null) return;
        int idx = SelectedBone.Index;
        if (idx <= 0)
        {
            ShowToast("PROTECTED", "Root bone cannot be deleted", ToastKind.Warning, 1800);
            return;
        }
        int parentFallback = Math.Max(0, CurrentDocument.Bones[idx].ParentIndex);
        var cmd = RigDeletionManager.BuildDeleteBoneCommand(CurrentDocument, idx);
        if (cmd == null) return;
        UndoStack.Execute(cmd);
        RebuildFullRigAfterStructureEdit(parentFallback, cmd.Description);
        ShowToast("BONE DELETED", cmd.Description, ToastKind.Info, 2000);
    }

    [RelayCommand]
    public void DeleteSelectedConstraint()
    {
        if (CurrentDocument == null || SelectedConstraint == null) return;
        RigConstraintKind kind;
        int idx;
        if (SelectedConstraint.Kind.Equals("IK", StringComparison.OrdinalIgnoreCase))
        {
            kind = RigConstraintKind.Ik;
            idx = CurrentDocument.IkConstraints.FindIndex(c => c.Name == SelectedConstraint.Name);
        }
        else if (SelectedConstraint.Kind.Equals("Transform", StringComparison.OrdinalIgnoreCase))
        {
            kind = RigConstraintKind.Transform;
            idx = CurrentDocument.TransformConstraints.FindIndex(c => c.Name == SelectedConstraint.Name);
        }
        else if (SelectedConstraint.Kind.Equals("Path", StringComparison.OrdinalIgnoreCase))
        {
            kind = RigConstraintKind.Path;
            idx = CurrentDocument.PathConstraints.FindIndex(c => c.Name == SelectedConstraint.Name);
        }
        else return;

        var cmd = RigDeletionManager.BuildDeleteConstraintCommand(CurrentDocument, kind, idx);
        if (cmd == null) return;
        UndoStack.Execute(cmd);
        RebuildFullRigAfterStructureEdit(SelectedBone?.Index, cmd.Description);
        ShowToast("CONSTRAINT DELETED", SelectedConstraint.Name, ToastKind.Info, 1800);
    }

    private bool AtlasRowsMatchDocument() =>
        AtlasPages.Select(r => r.Page).SequenceEqual(CurrentDocument?.Atlas?.Pages ?? new List<AtlasPage>());

    private void RebuildFullRigAfterStructureEdit(int? selectBoneIndex, string status)
    {
        if (CurrentDocument == null) return;
        string? prevSkinName = CurrentRigState?.ActiveSkin?.Name;
        string? prevAnimName = _activeAnimation?.Name ?? SelectedAnimationName;

        // An undone new bone hands the selection to its parent, so the next one drawn does not land under the root
        while (selectBoneIndex >= CurrentDocument.Bones.Count && selectBoneIndex < CurrentRigState?.Bones.Length)
            selectBoneIndex = CurrentRigState.Bones[selectBoneIndex.Value].Data.ParentIndex;

        if (!string.IsNullOrEmpty(prevAnimName) && prevAnimName != "(Setup Pose)")
            _activeAnimation = CurrentDocument.FindAnimation(prevAnimName) ?? CurrentDocument.Animations.FirstOrDefault();

        CurrentRigState = new RigState(CurrentDocument);
        var nextSkin = !string.IsNullOrEmpty(prevSkinName)
            ? CurrentDocument.FindSkin(prevSkinName) ?? CurrentDocument.DefaultSkin
            : CurrentDocument.DefaultSkin;
        if (nextSkin != null) CurrentRigState.SetSkin(nextSkin);

        // Rebuild Bones list
        Bones.Clear();
        var depths = new int[CurrentDocument.Bones.Count];
        for (int i = 0; i < CurrentDocument.Bones.Count; i++)
        {
            int p = CurrentDocument.Bones[i].ParentIndex;
            depths[i] = p >= 0 && p < i ? depths[p] + 1 : 0;
            string indent = new string(' ', Math.Min(depths[i], 12) * 2);
            Bones.Add(new BoneRowViewModel
            {
                Index = i,
                Name = CurrentDocument.Bones[i].Name,
                DisplayLabel = $"{indent}{(depths[i] > 0 ? "└ " : "")}{CurrentDocument.Bones[i].Name}",
                TransformModeText = CurrentDocument.Bones[i].TransformMode.ToString(),
                Length = CurrentDocument.Bones[i].Length
            });
        }

        EvaluatePoseAtCurrentTime();
        RebuildSlotsListPreservingSelection();
        RebuildConstraintsSummary();
        AnimationDuration = _activeAnimation?.Duration ?? 0.0;
        if (selectBoneIndex.HasValue && selectBoneIndex.Value >= 0 && selectBoneIndex.Value < Bones.Count)
            SelectedBone = Bones[selectBoneIndex.Value];
        else if (Bones.Count > 0 && (SelectedBone == null || SelectedBone.Index >= Bones.Count))
            SelectedBone = PicksImages && SelectedSlot != null ? null : Bones[0];

        SyncSelectedBoneInspector();
        SyncSelectedSlotInspector();
        SyncMeshAndWeightsInspector();
        if (!AtlasRowsMatchDocument())
        {
            AtlasPages.Clear();
            foreach (var p in CurrentDocument.Atlas?.Pages ?? new List<AtlasPage>())
                AtlasPages.Add(new AtlasPageRowViewModel(p));
            SelectedAtlasPage = AtlasPages.FirstOrDefault();
            RefreshFilteredAtlasRegions();
        }
        RefreshAtlasPagesDisplay();
        RefreshMediaClipsList();
        RefreshDiagnosticsAndFlipbooks();
        SyncWorkAreaToDocumentAndTimeline();
        RigStateChanged?.Invoke(CurrentRigState, false);
        TimelineContextRefreshRequested?.Invoke();
        ViewportRedrawRequested?.Invoke();
        StatusText = status;
    }

    // =========================================================================
    // Media Preview Export (Animated GIF & PNG Sequence)
    // =========================================================================

    public async Task<bool> ExportAnimatedGifAsync(string outputGifPath, MediaWidgetExportContext? widgetContext = null)
    {
        if (CurrentDocument == null) return false;
        var doc = CurrentDocument;
        var anim = _activeAnimation;
        IsBusy = true;
        StatusText = widgetContext != null
            ? $"Rendering widget-framed animated GIF preview to {outputGifPath}..."
            : $"Rendering animated GIF preview to {outputGifPath}...";
        try
        {
            var (waStart, waEnd) = doc.GetEffectiveWorkArea(anim);
            int frames = await Task.Run(() => MediaExporter.ExportAnimatedGif(doc, anim, outputGifPath, new MediaExportOptions
            {
                Width = widgetContext != null ? 1008 : 800,
                Height = widgetContext != null ? 400 : 300,
                Fps = 20,
                TransparentBackground = false,
                StartTime = doc.WorkAreaEnabled ? waStart : null,
                EndTime = doc.WorkAreaEnabled ? waEnd : null,
                WidgetContext = widgetContext
            }));
            StatusText = widgetContext != null
                ? $"Exported {frames}-frame widget-framed animated GIF to {outputGifPath}"
                : $"Exported {frames}-frame animated GIF to {outputGifPath}";
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"GIF export failed: {ex.Message}";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task<bool> ExportPngSequenceAsync(string outputDir, MediaWidgetExportContext? widgetContext = null)
    {
        if (CurrentDocument == null) return false;
        var doc = CurrentDocument;
        var anim = _activeAnimation;
        IsBusy = true;
        StatusText = widgetContext != null
            ? $"Rendering widget-framed PNG sequence to {outputDir}..."
            : $"Rendering PNG sequence to {outputDir}...";
        try
        {
            var (waStart, waEnd) = doc.GetEffectiveWorkArea(anim);
            int frames = await Task.Run(() => MediaExporter.ExportPngSequence(doc, anim, outputDir, new MediaExportOptions
            {
                Width = widgetContext != null ? 1260 : 1280,
                Height = widgetContext != null ? 500 : 480,
                Fps = 30,
                TransparentBackground = true,
                StartTime = doc.WorkAreaEnabled ? waStart : null,
                EndTime = doc.WorkAreaEnabled ? waEnd : null,
                WidgetContext = widgetContext
            }));
            StatusText = widgetContext != null
                ? $"Exported {frames} transparent widget-framed PNG frames to {outputDir}"
                : $"Exported {frames} transparent PNG frames to {outputDir}";
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"PNG sequence export failed: {ex.Message}";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
