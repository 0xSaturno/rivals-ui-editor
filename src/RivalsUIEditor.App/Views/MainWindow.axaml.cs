using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kari.UI.Controls;
using RivalsUIEditor.App.Controls;
using RivalsUIEditor.App.Services;
using RivalsUIEditor.App.ViewModels;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Export;
using RivalsUIEditor.Core.Runtime;
using RivalsUIEditor.Core.Sources;

namespace RivalsUIEditor.App.Views;

public partial class MainWindow : KariWindow
{
    private bool _running;
    private TimeSpan? _lastVsyncTime;
    private MainViewModel? _vm;
    private double _savedTimelineDockHeight = 290;
    private IReadOnlyList<(RigState Rig, bool BehindActive, bool IsBroken)>? _lastCompositeLayers;

    // Photoshop-style Layers Panel interaction state (Eye paint, Drag-reorder, Multi-select)
    private bool _suppressSlotListSelectionSync;
    private bool _isEyePainting;
    private bool _eyePaintTargetVisible;
    private readonly List<(int SlotIndex, bool OldHidden, bool NewHidden)> _eyePaintBatch = new();
    private readonly HashSet<int> _eyePaintVisited = new();
    private SlotRowViewModel? _layerDragRow;
    private Point _layerDragStartPos;
    private bool _isDraggingLayers;
    private int _layerDropInsertIndex = -1;
    private SlotRowViewModel? _layerContextTargetRow;

    // Skeleton hierarchy drag-and-drop reparenting state
    private Point _boneDragStartPos;
    private BoneRowViewModel? _boneDragRow;
    private bool _isDraggingBone;
    private BoneRowViewModel? _boneDropTargetRow;

    public MainWindow()
    {
        InitializeComponent();

        ViewportControl.FrameRendered += (metrics, zoom, fps) =>
        {
            if (_vm == null) return;
            Dispatcher.UIThread.Post(() => _vm.UpdateFrameMetrics(metrics, zoom, fps), DispatcherPriority.Background);
        };
        ViewportControl.GuidesChanged += (guides, what) => _vm?.SetGuides(guides, what);
        ViewportControl.BonePicked += idx => _vm?.SelectBoneFromViewport(idx);
        ViewportControl.SlotPicked += idx => _vm?.SelectSlotFromViewport(idx);
        ViewportControl.ImagesDragged += (move, action, ended) => _vm?.MoveSelectedImages(move, action, ended);
        ViewportControl.SlotTogglePicked += idx => _vm?.ToggleSlotSelectionFromViewport(idx);
        ViewportControl.CompareSplitRatioChanged += r => _vm?.HandleViewportCompareSplitChanged(r);
        ViewportControl.BoneDragUpdated += (idx, pose) => _vm?.HandleViewportBoneDragUpdated(idx, pose);
        ViewportControl.BoneDragCommitted += (idx, start, final) => _vm?.HandleViewportBoneDragCommitted(idx, start, final);
        ViewportControl.MultiBoneDragUpdated += poses => _vm?.HandleViewportMultiBoneDragUpdated(poses);
        ViewportControl.MultiBoneDragCommitted += (start, final, label) => _vm?.HandleViewportMultiBoneDragCommitted(start, final, label);
        ViewportControl.ChainPoseUpdated += (effIdx, poses) => _vm?.HandleViewportChainPoseUpdated(effIdx, poses);
        ViewportControl.ChainPoseCommitted += (effIdx, start, final) => _vm?.HandleViewportChainPoseCommitted(effIdx, start, final);
        ViewportControl.MeshEditCommitted += (mesh, before, after, desc) => _vm?.HandleMeshEditCommitted(mesh, before, after, desc);
        ViewportControl.MeshEditRefused += why => { if (_vm != null) _vm.StatusText = why; };
        ViewportControl.WeightVertexPicked += vertex => _vm?.HandleWeightVertexPicked(vertex);
        ViewportControl.WeightVertexDragged += percent => _vm?.HandleWeightVertexDragged(percent);
        ViewportControl.WeightVertexDragEnded += () => _vm?.CommitVertexWeight();
        ViewportControl.DeformKeyCommitted += (slotIdx, mesh, verts) => _vm?.HandleDeformKeyCommitted(slotIdx, mesh, verts);
        ViewportControl.CreateBoneCommitted += (pIdx, lx, ly, rot, len) => _vm?.HandleCreateBoneCommitted(pIdx, lx, ly, rot, len);

        TimelineControl.PlayheadScrubbed += t => _vm?.HandleTimelinePlayheadScrubbed(t);
        TimelineControl.BoneSelectedFromTimeline += idx => _vm?.SelectBoneByIndex(idx);
        TimelineControl.MediaClipSelected += clip => _vm?.SelectMediaClipFromTimeline(clip);
        TimelineControl.MediaClipDeleteRequested += clip => _vm?.DeleteMediaClip(clip);
        TimelineControl.MotionLayerSelected += layer => _vm?.SelectMotionLayerFromTimeline(layer);
        TimelineControl.WorkAreaChanged += (start, end, enabled) => _vm?.ApplyWorkAreaFromTimeline(start, end, enabled);
        TimelineControl.TimelineLiveUpdated += () => _vm?.HandleTimelineLiveUpdated();
        TimelineControl.TimelineMutationCommitted += (tl, wasPres, before, after, desc) =>
            _vm?.HandleTimelineMutationCommitted(tl, wasPres, before, after, desc);
        TimelineControl.TimelineBatchMutationCommitted += (cmd, desc) =>
            _vm?.HandleTimelineBatchMutationCommitted(cmd, desc);
        TimelineControl.MediaClipEditCommitted += (cmd, desc) =>
            _vm?.HandleTimelineBatchMutationCommitted(cmd, desc, toast: false);

        PlayheadScrubber.ScrubStarted += () =>
        {
            if (_vm != null) _vm.IsPlaying = false;
        };

        ExplorerViewPanel.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && !ExplorerViewPanel.IsVisible)
                KariSweepEffect.CancelAll();
        };

        ExportPage.QuickExportAnimatedGifRequested += () => OnExportAnimatedGifClick(this, new RoutedEventArgs());
        ExportPage.QuickExportPngSequenceRequested += () => OnExportPngSequenceClick(this, new RoutedEventArgs());
        ExportPage.QuickExportFramePngRequested += () => OnExportFramePngClick(this, new RoutedEventArgs());
        ExportPage.QuickExportAtlasPngRequested += () => OnExportTexturePngClick(this, new RoutedEventArgs());
        ExportPage.QuickExportAtlasBoxesPngRequested += () => OnExportAtlasBoxesPngClick(this, new RoutedEventArgs());
        ExportPage.QuickExportSkelRequested += () => OnExportSkelClick(this, new RoutedEventArgs());
        ExportPage.QuickExportSpineJsonRequested += () => OnExportSpineJsonClick(this, new RoutedEventArgs());
        ExportPage.QuickExportAtlasTextRequested += () => OnExportAtlasClick(this, new RoutedEventArgs());

        AtlasPreviewDropTarget.AddHandler(DragDrop.DragOverEvent, OnAtlasPreviewDragOver);
        AtlasPreviewDropTarget.AddHandler(DragDrop.DropEvent, OnAtlasPreviewDrop);

        SceneLayersDropHost.AddHandler(DragDrop.DragEnterEvent, OnSpinePngLayerDragOver);
        SceneLayersDropHost.AddHandler(DragDrop.DragOverEvent, OnSpinePngLayerDragOver);
        SceneLayersDropHost.AddHandler(DragDrop.DragLeaveEvent, OnSpinePngLayerDragLeave);
        SceneLayersDropHost.AddHandler(DragDrop.DropEvent, OnSpinePngLayerDrop);

        ViewerPanel.AddHandler(DragDrop.DragEnterEvent, OnSpinePngLayerDragOver);
        ViewerPanel.AddHandler(DragDrop.DragOverEvent, OnSpinePngLayerDragOver);
        ViewerPanel.AddHandler(DragDrop.DragLeaveEvent, OnSpinePngLayerDragLeave);
        ViewerPanel.AddHandler(DragDrop.DropEvent, OnSpinePngLayerDrop);

        SlotsListBox.AddHandler(PointerPressedEvent, OnSlotsListPointerPressed, RoutingStrategies.Tunnel);
        SlotsListBox.AddHandler(PointerMovedEvent, OnSlotsListPointerMoved, RoutingStrategies.Tunnel);
        SlotsListBox.AddHandler(PointerReleasedEvent, OnSlotsListPointerReleased, RoutingStrategies.Tunnel);
        SlotsListBox.PointerExited += OnSlotsListPointerExited;
        SlotsListBox.KeyDown += OnSlotsListKeyDown;

        BonesListBox.AddHandler(PointerPressedEvent, OnBonesListPointerPressed, RoutingStrategies.Tunnel);
        BonesListBox.AddHandler(PointerMovedEvent, OnBonesListPointerMoved, RoutingStrategies.Tunnel);
        BonesListBox.AddHandler(PointerReleasedEvent, OnBonesListPointerReleased, RoutingStrategies.Tunnel);
        BonesListBox.PointerExited += OnBonesListPointerExited;
        BonesListBox.KeyDown += OnBonesListKeyDown;

        DataContextChanged += OnDataContextChanged;
        Opened += OnWindowOpened;
        Closed += (_, _) => _running = false;
        KeyDown += OnMainKeyDown;
        AddHandler(KeyDownEvent, (sender, e) => // one handler, because tunnel handlers of the same control run last to first
        {
            HandlePreviewPaletteKey(e);
            ShortcutsOverlay.HandlePreviewKey(e);
            OnPreviewSpace(sender, e);
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnPreviewSpace, RoutingStrategies.Tunnel); // buttons click on release
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            _vm = vm;
            CommandPalette.Commands = BuildCommands(vm);
            vm.ConfirmUnsavedChanges = ConfirmUnsavedChangesAsync;
            vm.UiTextures.ConfirmDiscardEdits = ConfirmDiscardTextureEditsAsync;
            vm.RigStateChanged += (state, zoomToFit) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    ViewportControl.SetRigState(state, zoomToFit);
                    if (_vm != null && _vm.SelectedMainTabIndex == 2)
                        ExportPage.Activate(_vm, _lastCompositeLayers);
                });
            };
            vm.VanillaRigStateChanged += vanillaState =>
            {
                Dispatcher.UIThread.Post(() => ViewportControl.SetVanillaRigState(vanillaState));
            };
            vm.CompareStateChanged += (mode, split) =>
            {
                Dispatcher.UIThread.Post(() => ViewportControl.UpdateCompareState(mode, split));
            };
            vm.CompositeLayersChanged += layers =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    _lastCompositeLayers = layers;
                    ViewportControl.SetCompositeLayers(layers);
                    if (_vm != null && _vm.SelectedMainTabIndex == 2)
                        ExportPage.UpdateCompositeLayers(layers);
                });
            };
            vm.ViewportRedrawRequested += () =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                {
                    ViewportControl.InvalidateVisual();
                    if (_vm != null && _vm.SelectedMainTabIndex == 2)
                        ExportPage.InvalidatePreview();
                }
                else
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        ViewportControl.InvalidateVisual();
                        if (_vm != null && _vm.SelectedMainTabIndex == 2)
                            ExportPage.InvalidatePreview();
                    });
                }
            };
            vm.RenderOptionsChanged += (opts, bg) =>
            {
                Dispatcher.UIThread.Post(() => ViewportControl.UpdateOptions(opts, bg));
            };
            vm.AuthoringStateChanged += (mode, tool, space) =>
            {
                Dispatcher.UIThread.Post(() => ViewportControl.UpdateAuthoringState(mode, tool, space));
            };
            vm.AutoIkStateChanged += (enabled, depth, tolerance) =>
            {
                Dispatcher.UIThread.Post(() => ViewportControl.UpdateAutoIkState(enabled, depth, tolerance));
            };
            vm.WeightBrushChanged += (mode, radius, strength) =>
            {
                Dispatcher.UIThread.Post(() => ViewportControl.UpdateWeightBrush(mode, radius, strength));
            };
            vm.GhostContextChanged += (anim, t) =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                    ViewportControl.UpdateGhostContext(anim, t);
                else
                    Dispatcher.UIThread.Post(() => ViewportControl.UpdateGhostContext(anim, t));
            };
            vm.TimelineContextRefreshRequested += () =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_vm == null) return;
                    TimelineControl.SetContext(
                        _vm.CurrentDocument,
                        _vm.ActiveAnimation,
                        _vm.SelectedBone?.Index ?? -1,
                        _vm.FilterTimelineToSelectedBone);
                    TimelineControl.SetWorkArea(_vm.WorkAreaEnabled, (float)_vm.WorkAreaStart, (float)_vm.WorkAreaEnd);
                    TimelineControl.SetCurrentTime((float)_vm.CurrentTime);
                });
            };
            vm.WorkAreaSyncRequested += (enabled, start, end) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    TimelineControl.SetWorkArea(enabled, start, end);
                    ExportPage.OnWorkAreaUpdated();
                });
            };
            vm.TimelineTimeSyncRequested += t =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                    TimelineControl.SetCurrentTime(t);
                else
                    Dispatcher.UIThread.Post(() => TimelineControl.SetCurrentTime(t));
            };
            vm.ArtHidden += (hint, showAll) =>
                Notifications.Show(new KariNotification("Part of the new art is cut off", hint, "Show All Art", showAll, NotificationType.Warning, TimeSpan.FromSeconds(30)));
            vm.SelectedMotionLayerSyncRequested += layer =>
            {
                Dispatcher.UIThread.Post(() => TimelineControl.SetSelectedMotionLayer(layer));
            };
            vm.SelectedMediaClipSyncRequested += clip =>
            {
                Dispatcher.UIThread.Post(() => TimelineControl.SetSelectedMediaClip(clip));
            };
            vm.SelectedSlotsSyncRequested += indices =>
            {
                Dispatcher.UIThread.Post(() => ApplySlotListSelection(indices), DispatcherPriority.Loaded);
            };
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(MainViewModel.ShowTimelineDock) or nameof(MainViewModel.IsAnimateMode))
                    SyncTimelineDockRow();
                else if (args.PropertyName == nameof(MainViewModel.SelectedMainTabIndex))
                    SyncExportPageLifecycle();
                else if (args.PropertyName == nameof(MainViewModel.SelectedAtlasRegion))
                    ScrollListToItem(AtlasRegionsListBox, _vm?.SelectedAtlasRegion);
                else if (args.PropertyName == nameof(MainViewModel.SelectedSlot))
                    ScrollListToItem(SlotsListBox, _vm?.SelectedSlot);
                else if (args.PropertyName == nameof(MainViewModel.SelectedBone))
                    ScrollListToItem(BonesListBox, _vm?.SelectedBone);
                else if (args.PropertyName is nameof(MainViewModel.SelectedInspectorTabIndex) or nameof(MainViewModel.SelectedOutlinerTabIndex))
                    ScrollActiveInspectorLists();
            };
            SyncTimelineDockRow();
        }
    }

    private void OnVertexWeightCommitted(object? sender, double value) => _vm?.CommitVertexWeight();

    private void ScrollActiveInspectorLists()
    {
        if (_vm == null) return;
        if (_vm.SelectedInspectorTabIndex == 1)
            ScrollListToItem(AtlasRegionsListBox, _vm.SelectedAtlasRegion);
        else if (_vm.SelectedInspectorTabIndex == 0)
        {
            if (_vm.SelectedOutlinerTabIndex == 0)
                ScrollListToItem(SlotsListBox, _vm.SelectedSlot);
            else if (_vm.SelectedOutlinerTabIndex == 1)
                ScrollListToItem(BonesListBox, _vm.SelectedBone);
        }
    }

    private static void ScrollListToItem(ListBox? listBox, object? item)
    {
        if (listBox == null || item == null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (listBox.IsVisible)
                listBox.ScrollIntoView(item);
        }, DispatcherPriority.Loaded);
    }

    // =========================================================================
    // Photoshop-Style Layers Panel: Multi-Select, Eye Paint, Drag-Reorder & Menu
    // =========================================================================

    private void ApplySlotListSelection(IReadOnlyList<int> slotIndices)
    {
        if (_vm == null || SlotsListBox.SelectedItems == null) return;
        _suppressSlotListSelectionSync = true;
        try
        {
            var wanted = new HashSet<int>(slotIndices);
            SlotsListBox.SelectedItems.Clear();
            var matched = new List<SlotRowViewModel>();
            foreach (var row in _vm.Slots)
            {
                if (wanted.Contains(row.Index))
                {
                    SlotsListBox.SelectedItems.Add(row);
                    matched.Add(row);
                }
            }
            _vm.UpdateSelectedSlots(matched);
            ViewportControl.SetSelectedSlots(matched.Select(r => r.Index).ToList());
        }
        finally
        {
            _suppressSlotListSelectionSync = false;
        }
    }

    private void OnSlotsListSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSlotListSelectionSync || _vm == null) return;
        var selected = SlotsListBox.SelectedItems?.OfType<SlotRowViewModel>().ToList() ?? new List<SlotRowViewModel>();
        _vm.UpdateSelectedSlots(selected);
        ViewportControl.SetSelectedSlots(selected.Select(r => r.Index).ToList());
    }

    private static SlotRowViewModel? FindSlotRowAtVisual(Visual? origin)
    {
        var cur = origin;
        while (cur != null)
        {
            if (cur is ListBoxItem { DataContext: SlotRowViewModel row })
                return row;
            cur = cur.GetVisualParent();
        }
        return null;
    }

    private static bool IsInsideVisualType<T>(Visual? origin, Visual? stopAt) where T : Visual
    {
        var cur = origin;
        while (cur != null && !ReferenceEquals(cur, stopAt))
        {
            if (cur is T) return true;
            cur = cur.GetVisualParent();
        }
        return false;
    }

    private static Button? FindEyeButton(Visual? origin)
    {
        var cur = origin;
        while (cur != null)
        {
            if (cur is Button btn && btn.Classes.Contains("eyeToggleBtn"))
                return btn;
            cur = cur.GetVisualParent();
        }
        return null;
    }

    private void OnSlotsListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm == null) return;
        var srcVisual = e.Source as Visual;
        if (IsInsideVisualType<ScrollBar>(srcVisual, SlotsListBox)) return;

        var pt = e.GetCurrentPoint(SlotsListBox);
        var row = FindSlotRowAtVisual(srcVisual);

        // Right-click: preserve multi-select if clicking an already-selected row, otherwise select clicked row
        if (pt.Properties.IsRightButtonPressed)
        {
            _layerContextTargetRow = row;
            if (row != null && SlotsListBox.SelectedItems != null && !SlotsListBox.SelectedItems.Contains(row))
            {
                SlotsListBox.SelectedItems.Clear();
                SlotsListBox.SelectedItems.Add(row);
                _vm.SelectedSlot = row;
            }
            return;
        }

        if (!pt.Properties.IsLeftButtonPressed) return;

        // Eye toggle button: click, Alt+Click Solo, or click-drag paint
        var eyeBtn = FindEyeButton(srcVisual);
        if (eyeBtn != null && row != null)
        {
            e.Handled = true;
            bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            if (alt)
            {
                _vm.SoloSlot(row);
                return;
            }

            if (_vm.SelectedSlots.Count > 1 && _vm.SelectedSlots.Contains(row))
            {
                _vm.ToggleSlotVisibility(row, altSolo: false);
                return;
            }

            // Begin Photoshop-style click-and-drag visibility paint
            _isEyePainting = true;
            _eyePaintTargetVisible = !row.IsVisible;
            _eyePaintBatch.Clear();
            _eyePaintVisited.Clear();
            _eyePaintVisited.Add(row.Index);
            _eyePaintBatch.Add((row.Index, row.Slot.Data.IsHidden, !_eyePaintTargetVisible));
            _vm.PreviewEyePaintVisibility(row, _eyePaintTargetVisible);
            e.Pointer.Capture(SlotsListBox);
            return;
        }

        // Potential drag-reorder start (do not mark Handled so normal / Shift / Ctrl selection works)
        if (row != null)
        {
            if (_vm.PicksImages) _vm.SelectedBone = null; // the image was picked, not the bone selected before
            _layerDragRow = row;
            _layerDragStartPos = pt.Position;
            _isDraggingLayers = false;
            _layerDropInsertIndex = -1;
        }
    }

    private void OnSlotsListPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_vm == null) return;
        var pos = e.GetPosition(SlotsListBox);
        var pt = e.GetCurrentPoint(SlotsListBox);

        // Find hovered row under pointer for live viewport highlight & eye painting
        var hoveredRow = FindSlotRowAtPoint(pos);
        ViewportControl.SetHoveredSlot(hoveredRow?.Index ?? -1);

        if (_isEyePainting)
        {
            if (!pt.Properties.IsLeftButtonPressed)
            {
                FinishEyePaint();
                return;
            }
            if (hoveredRow != null && _eyePaintVisited.Add(hoveredRow.Index) && hoveredRow.IsVisible != _eyePaintTargetVisible)
            {
                _eyePaintBatch.Add((hoveredRow.Index, hoveredRow.Slot.Data.IsHidden, !_eyePaintTargetVisible));
                _vm.PreviewEyePaintVisibility(hoveredRow, _eyePaintTargetVisible);
            }
            return;
        }

        if (_layerDragRow != null)
        {
            if (!pt.Properties.IsLeftButtonPressed)
            {
                CancelLayerDrag();
                return;
            }

            if (!_isDraggingLayers && Math.Abs(pos.Y - _layerDragStartPos.Y) >= 6.0)
            {
                _isDraggingLayers = true;
                e.Pointer.Capture(SlotsListBox);
            }

            if (_isDraggingLayers)
            {
                UpdateLayerDropIndicator(pos.Y);
            }
        }
    }

    private void OnSlotsListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isEyePainting)
        {
            FinishEyePaint();
            if (Equals(e.Pointer.Captured, SlotsListBox))
                e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }

        if (_isDraggingLayers && _vm != null && _layerDragRow != null)
        {
            int insertIdx = _layerDropInsertIndex;
            var dragRow = _layerDragRow;
            CancelLayerDrag();
            if (Equals(e.Pointer.Captured, SlotsListBox))
                e.Pointer.Capture(null);

            if (insertIdx >= 0)
            {
                var moving = _vm.SelectedSlots.Count > 1 && _vm.SelectedSlots.Contains(dragRow)
                    ? _vm.SelectedSlots.Select(r => r.Index).ToList()
                    : new List<int> { dragRow.Index };
                _vm.ReorderSlotsByDrag(moving, insertIdx);
            }
            e.Handled = true;
            return;
        }

        _layerDragRow = null;
    }

    private void OnSlotsListPointerExited(object? sender, PointerEventArgs e)
    {
        if (!_isEyePainting && !_isDraggingLayers)
            ViewportControl.SetHoveredSlot(-1);
    }

    private void OnSlotsListKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None)
        {
            _vm.DeleteSelectedSlot();
            e.Handled = true;
        }
    }

    private void FinishEyePaint()
    {
        _isEyePainting = false;
        if (_vm != null && _eyePaintBatch.Count > 0)
        {
            var batch = new List<(int, bool, bool)>(_eyePaintBatch);
            _eyePaintBatch.Clear();
            _eyePaintVisited.Clear();
            _vm.CommitEyePaintBatch(batch);
        }
        else
        {
            _eyePaintBatch.Clear();
            _eyePaintVisited.Clear();
        }
    }

    private void CancelLayerDrag()
    {
        _isDraggingLayers = false;
        _layerDragRow = null;
        _layerDropInsertIndex = -1;
        LayerDropIndicator.IsVisible = false;
    }

    private SlotRowViewModel? FindSlotRowAtPoint(Point listPos)
    {
        foreach (var item in SlotsListBox.GetVisualDescendants().OfType<ListBoxItem>())
        {
            if (item.DataContext is not SlotRowViewModel row) continue;
            var tl = item.TranslatePoint(new Point(0, 0), SlotsListBox);
            if (!tl.HasValue) continue;
            if (listPos.Y >= tl.Value.Y && listPos.Y <= tl.Value.Y + item.Bounds.Height)
                return row;
        }
        return null;
    }

    private void UpdateLayerDropIndicator(double pointerY)
    {
        if (_vm == null || _vm.Slots.Count == 0)
        {
            LayerDropIndicator.IsVisible = false;
            return;
        }

        var items = new List<(int DisplayIndex, double Top, double Height)>();
        foreach (var item in SlotsListBox.GetVisualDescendants().OfType<ListBoxItem>())
        {
            if (item.DataContext is not SlotRowViewModel row) continue;
            int dIdx = _vm.Slots.IndexOf(row);
            if (dIdx < 0) continue;
            var tl = item.TranslatePoint(new Point(0, 0), SlotsListBox);
            if (!tl.HasValue) continue;
            items.Add((dIdx, tl.Value.Y, item.Bounds.Height));
        }

        if (items.Count == 0)
        {
            LayerDropIndicator.IsVisible = false;
            return;
        }

        items.Sort((a, b) => a.DisplayIndex.CompareTo(b.DisplayIndex));

        int bestInsert = items[^1].DisplayIndex + 1;
        double indicatorY = items[^1].Top + items[^1].Height;

        foreach (var it in items)
        {
            double mid = it.Top + it.Height * 0.5;
            if (pointerY < mid)
            {
                bestInsert = it.DisplayIndex;
                indicatorY = it.Top;
                break;
            }
        }

        _layerDropInsertIndex = Math.Clamp(bestInsert, 0, _vm.Slots.Count);
        double clampedY = Math.Clamp(indicatorY - 1.0, 0, Math.Max(0, SlotsListBox.Bounds.Height - 2));
        LayerDropIndicator.Width = Math.Max(0, SlotsListBox.Bounds.Width - 12);
        Canvas.SetLeft(LayerDropIndicator, 6);
        Canvas.SetTop(LayerDropIndicator, clampedY);
        LayerDropIndicator.IsVisible = true;
    }

    // =========================================================================
    // Skeleton Hierarchy Drag-and-Drop Reparenting (BonesListBox)
    // =========================================================================

    private static BoneRowViewModel? FindBoneRowAtVisual(Visual? origin)
    {
        var cur = origin;
        while (cur != null)
        {
            if (cur is ListBoxItem { DataContext: BoneRowViewModel row })
                return row;
            cur = cur.GetVisualParent();
        }
        return null;
    }

    private void OnBonesListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm == null) return;
        var srcVisual = e.Source as Visual;
        if (IsInsideVisualType<ScrollBar>(srcVisual, BonesListBox)) return;

        var pt = e.GetCurrentPoint(BonesListBox);
        if (!pt.Properties.IsLeftButtonPressed) return;

        var row = FindBoneRowAtVisual(srcVisual);
        if (row != null && row.Index > 0)
        {
            _boneDragRow = row;
            _boneDragStartPos = pt.Position;
            _isDraggingBone = false;
            _boneDropTargetRow = null;
        }
        else
        {
            CancelBoneDrag();
        }
    }

    private void OnBonesListPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_vm == null || _boneDragRow == null) return;
        var pt = e.GetCurrentPoint(BonesListBox);
        if (!pt.Properties.IsLeftButtonPressed)
        {
            CancelBoneDrag();
            return;
        }

        var pos = pt.Position;
        if (!_isDraggingBone)
        {
            if (Math.Abs(pos.Y - _boneDragStartPos.Y) >= 5.0 || Math.Abs(pos.X - _boneDragStartPos.X) >= 5.0)
            {
                _isDraggingBone = true;
                e.Pointer.Capture(BonesListBox);
            }
        }

        if (_isDraggingBone)
        {
            UpdateBoneDropTarget(pos);
            e.Handled = true;
        }
    }

    private void OnBonesListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isDraggingBone && _vm != null && _boneDragRow != null)
        {
            var dragRow = _boneDragRow;
            var targetRow = _boneDropTargetRow;
            CancelBoneDrag();
            if (Equals(e.Pointer.Captured, BonesListBox))
                e.Pointer.Capture(null);

            if (targetRow != null && _vm.CanReparentBone(dragRow.Index, targetRow.Index))
            {
                _vm.ReparentBone(dragRow.Index, targetRow.Index);
            }
            e.Handled = true;
            return;
        }

        CancelBoneDrag();
    }

    private void OnBonesListPointerExited(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingBone)
            CancelBoneDrag();
    }

    private void OnBonesListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isDraggingBone)
        {
            CancelBoneDrag();
            e.Handled = true;
        }
    }

    private void CancelBoneDrag()
    {
        _isDraggingBone = false;
        _boneDragRow = null;
        _boneDropTargetRow = null;
        BoneDropTargetHighlight.IsVisible = false;
        BoneDragGhostPill.IsVisible = false;
    }

    private static readonly Avalonia.Media.IBrush ValidBoneDropBg = Avalonia.Media.Brush.Parse("#2838BDF8");
    private static readonly Avalonia.Media.IBrush ValidBoneDropBorder = Avalonia.Media.Brush.Parse("#38BDF8");
    private static readonly Avalonia.Media.IBrush InvalidBoneDropBg = Avalonia.Media.Brush.Parse("#28F87171");
    private static readonly Avalonia.Media.IBrush InvalidBoneDropBorder = Avalonia.Media.Brush.Parse("#F87171");

    private void UpdateBoneDropTarget(Point listPos)
    {
        if (_vm == null || _boneDragRow == null)
        {
            BoneDropTargetHighlight.IsVisible = false;
            BoneDragGhostPill.IsVisible = false;
            return;
        }

        BoneRowViewModel? hoveredRow = null;
        Rect hoveredRect = default;

        foreach (var lbi in BonesListBox.GetVisualDescendants().OfType<ListBoxItem>())
        {
            if (lbi.DataContext is not BoneRowViewModel row) continue;
            var topLeft = lbi.TranslatePoint(new Point(0, 0), BonesListBox);
            if (!topLeft.HasValue) continue;
            var rect = new Rect(topLeft.Value.X, topLeft.Value.Y, lbi.Bounds.Width, lbi.Bounds.Height);
            if (listPos.Y >= rect.Top && listPos.Y <= rect.Bottom)
            {
                hoveredRow = row;
                hoveredRect = rect;
                break;
            }
        }

        _boneDropTargetRow = hoveredRow;
        if (hoveredRow == null || hoveredRow.Index == _boneDragRow.Index)
        {
            BoneDropTargetHighlight.IsVisible = false;
            BoneDragGhostText.Text = $"Drag '{_boneDragRow.Name}' onto parent bone";
            BoneDragGhostPill.BorderBrush = ValidBoneDropBorder;
            Canvas.SetLeft(BoneDragGhostPill, Math.Clamp(listPos.X + 12, 6, Math.Max(6, BonesListBox.Bounds.Width - 180)));
            Canvas.SetTop(BoneDragGhostPill, Math.Clamp(listPos.Y - 22, 4, Math.Max(4, BonesListBox.Bounds.Height - 26)));
            BoneDragGhostPill.IsVisible = true;
            return;
        }

        bool valid = _vm.CanReparentBone(_boneDragRow.Index, hoveredRow.Index);
        BoneDropTargetHighlight.Width = Math.Max(0, hoveredRect.Width - 4);
        BoneDropTargetHighlight.Height = Math.Max(0, hoveredRect.Height);
        Canvas.SetLeft(BoneDropTargetHighlight, hoveredRect.X + 2);
        Canvas.SetTop(BoneDropTargetHighlight, hoveredRect.Y);
        BoneDropTargetHighlight.Background = valid ? ValidBoneDropBg : InvalidBoneDropBg;
        BoneDropTargetHighlight.BorderBrush = valid ? ValidBoneDropBorder : InvalidBoneDropBorder;
        BoneDropTargetHighlight.IsVisible = true;

        BoneDragGhostText.Text = valid
            ? $"Parent '{_boneDragRow.Name}' → '{hoveredRow.Name}'"
            : $"Cannot parent under '{hoveredRow.Name}'";
        BoneDragGhostPill.BorderBrush = valid ? ValidBoneDropBorder : InvalidBoneDropBorder;
        double pillTop = hoveredRect.Y >= 26 ? hoveredRect.Y - 24 : hoveredRect.Bottom + 4;
        Canvas.SetLeft(BoneDragGhostPill, 8);
        Canvas.SetTop(BoneDragGhostPill, Math.Clamp(pillTop, 2, Math.Max(2, BonesListBox.Bounds.Height - 24)));
        BoneDragGhostPill.IsVisible = true;
    }

    private void OnLayerContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (_vm == null || _vm.Slots.Count == 0)
        {
            e.Cancel = true;
            return;
        }
        var targets = _vm.GetActiveTargetSlots();
        var primary = _layerContextTargetRow ?? _vm.SelectedSlot;
        if (targets.Count == 0 && primary == null)
        {
            e.Cancel = true;
            return;
        }
        bool single = targets.Count <= 1 && primary != null;
        bool multi = targets.Count > 1;

        var region = single ? _vm.GetAtlasRegionForSlot(primary) : null;
        LayerCtxRename.IsEnabled = single;
        LayerCtxSwapSprite.IsEnabled = region != null;
        LayerCtxSelectBone.IsEnabled = single;
        LayerCtxSolo.IsEnabled = single;
        LayerCtxHideSelected.IsVisible = multi;
        LayerCtxShowSelected.IsVisible = multi;
        bool canKey = _vm.IsAnimateMode;
        LayerCtxKeySep.IsVisible = canKey;
        LayerCtxKeyHide.IsVisible = canKey;
        LayerCtxKeyShow.IsVisible = canKey;
        LayerCtxDelete.Header = multi ? $"Delete {targets.Count} Layers" : "Delete Layer";
    }

    private void OnKeyHideLayerClick(object? sender, RoutedEventArgs e)
        => _vm?.KeySlotVisibilityToggle(visible: false);

    private void OnKeyShowLayerClick(object? sender, RoutedEventArgs e)
        => _vm?.KeySlotVisibilityToggle(visible: true);

    private void OnBoneContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (_vm == null || _vm.SelectedBone == null)
        {
            e.Cancel = true;
            return;
        }
        int count = _vm.GetBoundSlotIndicesForBone(_vm.SelectedBone.Index).Count;
        BoneCtxSelectBoundLayers.Header = count > 0
            ? $"Select Bound Layers ({count})"
            : "Select Bound Layers (0)";
        BoneCtxRename.IsEnabled = _vm.CanRenameSelectedBone;
        BoneCtxSelectBoundLayers.IsEnabled = count > 0;
    }

    private void FocusLayerNameBox()
    {
        if (_vm == null || !_vm.HasSelectedSlot || !_vm.CanEditSingleSlotAttachment) return;
        Dispatcher.UIThread.Post(() =>
        {
            LayerNameBox.Focus();
            LayerNameBox.SelectAll();
        });
    }

    private void FocusBoneNameBox()
    {
        if (_vm == null || !_vm.CanRenameSelectedBone) return;
        Dispatcher.UIThread.Post(() =>
        {
            BoneNameBox.Focus();
            BoneNameBox.SelectAll();
        });
    }

    private void OnLayerContextRenameClick(object? sender, RoutedEventArgs e) => FocusLayerNameBox();
    private void OnBoneContextRenameClick(object? sender, RoutedEventArgs e) => FocusBoneNameBox();

    private void OnLayerNameBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        if (e.Key == Key.Enter)
        {
            _vm.CommitSelectedSlotRename(LayerNameBox.Text);
            SlotsListBox.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_vm.SelectedSlot != null)
                LayerNameBox.Text = _vm.SelectedSlot.Name;
            SlotsListBox.Focus();
            e.Handled = true;
        }
    }

    private void OnLayerNameBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        _vm?.CommitSelectedSlotRename(LayerNameBox.Text);
    }

    private void OnBoneNameBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        if (e.Key == Key.Enter)
        {
            _vm.CommitSelectedBoneRename(BoneNameBox.Text);
            BonesListBox.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_vm.SelectedBone != null)
                BoneNameBox.Text = _vm.SelectedBone.Name;
            BonesListBox.Focus();
            e.Handled = true;
        }
    }

    private void OnBoneNameBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        _vm?.CommitSelectedBoneRename(BoneNameBox.Text);
    }

    private void OnUiTextureCardPrepared(object? sender, ItemsRepeaterElementPreparedEventArgs e)
    {
        if (e.Element.DataContext is UiTextureCardViewModel card)
            _vm?.UiTextures.RequestCardThumbnail(card);
    }

    private async void OnUiTextureCardClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && sender is Control c && c.Tag is UiTextureCardViewModel card)
            await _vm.UiTextures.OpenAssetAsync(card.Entry);
    }

    private void OnUiTextureCardStarClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_vm != null && sender is Control c && c.Tag is UiTextureCardViewModel card)
            _vm.UiTextures.ToggleFavorite(card);
    }

    private async void OnLayerContextSwapSpriteClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var row = _layerContextTargetRow ?? _vm.SelectedSlot;
        var region = _vm.GetAtlasRegionForSlot(row);
        if (region == null) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Swap Sprite for '{row!.Name}' ({region.Name})",
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("PNG Image") { Patterns = new[] { "*.png" } } }
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            await _vm.ReplaceSpriteRegionAsync(region, path);
    }

    private void OnLayerContextSelectBoneClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        _vm.SelectDrivingBoneForSlot(_layerContextTargetRow ?? _vm.SelectedSlot);
    }

    private void OnLayerContextSoloClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        _vm.SoloSlot(_layerContextTargetRow ?? _vm.SelectedSlot);
    }

    private void OnLayerContextHideSelectedClick(object? sender, RoutedEventArgs e)
    {
        _vm?.SetSelectedSlotsVisibility(false);
    }

    private void OnLayerContextShowSelectedClick(object? sender, RoutedEventArgs e)
    {
        _vm?.SetSelectedSlotsVisibility(true);
    }

    private void SyncTimelineDockRow()
    {
        if (_vm == null || WorkspaceSplitGrid.RowDefinitions.Count < 3) return;
        var row = WorkspaceSplitGrid.RowDefinitions[2];
        if (_vm.ShowTimelineDock && _vm.IsAnimateMode)
        {
            row.MinHeight = 170;
            row.Height = new GridLength(Math.Max(170, _savedTimelineDockHeight), GridUnitType.Pixel);
        }
        else
        {
            if (row.Height.IsAbsolute && row.Height.Value >= 170)
                _savedTimelineDockHeight = row.Height.Value;
            row.MinHeight = 0;
            row.Height = GridLength.Auto;
        }
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        _running = true;
        _lastVsyncTime = null;
        RequestAnimationFrame(OnVSyncFrame);
        if (_vm != null)
            await _vm.InitializeAsync();
    }

    private void OnVSyncFrame(TimeSpan compositorTime)
    {
        if (!_running) return;
        double dt = _lastVsyncTime.HasValue
            ? Math.Clamp((compositorTime - _lastVsyncTime.Value).TotalSeconds, 0.0, 0.05)
            : 0.0;
        _lastVsyncTime = compositorTime;

        if (_vm != null && (_vm.SelectedMainTabIndex == 1 || _vm.SelectedMainTabIndex == 2))
        {
            if (dt > 0.0)
            {
                _vm.TickAnimation(dt);
                if (_vm.SelectedMainTabIndex == 2)
                    ExportPage.TickWidgetAnimation(dt);
            }
            if (_vm.SelectedMainTabIndex == 1)
                ViewportControl.FlushPendingRedraw();
            else
                ExportPage.FlushPreviewRedraw();
        }

        RequestAnimationFrame(OnVSyncFrame);
    }

    private void SyncExportPageLifecycle()
    {
        if (_vm == null) return;
        if (_vm.SelectedMainTabIndex == 2)
            ExportPage.Activate(_vm, _lastCompositeLayers);
        else
            ExportPage.Deactivate();
    }

    private void OnSwitchToExplorerClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.SelectedMainTabIndex = 0;
    }

    private void OnSwitchToViewerClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.SelectedMainTabIndex = 1;
    }

    private void OnSwitchToExportClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.SelectedMainTabIndex = 2;
    }

    private void OnExplorerCardPrepared(object? sender, ItemsRepeaterElementPreparedEventArgs e)
    {
        if (_vm != null && e.Element.DataContext is ExplorerCardViewModel card)
            _vm.RequestCardThumbnail(card);
    }

    private void OnExplorerCardClearing(object? sender, ItemsRepeaterElementClearingEventArgs e)
    {
        if (_vm != null && e.Element.DataContext is ExplorerCardViewModel card)
            _vm.ReleaseCardThumbnail(card);
    }

    private void OnHeroCategoryPrepared(object? sender, ItemsRepeaterElementPreparedEventArgs e)
    {
        if (_vm != null && e.Element.DataContext is HeroCategoryItemViewModel item)
            _vm.RequestHeroIcon(item);
    }

    private void OnHeroCategoryClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && sender is Button { Tag: HeroCategoryItemViewModel item })
            _vm.SelectCategory(item);
    }

    private void OnHeroScrollerPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (Math.Abs(e.Delta.Y) > 0 && Math.Abs(e.Delta.X) < 0.01)
        {
            double maxX = Math.Max(0, HeroScroller.Extent.Width - HeroScroller.Viewport.Width);
            double nextX = Math.Clamp(HeroScroller.Offset.X - e.Delta.Y * 84, 0, maxX);
            HeroScroller.Offset = new Avalonia.Vector(nextX, HeroScroller.Offset.Y);
            e.Handled = true;
        }
    }

    private async void OnExplorerCardClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && sender is Button { Tag: ExplorerCardViewModel card })
            await _vm.OpenCardAsync(card);
    }

    private void OnExplorerCardStarClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true; // Don't trigger outer card Open click
        if (_vm != null && sender is Button { Tag: ExplorerCardViewModel card })
            _vm.ToggleFavorite(card);
    }

    private async void OnCardContextOpenClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && sender is MenuItem { Tag: ExplorerCardViewModel card })
            await _vm.OpenCardAsync(card);
    }

    private void OnCardContextFavoriteClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && sender is MenuItem { Tag: ExplorerCardViewModel card })
            _vm.ToggleFavorite(card);
    }

    private async void OnCardContextExportClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || sender is not MenuItem { Tag: ExplorerCardViewModel card }) return;
        if (!await _vm.OpenCardAsync(card)) return;
        OnExportUAssetsClick(sender, e);
    }

    private async void OnCardContextCopyPathClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: ExplorerCardViewModel card }) return;
        if (Clipboard != null)
        {
            await Clipboard.SetTextAsync(card.Entry.SkeletonPath);
            if (_vm != null)
            {
                _vm.StatusText = $"Copied package path: {card.Entry.SkeletonPath}";
                _vm.ShowToast("COPIED", card.Entry.SkeletonPath, ToastKind.Info, 1800);
            }
        }
    }

    private async void OnOpenFileClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Rivals UI Editor Project (*.ruiproj) or UE JSON Bundle (*.json)",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Rivals UI Editor Project / UE JSON") { Patterns = new[] { "*.ruiproj", "*.rsproj", "*.json" } },
                new FilePickerFileType("Rivals UI Editor Project") { Patterns = new[] { "*.ruiproj", "*.rsproj" } },
                new FilePickerFileType("UE Nameplate JSON") { Patterns = new[] { "*.json" } },
                FilePickerFileTypes.All
            }
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            await _vm.OpenExternalFileAsync(path);
    }

    private async void OnSaveProjectClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.CurrentDocument == null) return;
        if (!string.IsNullOrEmpty(_vm.CurrentProjectPath))
            await _vm.SaveProjectAsync(_vm.CurrentProjectPath);
        else
            await SaveProjectAsAsync();
    }

    private bool _isConfirmingUnsaved;
    private bool _closeConfirmed;

    private async Task<bool> ConfirmUnsavedChangesAsync()
    {
        if (_vm == null) return true;
        if (_isConfirmingUnsaved) return false;
        _isConfirmingUnsaved = true;
        try
        {
            while (_vm.IsSavingProject) await Task.Delay(50);
            if (!_vm.HasUnsavedChanges) return true;

            string name = string.IsNullOrEmpty(_vm.CurrentProjectPath)
                ? _vm.ActiveAssetTitle
                : Path.GetFileName(_vm.CurrentProjectPath);
            switch (await KariDialog.ShowAsync(
                this, "Unsaved Changes", name, "Your changes will be lost if you don't save them.",
                "Icon.Project", primaryText: "Save", destructiveText: "Don't Save"))
            {
                case KariDialogResult.Primary:
                    return string.IsNullOrEmpty(_vm.CurrentProjectPath)
                        ? await SaveProjectAsAsync()
                        : await _vm.SaveProjectAsync(_vm.CurrentProjectPath);
                case KariDialogResult.Destructive:
                    return true;
                default:
                    return false;
            }
        }
        finally
        {
            _isConfirmingUnsaved = false;
        }
    }

    private async Task<bool> ConfirmDiscardTextureEditsAsync()
    {
        if (_vm is not { UiTextures.HasUnexportedEdits: true }) return true;
        if (_isConfirmingUnsaved) return false;
        _isConfirmingUnsaved = true;
        try
        {
            return await KariDialog.ShowAsync(
                this, "Unexported Changes", _vm.UiTextures.AssetTitle,
                "Your changes to this texture haven't been exported and will be lost.",
                "Icon.Project", primaryText: "Keep Editing", destructiveText: "Discard", cancelText: null) == KariDialogResult.Destructive;
        }
        finally
        {
            _isConfirmingUnsaved = false;
        }
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _closeConfirmed || _vm == null || !(_vm.HasUnsavedChanges || _vm.UiTextures.HasUnexportedEdits)) return;

        e.Cancel = true;
        if (await ConfirmUnsavedChangesAsync() && await ConfirmDiscardTextureEditsAsync())
        {
            _closeConfirmed = true;
            Close();
        }
    }

    private async Task<bool> SaveProjectAsAsync()
    {
        if (_vm?.CurrentDocument == null) return false;
        string suggested = (!string.IsNullOrEmpty(_vm.CurrentProjectPath)
            ? Path.GetFileNameWithoutExtension(_vm.CurrentProjectPath)
            : _vm.ActiveAssetTitle.Replace('/', '_').Replace('\\', '_')) + ProjectWorkspace.FileExtension;

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Rivals UI Editor Project",
            SuggestedFileName = suggested,
            DefaultExtension = "ruiproj",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("Rivals UI Editor Project (*.ruiproj)") { Patterns = new[] { "*.ruiproj" } }
            }
        });
        var path = file?.TryGetLocalPath();
        return !string.IsNullOrEmpty(path) && await _vm.SaveProjectAsync(path);
    }

    private async void OnSwitchCompositeLayerClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || sender is not Button { Tag: CompositeLayerRowViewModel layer }) return;
        try
        {
            await _vm.SwitchCompositeEditLayerAsync(layer);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Failed to switch 3D layer: {ex.Message}";
        }
    }

    private async void OnOpenSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var tone = ThemeColors.Tone;
        var dlg = new SettingsWindow(_vm.Settings);
        await dlg.ShowDialog(this);
        if (ThemeColors.Tone != tone)
            _vm.RefreshThumbnailsAfterThemeChange();
        if (dlg.Saved)
        {
            if (dlg.RequiresReload)
                await _vm.ReloadActiveSourceAsync();
            else
                _vm.ShowToast("SETTINGS", "Preferences saved", ToastKind.Success, 1600);
        }
    }

    private void OnZoomFitClick(object? sender, RoutedEventArgs e) => ViewportControl.ZoomToFit();
    private void OnZoom100Click(object? sender, RoutedEventArgs e) => ViewportControl.ZoomTo100();

    // =========================================================================
    // Timeline Dock Actions
    // =========================================================================

    private void OnTimelineModeDopesheetClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.TimelineViewModeIndex = 0;
        TimelineControl.SetViewMode(TimelineViewMode.Dopesheet);
    }

    private void OnTimelineModeGraphClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.TimelineViewModeIndex = 1;
        TimelineControl.SetViewMode(TimelineViewMode.CurveGraph);
    }

    private void OnCurvePresetClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<BezierPreset>(tag, out var preset))
        {
            if (TimelineControl.ApplyPresetToSelected(preset) == 0 && _vm != null)
            {
                _vm.StatusText = "Select one or more keyframes (Ctrl+Drag or Ctrl+A) in the Dopesheet or Curve Graph first.";
                _vm.ShowToast("CURVE", "Select keyframe(s) first (Ctrl+Drag)", ToastKind.Info, 1700);
            }
        }
    }

    private void OnDeleteSelectedKeyClick(object? sender, RoutedEventArgs e)
    {
        if (TimelineControl.DeleteSelectedKey() == 0 && _vm != null)
            _vm.StatusText = "Select one or more bone keyframes in the Timeline to delete.";
    }

    private void OnToggleExpandTimelineLayersClick(object? sender, RoutedEventArgs e)
    {
        TimelineControl.ToggleExpandAllTracks();
    }

    private async void OnImportGifClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || !_vm.HasLoadedRig) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import GIF or Video as Timeline Media Clip",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("GIFs and Videos") { Patterns = ClipPatterns }
            }
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            await _vm.ImportMediaClipsAsync([path]);
    }

    private void OnRazorSplitClipClick(object? sender, RoutedEventArgs e)
    {
        if (!TimelineControl.RazorSplitClipAtPlayhead() && _vm != null)
            _vm.ShowToast("RAZOR SPLIT", "Move playhead inside a clip to split", ToastKind.Info, 1800);
    }

    private void OnFitTimelineClick(object? sender, RoutedEventArgs e)
    {
        TimelineControl.FitTimelineHorizontal();
        TimelineControl.FitGraphVertical();
    }

    private async void OnImportFlipbookFolderClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Folder of PNG Sequence Frames for VFX Flipbook",
            AllowMultiple = false
        });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            await _vm.ImportFlipbookFolderAsync(path);
    }

    private async void OnExportAnimatedGifClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || !_vm.HasLoadedRig) return;
        bool withWidget = _vm.SelectedMainTabIndex == 2 && ExportPage.ExportWithWidgetEnabled;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = withWidget ? "Export Animated GIF Preview (With Widget)" : "Export Animated GIF Preview",
            SuggestedFileName = withWidget ? $"{_vm.ActiveAssetTitle}_widget.gif" : $"{_vm.ActiveAssetTitle}.gif",
            DefaultExtension = "gif",
            FileTypeChoices = new[] { new FilePickerFileType("Animated GIF") { Patterns = new[] { "*.gif" } } }
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
        {
            var widgetCtx = withWidget ? await ExportPage.BuildMediaWidgetExportContextAsync() : null;
            await _vm.ExportAnimatedGifAsync(path, widgetCtx);
        }
    }

    private async void OnExportPngSequenceClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || !_vm.HasLoadedRig) return;
        bool withWidget = _vm.SelectedMainTabIndex == 2 && ExportPage.ExportWithWidgetEnabled;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = withWidget ? "Select Output Folder for PNG Sequence (With Widget)" : "Select Output Folder for PNG Sequence",
            AllowMultiple = false
        });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
        {
            int existing = MediaExporter.FindSequenceFrames(path).Count;
            if (existing > 0 && await KariDialog.ShowAsync(
                    this, "Replace PNG Sequence", Path.GetFileName(path),
                    $"This folder already holds {existing} frame_####.png file(s). Exporting here replaces them, and extra ones are deleted for good.",
                    "Icon.Project", primaryText: "Cancel", destructiveText: "Replace", cancelText: null) != KariDialogResult.Destructive)
                return;

            var widgetCtx = withWidget ? await ExportPage.BuildMediaWidgetExportContextAsync() : null;
            await _vm.ExportPngSequenceAsync(path, widgetCtx);
        }
    }

    // =========================================================================
    // Export & Sprite Handlers
    // =========================================================================

    private async void OnExportTexturePngClick(object? sender, RoutedEventArgs e) => await ExportAtlasPngAsync(regionBoxes: false);
    private async void OnExportAtlasBoxesPngClick(object? sender, RoutedEventArgs e) => await ExportAtlasPngAsync(regionBoxes: true);

    private async Task ExportAtlasPngAsync(bool regionBoxes)
    {
        if (_vm?.SelectedAtlasPage == null) return;
        string suggested = _vm.SelectedAtlasPage.HeaderName;
        if (!suggested.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) suggested += ".png";
        if (regionBoxes) suggested = suggested[..^4] + "_regions.png"; // never offers to overwrite the clean atlas
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = regionBoxes ? "Export Atlas PNG with Region Boxes" : "Export Decoded Atlas Texture PNG",
            SuggestedFileName = suggested,
            DefaultExtension = "png",
            FileTypeChoices = new[] { new FilePickerFileType("PNG Image") { Patterns = new[] { "*.png" } } }
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path)) _vm.ExportSelectedTexturePng(path, regionBoxes);
    }

    private async void OnExportFramePngClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || !_vm.HasLoadedRig) return;
        bool withWidget = _vm.SelectedMainTabIndex == 2 && ExportPage.ExportWithWidgetEnabled;
        var png = _vm.SelectedMainTabIndex == 2
            ? await ExportPage.CaptureCurrentFramePngAsync(1600, 800, includeWidgetOverride: withWidget)
            : ViewportControl.CaptureCurrentFramePng(1600, 800);
        if (png == null) return;

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = withWidget ? "Export Rendered Widget Frame PNG" : "Export Rendered Nameplate Frame PNG",
            SuggestedFileName = withWidget ? $"{_vm.ActiveAssetTitle}_widget.png" : $"{_vm.ActiveAssetTitle}_frame.png",
            DefaultExtension = "png",
            FileTypeChoices = new[] { new FilePickerFileType("PNG Image") { Patterns = new[] { "*.png" } } }
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
        {
            await File.WriteAllBytesAsync(path, png);
            _vm.StatusText = withWidget
                ? $"Exported rendered widget frame PNG to {path}"
                : $"Exported rendered frame PNG to {path}";
        }
    }

    private async void OnExportAtlasClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.CurrentDocument?.Atlas == null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Raw .atlas Text",
            SuggestedFileName = $"{_vm.ActiveAssetTitle}.atlas",
            DefaultExtension = "atlas",
            FileTypeChoices = new[] { new FilePickerFileType("Spine Atlas") { Patterns = new[] { "*.atlas" } } }
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path)) _vm.ExportAtlasText(path);
    }

    private async void OnExportSkelClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.CurrentDocument == null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Validated v4.0.45 Binary .skel",
            SuggestedFileName = $"{_vm.ActiveAssetTitle}.skel",
            DefaultExtension = "skel",
            FileTypeChoices = new[] { new FilePickerFileType("Spine v4.0 Binary") { Patterns = new[] { "*.skel" } } }
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path)) _vm.ExportBinarySkel(path);
    }

    private async void OnExportSpineJsonClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.CurrentDocument == null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Spine v4.0 JSON",
            SuggestedFileName = $"{_vm.ActiveAssetTitle}.json",
            DefaultExtension = "json",
            FileTypeChoices = new[] { new FilePickerFileType("Spine v4.0 JSON") { Patterns = new[] { "*.json" } } }
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path)) _vm.ExportSpineJson(path);
    }

    private async void OnReplaceAtlasTextureClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.CurrentDocument?.Atlas == null) return;
        var pageRow = _vm.SelectedAtlasPage ?? _vm.AtlasPages.FirstOrDefault();
        if (pageRow == null)
        {
            _vm.StatusText = "No atlas page available to replace.";
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Replace Atlas Texture for '{pageRow.TextureObjectName}'",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Texture Images (PNG, TGA, DDS, WebP, JPG, BMP)")
                {
                    Patterns = new[] { "*.png", "*.tga", "*.dds", "*.webp", "*.jpg", "*.jpeg", "*.bmp" }
                },
                new FilePickerFileType("PNG Image") { Patterns = new[] { "*.png" } },
                new FilePickerFileType("DDS / TGA Texture") { Patterns = new[] { "*.dds", "*.tga" } },
                FilePickerFileTypes.All
            }
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            await _vm.ReplaceSelectedAtlasTextureAsync(path);
    }

    private void OnAtlasPreviewDragOver(object? sender, DragEventArgs e)
    {
        if (_vm?.CurrentDocument?.Atlas == null)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }
        var droppedPath = e.Data.GetFiles()?.FirstOrDefault()?.TryGetLocalPath();
        e.DragEffects = AtlasTextureLoader.IsSupportedImageExtension(droppedPath)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnAtlasPreviewDrop(object? sender, DragEventArgs e)
    {
        if (_vm?.CurrentDocument?.Atlas == null) return;
        var droppedPath = e.Data.GetFiles()?.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(droppedPath) || !AtlasTextureLoader.IsSupportedImageExtension(droppedPath))
            return;

        e.Handled = true;
        await _vm.ReplaceSelectedAtlasTextureAsync(droppedPath);
    }

    private static List<string> ExtractSpriteDropPaths(DragEventArgs e)
    {
        var list = new List<string>();
        var files = e.Data.GetFiles();
        if (files == null) return list;
        foreach (var f in files)
        {
            string? path = f.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path) &&
                File.Exists(path) &&
                (AtlasTextureLoader.IsSupportedImageExtension(path) || IsClip(path)))
            {
                list.Add(path);
            }
        }
        return list;
    }

    private static readonly string[] ClipPatterns = FfmpegVideoService.VideoExtensions.Prepend(".gif").Select(x => "*" + x).ToArray();

    private static bool IsClip(string path) => ClipPatterns.Contains("*" + Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Images become layers; GIFs and videos become clips on the timeline.</summary>
    private async Task AddSpritesAsync(MainViewModel vm, IReadOnlyList<string> paths)
    {
        await vm.ImportPngLayersAsync(paths.Where(p => !IsClip(p)).ToList());
        await vm.ImportMediaClipsAsync(paths.Where(IsClip).ToList());
    }

    private void HideSpinePngLayerDropOverlays()
    {
        SceneLayersDropOverlay.IsVisible = false;
        SpineViewportDropOverlay.IsVisible = false;
    }

    private void OnSpinePngLayerDragOver(object? sender, DragEventArgs e)
    {
        if (_vm == null || !_vm.CanAcceptSpinePngLayerDrop)
        {
            HideSpinePngLayerDropOverlays();
            e.DragEffects = DragDropEffects.None;
            if (_vm != null) _vm.StatusText = "Open or create a nameplate first, then drop images on it.";
            return;
        }

        var images = ExtractSpriteDropPaths(e);
        if (images.Count == 0)
        {
            HideSpinePngLayerDropOverlays();
            e.DragEffects = DragDropEffects.None;
            if (e.Data.Contains(DataFormats.Files)) _vm.StatusText = "Only images, GIFs and videos can be added: PNG, TGA, DDS, WebP, JPG, BMP, GIF, MP4, WebM, MOV, MKV or AVI.";
            e.Handled = true;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;

        string label = images.Count == 1
            ? $"Drop '{Path.GetFileName(images[0])}' to add layer"
            : $"Drop {images.Count} files to add layers";

        bool isLayersList = ReferenceEquals(sender, SceneLayersDropHost);
        SceneLayersDropLabel.Text = label;
        SpineViewportDropLabel.Text = label;
        SceneLayersDropOverlay.IsVisible = isLayersList;
        SpineViewportDropOverlay.IsVisible = !isLayersList;
    }

    private void OnSpinePngLayerDragLeave(object? sender, DragEventArgs e) => HideSpinePngLayerDropOverlays();

    private async void OnSpinePngLayerDrop(object? sender, DragEventArgs e)
    {
        HideSpinePngLayerDropOverlays();
        if (_vm == null || !_vm.CanAcceptSpinePngLayerDrop) return;

        var images = ExtractSpriteDropPaths(e);
        if (images.Count == 0) return;

        e.Handled = true;
        await AddSpritesAsync(_vm, images);
    }

    private async void OnAddSpriteClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || !_vm.HasLoadedRig) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add Sprite",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Images, GIFs and Videos") { Patterns = [.. AtlasTextureLoader.SupportedExtensions.Select(x => "*" + x), .. ClipPatterns] }
            }
        });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count > 0) await AddSpritesAsync(_vm, paths);
    }

    private async void OnUnpackSpritesClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.CurrentDocument?.Atlas == null) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Folder to Unpack All Sprites",
            AllowMultiple = false
        });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            await _vm.UnpackAllSpritesAsync(path);
    }

    private async void OnRepackFolderClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.CurrentDocument == null) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Folder of PNG Sprites to Repack",
            AllowMultiple = false
        });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            await _vm.RepackAtlasFromDirectoryAsync(path);
    }

    private async void OnReplaceSpriteClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.SelectedAtlasRegion == null)
        {
            if (_vm != null) _vm.StatusText = "Select an atlas region in the list first to swap its sprite.";
            return;
        }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Select Replacement PNG for '{_vm.SelectedAtlasRegion.Name}'",
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("PNG Image") { Patterns = new[] { "*.png" } } }
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            await _vm.ReplaceSelectedSpriteAsync(path);
    }

    private async void OnExportSelectedSpriteClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.SelectedAtlasRegion == null)
        {
            if (_vm != null) _vm.StatusText = "Select an atlas region in the list first to save it.";
            return;
        }
        string safeName = _vm.SelectedAtlasRegion.Name.Replace('/', '_').Replace('\\', '_') + ".png";
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = $"Save Sprite '{_vm.SelectedAtlasRegion.Name}'",
            SuggestedFileName = safeName,
            DefaultExtension = "png",
            FileTypeChoices = new[] { new FilePickerFileType("PNG Image") { Patterns = new[] { "*.png" } } }
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path)) _vm.ExportSelectedSpritePng(path);
    }

    private void OnExportUAssetsClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.CurrentDocument == null) return;
        _vm.SelectedMainTabIndex = 2;
    }

    // =========================================================================
    // Keyboard Shortcuts (docs/04 §10). Update ShortcutsOverlay.axaml.cs (F1) and MainWindow.Commands.cs (F3) when changing these.
    // =========================================================================

    private void OnShowShortcutsClick(object? sender, RoutedEventArgs e) => ShortcutsOverlay.Toggle();

    /// <summary>Space plays or pauses before the focused button or list can use it. Text fields still get their spaces.</summary>
    private void OnPreviewSpace(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None || e.Source is TextBox) return;
        if (_vm == null || _isConfirmingUnsaved || _vm.SelectedMainTabIndex is not (1 or 2)) return;
        e.Handled = true;
        if (e.RoutedEvent == KeyUpEvent) return;
        if (_vm.IsEditingUiTexture) _vm.UiTextures.TogglePlayPause();
        else _vm.TogglePlayPause();
    }

    private void SelectAllKeyframes()
    {
        int count = TimelineControl.SelectAllVisibleKeys();
        _vm?.ShowToast("TIMELINE", count > 0 ? $"Selected all {count} keyframe(s)" : "No keyframes to select", ToastKind.Info, 1600);
    }

    private bool CopyKeyframes()
    {
        int copied = TimelineControl.CopySelectedKeys();
        if (copied == 0 || _vm == null) return false;
        _vm.StatusText = $"Copied {copied} keyframe(s) to timeline clipboard.";
        _vm.ShowToast("TIMELINE", $"Copied {copied} keyframe(s)", ToastKind.Info, 1500);
        return true;
    }

    private void ToggleHudStats()
    {
        if (_vm == null) return;
        _vm.ShowHudStats = !_vm.ShowHudStats;
        _vm.ShowToast("STATS", _vm.ShowHudStats ? "FPS and triangle counts shown" : "FPS and triangle counts hidden", ToastKind.Info, 1400);
    }

    private void OnMainKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm == null || _isConfirmingUnsaved) return;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (focused is TextBox or NumericUpDown) return;

        var mods = e.KeyModifiers;

        // Ctrl+E opens the full-screen Export page from anywhere when a rig is loaded
        if (e.Key == Key.E && mods == KeyModifiers.Control && _vm.HasLoadedRig)
        {
            _vm.SelectedMainTabIndex = 2;
            e.Handled = true;
            return;
        }

        // Export Page playback & monitor shortcuts
        if (_vm.SelectedMainTabIndex == 2)
        {
            if (e.Key == Key.S && mods == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                _ = SaveProjectAsAsync();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.S && mods == KeyModifiers.Control)
            {
                OnSaveProjectClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (e.Key == Key.F && mods == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                ExportPage.ZoomToFit();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.F && mods == KeyModifiers.Control)
            {
                ExportPage.ZoomTo100();
                e.Handled = true;
                return;
            }
            if (mods == KeyModifiers.None)
            {
                switch (e.Key)
                {
                    case Key.Left:
                        _vm.StepBackward();
                        e.Handled = true;
                        return;
                    case Key.Right:
                        _vm.StepForward();
                        e.Handled = true;
                        return;
                    case Key.OemOpenBrackets:
                        _vm.SetWorkAreaStartToPlayhead();
                        e.Handled = true;
                        return;
                    case Key.OemCloseBrackets:
                        _vm.SetWorkAreaEndToPlayhead();
                        e.Handled = true;
                        return;
                }
            }
            return;
        }

        if (_vm.SelectedMainTabIndex != 1) return;

        // F2 quick rename for selected Layer or Bone in Scene inspector
        if (e.Key == Key.F2 && mods == KeyModifiers.None && _vm.IsSpineEditorView && _vm.IsInspectorScene)
        {
            if (_vm.IsSceneLayers && _vm.HasSelectedSlot && _vm.CanEditSingleSlotAttachment)
            {
                FocusLayerNameBox();
                e.Handled = true;
                return;
            }
            if (_vm.IsSceneBones && _vm.CanRenameSelectedBone)
            {
                FocusBoneNameBox();
                e.Handled = true;
                return;
            }
        }

        // Global Undo / Redo / Mode / Export
        if (e.Key == Key.Z && mods == KeyModifiers.Control)
        {
            _vm.Undo();
            e.Handled = true;
            return;
        }
        if ((e.Key == Key.Y && mods == KeyModifiers.Control) ||
            (e.Key == Key.Z && mods == (KeyModifiers.Control | KeyModifiers.Shift)))
        {
            _vm.Redo();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.A && mods == KeyModifiers.Control && TimelineControl.IsPointerOver)
        {
            SelectAllKeyframes();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.C && mods == KeyModifiers.Control && _vm.IsSpineEditorView && !_vm.IsRigMode)
        {
            if (CopyKeyframes())
            {
                e.Handled = true;
                return;
            }
        }
        if (e.Key == Key.V && mods == KeyModifiers.Control && _vm.IsSpineEditorView && !_vm.IsRigMode && TimelineControl.HasCopiedKeys)
        {
            int pasted = TimelineControl.PasteCopiedKeysAtPlayhead();
            if (pasted > 0)
            {
                e.Handled = true;
                return;
            }
        }
        if (e.Key == Key.Escape && mods == KeyModifiers.None && TimelineControl.SelectedKeyCount > 0)
        {
            TimelineControl.ClearKeySelection();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.K && mods == KeyModifiers.Control)
        {
            OnRazorSplitClipClick(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Tab && mods == KeyModifiers.Control)
        {
            _vm.ToggleEditorMode();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.S && mods == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            _ = SaveProjectAsAsync();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.S && mods == KeyModifiers.Control)
        {
            OnSaveProjectClick(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (e.Key == Key.E && mods == KeyModifiers.Control)
        {
            OnExportUAssetsClick(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F && mods == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            ViewportControl.ZoomToFit();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F && mods == KeyModifiers.Control)
        {
            ViewportControl.ZoomTo100();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.J && mods == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            _vm.ResetSelectedBoneToSetupPose();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F3 && mods == KeyModifiers.Shift)
        {
            ToggleHudStats();
            e.Handled = true;
            return;
        }

        // Single-key shortcuts (no Ctrl/Alt)
        if (mods == KeyModifiers.None)
        {
            switch (e.Key)
            {
                case Key.Q:
                    _vm.ActiveTool = ViewportTool.Select;
                    e.Handled = true;
                    return;
                case Key.V:
                    _vm.ActiveTool = ViewportTool.Translate;
                    e.Handled = true;
                    return;
                case Key.C:
                    _vm.ActiveTool = ViewportTool.Rotate;
                    e.Handled = true;
                    return;
                case Key.X:
                    _vm.ActiveTool = ViewportTool.Scale;
                    e.Handled = true;
                    return;
                case Key.B:
                    _vm.ActiveTool = ViewportTool.Transform;
                    e.Handled = true;
                    return;
                case Key.Z:
                    _vm.ActiveTool = ViewportTool.Shear;
                    e.Handled = true;
                    return;
                case Key.M:
                    _vm.SetTool(nameof(ViewportTool.EditMesh));
                    e.Handled = true;
                    return;
                case Key.G:
                    _vm.ActiveTool = ViewportTool.Weights;
                    e.Handled = true;
                    return;
                case Key.N:
                    _vm.SetTool(nameof(ViewportTool.CreateBone));
                    e.Handled = true;
                    return;
                case Key.H when _vm.FindSlotRow(ViewportControl.HoveredSlotIndex) is { } row:
                    _vm.ToggleSlotVisibility(row, altSolo: false);
                    ViewportControl.UpdateHoveredSlot(); // on to the layer beneath, so H can peel a stack
                    e.Handled = true;
                    return;
                case Key.I:
                    _vm.ToggleAutoIk();
                    e.Handled = true;
                    return;
                case Key.K:
                    _vm.KeyEdited();
                    e.Handled = true;
                    return;
                case Key.L:
                    _vm.KeyActiveTool();
                    e.Handled = true;
                    return;
                // Rig mode hides the timeline, so its keys must not change it unseen
                case Key.OemOpenBrackets when _vm.IsAnimateMode:
                    _vm.SetWorkAreaStartToPlayhead();
                    e.Handled = true;
                    return;
                case Key.OemCloseBrackets when _vm.IsAnimateMode:
                    _vm.SetWorkAreaEndToPlayhead();
                    e.Handled = true;
                    return;
                case Key.Delete when _vm.IsAnimateMode:
                    if (TimelineControl.DeleteSelectedKey() > 0)
                        e.Handled = true;
                    return;
                case Key.T:
                    _vm.ActiveTool = ViewportTool.Measure;
                    e.Handled = true;
                    return;
                case Key.R:
                    _vm.ShowRulers = !_vm.ShowRulers;
                    e.Handled = true;
                    return;
            }
        }

        // Arrow keys: Nudge the selected bone or image when the Move or Transform tool is active, otherwise step frames
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down &&
            (mods == KeyModifiers.None || mods == KeyModifiers.Shift))
        {
            if (_vm.ActiveTool is ViewportTool.Translate or ViewportTool.Transform && (_vm.HasSelectedBone || _vm.IsRigMode))
            {
                float step = mods == KeyModifiers.Shift ? 1f : 10f;
                float dx = e.Key == Key.Right ? step : e.Key == Key.Left ? -step : 0f;
                float dy = e.Key == Key.Up ? step : e.Key == Key.Down ? -step : 0f;
                _vm.NudgeSelection(dx, dy);
                e.Handled = true;
                return;
            }

            if (_vm.IsRigMode) return;
            if (e.Key == Key.Right) { _vm.StepForward(); e.Handled = true; }
            else if (e.Key == Key.Left) { _vm.StepBackward(); e.Handled = true; }
        }
    }
}
