using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Kari.UI.Controls;
using RivalsUIEditor.App.ViewModels;
using RivalsUIEditor.Core.Editing;

namespace RivalsUIEditor.App.Views;

// The actions of the F3 command palette. Each one appears only while its button or key would work.
public partial class MainWindow
{
    /// <summary>F3 works everywhere, also in a text field. F1 replaces the palette with the shortcut list.</summary>
    private void HandlePreviewPaletteKey(KeyEventArgs e)
    {
        if (_vm == null || _isConfirmingUnsaved || ShortcutsOverlay.IsVisible || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key == Key.F1) CommandPalette.IsOpen = false;
        if (e.Key != Key.F3) return;
        CommandPalette.IsOpen = true;
        e.Handled = true;
    }

    private List<KariCommand> BuildCommands(MainViewModel vm)
    {
        var commands = new List<KariCommand>();
        var click = new RoutedEventArgs();

        bool Rig() => vm.HasLoadedRig && !vm.IsEditingUiTexture && !vm.IsExplorerView;
        bool Editor() => vm.HasLoadedRig && vm.IsSpineEditorView;
        bool Animate() => Editor() && vm.IsAnimateMode;
        bool Bone() => Editor() && vm.HasSelectedBone;
        bool Layer() => Editor() && vm.HasSelectedSlot;
        bool Mesh() => Editor() && vm.HasSelectedMesh;
        bool Weights() => Mesh() && vm.SelectedMeshIsWeighted;

        void Add(string title, string icon, Action run, Func<bool> when, string? keys = null) => commands.Add(new KariCommand(title, run)
        {
            Icon = (Geometry)Application.Current!.FindResource($"Icon.{icon}")!,
            Shortcut = keys,
            CanRun = when
        });
        void Tool(string title, string icon, string tool, string keys) => Add(title, icon, () => vm.SetTool(tool), Editor, keys);
        void Panel(string title, string icon, string tab, string? sceneTab = null) => Add($"Open {title} panel", icon, () =>
        {
            vm.SetInspectorTab(tab);
            if (sceneTab != null) vm.SetSceneSubTab(sceneTab);
        }, Editor);
        void Curve(string title, string icon, BezierPreset preset) =>
            Add($"Curve: {title}", icon, () => TimelineControl.ApplyPresetToSelected(preset), () => Animate() && TimelineControl.HasEasedKeySelected);
        void Motion(string title, string preset) => Add($"Motion preset: {title}", "MagicWand", () => vm.ApplyMotionPreset(preset), Animate);

        // Edit and tools
        Add("Undo", "Undo", vm.Undo, () => vm.CanUndo && vm.ShowSpineHeaderUndoControls, "Ctrl+Z");
        Add("Redo", "Redo", vm.Redo, () => vm.CanRedo && vm.ShowSpineHeaderUndoControls, "Ctrl+Y");
        Add("Show or hide history", "Clock", () => vm.ShowHistory = !vm.ShowHistory, Editor);
        Add("Switch to Rig mode", "RigMode", vm.ToggleEditorMode, Animate, "Ctrl+Tab");
        Add("Switch to Animate mode", "AnimateMode", vm.ToggleEditorMode, () => Editor() && vm.IsRigMode, "Ctrl+Tab");
        Tool("Select tool", "Select", "Select", "Q");
        Tool("Move tool", "Move", "Translate", "V");
        Tool("Rotate tool", "Rotate", "Rotate", "C");
        Tool("Scale tool", "Scale", "Scale", "X");
        Tool("Transform tool: move, rotate and scale", "Transform", "Transform", "B");
        Tool("Shear tool", "Shear", "Shear", "Z");
        Tool("Measure tool", "Measure", "Measure", "T");
        Tool("Edit mesh tool", "Mesh", "EditMesh", "M");
        Tool("Paint weights tool", "Weights", "Weights", "G");
        Tool("Create bone tool", "CreateBone", "CreateBone", "N");

        // Keyframes and timeline
        Add("Key all edited properties", "Keyframe", vm.KeyEdited, Animate, "K");
        Add("Key the active tool's property", "Keyframe", vm.KeyActiveTool, () => Animate() && vm.HasSelectedBone, "L");
        Add("Key layer attachment", "Keyframe", vm.KeySlotAttachment, () => Animate() && vm.HasSelectedSlot && vm.CanEditSingleSlotAttachment);
        Add("Key layer opacity", "Keyframe", vm.KeySlotAlpha, () => Animate() && vm.HasSelectedSlot);
        Add("Key hide selected layers", "EyeOff", () => vm.KeySlotVisibilityToggle(false), () => Animate() && vm.HasSelectedSlot);
        Add("Key show selected layers", "Eye", () => vm.KeySlotVisibilityToggle(true), () => Animate() && vm.HasSelectedSlot);
        Add("Auto Key on / off", "AutoKey", () => vm.AutoKey = !vm.AutoKey, Animate);
        Add("Auto-IK on / off", "ChainIk", vm.ToggleAutoIk, Animate, "I");
        Add("Select all keyframes", "Dopesheet", SelectAllKeyframes, Animate, "Ctrl+A");
        Add("Copy selected keyframes", "Copy", () => CopyKeyframes(), () => Animate() && TimelineControl.SelectedKeyCount > 0, "Ctrl+C");
        Add("Paste keyframes at the playhead", "Copy", () => TimelineControl.PasteCopiedKeysAtPlayhead(), () => Animate() && TimelineControl.HasCopiedKeys, "Ctrl+V");
        Add("Delete selected keyframes", "Delete", () => TimelineControl.DeleteSelectedKey(), () => Animate() && TimelineControl.SelectedKeyCount > 0, "Delete");
        Curve("Linear", "CurveLinear", BezierPreset.Linear);
        Curve("Stepped (hold)", "CurveStep", BezierPreset.Stepped);
        Curve("Auto smooth", "CurveAuto", BezierPreset.Auto);
        Curve("Flat (ease in and out)", "CurveFlat", BezierPreset.Flat);
        Curve("Ease in", "CurveEaseIn", BezierPreset.EaseIn);
        Curve("Ease out", "CurveEaseOut", BezierPreset.EaseOut);
        Add("Show dopesheet", "Dopesheet", () => OnTimelineModeDopesheetClick(this, click), () => Animate() && !vm.IsDopesheetView);
        Add("Show curve graph", "CurveGraph", () => OnTimelineModeGraphClick(this, click), () => Animate() && !vm.IsCurveGraphView);
        Add("Timeline: selected bone only on / off", "Bones", () => vm.FilterTimelineToSelectedBone = !vm.FilterTimelineToSelectedBone, Animate);
        Add("Expand or collapse all timeline tracks", "ExpandLayers", TimelineControl.ToggleExpandAllTracks, Animate);
        Add("Fit timeline and graph view", "ZoomFit", () => OnFitTimelineClick(this, click), Animate);
        Add("Show or hide the timeline", "TimelineDock", () => vm.ShowTimelineDock = !vm.ShowTimelineDock, Animate);
        Add("Freeze frame 0 (clear later keys)", "FreezeFrame0", vm.FreezeFrameZeroCleanStart, Animate);

        // Playback
        bool Player() => Animate() || vm.HasLoadedRig && vm.IsSpineExportView;
        Add("Play or pause", "Play", vm.TogglePlayPause, Player, "Space");
        Add("Go to first frame", "FirstFrame", vm.JumpToFirstFrame, Player);
        Add("Go to last frame", "LastFrame", vm.JumpToLastFrame, Player);
        Add("Loop playback on / off", "Loop", () => vm.IsLooping = !vm.IsLooping, Player);
        Add("Stepped 30 FPS playback on / off", "Stepped", () => vm.IsSteppedPlayback = !vm.IsSteppedPlayback, Animate);
        Add("Set work area start to the playhead", "Clock", vm.SetWorkAreaStartToPlayhead, Player, "[");
        Add("Set work area end to the playhead", "Clock", vm.SetWorkAreaEndToPlayhead, Player, "]");
        Add("Reset work area", "Clock", vm.ResetWorkArea, () => Player() && vm.WorkAreaEnabled);
        Add("Play or pause", "Play", vm.UiTextures.TogglePlayPause, () => vm.IsEditingUiTexture && !vm.IsExplorerView, "Space");

        // View
        Add("Zoom to fit", "ZoomFit", () => { if (vm.IsExportView) ExportPage.ZoomToFit(); else ViewportControl.ZoomToFit(); }, Rig, "Ctrl+Shift+F");
        Add("Zoom to 100%", "Zoom100", () => { if (vm.IsExportView) ExportPage.ZoomTo100(); else ViewportControl.ZoomTo100(); }, Rig, "Ctrl+F");
        Add("Show or hide images", "Image", () => vm.ShowImages = !vm.ShowImages, Editor);
        Add("Show or hide bones", "Bones", () => vm.ShowBones = !vm.ShowBones, Editor);
        Add("Show or hide mesh wireframe", "Wireframe", () => vm.ShowMeshWireframe = !vm.ShowMeshWireframe, Editor);
        Add("Show or hide safe frame and cutout guide", "SafeFrame", () => vm.ShowNameplateFrame = !vm.ShowNameplateFrame, () => Editor() && vm.PlateOutlineFits);
        Add("Show or hide rulers and guides", "Rulers", () => vm.ShowRulers = !vm.ShowRulers, Editor, "R");
        Add("Show or hide FPS and triangle counts", "HudStats", ToggleHudStats, Editor, "Shift+F3");
        Add("Clipping masks on / off", "ClipMask", () => vm.UseClipping = !vm.UseClipping, Editor);
        Add("Ghosting (onion skin) on / off", "Ghost", () => vm.GhostingEnabled = !vm.GhostingEnabled, Editor);
        Add("Compare with original (off, split, onion)", "Compare", vm.CycleCompareMode, () => Editor() && vm.ShowCompareButton);

        // Layers
        Add("Add sprite", "Plus", () => OnAddSpriteClick(this, click), Editor);
        Add("Rename selected layer", "CodeFile", () =>
        {
            vm.SetInspectorTab("0");
            vm.SetSceneSubTab("0");
            FocusLayerNameBox();
        }, () => Layer() && vm.CanEditSingleSlotAttachment, "F2");
        Add("Move layer forward", "ArrowUp", vm.MoveSlotUp, Layer);
        Add("Move layer backward", "ArrowDown", vm.MoveSlotDown, Layer);
        Add("Solo selected layer", "Eye", () => vm.SoloSlot(vm.SelectedSlot), Layer);
        Add("Hide selected layers", "EyeOff", () => vm.SetSelectedSlotsVisibility(false), Layer);
        Add("Show selected layers", "Eye", () => vm.SetSelectedSlotsVisibility(true), Layer);
        Add("Show all layers", "Eye", vm.ShowAllSlots, () => Editor() && vm.HasAnyHiddenSlots);
        Add("Select the layer's driving bone", "Bones", () => vm.SelectDrivingBoneForSlot(vm.SelectedSlot), Layer);
        Add("Delete selected layers", "Delete", vm.DeleteSelectedSlot, Layer);

        // Bones and constraints
        Add("Create child bone", "CreateBone", vm.CreateChildBone, Editor);
        Add("Rename selected bone", "CodeFile", () =>
        {
            vm.SetInspectorTab("0");
            vm.SetSceneSubTab("1");
            FocusBoneNameBox();
        }, () => Editor() && vm.CanRenameSelectedBone, "F2");
        Add("Select layers bound to the bone", "QuickList", vm.SelectBoundLayersForSelectedBone, Bone);
        Add("Reset bone to setup pose", "ResetPose", vm.ResetSelectedBoneToSetupPose, Bone, "Ctrl+Shift+J");
        Add("Flip left / right", "FlipX", vm.FlipBoneScaleX, () => Editor() && vm.HasNumericTarget);
        Add("Flip up / down", "FlipY", vm.FlipBoneScaleY, () => Editor() && vm.HasNumericTarget);
        Add("Pin child bones on / off", "BoneComp", () => vm.BoneCompensation = !vm.BoneCompensation, () => Editor() && vm.IsRigMode);
        Add("Pin images on / off", "Image", () => vm.ImageCompensation = !vm.ImageCompensation, () => Editor() && vm.IsRigMode);
        Add("Delete selected bone and children", "Delete", vm.DeleteSelectedBone, () => Editor() && vm.CanRenameSelectedBone);
        Add("Delete selected constraint", "Delete", vm.DeleteSelectedConstraint, () => Editor() && vm.HasSelectedConstraint);

        // Mesh and weights
        Add("Convert image to mesh", "Mesh", vm.ConvertSelectedSlotToMesh, () => Editor() && vm.CanConvertSelectedSlotToMesh);
        Add("Mesh: auto-trace", "MagicWand", vm.TraceAlphaHull, Mesh);
        Add("Mesh: add inner vertices", "Mesh", vm.GenerateMeshInterior, Mesh);
        Add("Mesh: reset to rectangle", "ResetPose", vm.ResetMeshToQuad, Mesh);
        Add("Weights: bind selected bone", "Weights", vm.BindSelectedBoneToMesh, () => Mesh() && vm.HasSelectedBone);
        Add("Weights: unbind selected bone", "Weights", vm.UnbindSelectedBoneFromMesh, () => Weights() && vm.HasSelectedBone);
        Add("Weights: auto weight", "MagicWand", vm.AutoWeightMesh, Weights);
        Add("Weights: smooth", "Weights", vm.SmoothMeshWeights, Weights);
        Add("Weights: prune", "CleanKeys", vm.PruneMeshWeights, Weights);

        // Media, atlas and motion presets
        Add("Import GIF or video", "Film", () => OnImportGifClick(this, click), Editor);
        Add("Import PNG sequence folder", "Film", () => OnImportFlipbookFolderClick(this, click), Editor);
        Add("Split clip at the playhead", "RazorSplit", () => OnRazorSplitClipClick(this, click), () => Animate() && vm.HasAnyMediaClips, "Ctrl+K");
        Add("Delete selected clip", "Delete", vm.DeleteSelectedMediaClip, () => Editor() && vm.HasSelectedMediaClip);
        Add("Replace atlas image", "Swap", () => OnReplaceAtlasTextureClick(this, click), Editor);
        Add("Unpack all sprites to a folder", "Unpack", () => OnUnpackSpritesClick(this, click), Editor);
        Add("Repack atlas from a folder", "Repack", () => OnRepackFolderClick(this, click), Editor);
        Add("Swap selected atlas sprite", "Swap", () => OnReplaceSpriteClick(this, click), () => Editor() && vm.SelectedAtlasRegion != null);
        Add("Save selected atlas sprite", "Save", () => OnExportSelectedSpriteClick(this, click), () => Editor() && vm.SelectedAtlasRegion != null);
        Motion("Idle Breathe", "IdleBreathe");
        Motion("Hair / Cape Sway", "HairCapeSway");
        Motion("Floating Bob", "FloatingBob");
        Motion("Parallax Drift", "ParallaxDrift");
        Motion("Glow Pulse", "GlowPulse");
        Motion("Shimmer Flash", "ShimmerFlash");

        // Panels and pages
        Panel("Layers", "Layers3D", "0", "0");
        Panel("Bones", "Bones", "0", "1");
        Panel("Constraints", "Constraints", "0", "2");
        Panel("Atlas", "Image", "1");
        Panel("Media", "Film", "2");
        Panel("Mesh", "Mesh", "3");
        Panel("Tools", "Mixer", "4");
        Add("Go to Explorer", "Grid", () => vm.SelectedMainTabIndex = 0, () => !vm.IsExplorerView);
        Add("Go to Editor", "Viewport", () => vm.SelectedMainTabIndex = 1, () => !vm.IsEditorView);
        Add("Go to Export", "Export", () => vm.SelectedMainTabIndex = 2, () => !vm.IsExportView, "Ctrl+E");
        Add("Refresh the Explorer", "Refresh", () => vm.ReloadActiveSourceCommand.Execute(null), () => vm.IsExplorerView);

        // Files
        bool Saveable() => vm.HasLoadedRig && vm.IsSpineHeaderContext;
        Add("New nameplate", "Template", () => vm.NewNameplateTemplateCommand.Execute(null), () => vm.IsSpineHeaderContext);
        Add("Open project or Spine JSON", "OpenFile", () => OnOpenFileClick(this, click), () => vm.IsSpineHeaderContext);
        Add("Save project", "Save", () => OnSaveProjectClick(this, click), Saveable, "Ctrl+S");
        Add("Save project as", "Save", () => _ = SaveProjectAsAsync(), Saveable, "Ctrl+Shift+S");
        Add("Export animated GIF", "Film", () => OnExportAnimatedGifClick(this, click), Rig);
        Add("Export PNG sequence", "Image", () => OnExportPngSequenceClick(this, click), Rig);
        Add("Export current frame as PNG", "Image", () => OnExportFramePngClick(this, click), Rig);
        Add("Export atlas page as PNG", "Image", () => OnExportTexturePngClick(this, click), Rig);
        Add("Export atlas page as PNG with region boxes", "Image", () => OnExportAtlasBoxesPngClick(this, click), Rig);
        Add("Export binary .skel", "CodeFile", () => OnExportSkelClick(this, click), Rig);
        Add("Export Spine .json", "CodeFile", () => OnExportSpineJsonClick(this, click), Rig);
        Add("Export raw .atlas text", "CodeFile", () => OnExportAtlasClick(this, click), Rig);
        Add("Keyboard shortcuts", "Shortcuts", ShortcutsOverlay.Toggle, () => true, "F1");
        Add("Settings", "Settings", () => OnOpenSettingsClick(this, click), () => true);
        return commands;
    }
}
