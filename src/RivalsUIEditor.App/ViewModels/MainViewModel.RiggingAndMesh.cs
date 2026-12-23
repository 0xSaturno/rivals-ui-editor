using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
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
    [ObservableProperty] private int _weightBrushModeIndex = 0; // 0=Add, 1=Remove
    [ObservableProperty] private double _weightBrushRadius = 46.0;
    [ObservableProperty] private double _weightBrushStrength = 0.25;

    [ObservableProperty] private bool _hasSelectedMesh;
    [ObservableProperty] private bool _canConvertSelectedSlotToMesh;
    [ObservableProperty] private string _selectedMeshSummary = "Select a slot with a Mesh or Region attachment";
    [ObservableProperty] private double _traceAlphaThreshold = 24.0;
    [ObservableProperty] private double _traceSimplifyEpsilon = 6.0;
    [ObservableProperty] private int _interiorGridDivisions = 3;

    public ObservableCollection<string> BoundMeshBones { get; } = new();

    partial void OnWeightBrushModeIndexChanged(int value) => PushWeightBrush();
    partial void OnWeightBrushRadiusChanged(double value) => PushWeightBrush();
    partial void OnWeightBrushStrengthChanged(double value) => PushWeightBrush();

    private void PushWeightBrush()
    {
        var mode = WeightBrushModeIndex == 1 ? WeightBrushMode.Remove : WeightBrushMode.Add;
        WeightBrushChanged?.Invoke(mode, (float)WeightBrushRadius, (float)WeightBrushStrength);
    }

    public void SelectSlotByIndex(int slotIndex)
    {
        var row = FindSlotRow(slotIndex);
        if (row != null) SelectedSlot = row;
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

        // Also select the driving bone unless in Weights mode (where the brush bone stays pinned)
        if (ActiveTool != ViewportTool.Weights && slotIndex < CurrentRigState.Slots.Length)
        {
            var slot = CurrentRigState.Slots[slotIndex];
            int boneIdx = FindPrimaryBoneForSlot(slot);
            if (boneIdx >= 0 && boneIdx < Bones.Count)
                SelectedBone = Bones[boneIdx];
        }

        if (SelectedInspectorTabIndex == 0)
            SelectedOutlinerTabIndex = 0; // Focus Layers (Slots) list when Scene tab is open

        if (slotIndex < CurrentRigState.Slots.Length)
        {
            var s = CurrentRigState.Slots[slotIndex];
            string attName = s.Attachment?.Name ?? "(empty)";
            StatusText = $"Selected layer '{s.Data.Name}' ({attName}) · Bone: {SelectedBone?.Name ?? s.Bone.Data.Name}";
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
        OnPropertyChanged(nameof(IsCreateBoneTool));
        if (ActiveTool == ViewportTool.CreateBone && !IsRigMode)
            IsRigMode = true;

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
                string boneName = SelectedBone?.Name ?? "root";
                StatusText = ActiveTool == ViewportTool.EditMesh
                    ? $"Edit Mesh: '{mesh.Name}' ({mesh.VertexData.WorldVerticesLength / 2} verts) — drag vertices to deform, click any highlighted mesh to switch."
                    : $"Paint Weights: '{mesh.Name}' → bone '{boneName}' — paint vertices in viewport, click a bone or mesh to switch.";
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
        BoundMeshBones.Clear();
        if (CurrentRigState == null || SelectedSlot == null || CurrentDocument == null)
        {
            HasSelectedMesh = false;
            CanConvertSelectedSlotToMesh = false;
            SelectedMeshSummary = "Select a slot in Outliner";
            return;
        }

        var slot = CurrentRigState.Slots[SelectedSlot.Index];
        if (slot.Attachment is MeshAttachment mesh)
        {
            HasSelectedMesh = true;
            CanConvertSelectedSlotToMesh = false;
            int verts = mesh.VertexData.WorldVerticesLength / 2;
            int tris = mesh.Triangles.Length / 3;
            var bound = WeightEditor.GetBoundBoneIndices(mesh);
            SelectedMeshSummary = $"Mesh '{mesh.Name}': {verts} verts ({mesh.HullLength} hull) · {tris} tris · {(mesh.VertexData.IsWeighted ? $"Weighted ({bound.Count} bones)" : "Unweighted")}";
            foreach (int bIdx in bound)
            {
                string bName = bIdx >= 0 && bIdx < CurrentDocument.Bones.Count ? CurrentDocument.Bones[bIdx].Name : $"bone#{bIdx}";
                BoundMeshBones.Add($"#{bIdx}  {bName}");
            }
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
        StatusText = $"Converted '{key}' to 4-vertex MeshAttachment.";
    }

    [RelayCommand]
    public void TraceAlphaHull()
    {
        if (CurrentDocument?.Atlas == null) return;
        var (slot, mesh) = GetSelectedSlotMesh();
        if (slot == null || mesh == null) return;

        var before = MeshEditor.TakeSnapshot(mesh);
        int hullVerts = MeshEditor.TraceAlphaHull(CurrentDocument.Atlas, mesh, (byte)Math.Clamp(TraceAlphaThreshold, 1, 250), (float)TraceSimplifyEpsilon, 2f);
        if (hullVerts < 3)
        {
            StatusText = "Auto-Trace could not find an opaque contour for this mesh's region.";
            return;
        }
        var after = MeshEditor.TakeSnapshot(mesh);
        UndoStack.PushAlreadyExecuted(new EditMeshCommand($"Auto-Trace '{mesh.Name}'", mesh, CurrentDocument.Atlas, before, after));
        SyncMeshAndWeightsInspector();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Auto-Traced '{mesh.Name}' -> {hullVerts} hull vertices, {mesh.Triangles.Length / 3} triangles.";
    }

    [RelayCommand]
    public void GenerateMeshInterior()
    {
        if (CurrentDocument == null) return;
        var (slot, mesh) = GetSelectedSlotMesh();
        if (slot == null || mesh == null) return;
        if (mesh.VertexData.IsWeighted)
        {
            StatusText = "Generate Interior requires an unweighted mesh (or reset/unbind before changing vertex count).";
            return;
        }

        var before = MeshEditor.TakeSnapshot(mesh);
        int added = MeshEditor.GenerateInteriorVertices(mesh, CurrentDocument.Atlas, InteriorGridDivisions);
        if (added == 0)
        {
            StatusText = "No new interior vertices fit inside the hull at this grid spacing.";
            return;
        }
        var after = MeshEditor.TakeSnapshot(mesh);
        UndoStack.PushAlreadyExecuted(new EditMeshCommand($"Generate Interior ({added} verts)", mesh, CurrentDocument.Atlas, before, after));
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

        var before = MeshEditor.TakeSnapshot(mesh);
        MeshEditor.ResetToQuad(mesh, CurrentDocument.Atlas);
        var after = MeshEditor.TakeSnapshot(mesh);
        UndoStack.PushAlreadyExecuted(new EditMeshCommand($"Reset '{mesh.Name}' to Quad", mesh, CurrentDocument.Atlas, before, after));
        SyncMeshAndWeightsInspector();
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Reset '{mesh.Name}' to a 4-vertex quad.";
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

        var before = MeshEditor.TakeSnapshot(mesh);
        WeightEditor.BindBone(CurrentRigState, slot, mesh, SelectedBone.Index, autoWeight: true);
        var after = MeshEditor.TakeSnapshot(mesh);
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

        var before = MeshEditor.TakeSnapshot(mesh);
        if (!WeightEditor.RemoveBone(CurrentRigState, slot, mesh, SelectedBone.Index))
        {
            StatusText = $"Bone '{SelectedBone.Name}' is not bound to '{mesh.Name}'.";
            return;
        }
        var after = MeshEditor.TakeSnapshot(mesh);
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

        var before = MeshEditor.TakeSnapshot(mesh);
        WeightEditor.AutoWeight(CurrentRigState, slot, mesh);
        var after = MeshEditor.TakeSnapshot(mesh);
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

        var before = MeshEditor.TakeSnapshot(mesh);
        WeightEditor.SmoothWeights(CurrentRigState, slot, mesh, iterations: 2, factor: 0.5f);
        var after = MeshEditor.TakeSnapshot(mesh);
        UndoStack.PushAlreadyExecuted(new EditMeshCommand($"Smooth Weights '{mesh.Name}'", mesh, CurrentDocument.Atlas, before, after));
        ViewportRedrawRequested?.Invoke();
        StatusText = $"Smoothed weights across mesh edges for '{mesh.Name}'.";
    }

    [RelayCommand]
    public void PruneMeshWeights()
    {
        if (CurrentDocument == null || CurrentRigState == null) return;
        var (slot, mesh) = GetSelectedSlotMesh();
        if (slot == null || mesh == null) return;

        var before = MeshEditor.TakeSnapshot(mesh);
        int pruned = WeightEditor.PruneWeights(CurrentRigState, slot, mesh, 0.01f);
        if (pruned == 0) { StatusText = "No weights below 1% found to prune."; return; }
        var after = MeshEditor.TakeSnapshot(mesh);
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
        int parentIdx = SelectedBone?.Index ?? 0;
        HandleCreateBoneCommitted(parentIdx, 20f, 0f, 0f, 50f);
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
            SelectedBone = Bones[0];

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
