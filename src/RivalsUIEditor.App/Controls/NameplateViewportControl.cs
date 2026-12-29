using System;
using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;
using RivalsUIEditor.App.Services;
using SkiaSharp;
using RigRenderOptions = RivalsUIEditor.Core.Runtime.RenderOptions;

namespace RivalsUIEditor.App.Controls;

public enum ViewportBackgroundMode
{
    Checker,
    Dark,
    Black,
    Light
}

public enum EditorMode
{
    Rig,
    Animate
}

public enum ViewportTool
{
    Select,
    Translate,
    Rotate,
    Scale,
    Transform,
    Shear,
    EditMesh,
    Weights,
    CreateBone,
    Measure
}

public enum TransformSpace
{
    Parent,
    Local,
    World
}

public enum ViewportCompareMode
{
    Off,
    SplitWipe,
    OnionDiff
}

public sealed partial class NameplateViewportControl : Control
{
    private enum GizmoHandle
    {
        None,
        Free,
        AxisX,
        AxisY,
        RotateRing,
        ScaleX, // the scale handles of the Transform tool, whose arms and centre already move
        ScaleY,
        ScaleFree
    }

    private readonly SkiaRigRenderer _renderer = new();
    private readonly SkiaRigRenderer _vanillaRenderer = new();
    private RigState? _rigState;
    private RigState? _vanillaRigState;
    private ViewportCompareMode _compareMode = ViewportCompareMode.Off;
    private float _compareSplitRatio = 0.5f;
    private bool _isDraggingCompareSplit;

    private sealed class CompositeLayerRenderSlot
    {
        public SkiaRigRenderer Renderer { get; } = new();
        public RigState Rig { get; set; } = null!;
        public bool BehindActive { get; set; }
        public bool IsBroken { get; set; }
        public bool Visible { get; set; }
    }
    private readonly System.Collections.Generic.List<CompositeLayerRenderSlot> _compositeLayers = new();
    private RigRenderOptions _options = new();
    private ViewportBackgroundMode _backgroundMode = ViewportBackgroundMode.Checker;
    private EditorMode _editorMode = EditorMode.Animate;
    private ViewportTool _activeTool = ViewportTool.Select;
    private TransformSpace _transformSpace = TransformSpace.Parent;

    // In-game nameplate widget preview state (docs/NameplateWidget_Guide.md)
    private static readonly Cursor IbeamCursor = new(StandardCursorType.Ibeam);
    private bool _widgetPreviewEnabled;
    private NameplateWidgetState? _widgetState;
    private NameplateWidgetCommonAssets? _widgetCommonAssets;
    private bool _widgetIs3DNameplate;
    private bool _widgetPrimaryIsBroken;
    private NameplateRigPlacement _cachedPlatePlacement = new(1f, NameplateWidgetRenderer.NameplateCentre);
    private RigDocument? _cachedPlacementDoc;
    private bool _cachedPlacementIs3D;
    private NameplateWidgetTextField _hoveredWidgetField = NameplateWidgetTextField.None;
    private NameplateWidgetTextField _editingWidgetField = NameplateWidgetTextField.None;

    private bool IsWidgetPreviewActive =>
        _widgetPreviewEnabled &&
        _widgetState != null &&
        _widgetCommonAssets != null &&
        !_options.FlipX &&
        _compareMode == ViewportCompareMode.Off;

    private float _cameraX;
    private float _cameraY;
    private float _zoom = 1f;
    private bool _needsInitialFit;

    private bool _isPanning;
    private bool _pendingClickPick;
    private Point _pressStartPos;
    private Point _lastPointerPos;
    private bool _redrawQueued;

    /// <summary>
    /// Marks the viewport dirty without flooding Avalonia's compositor on 1000Hz mouse move events.
    /// Flushed once per VSync frame via <see cref="FlushPendingRedraw"/>.
    /// </summary>
    public void RequestDeferredRedraw() => _redrawQueued = true;

    public void FlushPendingRedraw()
    {
        if (!_redrawQueued) return;
        _redrawQueued = false;
        InvalidateVisual();
    }

    // Active gizmo drag state
    private bool _isDraggingGizmo;
    private GizmoHandle _activeHandle = GizmoHandle.None;
    private GizmoHandle _hoveredHandle = GizmoHandle.None;
    private int _dragBoneIndex = -1;
    private BonePose _dragStartPose;
    private float _dragStartWorldX, _dragStartWorldY;
    private float _dragStartAngleDeg;
    private float _dragStartPivotWorldX, _dragStartPivotWorldY;
    private float _dragAxisX_WX, _dragAxisX_WY;
    private float _dragAxisY_WX, _dragAxisY_WY;

    // Multi-layer median-anchor gizmo drag state
    private BoneState? _imageDrag; // stand-in bone while an image is dragged on its own
    private bool _isDraggingMultiLayers;
    private System.Collections.Generic.List<MultiBoneDragTarget>? _multiDragTargets;
    private System.Collections.Generic.Dictionary<int, BonePose>? _multiDragStartPoses;
    private System.Collections.Generic.Dictionary<int, BonePose>? _multiDragCurrentPoses;
    private float _multiDragLivePivotX, _multiDragLivePivotY;
    private float _dragParentA, _dragParentB, _dragParentC, _dragParentD;
    private string? _dragHudText;

    // Auto-IK (Smart Chain Pose) state
    private bool _autoIkEnabled;
    private int _autoIkChainLength = 3;
    private float _autoIkTolerance = 0.65f;
    private bool _isDraggingIkChain;
    private int[] _dragIkChain = Array.Empty<int>();
    private System.Collections.Generic.Dictionary<int, BonePose>? _dragIkStartPoses;
    private System.Collections.Generic.Dictionary<int, BonePose>? _dragIkCurrentPoses;
    private float _dragIkTargetWx, _dragIkTargetWy;

    private bool IsAutoIkActiveForDrag => _autoIkEnabled && _editorMode == EditorMode.Animate && DragTool == ViewportTool.Translate;

    /// <summary>What the grabbed handle does: the Transform tool shows the handles of three tools at once.</summary>
    private ViewportTool DragTool => _activeTool != ViewportTool.Transform ? _activeTool : _activeHandle switch
    {
        GizmoHandle.RotateRing => ViewportTool.Rotate,
        GizmoHandle.ScaleX or GizmoHandle.ScaleY or GizmoHandle.ScaleFree => ViewportTool.Scale,
        _ => ViewportTool.Translate
    };

    // Gizmo sizes in pixels. The Transform tool stacks them outwards: arrows, scale boxes, ring.
    private static float RingRadius(ViewportTool tool) => tool == ViewportTool.Transform ? 90f : 58f;
    private static float ArmLength(ViewportTool tool) => tool == ViewportTool.Transform ? 48f : 68f;
    private const float ScaleBoxDistance = 68f;

    /// <summary>Whether a click can pick a bone. In Rig mode a hidden bone never takes a click meant for an image.</summary>
    private bool PicksBones => _options.ShowBones || (_activeTool != ViewportTool.Select && _editorMode != EditorMode.Rig);

    // Ghosting context
    private AnimationData? _ghostAnimation;
    private float _ghostTime;

    // Phase 4: Mesh editing, Weight brush & Create Bone state
    private int _dragMeshVertexIndex = -1;
    private MeshAttachment? _dragMesh;
    private MeshSnapshot? _dragMeshStartSnapshot;
    private MeshSnapshot? _slideMeshFrom; // set while dragging a vertex across the picture
    private string? _meshEditName; // what the drag did so far
    private float[]? _dragDeformFrame;
    private int _dragDeformSlotIndex = -1;
    private bool _isPaintingWeights;
    private WeightBrushMode _weightBrushMode = WeightBrushMode.Add;
    private float _weightBrushRadiusPx = 46f;
    private float _weightBrushStrength = 0.25f;
    private SlotData? _weightVertexSlot;
    private int _weightVertex = -1; // vertex whose weights are shown: last hovered, or clicked in Direct mode
    private double? _weightDragY; // where the held vertex was pressed, in Direct mode
    private bool _weightDragMoved;
    private Point _lastHoverPointer;
    private bool _isCreatingBone;
    private float _createStartWx, _createStartWy, _createCurWx, _createCurWy;

    private readonly Stopwatch _fpsSw = Stopwatch.StartNew();
    private readonly Stopwatch _hudThrottleSw = Stopwatch.StartNew();
    private int _frameCounter;
    public double CurrentFps { get; private set; }
    public RenderMetrics LastMetrics { get; private set; } = new();
    public float Zoom => _zoom;

    /// <summary>
    /// When true (e.g. Export Monitor), disables bone/slot picking, gizmos, and mesh/weight authoring
    /// while preserving smooth pan, zoom, and double-click Zoom-to-Fit.
    /// </summary>
    public bool IsReadOnlyPreview { get; set; }

    public event Action<RenderMetrics, float, double>? FrameRendered;
    public event Action<int>? BonePicked;
    public event Action<int>? SlotPicked;
    /// <summary>World-space move of the picked images since the drag began, what to call it, and whether the drag ended.</summary>
    public event Action<Matrix3x2, string, bool>? ImagesDragged;
    public event Action<int>? SlotTogglePicked;
    public event Action<float>? CompareSplitRatioChanged;
    public event Action<int, BonePose>? BoneDragUpdated;
    public event Action<int, BonePose, BonePose>? BoneDragCommitted;
    public event Action<System.Collections.Generic.IReadOnlyDictionary<int, BonePose>>? MultiBoneDragUpdated;
    public event Action<System.Collections.Generic.IReadOnlyDictionary<int, BonePose>, System.Collections.Generic.IReadOnlyDictionary<int, BonePose>, string>? MultiBoneDragCommitted;
    public event Action<int, System.Collections.Generic.IReadOnlyDictionary<int, BonePose>>? ChainPoseUpdated;
    public event Action<int, System.Collections.Generic.IReadOnlyDictionary<int, BonePose>, System.Collections.Generic.IReadOnlyDictionary<int, BonePose>>? ChainPoseCommitted;
    public event Action<MeshAttachment, MeshSnapshot, MeshSnapshot, string>? MeshEditCommitted;
    public event Action<string>? MeshEditRefused;
    public event Action<int>? WeightVertexPicked;
    public event Action<double>? WeightVertexDragged;
    public event Action? WeightVertexDragEnded;
    public event Action<int, MeshAttachment, float[]>? DeformKeyCommitted;
    public event Action<int, float, float, float, float>? CreateBoneCommitted;
    public event Action<NameplateWidgetTextField, Rect, float>? WidgetTextFieldClicked;
    public event Action? CameraChanged;

    public NameplateViewportControl()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    public void SetRigState(RigState? state, bool zoomToFit = true)
    {
        if (state?.Document != _rigState?.Document) _tape = null;
        (_tapeEnd, _tapeAt) = (-1, null);
        _rigState = state;
        _imageDrag = null;
        _guideDrag = null;
        _isDraggingGizmo = false;
        _isDraggingMultiLayers = false;
        _multiDragTargets = null;
        _multiDragStartPoses = null;
        _multiDragCurrentPoses = null;
        _dragHudText = null;
        if (state == null)
        {
            _renderer.ClearCache();
            _cachedPlacementDoc = null;
        }
        else
        {
            EnsureWidgetPlacementUpToDate();
            if (zoomToFit)
            {
                _needsInitialFit = true;
                if (Bounds.Width > 10 && Bounds.Height > 10)
                {
                    ZoomToFit();
                    _needsInitialFit = false;
                }
            }
        }
        InvalidateVisual();
    }

    public void SetVanillaRigState(RigState? vanillaState)
    {
        _vanillaRigState = vanillaState;
        if (vanillaState == null)
            _vanillaRenderer.ClearCache();
        InvalidateVisual();
    }

    public void UpdateCompareState(ViewportCompareMode mode, float splitRatio)
    {
        _compareMode = mode;
        _compareSplitRatio = Math.Clamp(splitRatio, 0.05f, 0.95f);
        InvalidateVisual();
    }

    public void SetCompositeLayers(System.Collections.Generic.IReadOnlyList<(RigState Rig, bool BehindActive, bool IsBroken)>? layers)
    {
        // null means we switched to a different document: dispose all old composite renderers safely (lock-protected)
        if (layers == null)
        {
            foreach (var l in _compositeLayers) l.Renderer.Dispose();
            _compositeLayers.Clear();
            InvalidateVisual();
            return;
        }

        // Empty list means layers were toggled hidden: keep cached renderers alive (Visible=false) for instant toggle-back!
        if (layers.Count == 0)
        {
            foreach (var l in _compositeLayers) l.Visible = false;
            InvalidateVisual();
            return;
        }

        foreach (var l in _compositeLayers) l.Visible = false;

        // Reuse existing renderers where Rig reference matches so GPU/SKImage caches stay hot
        foreach (var (rig, behind, isBroken) in layers)
        {
            var existing = _compositeLayers.Find(c => ReferenceEquals(c.Rig, rig));
            if (existing != null)
            {
                existing.BehindActive = behind;
                existing.IsBroken = isBroken;
                existing.Visible = true;
            }
            else
            {
                _compositeLayers.Add(new CompositeLayerRenderSlot
                {
                    Rig = rig,
                    BehindActive = behind,
                    IsBroken = isBroken,
                    Visible = true
                });
            }
        }
        InvalidateVisual();
    }

    public void SetWidgetPreview(
        bool enabled,
        NameplateWidgetState? state,
        NameplateWidgetCommonAssets? commonAssets,
        bool is3DNameplate,
        bool primaryIsBroken)
    {
        bool wasActive = IsWidgetPreviewActive;
        _widgetPreviewEnabled = enabled;
        _widgetState = state;
        _widgetCommonAssets = commonAssets;
        _widgetIs3DNameplate = is3DNameplate;
        _widgetPrimaryIsBroken = primaryIsBroken;

        if (!enabled)
        {
            _hoveredWidgetField = NameplateWidgetTextField.None;
            _editingWidgetField = NameplateWidgetTextField.None;
            Cursor = null;
        }

        EnsureWidgetPlacementUpToDate();

        if (wasActive != IsWidgetPreviewActive && _rigState != null && Bounds.Width > 10 && Bounds.Height > 10)
            ZoomToFit();
        else
            InvalidateVisual();
    }

    public void SetWidgetEditingField(NameplateWidgetTextField field)
    {
        if (_editingWidgetField == field) return;
        _editingWidgetField = field;
        if (field != NameplateWidgetTextField.None)
            _hoveredWidgetField = NameplateWidgetTextField.None;
        InvalidateVisual();
    }

    public void SetWidgetAnimationTime(float timeSeconds)
    {
        if (_widgetState == null) return;
        _widgetState = _widgetState with { AnimationTime = timeSeconds };
    }

    public void InvalidateWidgetPlacement()
    {
        _cachedPlacementDoc = null;
        EnsureWidgetPlacementUpToDate();
        InvalidateVisual();
    }

    private void EnsureWidgetPlacementUpToDate()
    {
        if (_rigState == null) return;
        if (ReferenceEquals(_cachedPlacementDoc, _rigState.Document) && _cachedPlacementIs3D == _widgetIs3DNameplate)
            return;

        _cachedPlacementDoc = _rigState.Document;
        _cachedPlacementIs3D = _widgetIs3DNameplate;
        var centre = _widgetIs3DNameplate
            ? NameplateWidgetRenderer.Nameplate3DCentre
            : NameplateWidgetRenderer.NameplateCentre;
        _cachedPlatePlacement = NameplateWidgetRenderer.PlaceDocument(_rigState.Document, centre);
    }

    public bool TryGetWidgetFieldScreenRect(NameplateWidgetTextField field, out Rect screenRect, out float fontSizePx)
    {
        screenRect = default;
        fontSizePx = 14f;
        if (!IsWidgetPreviewActive || _rigState == null || _widgetState == null || _widgetCommonAssets == null)
            return false;
        if (Bounds.Width < 10 || Bounds.Height < 10)
            return false;

        EnsureWidgetPlacementUpToDate();
        var boxes = NameplateWidgetRenderer.ComputeTextHitBoxes(_widgetState, _widgetCommonAssets);
        SKRect cardRect = field switch
        {
            NameplateWidgetTextField.Level => boxes.LevelRect,
            NameplateWidgetTextField.PlayerName => boxes.PlayerNameRect,
            NameplateWidgetTextField.Title => boxes.TitleRect,
            _ => default
        };
        if (cardRect.IsEmpty) return false;

        float baseFontSize = field == NameplateWidgetTextField.Level
            ? NameplateWidgetRenderer.LevelFontSize
            : NameplateWidgetRenderer.NameFontSize;

        float vw = (float)Bounds.Width;
        float vh = (float)Bounds.Height;
        NameplateWidgetRenderer.CardToScreen(cardRect.Left, cardRect.Top, vw, vh, _cameraX, _cameraY, _zoom, _cachedPlatePlacement, out float x0, out float y0, out float cardZoom);
        NameplateWidgetRenderer.CardToScreen(cardRect.Right, cardRect.Bottom, vw, vh, _cameraX, _cameraY, _zoom, _cachedPlatePlacement, out float x1, out float y1, out _);

        screenRect = new Rect(x0, y0, Math.Max(24f, x1 - x0), Math.Max(20f, y1 - y0));
        fontSizePx = Math.Clamp(baseFontSize * cardZoom, 10f, 96f);
        return true;
    }

    private int _hoveredSlotIndex = -1;
    private int[] _selectedSlotIndices = Array.Empty<int>();

    public void UpdateOptions(RigRenderOptions options, ViewportBackgroundMode bgMode)
    {
        _options = options;
        _backgroundMode = bgMode;
        InvalidateVisual();
    }

    /// <summary>Layer under the mouse, here in Rig mode or in the layer list; -1 for none.</summary>
    public int HoveredSlotIndex => _hoveredSlotIndex;

    /// <summary>Highlights the front-most image under the mouse, so stacked images can be told apart.</summary>
    public void UpdateHoveredSlot()
    {
        if (!IsPointerOver) return; // the layer list may own the highlight
        bool picksLayers = _activeTool is ViewportTool.Select or ViewportTool.Translate or ViewportTool.Rotate or ViewportTool.Scale or ViewportTool.Transform or ViewportTool.Shear;
        SetHoveredSlot(_editorMode == EditorMode.Rig && picksLayers ? HitTestVisibleSlot(_lastHoverPointer, meshOnly: false) : -1);
    }

    public void SetHoveredSlot(int slotIndex)
    {
        if (_hoveredSlotIndex == slotIndex) return;
        _hoveredSlotIndex = slotIndex;
        InvalidateVisual();
    }

    public void SetSelectedSlots(IReadOnlyList<int>? slotIndices)
    {
        int[] next = slotIndices is { Count: > 0 } ? slotIndices.ToArray() : Array.Empty<int>();
        if (_selectedSlotIndices.AsSpan().SequenceEqual(next)) return;
        _selectedSlotIndices = next;
        InvalidateVisual();
    }

    public void UpdateAuthoringState(EditorMode mode, ViewportTool tool, TransformSpace space)
    {
        _editorMode = mode;
        bool toolChanged = _activeTool != tool;
        _activeTool = tool;
        if (toolChanged) (Cursor, _tapeAt) = (ToolCursor, null);
        _transformSpace = space;
        UpdateHoveredSlot();
        InvalidateVisual();
    }

    public void UpdateAutoIkState(bool enabled, int chainLength, float tolerance)
    {
        _autoIkEnabled = enabled;
        _autoIkChainLength = Math.Clamp(chainLength, 1, 8);
        _autoIkTolerance = Math.Clamp(tolerance, 0.05f, 1.0f);
        InvalidateVisual();
    }

    public void UpdateGhostContext(AnimationData? anim, float currentTime)
    {
        _ghostAnimation = anim;
        _ghostTime = currentTime;
        if (_options.GhostingEnabled)
            InvalidateVisual();
    }

    public void UpdateWeightBrush(WeightBrushMode mode, float radiusPx, float strength)
    {
        _weightBrushMode = mode;
        _weightBrushRadiusPx = Math.Clamp(radiusPx, 10f, 200f);
        _weightBrushStrength = Math.Clamp(strength, 0.02f, 1f);
        if (_activeTool == ViewportTool.Weights)
            InvalidateVisual();
    }

    private (SlotState? Slot, MeshAttachment? Mesh) GetActiveSelectedMesh()
    {
        if (_rigState == null) return (null, null);
        int sIdx = _options.SelectedSlotIndex;
        if (sIdx >= 0 && sIdx < _rigState.Slots.Length && _rigState.Slots[sIdx].Attachment is MeshAttachment m)
            return (_rigState.Slots[sIdx], m);
        return (null, null);
    }

    public void ZoomToFit()
    {
        if (_rigState == null || Bounds.Width < 10 || Bounds.Height < 10) return;

        float vw = (float)Bounds.Width;
        float vh = (float)Bounds.Height;

        if (IsWidgetPreviewActive)
        {
            EnsureWidgetPlacementUpToDate();
            (_cameraX, _cameraY, _zoom) = NameplateWidgetRenderer.ComputeFramedCamera(_cachedPlatePlacement, vw, vh, paddingScale: 0.90f);
            CameraChanged?.Invoke();
            InvalidateVisual();
            return;
        }

        var bounds = _renderer.ComputeVisibleBounds(_rigState);
        float bw = MathF.Max(1f, bounds.Width);
        float bh = MathF.Max(1f, bounds.Height);
        float cx = (bounds.Left + bounds.Right) * 0.5f;
        float cy = (bounds.Top + bounds.Bottom) * 0.5f;

        _zoom = Math.Clamp(MathF.Min(vw / bw, vh / bh) * 0.86f, 0.02f, 20f);
        _cameraX = _options.FlipX ? cx * _zoom : -cx * _zoom;
        _cameraY = cy * _zoom;
        CameraChanged?.Invoke();
        InvalidateVisual();
    }

    public void ZoomTo100()
    {
        _zoom = 1f;
        if (IsWidgetPreviewActive && _rigState != null)
        {
            EnsureWidgetPlacementUpToDate();
            float cardZoom = 1f;
            float zoom = cardZoom * _cachedPlatePlacement.K;
            var rect = NameplateWidgetRenderer.FramedExportRect;
            float vw = (float)Math.Max(10, Bounds.Width);
            float vh = (float)Math.Max(10, Bounds.Height);
            float cardX = vw * 0.5f - rect.MidX * cardZoom;
            float cardY = vh * 0.5f - rect.MidY * cardZoom;
            _zoom = zoom;
            _cameraX = cardX - vw * 0.5f + _cachedPlatePlacement.Origin.X * cardZoom;
            _cameraY = cardY - vh * 0.5f + _cachedPlatePlacement.Origin.Y * cardZoom;
            CameraChanged?.Invoke();
            InvalidateVisual();
            return;
        }
        if (_rigState != null)
        {
            var bounds = _renderer.ComputeVisibleBounds(_rigState);
            float cx = (bounds.Left + bounds.Right) * 0.5f;
            float cy = (bounds.Top + bounds.Bottom) * 0.5f;
            _cameraX = _options.FlipX ? cx : -cx;
            _cameraY = cy;
        }
        else
        {
            _cameraX = 0;
            _cameraY = 0;
        }
        CameraChanged?.Invoke();
        InvalidateVisual();
    }

    public byte[]? CaptureCurrentFramePng(int width = 1280, int height = 640, bool includeWidget = false, SKColor? backgroundColor = null)
    {
        if (_rigState == null) return null;
        if (includeWidget && _widgetState != null && _widgetCommonAssets != null)
        {
            EnsureWidgetPlacementUpToDate();
            var compList = new System.Collections.Generic.List<(SkiaRigRenderer Renderer, RigState Rig, bool BehindActive, bool IsBroken)>();
            for (int i = 0; i < _compositeLayers.Count; i++)
            {
                var cl = _compositeLayers[i];
                if (cl.Visible)
                    compList.Add((cl.Renderer, cl.Rig, cl.BehindActive, cl.IsBroken));
            }
            return NameplateWidgetRenderer.RenderToPng(
                _renderer, _rigState, _cachedPlatePlacement, _widgetPrimaryIsBroken,
                compList.Count > 0 ? compList : null,
                _options, _widgetState, _widgetCommonAssets,
                outWidth: width, outHeight: height, backgroundColor: backgroundColor ?? SKColors.Transparent);
        }
        return _renderer.RenderToPng(_rigState, width, height, _options, backgroundColor ?? SKColors.Transparent);
    }

    // =========================================================================
    // Coordinate Conversion Helpers
    // =========================================================================

    private SKPoint WorldToScreen(float wx, float wy)
    {
        float vw = (float)Bounds.Width;
        float vh = (float)Bounds.Height;
        float sx = vw * 0.5f + _cameraX + (_options.FlipX ? -_zoom : _zoom) * wx;
        float sy = vh * 0.5f + _cameraY - _zoom * wy;
        return new SKPoint(sx, sy);
    }

    private (float wx, float wy) ScreenToWorld(Point p)
    {
        float vw = (float)Bounds.Width;
        float vh = (float)Bounds.Height;
        float xScale = _options.FlipX ? -_zoom : _zoom;
        float wx = ((float)p.X - vw * 0.5f - _cameraX) / xScale;
        float wy = -((float)p.Y - vh * 0.5f - _cameraY) / _zoom;
        return (wx, wy);
    }

    /// <summary>An image is always scaled along its own sides, because it cannot be skewed.</summary>
    private TransformSpace GizmoSpace => _activeTool is ViewportTool.Scale or ViewportTool.Transform && _options.SelectedBoneIndex < 0 ? TransformSpace.Local : _transformSpace;

    private void GetGizmoAxesWorld(BoneState bone, out float axX, out float axY, out float ayX, out float ayY)
    {
        switch (GizmoSpace)
        {
            case TransformSpace.World:
                axX = 1f; axY = 0f;
                ayX = 0f; ayY = 1f;
                return;
            case TransformSpace.Local:
                Normalize(bone.A, bone.C, out axX, out axY, 1f, 0f);
                Normalize(bone.B, bone.D, out ayX, out ayY, 0f, 1f);
                return;
            default: // Parent
                if (bone.Parent != null)
                {
                    Normalize(bone.Parent.A, bone.Parent.C, out axX, out axY, 1f, 0f);
                    Normalize(bone.Parent.B, bone.Parent.D, out ayX, out ayY, 0f, 1f);
                }
                else
                {
                    axX = 1f; axY = 0f;
                    ayX = 0f; ayY = 1f;
                }
                return;
        }
    }

    private static void Normalize(float x, float y, out float nx, out float ny, float fx, float fy)
    {
        float len = MathF.Sqrt(x * x + y * y);
        if (len > 1e-5f) { nx = x / len; ny = y / len; }
        else { nx = fx; ny = fy; }
    }

    private SKPoint WorldDirToScreenUnit(float wx, float wy)
    {
        float sx = _options.FlipX ? -wx : wx;
        float sy = -wy;
        Normalize(sx, sy, out float nx, out float ny, 1f, 0f);
        return new SKPoint(nx, ny);
    }

    private bool TryGetActiveMultiLayerAnchor(
        out System.Collections.Generic.List<int> targetBones,
        out float medianWx,
        out float medianWy)
    {
        targetBones = new System.Collections.Generic.List<int>();
        medianWx = 0f;
        medianWy = 0f;
        if (_rigState == null || _selectedSlotIndices.Length <= 1) return false;
        if (_activeTool is ViewportTool.EditMesh or ViewportTool.Weights or ViewportTool.CreateBone) return false;

        targetBones = MultiLayerTransformHelper.CollectTargetBoneIndices(_rigState, _selectedSlotIndices);
        if (targetBones.Count == 0) return false;
        return MultiLayerTransformHelper.TryComputeMedianAnchorWorld(_rigState, _selectedSlotIndices, out medianWx, out medianWy);
    }

    /// <summary>Rig mode with images picked and no bone: a stand-in bone at their centre, so the gizmo moves the images alone.</summary>
    private BoneState? ImageHandle()
    {
        if (_imageDrag != null) return _imageDrag;
        if (_rigState == null || IsReadOnlyPreview || _editorMode != EditorMode.Rig || _options.SelectedBoneIndex >= 0 ||
            _activeTool is not (ViewportTool.Translate or ViewportTool.Rotate or ViewportTool.Scale or ViewportTool.Transform) ||
            ImageCompensationHelper.MovableImages(_rigState, _selectedSlotIndices).Count == 0 ||
            !MultiLayerTransformHelper.TryComputeMedianAnchorWorld(_rigState, _selectedSlotIndices, out float x, out float y)) return null;

        var slot = _selectedSlotIndices.Length == 1 ? _rigState.Slots[_selectedSlotIndices[0]] : null;
        var bone = slot?.Attachment is MeshAttachment { VertexData.IsWeighted: true } ? null : slot?.Bone; // a weighted mesh does not follow its layer's bone
        float angle = bone?.LocalToWorldRotation((slot!.Attachment as RegionAttachment)?.Rotation ?? 0f) ?? 0f;
        var handle = new BoneState(new BoneData { X = x, Y = y, Rotation = angle }) { Parent = bone };
        PlaceHandle(handle, ImageCompensationHelper.PoseMatrix(BonePose.FromData(handle.Data)));
        return handle;
    }

    private static void PlaceHandle(BoneState handle, Matrix3x2 m) =>
        (handle.A, handle.C, handle.B, handle.D, handle.WorldX, handle.WorldY) = (m.M11, m.M12, m.M21, m.M22, m.M31, m.M32);

    private void DragImages(Point pos, bool fineSnap, bool ended)
    {
        Matrix3x2.Invert(ImageCompensationHelper.PoseMatrix(_dragStartPose), out var back);
        var now = ImageCompensationHelper.PoseMatrix(ComputeDraggedPose(pos, fineSnap));
        PlaceHandle(_imageDrag!, now); // the gizmo follows the image
        ImagesDragged?.Invoke(back * now, DragTool == ViewportTool.Translate ? "Move" : DragTool.ToString(), ended);
    }

    private GizmoHandle HitTestGizmo(Point pointer)
    {
        if (_rigState == null || _activeTool == ViewportTool.Select) return GizmoHandle.None;

        SKPoint origin;
        float axX, axY, ayX, ayY;
        var image = ImageHandle();
        if (image == null && TryGetActiveMultiLayerAnchor(out _, out float medianWx, out float medianWy))
        {
            origin = WorldToScreen(medianWx, medianWy);
            axX = 1f; axY = 0f;
            ayX = 0f; ayY = 1f;
        }
        else
        {
            int sel = _options.SelectedBoneIndex;
            if (image == null && (sel < 0 || sel >= _rigState.Bones.Length)) return GizmoHandle.None;

            var bone = image ?? _rigState.Bones[sel];
            origin = WorldToScreen(bone.WorldX, bone.WorldY);
            GetGizmoAxesWorld(bone, out axX, out axY, out ayX, out ayY);
        }

        float px = (float)pointer.X;
        float py = (float)pointer.Y;
        float distCenter = float.Hypot(px - origin.X, py - origin.Y);

        float fromRing = distCenter - RingRadius(_activeTool);
        if (_activeTool == ViewportTool.Rotate)
        {
            if (fromRing > 13f) return GizmoHandle.None;
            // Inside the ring another bone can be picked, everywhere else a drag turns the selected one
            bool otherBone = fromRing < -13f && PicksBones && HitTestBone(pointer) is >= 0 and var hit && hit != _options.SelectedBoneIndex;
            return otherBone ? GizmoHandle.None : GizmoHandle.RotateRing;
        }

        // Translate / Scale / Shear axes
        var uX = WorldDirToScreenUnit(axX, axY);
        var uY = WorldDirToScreenUnit(ayX, ayY);
        float armLen = ArmLength(_activeTool);

        if (distCenter <= 14f) return GizmoHandle.Free;

        if (_activeTool == ViewportTool.Transform)
        {
            bool Over(SKPoint offset) => float.Hypot(px - origin.X - offset.X, py - origin.Y - offset.Y) <= 10f;
            if (Over(ScaleFreeBox(uX, uY))) return GizmoHandle.ScaleFree;
            if (Over(new SKPoint(uX.X * ScaleBoxDistance, uX.Y * ScaleBoxDistance))) return GizmoHandle.ScaleX;
            if (Over(new SKPoint(uY.X * ScaleBoxDistance, uY.Y * ScaleBoxDistance))) return GizmoHandle.ScaleY;
            if (MathF.Abs(fromRing) <= 10f) return GizmoHandle.RotateRing;
        }

        var endX = new SKPoint(origin.X + uX.X * armLen, origin.Y + uX.Y * armLen);
        var endY = new SKPoint(origin.X + uY.X * armLen, origin.Y + uY.Y * armLen);

        float dX = DistancePointToSegment(px, py, origin.X, origin.Y, endX.X, endX.Y);
        float dY = DistancePointToSegment(px, py, origin.X, origin.Y, endY.X, endY.Y);
        if (dX <= 11f && dX <= dY) return GizmoHandle.AxisX;
        if (dY <= 11f) return GizmoHandle.AxisY;

        return GizmoHandle.None;
    }

    /// <summary>Where the Transform tool's even scale box sits from the pivot: between the two arrows.</summary>
    private static SKPoint ScaleFreeBox(SKPoint uX, SKPoint uY)
    {
        Normalize(uX.X + uY.X, uX.Y + uY.Y, out float x, out float y, 1f, 0f);
        return new SKPoint(x * 40f, y * 40f);
    }

    private int HitTestBone(Point pointer)
    {
        if (_rigState == null) return -1;
        float px = (float)pointer.X;
        float py = (float)pointer.Y;
        int bestIdx = -1;
        float bestDist = 14f;

        for (int i = 0; i < _rigState.Bones.Length; i++)
        {
            var b = _rigState.Bones[i];
            if (!b.Active) continue;
            var p0 = WorldToScreen(b.WorldX, b.WorldY);
            float d = float.Hypot(px - p0.X, py - p0.Y);
            if (b.Data.Length > 1f)
            {
                b.LocalToWorld(b.Data.Length, 0f, out float tx, out float ty);
                var p1 = WorldToScreen(tx, ty);
                float segD = DistancePointToSegment(px, py, p0.X, p0.Y, p1.X, p1.Y);
                d = MathF.Min(d, segD);
            }

            // Slight preference for child bones over root at identical positions
            if (d < bestDist || (MathF.Abs(d - bestDist) < 1.5f && i > bestIdx))
            {
                bestDist = d;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static float DistancePointToSegment(float px, float py, float x1, float y1, float x2, float y2)
    {
        float dx = x2 - x1, dy = y2 - y1;
        float lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-5f) return float.Hypot(px - x1, py - y1);
        float t = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / lenSq, 0f, 1f);
        return float.Hypot(px - (x1 + t * dx), py - (y1 + t * dy));
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_needsInitialFit && _rigState != null && Bounds.Width > 10 && Bounds.Height > 10)
        {
            ZoomToFit();
            _needsInitialFit = false;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var pt = e.GetCurrentPoint(this);
        var props = pt.Properties;
        var pos = pt.Position;

        if (props.IsLeftButtonPressed && (PressRulers(e, pos) || PressTapeClose(e, pos))) return;

        if (e.ClickCount == 2 && props.IsLeftButtonPressed && (IsReadOnlyPreview || _activeTool == ViewportTool.Select))
        {
            // Don't zoom-to-fit if double-clicking directly on an editable widget text field
            if (IsWidgetPreviewActive && HitTestWidgetTextAt(pos) != NameplateWidgetTextField.None)
            {
                var hitField = HitTestWidgetTextAt(pos);
                if (TryGetWidgetFieldScreenRect(hitField, out var rect, out float fs))
                    WidgetTextFieldClicked?.Invoke(hitField, rect, fs);
                e.Handled = true;
                return;
            }
            ZoomToFit();
            e.Handled = true;
            return;
        }

        // Direct click-to-edit on Level, PlayerName, or Title when Widget preview is active
        if (IsReadOnlyPreview && props.IsLeftButtonPressed && IsWidgetPreviewActive)
        {
            var hitField = HitTestWidgetTextAt(pos);
            if (hitField != NameplateWidgetTextField.None && TryGetWidgetFieldScreenRect(hitField, out var rect, out float fs))
            {
                WidgetTextFieldClicked?.Invoke(hitField, rect, fs);
                e.Handled = true;
                return;
            }
        }

        // Right or Middle mouse ALWAYS pans (and Left mouse always pans in ReadOnlyPreview)
        if (props.IsRightButtonPressed || props.IsMiddleButtonPressed || (IsReadOnlyPreview && props.IsLeftButtonPressed))
        {
            _isPanning = true;
            _pendingClickPick = false;
            _lastPointerPos = pos;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (IsReadOnlyPreview)
            return;

        if (props.IsLeftButtonPressed && _rigState != null)
        {
            // 0. Draggable Split-Wipe comparison divider
            if (_compareMode == ViewportCompareMode.SplitWipe && _vanillaRigState != null && Bounds.Width > 20)
            {
                float splitX = (float)Bounds.Width * _compareSplitRatio;
                if (MathF.Abs((float)pos.X - splitX) <= 10f)
                {
                    _isDraggingCompareSplit = true;
                    e.Pointer.Capture(this);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
            }

            if (_activeTool == ViewportTool.Measure)
            {
                PressTape(e, pos);
                return;
            }

            // 0A. Phase 4: Create Bone tool (Rig Mode)
            if (_activeTool == ViewportTool.CreateBone && _editorMode == EditorMode.Rig)
            {
                var (wx, wy) = ScreenToWorld(pos);
                _isCreatingBone = true;
                _createStartWx = _createCurWx = wx;
                _createStartWy = _createCurWy = wy;
                e.Pointer.Capture(this);
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            // 0B. Phase 4: Edit Mesh Vertex drag
            if (_activeTool == ViewportTool.EditMesh)
            {
                var (slot, mesh) = GetActiveSelectedMesh();
                if (slot != null && mesh != null)
                {
                    int bestV = HitTestMeshVertex(slot, mesh, pos);
                    // Rig mode shapes the mesh under a picture that stays put. Bending the picture is a deform, keyed in Animate mode.
                    if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt)) != 0 || (bestV >= 0 && _editorMode == EditorMode.Rig))
                    {
                        PressMeshTopology(e, slot, mesh, bestV, pos);
                        e.Handled = true;
                        return;
                    }
                    if (bestV >= 0)
                    {
                        _dragMesh = mesh;
                        _dragMeshVertexIndex = bestV;
                        _dragDeformSlotIndex = slot.Data.Index;
                        _dragDeformFrame = null;
                        _dragMeshStartSnapshot = null;
                        e.Pointer.Capture(this);
                        InvalidateVisual();
                        e.Handled = true;
                        return;
                    }
                }

                // Allow clicking directly on any visible mesh in the viewport to select its slot
                int hitMeshSlot = HitTestVisibleSlot(pos, meshOnly: true);
                if (hitMeshSlot >= 0 && hitMeshSlot != _options.SelectedSlotIndex)
                {
                    SlotPicked?.Invoke(hitMeshSlot);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
            }

            // 0C. Weights, Direct mode: click one vertex, hold and drag up/down to change its weight
            if (_activeTool == ViewportTool.Weights && _weightBrushMode == WeightBrushMode.Direct && UpdateWeightVertex(pos))
            {
                (_weightDragY, _weightDragMoved) = (pos.Y, false);
                e.Pointer.Capture(this);
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            // 0D. Phase 4: Weight Painting radial brush
            if (_activeTool == ViewportTool.Weights && _options.SelectedBoneIndex >= 0)
            {
                var (slot, mesh) = GetActiveSelectedMesh();
                bool nearActiveMesh = _weightBrushMode != WeightBrushMode.Direct && slot != null && mesh != null && IsPointNearMesh(slot, mesh, pos, _weightBrushRadiusPx);
                if (slot != null && mesh != null && nearActiveMesh)
                {
                    _dragMesh = mesh;
                    _dragMeshStartSnapshot = MeshEditor.TakeSnapshot(mesh, _rigState.Document);
                    _isPaintingWeights = true;
                    ApplyWeightBrushAt(slot, mesh, pos);
                    e.Pointer.Capture(this);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }

                // Clicking a bone outside the active mesh brush radius switches the active weight bone
                int pickedBone = HitTestBone(pos);
                if (pickedBone >= 0)
                {
                    BonePicked?.Invoke(pickedBone);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }

                // Clicking another visible mesh switches the active mesh slot
                int hitMeshSlot = HitTestVisibleSlot(pos, meshOnly: true);
                if (hitMeshSlot >= 0 && hitMeshSlot != _options.SelectedSlotIndex)
                {
                    SlotPicked?.Invoke(hitMeshSlot);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
            }

            // 1. Check active gizmo handles first
            var handle = HitTestGizmo(pos);
            if (ImageHandle() is { } image)
            {
                // A picked image can also be dragged by its own pixels, even under bones. Without moving it is a click, see OnPointerReleased.
                bool onImage = handle == GizmoHandle.None && !e.KeyModifiers.HasFlag(KeyModifiers.Control) &&
                    Array.IndexOf(_selectedSlotIndices, HitTestVisibleSlot(pos, meshOnly: false)) >= 0;
                if (onImage) handle = _activeTool == ViewportTool.Rotate ? GizmoHandle.RotateRing : GizmoHandle.Free;
                if (handle != GizmoHandle.None)
                {
                    (_pendingClickPick, _pressStartPos) = (onImage, pos);
                    BeginGizmoDrag(0, handle, pos, image);
                    e.Pointer.Capture(this);
                    e.Handled = true;
                    return;
                }
            }
            if (handle != GizmoHandle.None)
            {
                if (TryGetActiveMultiLayerAnchor(out var multiBones, out float medianWx, out float medianWy))
                {
                    BeginMultiLayerGizmoDrag(multiBones, medianWx, medianWy, handle, pos);
                    e.Pointer.Capture(this);
                    e.Handled = true;
                    return;
                }
                if (_options.SelectedBoneIndex >= 0 && _options.SelectedBoneIndex < _rigState.Bones.Length)
                {
                    BeginGizmoDrag(_options.SelectedBoneIndex, handle, pos);
                    e.Pointer.Capture(this);
                    e.Handled = true;
                    return;
                }
            }

            // 2. Check bone picking
            if (PicksBones)
            {
                int picked = HitTestBone(pos);
                if (picked >= 0)
                {
                    bool wasSelected = picked == _options.SelectedBoneIndex;
                    BonePicked?.Invoke(picked);
                    // In Auto-IK mode, allow immediate grab-and-pose on ANY clicked bone; otherwise drag if already selected
                    if ((wasSelected || IsAutoIkActiveForDrag) &&
                        _activeTool is ViewportTool.Translate or ViewportTool.Rotate or ViewportTool.Scale or ViewportTool.Transform or ViewportTool.Shear)
                    {
                        var defaultHandle = _activeTool == ViewportTool.Rotate ? GizmoHandle.RotateRing : GizmoHandle.Free;
                        BeginGizmoDrag(picked, defaultHandle, pos);
                        e.Pointer.Capture(this);
                    }
                    e.Handled = true;
                    return;
                }
            }

            // 2B. Defer part picking until PointerReleased if user clicks without dragging (prevents hit-test + inspector scroll lag on every pan start!)
            _isPanning = true;
            _pendingClickPick = true;
            _pressStartPos = pos;
            _lastPointerPos = pos;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    private void ApplyWeightBrushAt(SlotState slot, MeshAttachment mesh, Point pos)
    {
        if (_rigState == null || _options.SelectedBoneIndex < 0) return;
        var (wx, wy) = ScreenToWorld(pos);
        float radiusWorld = _weightBrushRadiusPx / MathF.Max(0.05f, _zoom);
        WeightEditor.PaintBrush(_rigState, slot, mesh, _options.SelectedBoneIndex, wx, wy, radiusWorld, _weightBrushStrength, _weightBrushMode);
    }

    /// <summary>Alt+click deletes the vertex. Pressing one takes it, and Ctrl+press elsewhere adds one. Dragging then slides it across the picture, with Shift along an edge.</summary>
    private void PressMeshTopology(PointerPressedEventArgs e, SlotState slot, MeshAttachment mesh, int vertex, Point pos)
    {
        var atlas = _rigState!.Document.Atlas;
        bool delete = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        if (_editorMode != EditorMode.Rig)
        {
            MeshEditRefused?.Invoke("Vertices can only be added or deleted in Rig mode (Ctrl+Tab).");
            return;
        }
        if (mesh.HullLength < 3)
        {
            MeshEditRefused?.Invoke("This mesh has no outline. Use Auto-Trace or Reset to Rectangle first.");
            return;
        }
        var before = MeshEditor.TakeSnapshot(mesh, _rigState.Document);
        if (delete)
        {
            if (vertex < 0) return;
            if (MeshEditor.DeleteVertex(before, vertex) is not { } less)
            {
                MeshEditRefused?.Invoke(mesh.HullLength <= 3 && vertex < mesh.HullLength
                    ? "A mesh needs at least 3 outline vertices."
                    : "Can't delete this vertex: the outline would cross itself.");
                return;
            }
            MeshEditor.RestoreSnapshot(mesh, less, atlas);
            MeshEditCommitted?.Invoke(mesh, before, less, "Delete Mesh Vertex");
            InvalidateVisual();
            return;
        }

        _meshEditName = null;
        _slideMeshFrom = before;
        if (vertex < 0)
        {
            var (wx, wy) = ScreenToWorld(pos);
            if (MeshEditor.AddVertex(_rigState, slot, before, wx, wy, 8f / MathF.Max(0.05f, _zoom), out vertex) is not { } more)
            {
                _slideMeshFrom = null;
                MeshEditRefused?.Invoke("Ctrl+click inside the mesh or on its outline to add a vertex.");
                return;
            }
            MeshEditor.RestoreSnapshot(mesh, more, atlas);
            _slideMeshFrom = more;
            _meshEditName = "Add Mesh Vertex";
        }
        (_dragMesh, _dragMeshVertexIndex, _dragMeshStartSnapshot, _pressStartPos) = (mesh, vertex, before, pos);
        (_dragDeformFrame, _dragDeformSlotIndex) = (null, -1);
        e.Pointer.Capture(this);
        InvalidateVisual();
    }

    private int HitTestMeshVertex(SlotState slot, MeshAttachment mesh, Point pos)
    {
        if (_rigState == null) return -1;
        var world = MeshEditor.ComputeWorldVertices(_rigState, slot, mesh);
        int bestV = -1;
        float bestD = 12f;
        for (int i = 0; i < world.Length; i += 2)
        {
            var sp = WorldToScreen(world[i], world[i + 1]);
            float d = float.Hypot((float)pos.X - sp.X, (float)pos.Y - sp.Y);
            if (d < bestD) { bestD = d; bestV = i / 2; }
        }
        return bestV;
    }

    /// <summary>The vertex a click here would take, or the one a drag holds. -1 for none.</summary>
    private int HoveredVertex()
    {
        if (_dragMeshVertexIndex >= 0) return _dragMeshVertexIndex;
        bool picksVertices = _activeTool == ViewportTool.EditMesh || (_activeTool == ViewportTool.Weights && _weightBrushMode == WeightBrushMode.Direct && _weightDragY == null);
        var (slot, mesh) = GetActiveSelectedMesh();
        return picksVertices && IsPointerOver && slot != null && mesh != null ? HitTestMeshVertex(slot, mesh, _lastHoverPointer) : -1;
    }

    private bool UpdateWeightVertex(Point pos)
    {
        var (slot, mesh) = GetActiveSelectedMesh();
        if (slot == null || mesh == null) return false;
        int hit = HitTestMeshVertex(slot, mesh, pos);
        if (hit >= 0) (_weightVertex, _weightVertexSlot) = (hit, slot.Data); // empty space keeps the last vertex, so its weights stay readable
        if (_weightVertexSlot == slot.Data) WeightVertexPicked?.Invoke(_weightVertex);
        return hit >= 0;
    }

    /// <summary>Color of a mesh's n-th bound bone in the weights view and the bone list. It stays the same whichever bone is selected.</summary>
    public static SKColor WeightColor(int boundOrder) =>
        SKColor.FromHsv((75f + (0.4f + boundOrder * 0.618034f) % 1f * 320f) % 360f, 72f, 96f);

    private bool IsPointNearMesh(SlotState slot, MeshAttachment mesh, Point pos, float radiusPx)
    {
        if (_rigState == null) return false;
        var world = MeshEditor.ComputeWorldVertices(_rigState, slot, mesh);
        int vCount = world.Length / 2;
        if (vCount == 0) return false;

        float px = (float)pos.X, py = (float)pos.Y;
        float r2 = radiusPx * radiusPx;
        var screenPts = new SKPoint[vCount];
        for (int i = 0; i < vCount; i++)
        {
            var sp = WorldToScreen(world[i * 2], world[i * 2 + 1]);
            screenPts[i] = sp;
            float dx = px - sp.X, dy = py - sp.Y;
            if (dx * dx + dy * dy <= r2) return true;
        }
        var tris = mesh.Triangles;
        for (int i = 0; i + 2 < tris.Length; i += 3)
        {
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            if (a < vCount && b < vCount && c < vCount && PointInTriangle(px, py, screenPts[a], screenPts[b], screenPts[c]))
                return true;
        }
        return false;
    }

    private static readonly ushort[] QuadTriIndices = { 0, 1, 2, 2, 3, 0 };

    private int HitTestVisibleSlot(Point pos, bool meshOnly)
    {
        if (_rigState == null) return -1;
        float px = (float)pos.X, py = (float)pos.Y;
        var atlasPages = _rigState.Document.Atlas?.Pages;
        int geometricFallback = -1;
        Span<float> quadWorld = stackalloc float[8];

        for (int d = _rigState.DrawOrder.Length - 1; d >= 0; d--)
        {
            var slot = _rigState.DrawOrder[d];
            if (!slot.Visible || slot.Color.A <= 0.01f || slot.Attachment == null) continue;

            SKPoint[] screenPts;
            ushort[] tris;
            float[]? uvs;
            AtlasRegion? region;

            if (slot.Attachment is MeshAttachment mesh)
            {
                var world = MeshEditor.ComputeWorldVertices(_rigState, slot, mesh);
                int vCount = world.Length / 2;
                if (vCount < 3 || mesh.Triangles.Length < 3) continue;
                screenPts = new SKPoint[vCount];
                for (int i = 0; i < vCount; i++)
                    screenPts[i] = WorldToScreen(world[i * 2], world[i * 2 + 1]);
                tris = mesh.Triangles;
                uvs = mesh.Uvs;
                region = mesh.Region;
            }
            else if (!meshOnly && slot.Attachment is RegionAttachment reg)
            {
                RigEvaluator.ComputeRegionWorldVertices(reg, slot.Bone, quadWorld);
                screenPts = new SKPoint[4];
                for (int i = 0; i < 4; i++)
                    screenPts[i] = WorldToScreen(quadWorld[i * 2], quadWorld[i * 2 + 1]);
                tris = QuadTriIndices;
                uvs = reg.Uvs;
                region = reg.Region;
            }
            else
            {
                continue;
            }

            int vLen = screenPts.Length;

            // Fast screen-space AABB reject before per-triangle barycentric tests
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
            for (int i = 0; i < vLen; i++)
            {
                var sp = screenPts[i];
                if (sp.X < minX) minX = sp.X;
                if (sp.X > maxX) maxX = sp.X;
                if (sp.Y < minY) minY = sp.Y;
                if (sp.Y > maxY) maxY = sp.Y;
            }
            if (px < minX || px > maxX || py < minY || py > maxY)
                continue;

            AtlasPage? page = region != null && atlasPages != null && region.PageIndex >= 0 && region.PageIndex < atlasPages.Count
                ? atlasPages[region.PageIndex]
                : null;

            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                if (a >= vLen || b >= vLen || c >= vLen) continue;
                if (!TryGetBarycentric(px, py, screenPts[a], screenPts[b], screenPts[c], out float w0, out float w1, out float w2))
                    continue;

                if (geometricFallback < 0)
                    geometricFallback = slot.Data.Index;

                // Pixel-alpha check so transparent margins / dark additive overlays don't block parts beneath
                if (page?.RgbaBytes != null && page.PhysicalWidth > 0 && page.PhysicalHeight > 0 &&
                    uvs != null && (a * 2 + 1) < uvs.Length && (b * 2 + 1) < uvs.Length && (c * 2 + 1) < uvs.Length)
                {
                    float u = w0 * uvs[a * 2] + w1 * uvs[b * 2] + w2 * uvs[c * 2];
                    float v = w0 * uvs[a * 2 + 1] + w1 * uvs[b * 2 + 1] + w2 * uvs[c * 2 + 1];
                    int tx = Math.Clamp((int)(u * page.PhysicalWidth), 0, page.PhysicalWidth - 1);
                    int ty = Math.Clamp((int)(v * page.PhysicalHeight), 0, page.PhysicalHeight - 1);
                    int off = (ty * page.PhysicalWidth + tx) * 4;
                    if (off + 3 < page.RgbaBytes.Length)
                    {
                        byte pr = page.RgbaBytes[off];
                        byte pg = page.RgbaBytes[off + 1];
                        byte pb = page.RgbaBytes[off + 2];
                        byte pa = page.RgbaBytes[off + 3];
                        float effAlpha = pa * slot.Color.A;
                        if (slot.Data.BlendMode == SlotBlendMode.Additive)
                        {
                            int maxRgb = Math.Max(pr, Math.Max(pg, pb));
                            if (maxRgb * effAlpha / 255f < 28f) continue;
                        }
                        else if (effAlpha < 18f)
                        {
                            continue;
                        }
                    }
                }

                return slot.Data.Index;
            }
        }
        return geometricFallback;
    }

    private static bool TryGetBarycentric(float px, float py, SKPoint a, SKPoint b, SKPoint c, out float w0, out float w1, out float w2)
    {
        float denom = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
        if (MathF.Abs(denom) < 1e-5f) { w0 = w1 = w2 = 0f; return false; }
        w0 = ((b.Y - c.Y) * (px - c.X) + (c.X - b.X) * (py - c.Y)) / denom;
        w1 = ((c.Y - a.Y) * (px - c.X) + (a.X - c.X) * (py - c.Y)) / denom;
        w2 = 1f - w0 - w1;
        return w0 >= -0.001f && w1 >= -0.001f && w2 >= -0.001f;
    }

    private static bool PointInTriangle(float px, float py, SKPoint a, SKPoint b, SKPoint c)
        => TryGetBarycentric(px, py, a, b, c, out _, out _, out _);

    private void BeginGizmoDrag(int boneIndex, GizmoHandle handle, Point pos, BoneState? image = null)
    {
        if (_rigState == null) return;
        var bone = image ?? _rigState.Bones[boneIndex];
        _imageDrag = image;
        _isDraggingGizmo = true;
        _activeHandle = handle;
        _dragBoneIndex = boneIndex;
        _dragStartPose = _editorMode == EditorMode.Rig
            ? BonePose.FromData(bone.Data)
            : BonePose.FromState(bone);

        var (wx, wy) = ScreenToWorld(pos);
        _dragStartWorldX = wx;
        _dragStartWorldY = wy;
        _dragStartPivotWorldX = bone.WorldX;
        _dragStartPivotWorldY = bone.WorldY;
        _dragStartAngleDeg = MathF.Atan2(wy - bone.WorldY, wx - bone.WorldX) * (180f / MathF.PI);

        GetGizmoAxesWorld(bone, out _dragAxisX_WX, out _dragAxisX_WY, out _dragAxisY_WX, out _dragAxisY_WY);
        BeginSnap(bone.WorldX, bone.WorldY, image != null ? null : new[] { boneIndex });

        if (image != null)
        {
            (_dragParentA, _dragParentB, _dragParentC, _dragParentD) = (1f, 0f, 0f, 1f); // its pose is in world space
        }
        else if (bone.Parent != null)
        {
            _dragParentA = bone.Parent.A;
            _dragParentB = bone.Parent.B;
            _dragParentC = bone.Parent.C;
            _dragParentD = bone.Parent.D;
        }
        else
        {
            _dragParentA = _rigState.ScaleX;
            _dragParentB = 0f;
            _dragParentC = 0f;
            _dragParentD = _rigState.ScaleY;
        }
        _dragHudText = null;
        _isDraggingIkChain = false;
        _isDraggingMultiLayers = false;
        _multiDragTargets = null;
        _multiDragStartPoses = null;
        _multiDragCurrentPoses = null;
        _dragIkChain = Array.Empty<int>();
        _dragIkStartPoses = null;
        _dragIkCurrentPoses = null;

        if (IsAutoIkActiveForDrag)
        {
            var chain = ChainIkSolver.CollectChain(_rigState, boneIndex, _autoIkChainLength, includeRoot: false);
            if (chain.Length > 0)
            {
                _isDraggingIkChain = true;
                _dragIkChain = chain;
                _dragIkStartPoses = new System.Collections.Generic.Dictionary<int, BonePose>(chain.Length + 1);
                for (int i = 0; i < chain.Length; i++)
                    _dragIkStartPoses[chain[i]] = BonePose.FromState(_rigState.Bones[chain[i]]);
                _dragIkStartPoses[boneIndex] = BonePose.FromState(bone);
                _dragIkTargetWx = bone.WorldX;
                _dragIkTargetWy = bone.WorldY;
                _dragHudText = $"Auto-IK · {chain.Length} bone{(chain.Length == 1 ? "" : "s")} (Tol {_autoIkTolerance:0.00})";
            }
        }

        InvalidateVisual();
    }

    private void BeginMultiLayerGizmoDrag(
        System.Collections.Generic.List<int> targetBones,
        float medianWx,
        float medianWy,
        GizmoHandle handle,
        Point pos)
    {
        if (_rigState == null || targetBones.Count == 0) return;
        _isDraggingGizmo = true;
        _isDraggingMultiLayers = true;
        _isDraggingIkChain = false;
        _activeHandle = handle;
        _dragBoneIndex = targetBones[0];

        var targets = MultiLayerTransformHelper.SnapshotTargets(_rigState, targetBones, _editorMode == EditorMode.Rig);
        _multiDragTargets = targets;
        _multiDragStartPoses = new System.Collections.Generic.Dictionary<int, BonePose>(targets.Count);
        foreach (var t in targets)
            _multiDragStartPoses[t.BoneIndex] = t.StartPose;
        _multiDragCurrentPoses = new System.Collections.Generic.Dictionary<int, BonePose>(_multiDragStartPoses);

        var (wx, wy) = ScreenToWorld(pos);
        _dragStartWorldX = wx;
        _dragStartWorldY = wy;
        _dragStartPivotWorldX = medianWx;
        _dragStartPivotWorldY = medianWy;
        _multiDragLivePivotX = medianWx;
        _multiDragLivePivotY = medianWy;
        _dragStartAngleDeg = MathF.Atan2(wy - medianWy, wx - medianWx) * (180f / MathF.PI);
        _dragAxisX_WX = 1f; _dragAxisX_WY = 0f;
        _dragAxisY_WX = 0f; _dragAxisY_WY = 1f;
        BeginSnap(medianWx, medianWy, targetBones);
        _dragHudText = $"Median · {_selectedSlotIndices.Length} layers";
        InvalidateVisual();
    }

    private (System.Collections.Generic.Dictionary<int, BonePose> Poses, string ActionLabel) ComputeMultiDraggedPoses(Point pos, bool fineSnap)
    {
        if (_multiDragTargets == null || _multiDragTargets.Count == 0)
            return (new System.Collections.Generic.Dictionary<int, BonePose>(), "Transform Layers");

        var (wx, wy) = ScreenToWorld(pos);
        float dwx = wx - _dragStartWorldX;
        float dwy = wy - _dragStartWorldY;
        int layerCount = _selectedSlotIndices.Length;

        if (DragTool == ViewportTool.Translate)
        {
            if (_activeHandle == GizmoHandle.AxisX) dwy = 0f;
            else if (_activeHandle == GizmoHandle.AxisY) dwx = 0f;
            (dwx, dwy) = SnapMove(dwx, dwy, fineSnap);
            if (fineSnap)
            {
                dwx = MathF.Round(dwx);
                dwy = MathF.Round(dwy);
            }
            _multiDragLivePivotX = _dragStartPivotWorldX + dwx;
            _multiDragLivePivotY = _dragStartPivotWorldY + dwy;
            _dragHudText = $"Move {layerCount} layers  dX: {dwx:+0.0;-0.0}  dY: {dwy:+0.0;-0.0}";
            return (MultiLayerTransformHelper.ComputeTranslatedPoses(_multiDragTargets, dwx, dwy), $"Move {layerCount} Layers");
        }

        if (DragTool == ViewportTool.Rotate)
        {
            float curAngle = MathF.Atan2(wy - _dragStartPivotWorldY, wx - _dragStartPivotWorldX) * (180f / MathF.PI);
            float delta = curAngle - _dragStartAngleDeg;
            while (delta > 180f) delta -= 360f;
            while (delta < -180f) delta += 360f;
            if (fineSnap) delta = MathF.Round(delta / 5f) * 5f;
            _multiDragLivePivotX = _dragStartPivotWorldX;
            _multiDragLivePivotY = _dragStartPivotWorldY;
            _dragHudText = $"Rotate {layerCount} layers  {delta:+0.0;-0.0}° (Median)";
            return (MultiLayerTransformHelper.ComputeRotatedPoses(_multiDragTargets, _dragStartPivotWorldX, _dragStartPivotWorldY, delta), $"Rotate {layerCount} Layers");
        }

        if (DragTool == ViewportTool.Scale)
        {
            float scaleSens = 120f / MathF.Max(0.15f, _zoom);
            float mulX = 1f, mulY = 1f;
            if (_activeHandle is GizmoHandle.AxisX or GizmoHandle.ScaleX)
            {
                mulX = 1f + dwx / scaleSens;
            }
            else if (_activeHandle is GizmoHandle.AxisY or GizmoHandle.ScaleY)
            {
                mulY = 1f + dwy / scaleSens;
            }
            else
            {
                float d = (dwx + dwy) / (scaleSens * 1.4f);
                mulX = 1f + d;
                mulY = 1f + d;
            }
            if (fineSnap)
            {
                mulX = MathF.Round(mulX * 20f) / 20f;
                mulY = MathF.Round(mulY * 20f) / 20f;
            }
            mulX = MathF.Max(0.05f, mulX);
            mulY = MathF.Max(0.05f, mulY);
            _multiDragLivePivotX = _dragStartPivotWorldX;
            _multiDragLivePivotY = _dragStartPivotWorldY;
            _dragHudText = $"Scale {layerCount} layers  ×{mulX:F2}, ×{mulY:F2} (Median)";
            return (MultiLayerTransformHelper.ComputeScaledPoses(_multiDragTargets, _dragStartPivotWorldX, _dragStartPivotWorldY, mulX, mulY), $"Scale {layerCount} Layers");
        }

        if (DragTool == ViewportTool.Shear)
        {
            float sens = 2.5f / MathF.Max(0.15f, _zoom);
            float dShX = 0f, dShY = 0f;
            if (_activeHandle == GizmoHandle.AxisX) dShX = dwx / sens;
            else if (_activeHandle == GizmoHandle.AxisY) dShY = dwy / sens;
            else { dShX = dwx / sens; dShY = dwy / sens; }
            if (fineSnap)
            {
                dShX = MathF.Round(dShX);
                dShY = MathF.Round(dShY);
            }
            _multiDragLivePivotX = _dragStartPivotWorldX;
            _multiDragLivePivotY = _dragStartPivotWorldY;
            _dragHudText = $"Shear {layerCount} layers  dX: {dShX:+0.0;-0.0}°  dY: {dShY:+0.0;-0.0}°";
            return (MultiLayerTransformHelper.ComputeShearedPoses(_multiDragTargets, dShX, dShY), $"Shear {layerCount} Layers");
        }

        return (_multiDragStartPoses ?? new System.Collections.Generic.Dictionary<int, BonePose>(), $"Transform {layerCount} Layers");
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        _lastHoverPointer = pos;
        _dragKeys = e.KeyModifiers;
        _tapeAt = null;
        if (RulersActive) RequestDeferredRedraw(); // the rulers mark the mouse

        if (_guideDrag != null)
        {
            MoveGuide(pos);
            e.Handled = true;
            return;
        }

        if (_tapeEnd >= 0)
        {
            MoveTape(pos);
            e.Handled = true;
            return;
        }

        if (_isDraggingCompareSplit && Bounds.Width > 20)
        {
            _compareSplitRatio = Math.Clamp((float)(pos.X / Bounds.Width), 0.05f, 0.95f);
            CompareSplitRatioChanged?.Invoke(_compareSplitRatio);
            RequestDeferredRedraw();
            e.Handled = true;
            return;
        }

        if (_isCreatingBone)
        {
            (_createCurWx, _createCurWy) = ScreenToWorld(pos);
            RequestDeferredRedraw();
            e.Handled = true;
            return;
        }

        if (_dragMesh != null && _dragMeshVertexIndex >= 0 && _rigState != null)
        {
            var (slot, _) = GetActiveSelectedMesh();
            if (slot != null)
            {
                var (wx, wy) = ScreenToWorld(pos);
                if (_slideMeshFrom != null)
                {
                    // A click with a shaky hand moves nothing. Where the outline would break, the vertex waits at the last good spot.
                    if ((_dragHudText != null || Point.Distance(pos, _pressStartPos) >= 3) &&
                        MeshEditor.SlideVertex(_rigState, slot, _slideMeshFrom, _dragMeshVertexIndex, wx, wy, alongEdge: e.KeyModifiers.HasFlag(KeyModifiers.Shift)) is { } moved)
                    {
                        MeshEditor.RestoreSnapshot(_dragMesh, moved, _rigState.Document.Atlas);
                        _meshEditName ??= "Move Mesh Vertex";
                        _dragHudText = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? $"Vertex #{_dragMeshVertexIndex} along edge" : $"Vertex #{_dragMeshVertexIndex}  ({wx:F1}, {wy:F1})";
                    }
                }
                else
                {
                    _dragDeformFrame = DeformEditor.ApplyWorldVertexToSlotDeform(_rigState, slot, _dragMesh, _dragMeshVertexIndex, wx, wy);
                    _dragHudText = $"Deform Vertex #{_dragMeshVertexIndex}  ({wx:F1}, {wy:F1})";
                }
                RequestDeferredRedraw();
            }
            e.Handled = true;
            return;
        }

        if (_weightDragY is { } startY)
        {
            double up = startY - pos.Y;
            _weightDragMoved |= Math.Abs(up) >= 3; // a click with a shaky hand changes nothing
            if (_weightDragMoved) WeightVertexDragged?.Invoke(up * (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.05 : 0.5));
            e.Handled = true;
            return;
        }

        if (_isPaintingWeights && _dragMesh != null && _rigState != null)
        {
            var (slot, _) = GetActiveSelectedMesh();
            if (slot != null)
                ApplyWeightBrushAt(slot, _dragMesh, pos);
            UpdateWeightVertex(pos);
            RequestDeferredRedraw();
            e.Handled = true;
            return;
        }

        if (_isDraggingGizmo && _rigState != null && _dragBoneIndex >= 0)
        {
            if (_imageDrag != null)
            {
                _pendingClickPick &= Point.Distance(pos, _pressStartPos) <= 4;
                if (!_pendingClickPick) DragImages(pos, e.KeyModifiers.HasFlag(KeyModifiers.Shift), ended: false);
                RequestDeferredRedraw();
                e.Handled = true;
                return;
            }

            if (_isDraggingMultiLayers && _multiDragTargets != null)
            {
                var (poses, _) = ComputeMultiDraggedPoses(pos, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                _multiDragCurrentPoses = poses;
                MultiBoneDragUpdated?.Invoke(poses);
                RequestDeferredRedraw();
                e.Handled = true;
                return;
            }

            if (_isDraggingIkChain && _dragIkStartPoses != null && _dragIkChain.Length > 0)
            {
                var (wx, wy) = ScreenToWorld(pos);
                float dwx = wx - _dragStartWorldX;
                float dwy = wy - _dragStartWorldY;

                if (_activeHandle == GizmoHandle.AxisX)
                {
                    float proj = dwx * _dragAxisX_WX + dwy * _dragAxisX_WY;
                    dwx = _dragAxisX_WX * proj;
                    dwy = _dragAxisX_WY * proj;
                }
                else if (_activeHandle == GizmoHandle.AxisY)
                {
                    float proj = dwx * _dragAxisY_WX + dwy * _dragAxisY_WY;
                    dwx = _dragAxisY_WX * proj;
                    dwy = _dragAxisY_WY * proj;
                }

                (dwx, dwy) = SnapMove(dwx, dwy, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                float tx = _dragStartPivotWorldX + dwx;
                float ty = _dragStartPivotWorldY + dwy;
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                {
                    tx = MathF.Round(tx);
                    ty = MathF.Round(ty);
                }

                _dragIkTargetWx = tx;
                _dragIkTargetWy = ty;
                _dragIkCurrentPoses = ChainIkSolver.Solve(
                    _rigState,
                    _dragBoneIndex,
                    _dragIkStartPoses,
                    _dragIkChain,
                    tx,
                    ty,
                    new ChainIkOptions(_autoIkChainLength, _autoIkTolerance));
                _dragHudText = $"Auto-IK · {_dragIkChain.Length} bone{(_dragIkChain.Length == 1 ? "" : "s")} (Tol {_autoIkTolerance:0.00})";
                ChainPoseUpdated?.Invoke(_dragBoneIndex, _dragIkCurrentPoses);
                RequestDeferredRedraw();
                e.Handled = true;
                return;
            }

            var newPose = ComputeDraggedPose(pos, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            BoneDragUpdated?.Invoke(_dragBoneIndex, newPose);
            RequestDeferredRedraw();
            e.Handled = true;
            return;
        }

        if (_isPanning)
        {
            if (_pendingClickPick)
            {
                float dist = float.Hypot((float)(pos.X - _pressStartPos.X), (float)(pos.Y - _pressStartPos.Y));
                if (dist > 4f)
                    _pendingClickPick = false;
            }
            _cameraX += (float)(pos.X - _lastPointerPos.X);
            _cameraY += (float)(pos.Y - _lastPointerPos.Y);
            _lastPointerPos = pos;
            CameraChanged?.Invoke();
            RequestDeferredRedraw();
            e.Handled = true;
            return;
        }

        if (IsReadOnlyPreview)
        {
            UpdateWidgetTextHover(pos);
            return;
        }

        if (HoverRulers(pos)) return;
        if (_activeTool == ViewportTool.Measure)
        {
            HoverTape(pos);
            return;
        }
        UpdateHoveredSlot();

        if (_activeTool == ViewportTool.Weights && _weightBrushMode != WeightBrushMode.Direct) UpdateWeightVertex(pos);
        if (_activeTool is ViewportTool.Weights or ViewportTool.EditMesh) RequestDeferredRedraw(); // the brush ring and the hovered vertex

        // Update hover highlight for gizmo handles (skip in Select/EditMesh/Weights where no gizmo is drawn)
        if (_activeTool is ViewportTool.Translate or ViewportTool.Rotate or ViewportTool.Scale or ViewportTool.Transform or ViewportTool.Shear)
        {
            var hovered = HitTestGizmo(pos);
            if (hovered != _hoveredHandle)
            {
                _hoveredHandle = hovered;
                RequestDeferredRedraw();
            }
        }
    }

    private BonePose ComputeDraggedPose(Point pos, bool fineSnap)
    {
        var (wx, wy) = ScreenToWorld(pos);
        float dwx = wx - _dragStartWorldX;
        float dwy = wy - _dragStartWorldY;

        if (DragTool == ViewportTool.Translate)
        {
            if (_activeHandle == GizmoHandle.AxisX)
            {
                float proj = dwx * _dragAxisX_WX + dwy * _dragAxisX_WY;
                dwx = _dragAxisX_WX * proj;
                dwy = _dragAxisX_WY * proj;
            }
            else if (_activeHandle == GizmoHandle.AxisY)
            {
                float proj = dwx * _dragAxisY_WX + dwy * _dragAxisY_WY;
                dwx = _dragAxisY_WX * proj;
                dwy = _dragAxisY_WY * proj;
            }

            (dwx, dwy) = SnapMove(dwx, dwy, fineSnap);

            // Convert world delta to parent-local delta via inverse parent 2x2 matrix
            float det = _dragParentA * _dragParentD - _dragParentB * _dragParentC;
            float dlx = 0f, dly = 0f;
            if (MathF.Abs(det) > 1e-8f)
            {
                dlx = (dwx * _dragParentD - dwy * _dragParentB) / det;
                dly = (dwy * _dragParentA - dwx * _dragParentC) / det;
            }

            float nx = _dragStartPose.X + dlx;
            float ny = _dragStartPose.Y + dly;
            if (fineSnap)
            {
                nx = MathF.Round(nx);
                ny = MathF.Round(ny);
            }
            _dragHudText = $"Translate  X: {nx:F1} ({dlx:+0.0;-0.0})  Y: {ny:F1} ({dly:+0.0;-0.0})";
            return _dragStartPose with { X = nx, Y = ny };
        }

        if (DragTool == ViewportTool.Rotate)
        {
            float curAngle = MathF.Atan2(wy - _dragStartPivotWorldY, wx - _dragStartPivotWorldX) * (180f / MathF.PI);
            float delta = curAngle - _dragStartAngleDeg;
            while (delta > 180f) delta -= 360f;
            while (delta < -180f) delta += 360f;

            float newRot = _dragStartPose.Rotation + BoneCompensationHelper.LocalTurn(_dragStartPose, (_imageDrag ?? _rigState!.Bones[_dragBoneIndex]).Data.TransformMode,
                _dragParentA, _dragParentB, _dragParentC, _dragParentD, delta);
            if (fineSnap) newRot = MathF.Round(newRot / 5f) * 5f;
            _dragHudText = $"Rotate  {newRot:F1}° ({newRot - _dragStartPose.Rotation:+0.0;-0.0}°)";
            return _dragStartPose with { Rotation = newRot };
        }

        if (DragTool == ViewportTool.Scale)
        {
            float projX = dwx * _dragAxisX_WX + dwy * _dragAxisX_WY;
            float projY = dwx * _dragAxisY_WX + dwy * _dragAxisY_WY;
            float scaleSens = 120f / MathF.Max(0.15f, _zoom);
            float sx = _dragStartPose.ScaleX;
            float sy = _dragStartPose.ScaleY;

            if (_activeHandle is GizmoHandle.AxisX or GizmoHandle.ScaleX)
            {
                sx = _dragStartPose.ScaleX + projX / scaleSens;
            }
            else if (_activeHandle is GizmoHandle.AxisY or GizmoHandle.ScaleY)
            {
                sy = _dragStartPose.ScaleY + projY / scaleSens;
            }
            else
            {
                float d = (_imageDrag != null ? dwx + dwy : projX + projY) / (scaleSens * 1.4f); // an image grows up and to the right whichever way it is turned
                sx = _dragStartPose.ScaleX + d;
                sy = _dragStartPose.ScaleY + d;
            }

            if (fineSnap)
            {
                sx = MathF.Round(sx * 20f) / 20f;
                sy = MathF.Round(sy * 20f) / 20f;
            }
            _dragHudText = $"Scale  X: {sx:F2}  Y: {sy:F2}";
            return _dragStartPose with { ScaleX = sx, ScaleY = sy };
        }

        if (DragTool == ViewportTool.Shear)
        {
            float projX = dwx * _dragAxisX_WX + dwy * _dragAxisX_WY;
            float projY = dwx * _dragAxisY_WX + dwy * _dragAxisY_WY;
            float sens = 2.5f / MathF.Max(0.15f, _zoom);
            float shX = _dragStartPose.ShearX;
            float shY = _dragStartPose.ShearY;

            if (_activeHandle == GizmoHandle.AxisX) shX += projX / sens;
            else if (_activeHandle == GizmoHandle.AxisY) shY += projY / sens;
            else { shX += projX / sens; shY += projY / sens; }

            if (fineSnap)
            {
                shX = MathF.Round(shX);
                shY = MathF.Round(shY);
            }
            _dragHudText = $"Shear  X: {shX:F1}°  Y: {shY:F1}°";
            return _dragStartPose with { ShearX = shX, ShearY = shY };
        }

        return _dragStartPose;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragKeys = e.KeyModifiers;
        if (_guideDrag != null)
        {
            MoveGuide(e.GetPosition(this));
            ReleaseGuide();
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }

        if (_tapeEnd >= 0)
        {
            MoveTape(e.GetPosition(this));
            ReleaseTape();
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }

        if (_isCreatingBone && _rigState != null)
        {
            _isCreatingBone = false;
            e.Pointer.Capture(null);
            int parentIdx = _options.SelectedBoneIndex >= 0 && _options.SelectedBoneIndex < _rigState.Bones.Length
                ? _options.SelectedBoneIndex
                : 0;
            var parent = _rigState.Bones[parentIdx];
            parent.WorldToLocal(_createStartWx, _createStartWy, out float lx0, out float ly0);
            parent.WorldToLocal(_createCurWx, _createCurWy, out float lx1, out float ly1);
            float dx = lx1 - lx0, dy = ly1 - ly0;
            float len = MathF.Sqrt(dx * dx + dy * dy);
            bool click = float.Hypot(_createCurWx - _createStartWx, _createCurWy - _createStartWy) < 2f;
            float rot = click ? 0f : MathF.Atan2(dy, dx) * (180f / MathF.PI);
            CreateBoneCommitted?.Invoke(parentIdx, lx0, ly0, rot, click ? 0f : len);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_weightDragY != null)
        {
            _weightDragY = null;
            e.Pointer.Capture(null);
            WeightVertexDragEnded?.Invoke();
            e.Handled = true;
            return;
        }

        if (_dragMesh != null && (_dragMeshVertexIndex >= 0 || _isPaintingWeights))
        {
            var mesh = _dragMesh;
            var before = _dragMeshStartSnapshot;
            var deformFrame = _dragDeformFrame;
            int deformSlot = _dragDeformSlotIndex;
            string? name = _slideMeshFrom != null ? _meshEditName : "Paint Mesh Weights";
            _slideMeshFrom = null;
            _dragMesh = null;
            _dragMeshVertexIndex = -1;
            _dragMeshStartSnapshot = null;
            _dragDeformFrame = null;
            _dragDeformSlotIndex = -1;
            _isPaintingWeights = false;
            _dragHudText = null;
            e.Pointer.Capture(null);

            if (deformFrame != null && deformSlot >= 0)
            {
                DeformKeyCommitted?.Invoke(deformSlot, mesh, deformFrame);
            }
            else if (before != null && name != null)
            {
                var after = MeshEditor.TakeSnapshot(mesh, _rigState.Document);
                MeshEditCommitted?.Invoke(mesh, before, after, name);
            }
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_isDraggingGizmo)
        {
            if (_imageDrag != null)
            {
                var at = e.GetPosition(this);
                bool click = _pendingClickPick;
                if (!click) DragImages(at, e.KeyModifiers.HasFlag(KeyModifiers.Shift), ended: true);
                _imageDrag = null;
                _isDraggingGizmo = _pendingClickPick = false;
                _activeHandle = GizmoHandle.None;
                _dragBoneIndex = -1;
                _dragHudText = null;
                e.Pointer.Capture(null);
                if (click)
                {
                    int bone = _options.ShowBones ? HitTestBone(at) : -1;
                    if (bone >= 0) BonePicked?.Invoke(bone);
                    else SlotPicked?.Invoke(HitTestVisibleSlot(at, meshOnly: false));
                }
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (_isDraggingMultiLayers)
            {
                var posMulti = e.GetPosition(this);
                var (finalPoses, actionLabel) = ComputeMultiDraggedPoses(posMulti, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                var startPoses = _multiDragStartPoses;

                _isDraggingGizmo = false;
                _isDraggingMultiLayers = false;
                _activeHandle = GizmoHandle.None;
                _dragBoneIndex = -1;
                _dragHudText = null;
                _multiDragTargets = null;
                _multiDragStartPoses = null;
                _multiDragCurrentPoses = null;
                e.Pointer.Capture(null);

                if (startPoses != null && finalPoses.Count > 0)
                    MultiBoneDragCommitted?.Invoke(startPoses, finalPoses, actionLabel);

                InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (_isDraggingIkChain)
            {
                int bIdx = _dragBoneIndex;
                var startPoses = _dragIkStartPoses;
                var finalPoses = _dragIkCurrentPoses;

                _isDraggingGizmo = false;
                _isDraggingIkChain = false;
                _activeHandle = GizmoHandle.None;
                _dragBoneIndex = -1;
                _dragHudText = null;
                _dragIkChain = Array.Empty<int>();
                _dragIkStartPoses = null;
                _dragIkCurrentPoses = null;
                e.Pointer.Capture(null);

                if (startPoses != null && finalPoses != null)
                    ChainPoseCommitted?.Invoke(bIdx, startPoses, finalPoses);

                InvalidateVisual();
                e.Handled = true;
                return;
            }

            var pos = e.GetPosition(this);
            var finalPose = ComputeDraggedPose(pos, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            int singleIdx = _dragBoneIndex;
            var startPose = _dragStartPose;

            _isDraggingGizmo = false;
            _activeHandle = GizmoHandle.None;
            _dragBoneIndex = -1;
            _dragHudText = null;
            e.Pointer.Capture(null);

            BoneDragCommitted?.Invoke(singleIdx, startPose, finalPose);

            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_isDraggingCompareSplit)
        {
            _isDraggingCompareSplit = false;
            e.Pointer.Capture(null);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_isPanning)
        {
            bool doClickPick = _pendingClickPick;
            _isPanning = false;
            _pendingClickPick = false;
            e.Pointer.Capture(null);
            if (doClickPick && _rigState != null)
            {
                var pos = e.GetPosition(this);
                int hitPartSlot = HitTestVisibleSlot(pos, meshOnly: false);
                if (hitPartSlot >= 0)
                {
                    if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
                        SlotTogglePicked?.Invoke(hitPartSlot);
                    else
                        SlotPicked?.Invoke(hitPartSlot);
                    InvalidateVisual();
                }
            }
            e.Handled = true;
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _tapeAt = null;
        if (RulersActive || _activeTool is ViewportTool.Weights or ViewportTool.EditMesh) RequestDeferredRedraw();
        SetHoveredSlot(-1);
        if (_hoveredWidgetField != NameplateWidgetTextField.None)
        {
            _hoveredWidgetField = NameplateWidgetTextField.None;
            Cursor = null;
            RequestDeferredRedraw();
        }
    }

    private NameplateWidgetTextField HitTestWidgetTextAt(Point pos)
    {
        if (!IsWidgetPreviewActive || _rigState == null || _widgetState == null || _widgetCommonAssets == null)
            return NameplateWidgetTextField.None;
        if (Bounds.Width < 10 || Bounds.Height < 10)
            return NameplateWidgetTextField.None;

        EnsureWidgetPlacementUpToDate();
        if (!NameplateWidgetRenderer.ScreenToCard(
                (float)pos.X, (float)pos.Y,
                (float)Bounds.Width, (float)Bounds.Height,
                _cameraX, _cameraY, _zoom, _cachedPlatePlacement,
                out float cx, out float cy))
            return NameplateWidgetTextField.None;

        return NameplateWidgetRenderer.HitTestTextField(cx, cy, _widgetState, _widgetCommonAssets);
    }

    private void UpdateWidgetTextHover(Point pos)
    {
        var hit = HitTestWidgetTextAt(pos);
        Cursor = hit != NameplateWidgetTextField.None ? IbeamCursor : null;
        if (hit != _hoveredWidgetField)
        {
            _hoveredWidgetField = hit;
            RequestDeferredRedraw();
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var pos = e.GetPosition(this);
        float vw = (float)Bounds.Width;
        float vh = (float)Bounds.Height;

        float oldZoom = _zoom;
        float factor = MathF.Pow(1.15f, (float)e.Delta.Y);
        _zoom = Math.Clamp(_zoom * factor, 0.02f, 30f);

        float mx = (float)pos.X - vw * 0.5f;
        float my = (float)pos.Y - vh * 0.5f;
        float ratio = _zoom / oldZoom;
        _cameraX = mx - (mx - _cameraX) * ratio;
        _cameraY = my - (my - _cameraY) * ratio;

        CameraChanged?.Invoke();
        FollowTape();
        RequestDeferredRedraw();
        e.Handled = true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;

        if (_needsInitialFit && _rigState != null)
        {
            ZoomToFit();
            _needsInitialFit = false;
        }

        var backLayers = new System.Collections.Generic.List<(SkiaRigRenderer Renderer, RigState Rig)>();
        var frontLayers = new System.Collections.Generic.List<(SkiaRigRenderer Renderer, RigState Rig)>();
        var widgetCompositeLayers = new System.Collections.Generic.List<(SkiaRigRenderer Renderer, RigState Rig, bool BehindActive, bool IsBroken)>();
        for (int i = 0; i < _compositeLayers.Count; i++)
        {
            var cl = _compositeLayers[i];
            if (!cl.Visible) continue;
            if (cl.BehindActive) backLayers.Add((cl.Renderer, cl.Rig));
            else frontLayers.Add((cl.Renderer, cl.Rig));
            widgetCompositeLayers.Add((cl.Renderer, cl.Rig, cl.BehindActive, cl.IsBroken));
        }

        if (IsWidgetPreviewActive)
            EnsureWidgetPlacementUpToDate();

        int[] autoIkOverlayChain = Array.Empty<int>();
        int autoIkEffectorIndex = -1;
        if (!IsReadOnlyPreview && _rigState != null && IsAutoIkActiveForDrag)
        {
            if (_isDraggingIkChain && _dragIkChain.Length > 0 && _dragBoneIndex >= 0)
            {
                autoIkOverlayChain = _dragIkChain;
                autoIkEffectorIndex = _dragBoneIndex;
            }
            else if (_options.SelectedBoneIndex >= 0 && _options.SelectedBoneIndex < _rigState.Bones.Length)
            {
                autoIkEffectorIndex = _options.SelectedBoneIndex;
                autoIkOverlayChain = ChainIkSolver.CollectChain(_rigState, autoIkEffectorIndex, _autoIkChainLength, includeRoot: false);
            }
        }

        var effectiveTool = IsReadOnlyPreview ? ViewportTool.Select : _activeTool;
        var effectiveGhostAnim = IsReadOnlyPreview ? null : _ghostAnimation;
        var effectiveCompareMode = IsReadOnlyPreview ? ViewportCompareMode.Off : _compareMode;

        context.Custom(new ViewportDrawOperation(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            _renderer,
            _rigState,
            _vanillaRenderer,
            _vanillaRigState,
            effectiveCompareMode,
            _compareSplitRatio,
            backLayers,
            frontLayers,
            widgetCompositeLayers,
            IsWidgetPreviewActive,
            _widgetState,
            _widgetCommonAssets,
            _cachedPlatePlacement,
            _widgetPrimaryIsBroken,
            _hoveredWidgetField,
            _editingWidgetField,
            _options,
            _backgroundMode,
            _cameraX,
            _cameraY,
            _zoom,
            _editorMode,
            ImageHandle(),
            effectiveTool,
            GizmoSpace,
            IsReadOnlyPreview ? GizmoHandle.None : (_isDraggingGizmo ? _activeHandle : _hoveredHandle),
            IsReadOnlyPreview ? null : _dragHudText,
            effectiveGhostAnim,
            _ghostTime,
            _weightBrushRadiusPx,
            _weightBrushMode,
            _weightVertexSlot == GetActiveSelectedMesh().Slot?.Data ? _weightVertex : -1,
            HoveredVertex(),
            _lastHoverPointer,
            !IsReadOnlyPreview && _isCreatingBone,
            _createStartWx, _createStartWy, _createCurWx, _createCurWy,
            autoIkOverlayChain,
            autoIkEffectorIndex,
            !IsReadOnlyPreview && _isDraggingIkChain,
            _dragIkTargetWx, _dragIkTargetWy,
            _autoIkTolerance,
            IsReadOnlyPreview || _isDraggingGizmo ? -1 : _hoveredSlotIndex,
            IsReadOnlyPreview ? Array.Empty<int>() : _selectedSlotIndices,
            !IsReadOnlyPreview && _isDraggingMultiLayers,
            _multiDragLivePivotX, _multiDragLivePivotY,
            OnMetricsUpdated));
        DrawRulers(context);
        DrawTape(context);
    }

    private void OnMetricsUpdated(RenderMetrics metrics)
    {
        LastMetrics = metrics;
        _frameCounter++;
        double elapsed = _fpsSw.Elapsed.TotalSeconds;
        if (elapsed >= 0.4)
        {
            CurrentFps = _frameCounter / elapsed;
            _frameCounter = 0;
            _fpsSw.Restart();
        }
        if (_hudThrottleSw.ElapsedMilliseconds >= 250)
        {
            _hudThrottleSw.Restart();
            FrameRendered?.Invoke(metrics, _zoom, CurrentFps);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (e.Root is Interactive window)
        {
            window.RemoveHandler(KeyDownEvent, OnTapeKey);
            window.RemoveHandler(KeyUpEvent, OnTapeKey);
        }
        _renderer.Dispose();
        _vanillaRenderer.Dispose();
        foreach (var l in _compositeLayers) l.Renderer.Dispose();
        _compositeLayers.Clear();
    }

    private sealed class ViewportDrawOperation : ICustomDrawOperation
    {
        private readonly SkiaRigRenderer _renderer;
        private readonly RigState? _rig;
        private readonly SkiaRigRenderer _vanillaRenderer;
        private readonly RigState? _vanillaRig;
        private readonly ViewportCompareMode _compareMode;
        private readonly float _compareSplitRatio;
        private readonly System.Collections.Generic.List<(SkiaRigRenderer Renderer, RigState Rig)> _backLayers;
        private readonly System.Collections.Generic.List<(SkiaRigRenderer Renderer, RigState Rig)> _frontLayers;
        private readonly System.Collections.Generic.List<(SkiaRigRenderer Renderer, RigState Rig, bool BehindActive, bool IsBroken)> _widgetCompositeLayers;
        private readonly bool _widgetPreviewActive;
        private readonly NameplateWidgetState? _widgetState;
        private readonly NameplateWidgetCommonAssets? _widgetCommonAssets;
        private readonly NameplateRigPlacement _platePlacement;
        private readonly bool _primaryIsBroken;
        private readonly NameplateWidgetTextField _hoveredWidgetField;
        private readonly NameplateWidgetTextField _editingWidgetField;
        private readonly RigRenderOptions _options;
        private readonly ViewportBackgroundMode _bgMode;
        private readonly float _camX, _camY, _zoom;
        private readonly EditorMode _editorMode;
        private readonly BoneState? _imageHandle;
        private readonly ViewportTool _tool;
        private readonly TransformSpace _space;
        private readonly GizmoHandle _highlightHandle;
        private readonly string? _dragHudText;
        private readonly AnimationData? _ghostAnim;
        private readonly float _ghostTime;
        private readonly float _brushRadiusPx;
        private readonly WeightBrushMode _brushMode;
        private readonly int _weightVertex;
        private readonly int _hoveredVertex;
        private readonly Point _hoverPtr;
        private readonly bool _isCreatingBone;
        private readonly float _cbX0, _cbY0, _cbX1, _cbY1;
        private readonly int[] _autoIkChain;
        private readonly int _autoIkEffectorIndex;
        private readonly bool _isDraggingIk;
        private readonly float _ikTargetWx, _ikTargetWy;
        private readonly float _ikTolerance;
        private readonly int _hoveredSlotIndex;
        private readonly int[] _selectedSlotIndices;
        private readonly bool _isDraggingMulti;
        private readonly float _multiPivotWx, _multiPivotWy;
        private readonly Action<RenderMetrics> _metricsCallback;

        public Rect Bounds { get; }

        public ViewportDrawOperation(
            Rect bounds,
            SkiaRigRenderer renderer,
            RigState? rig,
            SkiaRigRenderer vanillaRenderer,
            RigState? vanillaRig,
            ViewportCompareMode compareMode,
            float compareSplitRatio,
            System.Collections.Generic.List<(SkiaRigRenderer Renderer, RigState Rig)> backLayers,
            System.Collections.Generic.List<(SkiaRigRenderer Renderer, RigState Rig)> frontLayers,
            System.Collections.Generic.List<(SkiaRigRenderer Renderer, RigState Rig, bool BehindActive, bool IsBroken)> widgetCompositeLayers,
            bool widgetPreviewActive,
            NameplateWidgetState? widgetState,
            NameplateWidgetCommonAssets? widgetCommonAssets,
            NameplateRigPlacement platePlacement,
            bool primaryIsBroken,
            NameplateWidgetTextField hoveredWidgetField,
            NameplateWidgetTextField editingWidgetField,
            RigRenderOptions options,
            ViewportBackgroundMode bgMode,
            float camX, float camY, float zoom,
            EditorMode editorMode,
            BoneState? imageHandle,
            ViewportTool tool,
            TransformSpace space,
            GizmoHandle highlightHandle,
            string? dragHudText,
            AnimationData? ghostAnim,
            float ghostTime,
            float brushRadiusPx,
            WeightBrushMode brushMode,
            int weightVertex,
            int hoveredVertex,
            Point hoverPtr,
            bool isCreatingBone,
            float cbX0, float cbY0, float cbX1, float cbY1,
            int[] autoIkChain,
            int autoIkEffectorIndex,
            bool isDraggingIk,
            float ikTargetWx, float ikTargetWy,
            float ikTolerance,
            int hoveredSlotIndex,
            int[] selectedSlotIndices,
            bool isDraggingMulti,
            float multiPivotWx, float multiPivotWy,
            Action<RenderMetrics> metricsCallback)
        {
            Bounds = bounds;
            _renderer = renderer;
            _rig = rig;
            _vanillaRenderer = vanillaRenderer;
            _vanillaRig = vanillaRig;
            _compareMode = compareMode;
            _compareSplitRatio = compareSplitRatio;
            _backLayers = backLayers;
            _frontLayers = frontLayers;
            _widgetCompositeLayers = widgetCompositeLayers;
            _widgetPreviewActive = widgetPreviewActive;
            _widgetState = widgetState;
            _widgetCommonAssets = widgetCommonAssets;
            _platePlacement = platePlacement;
            _primaryIsBroken = primaryIsBroken;
            _hoveredWidgetField = hoveredWidgetField;
            _editingWidgetField = editingWidgetField;
            _options = options;
            _bgMode = bgMode;
            _camX = camX;
            _camY = camY;
            _zoom = zoom;
            _editorMode = editorMode;
            _imageHandle = imageHandle;
            _tool = tool;
            _space = space;
            _highlightHandle = highlightHandle;
            _dragHudText = dragHudText;
            _ghostAnim = ghostAnim;
            _ghostTime = ghostTime;
            _brushRadiusPx = brushRadiusPx;
            _brushMode = brushMode;
            _weightVertex = weightVertex;
            _hoveredVertex = hoveredVertex;
            _hoverPtr = hoverPtr;
            _isCreatingBone = isCreatingBone;
            _cbX0 = cbX0; _cbY0 = cbY0; _cbX1 = cbX1; _cbY1 = cbY1;
            _autoIkChain = autoIkChain;
            _autoIkEffectorIndex = autoIkEffectorIndex;
            _isDraggingIk = isDraggingIk;
            _ikTargetWx = ikTargetWx;
            _ikTargetWy = ikTargetWy;
            _ikTolerance = ikTolerance;
            _hoveredSlotIndex = hoveredSlotIndex;
            _selectedSlotIndices = selectedSlotIndices;
            _isDraggingMulti = isDraggingMulti;
            _multiPivotWx = multiPivotWx;
            _multiPivotWy = multiPivotWy;
            _metricsCallback = metricsCallback;
        }

        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => Bounds.Contains(p);

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature == null) return;

            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            float w = (float)Bounds.Width;
            float h = (float)Bounds.Height;

            canvas.Save();
            canvas.ClipRect(new SKRect(0, 0, w, h));
            DrawBackground(canvas, w, h, _bgMode);

            if (_rig != null)
            {
                if (_widgetPreviewActive && _widgetState != null && _widgetCommonAssets != null)
                {
                    var wMetrics = NameplateWidgetRenderer.RenderInViewport(
                        canvas, w, h, _camX, _camY, _zoom,
                        _renderer, _rig, _platePlacement, _primaryIsBroken,
                        _widgetCompositeLayers.Count > 0 ? _widgetCompositeLayers : null,
                        _options, _widgetState, _widgetCommonAssets,
                        hoveredField: _hoveredWidgetField,
                        editingField: _editingWidgetField);
                    _metricsCallback(wMetrics);
                }
                else
                {
                // 3D Composite Background Layers (behind the active edited layer)
                if (_backLayers.Count > 0)
                {
                    var layerOpts = new RigRenderOptions
                    {
                        ShowImages = _options.ShowImages,
                        ShowBones = false,
                        ShowMeshWireframe = false,
                        ShowClippingMasks = false,
                        ShowNameplateFrame = false,
                        ClipToNameplateCutout = _options.ClipToNameplateCutout,
                        UseClipping = _options.UseClipping,
                        DisableConstraints = _options.DisableConstraints,
                        SilhouetteMode = _options.SilhouetteMode,
                        FlipX = _options.FlipX
                    };
                    for (int i = 0; i < _backLayers.Count; i++)
                        _backLayers[i].Renderer.Render(canvas, _backLayers[i].Rig, w, h, _camX, _camY, _zoom, layerOpts);
                }

                RenderMetrics metrics;
                if (_compareMode == ViewportCompareMode.SplitWipe && _vanillaRig != null)
                {
                    float splitX = w * _compareSplitRatio;
                    var vanillaOpts = new RigRenderOptions
                    {
                        ShowImages = _options.ShowImages,
                        ShowBones = _options.ShowBones,
                        ShowMeshWireframe = _options.ShowMeshWireframe,
                        ShowClippingMasks = _options.ShowClippingMasks,
                        ShowNameplateFrame = _options.ShowNameplateFrame,
                        UseClipping = _options.UseClipping,
                        DisableConstraints = _options.DisableConstraints,
                        SilhouetteMode = _options.SilhouetteMode,
                        FlipX = _options.FlipX
                    };

                    // Left half: Vanilla
                    canvas.Save();
                    canvas.ClipRect(new SKRect(0, 0, splitX, h));
                    _vanillaRenderer.Render(canvas, _vanillaRig, w, h, _camX, _camY, _zoom, vanillaOpts);
                    canvas.Restore();

                    // Right half: Edited
                    canvas.Save();
                    canvas.ClipRect(new SKRect(splitX, 0, w, h));
                    if (_options.GhostingEnabled && _ghostAnim != null)
                        _renderer.RenderGhosting(canvas, _rig, _ghostAnim, _ghostTime, w, h, _camX, _camY, _zoom, _options);
                    metrics = _renderer.Render(canvas, _rig, w, h, _camX, _camY, _zoom, _options);
                    canvas.Restore();

                    DrawSplitCompareDivider(canvas, w, h, splitX);
                }
                else if (_compareMode == ViewportCompareMode.OnionDiff && _vanillaRig != null)
                {
                    var vanillaOpts = new RigRenderOptions
                    {
                        ShowImages = _options.ShowImages,
                        ShowBones = false,
                        UseClipping = _options.UseClipping,
                        DisableConstraints = _options.DisableConstraints,
                        FlipX = _options.FlipX
                    };
                    using var onionLayer = new SKPaint
                    {
                        Color = new SKColor(255, 255, 255, 115),
                        ColorFilter = SKColorFilter.CreateBlendMode(new SKColor(244, 114, 182, 160), SKBlendMode.Modulate)
                    };
                    canvas.SaveLayer(onionLayer);
                    _vanillaRenderer.Render(canvas, _vanillaRig, w, h, _camX, _camY, _zoom, vanillaOpts);
                    canvas.Restore();

                    if (_options.GhostingEnabled && _ghostAnim != null)
                        _renderer.RenderGhosting(canvas, _rig, _ghostAnim, _ghostTime, w, h, _camX, _camY, _zoom, _options);
                    metrics = _renderer.Render(canvas, _rig, w, h, _camX, _camY, _zoom, _options);

                    DrawOnionCompareBadge(canvas, w);
                }
                else
                {
                    if (_options.GhostingEnabled && _ghostAnim != null)
                        _renderer.RenderGhosting(canvas, _rig, _ghostAnim, _ghostTime, w, h, _camX, _camY, _zoom, _options);
                    metrics = _renderer.Render(canvas, _rig, w, h, _camX, _camY, _zoom, _options);
                }

                // 3D Composite Foreground Layers (in front of the active edited layer)
                if (_frontLayers.Count > 0)
                {
                    var layerOpts = new RigRenderOptions
                    {
                        ShowImages = _options.ShowImages,
                        ShowBones = false,
                        ShowMeshWireframe = false,
                        ShowClippingMasks = false,
                        ShowNameplateFrame = false,
                        ClipToNameplateCutout = _options.ClipToNameplateCutout,
                        UseClipping = _options.UseClipping,
                        DisableConstraints = _options.DisableConstraints,
                        SilhouetteMode = _options.SilhouetteMode,
                        FlipX = _options.FlipX
                    };
                    for (int i = 0; i < _frontLayers.Count; i++)
                        _frontLayers[i].Renderer.Render(canvas, _frontLayers[i].Rig, w, h, _camX, _camY, _zoom, layerOpts);
                }

                _metricsCallback(metrics);
                }

                if (_tool is ViewportTool.EditMesh or ViewportTool.Weights)
                    DrawMeshAndWeightOverlay(canvas, w, h);
                else
                    DrawSelectedSlotHighlight(canvas, w, h);

                if (_isCreatingBone)
                    DrawCreateBonePreview(canvas, w, h);

                if (_autoIkChain.Length > 0 && _autoIkEffectorIndex >= 0)
                    DrawAutoIkChainOverlay(canvas, w, h);

                DrawSelectedBoneGizmo(canvas, w, h);
            }
            else
            {
                DrawEmptyPlaceholder(canvas, w, h);
            }

            // Subtle Rig Mode border tint so user always knows they are editing Bind Pose
            if (_rig != null && _editorMode == EditorMode.Rig)
            {
                using var modeBorder = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    Color = new SKColor(56, 189, 248, 130),
                    StrokeWidth = 3f
                };
                canvas.DrawRect(1.5f, 1.5f, w - 3f, h - 3f, modeBorder);
            }

            canvas.Restore();
        }

        private static void DrawSplitCompareDivider(SKCanvas canvas, float w, float h, float splitX)
        {
            using var linePaint = new SKPaint { Color = new SKColor(56, 189, 248, 235), StrokeWidth = 2f, IsAntialias = true };
            canvas.DrawLine(splitX, 0, splitX, h, linePaint);

            // Center draggable pill grip
            float cy = h * 0.5f;
            var grip = new SKRect(splitX - 11f, cy - 22f, splitX + 11f, cy + 22f);
            using var gripFill = new SKPaint { Color = ThemeColors.Neutral(15, 23, 42, 235), IsAntialias = true };
            using var gripStroke = new SKPaint { Color = new SKColor(56, 189, 248), Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, IsAntialias = true };
            canvas.DrawRoundRect(grip, 8f, 8f, gripFill);
            canvas.DrawRoundRect(grip, 8f, 8f, gripStroke);
            using var arrowPaint = new SKPaint { Color = ThemeColors.Neutral(226, 232, 240), StrokeWidth = 1.6f, IsAntialias = true };
            canvas.DrawLine(splitX - 4f, cy - 5f, splitX - 7f, cy, arrowPaint);
            canvas.DrawLine(splitX - 7f, cy, splitX - 4f, cy + 5f, arrowPaint);
            canvas.DrawLine(splitX + 4f, cy - 5f, splitX + 7f, cy, arrowPaint);
            canvas.DrawLine(splitX + 7f, cy, splitX + 4f, cy + 5f, arrowPaint);

            // VANILLA / EDITED corner labels near the divider
            using var tagBg = new SKPaint { Color = ThemeColors.Neutral(15, 20, 30, 215), IsAntialias = true };
            using var txtVan = new SKPaint { Color = new SKColor(244, 114, 182), TextSize = 10.5f, IsAntialias = true, FakeBoldText = true };
            using var txtEd = new SKPaint { Color = new SKColor(56, 189, 248), TextSize = 10.5f, IsAntialias = true, FakeBoldText = true };

            if (splitX > 72f)
            {
                var rL = new SKRect(splitX - 68f, h - 34f, splitX - 8f, h - 14f);
                canvas.DrawRoundRect(rL, 4f, 4f, tagBg);
                canvas.DrawText("VANILLA", rL.Left + 8f, rL.Top + 13.5f, txtVan);
            }
            if (w - splitX > 72f)
            {
                var rR = new SKRect(splitX + 8f, h - 34f, splitX + 64f, h - 14f);
                canvas.DrawRoundRect(rR, 4f, 4f, tagBg);
                canvas.DrawText("EDITED", rR.Left + 8f, rR.Top + 13.5f, txtEd);
            }
        }

        private static void DrawOnionCompareBadge(SKCanvas canvas, float w)
        {
            const string lbl = "ONION COMPARE · Pink = Vanilla · Full = Edited";
            using var txt = new SKPaint { Color = new SKColor(244, 114, 182), TextSize = 11f, IsAntialias = true };
            float tw = txt.MeasureText(lbl);
            var r = new SKRect(w * 0.5f - tw * 0.5f - 10f, 14f, w * 0.5f + tw * 0.5f + 10f, 36f);
            using var bg = new SKPaint { Color = ThemeColors.Neutral(15, 20, 30, 220), IsAntialias = true };
            using var border = new SKPaint { Color = new SKColor(244, 114, 182, 165), Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f, IsAntialias = true };
            canvas.DrawRoundRect(r, 6f, 6f, bg);
            canvas.DrawRoundRect(r, 6f, 6f, border);
            canvas.DrawText(lbl, r.Left + 10f, r.Top + 14.5f, txt);
        }

        private void DrawSelectedBoneGizmo(SKCanvas canvas, float vw, float vh)
        {
            if (_rig == null) return;

            bool isMulti = false;
            float ox = 0f, oy = 0f;
            BoneState? singleBone = null;
            System.Collections.Generic.List<int>? multiBones = null;

            if (_imageHandle == null && _selectedSlotIndices.Length > 1 &&
                _tool is not (ViewportTool.EditMesh or ViewportTool.Weights or ViewportTool.CreateBone))
            {
                multiBones = MultiLayerTransformHelper.CollectTargetBoneIndices(_rig, _selectedSlotIndices);
                if (multiBones.Count > 0)
                {
                    float mx, my;
                    if (_isDraggingMulti)
                    {
                        mx = _multiPivotWx;
                        my = _multiPivotWy;
                        isMulti = true;
                    }
                    else if (MultiLayerTransformHelper.TryComputeMedianAnchorWorld(_rig, _selectedSlotIndices, out mx, out my))
                    {
                        isMulti = true;
                    }
                    else
                    {
                        mx = 0f; my = 0f;
                    }

                    if (isMulti)
                    {
                        ox = vw * 0.5f + _camX + (_options.FlipX ? -_zoom : _zoom) * mx;
                        oy = vh * 0.5f + _camY - _zoom * my;
                    }
                }
            }

            if (!isMulti)
            {
                int sel = _options.SelectedBoneIndex;
                if (_imageHandle == null && (sel < 0 || sel >= _rig.Bones.Length)) return;

                singleBone = _imageHandle ?? _rig.Bones[sel];
                ox = vw * 0.5f + _camX + (_options.FlipX ? -_zoom : _zoom) * singleBone.WorldX;
                oy = vh * 0.5f + _camY - _zoom * singleBone.WorldY;
            }

            using var pivotFill = new SKPaint { Color = new SKColor(251, 191, 36, 230), IsAntialias = true };
            using var pivotStroke = new SKPaint { Color = ThemeColors.Neutral(15, 23, 42, 230), Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true };

            if (isMulti && multiBones != null)
            {
                // Draw subtle dashed guide lines connecting the Median Anchor to each targeted bone pivot
                using var linkPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    Color = new SKColor(56, 189, 248, 125),
                    StrokeWidth = 1.2f,
                    IsAntialias = true,
                    PathEffect = SKPathEffect.CreateDash(new[] { 4f, 4f }, 0f)
                };
                using var subDotFill = new SKPaint { Color = new SKColor(56, 189, 248, 210), IsAntialias = true };
                for (int i = 0; i < multiBones.Count; i++)
                {
                    int bIdx = multiBones[i];
                    if (bIdx < 0 || bIdx >= _rig.Bones.Length) continue;
                    var mb = _rig.Bones[bIdx];
                    float bx = vw * 0.5f + _camX + (_options.FlipX ? -_zoom : _zoom) * mb.WorldX;
                    float by = vh * 0.5f + _camY - _zoom * mb.WorldY;
                    canvas.DrawLine(ox, oy, bx, by, linkPaint);
                    canvas.DrawCircle(bx, by, 3.2f, subDotFill);
                    canvas.DrawCircle(bx, by, 3.2f, pivotStroke);
                }

                // Draw distinct Median Anchor reticle (cyan diamond + amber center dot)
                using var diamondPath = new SKPath();
                const float dr = 9f;
                diamondPath.MoveTo(ox, oy - dr);
                diamondPath.LineTo(ox + dr, oy);
                diamondPath.LineTo(ox, oy + dr);
                diamondPath.LineTo(ox - dr, oy);
                diamondPath.Close();
                using var medianStroke = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    Color = new SKColor(56, 189, 248, 235),
                    StrokeWidth = 1.8f,
                    IsAntialias = true
                };
                canvas.DrawPath(diamondPath, medianStroke);
                canvas.DrawCircle(ox, oy, 4f, pivotFill);
                canvas.DrawCircle(ox, oy, 4f, pivotStroke);
            }
            else
            {
                canvas.DrawCircle(ox, oy, 5f, pivotFill);
                canvas.DrawCircle(ox, oy, 5f, pivotStroke);
            }

            if (_tool is ViewportTool.Select or ViewportTool.EditMesh or ViewportTool.Weights or ViewportTool.CreateBone or ViewportTool.Measure)
            {
                if (isMulti)
                {
                    string lbl = $"Median · {_selectedSlotIndices.Length} layers";
                    using var tp = new SKPaint { Color = new SKColor(125, 211, 252), TextSize = 10.5f, IsAntialias = true, Typeface = SKTypeface.FromFamilyName("Segoe UI") };
                    float tw = tp.MeasureText(lbl);
                    var r = new SKRect(ox + 14, oy - 22, ox + 26 + tw, oy - 4);
                    using var bg = new SKPaint { Color = ThemeColors.Neutral(15, 23, 42, 220), IsAntialias = true };
                    using var bd = new SKPaint { Color = new SKColor(56, 189, 248, 160), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
                    canvas.DrawRoundRect(r, 4, 4, bg);
                    canvas.DrawRoundRect(r, 4, 4, bd);
                    canvas.DrawText(lbl, ox + 20, oy - 9.5f, tp);
                }
                return;
            }

            // Compute screen-space axis unit vectors (World axes for multi-layer median anchor)
            float axW = 1, ayW = 0, bxW = 0, byW = 1;
            if (!isMulti && singleBone != null)
            {
                if (_space == TransformSpace.Local)
                {
                    Normalize(singleBone.A, singleBone.C, out axW, out ayW, 1, 0);
                    Normalize(singleBone.B, singleBone.D, out bxW, out byW, 0, 1);
                }
                else if (_space == TransformSpace.Parent && singleBone.Parent != null)
                {
                    Normalize(singleBone.Parent.A, singleBone.Parent.C, out axW, out ayW, 1, 0);
                    Normalize(singleBone.Parent.B, singleBone.Parent.D, out bxW, out byW, 0, 1);
                }
            }

            float uxX = _options.FlipX ? -axW : axW, uxY = -ayW;
            Normalize(uxX, uxY, out uxX, out uxY, 1, 0);
            float uyX = _options.FlipX ? -bxW : bxW, uyY = -byW;
            Normalize(uyX, uyY, out uyX, out uyY, 0, -1);

            if (_tool is ViewportTool.Rotate or ViewportTool.Transform)
            {
                float r = RingRadius(_tool);
                bool hot = _highlightHandle == GizmoHandle.RotateRing;
                using var ringPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    Color = hot ? new SKColor(251, 191, 36, 255) : new SKColor(56, 189, 248, 220),
                    StrokeWidth = hot ? 3.5f : 2.2f,
                    IsAntialias = true
                };
                canvas.DrawCircle(ox, oy, r, ringPaint);

                // Orientation tick along bone's X axis (or world +X for multi-layer median anchor)
                float bDirX = 1f, bDirY = 0f;
                if (!isMulti && singleBone != null)
                    Normalize(singleBone.A, singleBone.C, out bDirX, out bDirY, 1, 0);
                float bxS = _options.FlipX ? -bDirX : bDirX, byS = -bDirY;
                Normalize(bxS, byS, out bxS, out byS, 1, 0);
                if (_tool == ViewportTool.Rotate) canvas.DrawLine(ox, oy, ox + bxS * r, oy + byS * r, ringPaint);
                canvas.DrawCircle(ox + bxS * r, oy + byS * r, 5f, pivotFill);
            }
            if (_tool != ViewportTool.Rotate)
            {
                float armLen = ArmLength(_tool);
                bool hotX = _highlightHandle == GizmoHandle.AxisX;
                bool hotY = _highlightHandle == GizmoHandle.AxisY;
                bool hotFree = _highlightHandle == GizmoHandle.Free;

                using var xPaint = new SKPaint
                {
                    Color = hotX ? new SKColor(255, 225, 100) : new SKColor(248, 113, 113),
                    StrokeWidth = hotX ? 3.5f : 2.5f,
                    IsAntialias = true
                };
                using var yPaint = new SKPaint
                {
                    Color = hotY ? new SKColor(255, 225, 100) : new SKColor(74, 222, 128),
                    StrokeWidth = hotY ? 3.5f : 2.5f,
                    IsAntialias = true
                };

                float exX = ox + uxX * armLen, exY = oy + uxY * armLen;
                float eyX = ox + uyX * armLen, eyY = oy + uyY * armLen;

                canvas.DrawLine(ox, oy, exX, exY, xPaint);
                canvas.DrawLine(ox, oy, eyX, eyY, yPaint);

                if (_tool is ViewportTool.Translate or ViewportTool.Transform)
                {
                    DrawArrowHead(canvas, exX, exY, uxX, uxY, xPaint);
                    DrawArrowHead(canvas, eyX, eyY, uyX, uyY, yPaint);
                }
                else
                {
                    // Square/diamond tips for Scale & Shear
                    canvas.DrawRect(exX - 5, exY - 5, 10, 10, xPaint);
                    canvas.DrawRect(eyX - 5, eyY - 5, 10, 10, yPaint);
                }

                // Center free-move handle
                using var centerFill = new SKPaint
                {
                    Color = hotFree ? new SKColor(251, 191, 36, 220) : new SKColor(56, 189, 248, 140),
                    IsAntialias = true
                };
                canvas.DrawRect(ox - 8, oy - 8, 16, 16, centerFill);
                canvas.DrawRect(ox - 8, oy - 8, 16, 16, pivotStroke);

                if (_tool == ViewportTool.Transform)
                {
                    void ScaleBox(float dx, float dy, GizmoHandle handle, SKColor color)
                    {
                        bool hot = _highlightHandle == handle;
                        float half = hot ? 6.5f : 5f;
                        using var fill = new SKPaint { Color = hot ? new SKColor(255, 225, 100) : color, IsAntialias = true };
                        canvas.DrawRect(ox + dx - half, oy + dy - half, half * 2, half * 2, fill);
                        canvas.DrawRect(ox + dx - half, oy + dy - half, half * 2, half * 2, pivotStroke);
                    }
                    var even = ScaleFreeBox(new SKPoint(uxX, uxY), new SKPoint(uyX, uyY));
                    ScaleBox(even.X, even.Y, GizmoHandle.ScaleFree, new SKColor(56, 189, 248));
                    ScaleBox(uxX * ScaleBoxDistance, uxY * ScaleBoxDistance, GizmoHandle.ScaleX, new SKColor(248, 113, 113));
                    ScaleBox(uyX * ScaleBoxDistance, uyY * ScaleBoxDistance, GizmoHandle.ScaleY, new SKColor(74, 222, 128));
                }
            }

            // Live drag readout pill next to bone pivot
            if (!string.IsNullOrEmpty(_dragHudText))
            {
                using var textPaint = new SKPaint
                {
                    Color = SKColors.White,
                    TextSize = 12f,
                    IsAntialias = true,
                    Typeface = SKTypeface.FromFamilyName("Consolas")
                };
                float tw = textPaint.MeasureText(_dragHudText);
                var bgRect = new SKRect(ox + 16, oy - 34, ox + 30 + tw, oy - 12);
                using var bgPaint = new SKPaint { Color = ThemeColors.Neutral(15, 23, 42, 225), IsAntialias = true };
                canvas.DrawRoundRect(bgRect, 5, 5, bgPaint);
                canvas.DrawText(_dragHudText, ox + 23, oy - 19, textPaint);
            }
        }

        private static void DrawArrowHead(SKCanvas canvas, float tipX, float tipY, float dx, float dy, SKPaint paint)
        {
            float px = -dy, py = dx;
            using var path = new SKPath();
            path.MoveTo(tipX + dx * 6, tipY + dy * 6);
            path.LineTo(tipX - dx * 6 + px * 5, tipY - dy * 6 + py * 5);
            path.LineTo(tipX - dx * 6 - px * 5, tipY - dy * 6 - py * 5);
            path.Close();
            using var fill = new SKPaint { Color = paint.Color, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.DrawPath(path, fill);
        }

        private SKPoint W2S(float wx, float wy, float vw, float vh) => new(
            vw * 0.5f + _camX + (_options.FlipX ? -_zoom : _zoom) * wx,
            vh * 0.5f + _camY - _zoom * wy);

        private void DrawSelectedSlotHighlight(SKCanvas canvas, float vw, float vh)
        {
            if (_rig == null) return;

            int primaryIdx = _options.SelectedSlotIndex;
            bool drewPrimary = false;

            // 1. Draw extra multi-selected slot outlines (subtle, no overlapping badges)
            if (_selectedSlotIndices.Length > 1)
            {
                for (int i = 0; i < _selectedSlotIndices.Length; i++)
                {
                    int idx = _selectedSlotIndices[i];
                    if (idx == primaryIdx || idx == _hoveredSlotIndex) continue;
                    DrawSlotHighlight(canvas, vw, vh, idx, isHover: false, showHandlesAndBadge: false);
                }
            }

            // 2. Draw primary selected slot outline (with corner handles & badge unless hovered overrides)
            if (primaryIdx >= 0 && primaryIdx < _rig.Slots.Length)
            {
                bool hoveredSame = _hoveredSlotIndex == primaryIdx;
                DrawSlotHighlight(canvas, vw, vh, primaryIdx, isHover: hoveredSame, showHandlesAndBadge: true);
                drewPrimary = true;
            }

            // 3. Draw live amber hover preview of the layer under the mouse, in the Layers panel or in the viewport
            if (_hoveredSlotIndex >= 0 && _hoveredSlotIndex < _rig.Slots.Length && (!drewPrimary || _hoveredSlotIndex != primaryIdx))
            {
                DrawSlotHighlight(canvas, vw, vh, _hoveredSlotIndex, isHover: true, showHandlesAndBadge: true);
            }
        }

        private void DrawSlotHighlight(SKCanvas canvas, float vw, float vh, int sIdx, bool isHover, bool showHandlesAndBadge)
        {
            if (_rig == null || sIdx < 0 || sIdx >= _rig.Slots.Length) return;

            var slot = _rig.Slots[sIdx];
            var att = slot.Attachment ?? slot.SetupAttachment;
            if (att == null) return;

            bool isHidden = !slot.Visible || slot.Color.A <= 0.01f || slot.Attachment == null;
            bool isMask = att is ClippingAttachment;
            SKColor accent, fillCol;
            if (isHover && !isMask)
            {
                accent = new SKColor(251, 191, 36, (byte)(isHidden ? 175 : 245));
                fillCol = new SKColor(251, 191, 36, (byte)(isHidden ? 14 : 26));
            }
            else if (isMask)
            {
                accent = new SKColor(192, 132, 252, (byte)(isHidden ? 150 : 240));
                fillCol = new SKColor(192, 132, 252, (byte)(isHidden ? 14 : 28));
            }
            else
            {
                accent = new SKColor(56, 189, 248, (byte)(isHidden ? 150 : 240));
                fillCol = new SKColor(56, 189, 248, (byte)(isHidden ? 14 : 28));
            }

            using var fillPath = new SKPath { FillType = SKPathFillType.Winding };
            using var outlinePath = new SKPath();
            SKPoint[]? cornerHandles = null;
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;

            void TrackPt(SKPoint p)
            {
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }

            if (att is RegionAttachment reg)
            {
                Span<float> world = stackalloc float[8];
                RigEvaluator.ComputeRegionWorldVertices(reg, slot.Bone, world);
                cornerHandles = new SKPoint[4];
                for (int i = 0; i < 4; i++)
                {
                    var p = W2S(world[i * 2], world[i * 2 + 1], vw, vh);
                    cornerHandles[i] = p;
                    TrackPt(p);
                }
                fillPath.MoveTo(cornerHandles[0]);
                fillPath.LineTo(cornerHandles[1]);
                fillPath.LineTo(cornerHandles[2]);
                fillPath.LineTo(cornerHandles[3]);
                fillPath.Close();
                outlinePath.AddPath(fillPath);
            }
            else if (att is MeshAttachment mesh)
            {
                var world = MeshEditor.ComputeWorldVertices(_rig, slot, mesh);
                int vCount = world.Length / 2;
                if (vCount < 3) return;
                var pts = new SKPoint[vCount];
                for (int i = 0; i < vCount; i++)
                {
                    pts[i] = W2S(world[i * 2], world[i * 2 + 1], vw, vh);
                    TrackPt(pts[i]);
                }

                var tris = mesh.Triangles;
                for (int i = 0; i + 2 < tris.Length; i += 3)
                {
                    int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                    if (a < vCount && b < vCount && c < vCount)
                    {
                        fillPath.MoveTo(pts[a]);
                        fillPath.LineTo(pts[b]);
                        fillPath.LineTo(pts[c]);
                        fillPath.Close();
                    }
                }

                int hull = Math.Clamp(mesh.HullLength, 0, vCount);
                if (hull >= 3)
                {
                    outlinePath.MoveTo(pts[0]);
                    for (int i = 1; i < hull; i++)
                        outlinePath.LineTo(pts[i]);
                    outlinePath.Close();
                }
                else
                {
                    outlinePath.AddRect(new SKRect(minX, minY, maxX, maxY));
                }
            }
            else if (att is ClippingAttachment clip)
            {
                int wLen = clip.VertexData.WorldVerticesLength;
                int vCount = wLen / 2;
                if (vCount < 3) return;
                var world = new float[wLen];
                RigEvaluator.ComputeWorldVertices(_rig, clip, slot, world);
                for (int i = 0; i < vCount; i++)
                {
                    var p = W2S(world[i * 2], world[i * 2 + 1], vw, vh);
                    TrackPt(p);
                    if (i == 0) fillPath.MoveTo(p);
                    else fillPath.LineTo(p);
                }
                fillPath.Close();
                outlinePath.AddPath(fillPath);
            }
            else
            {
                return;
            }

            if (!float.IsFinite(minX)) return;

            // Soft tint over the highlighted sprite so it's unmistakable even in dense overlapping layers
            using var fillPaint = new SKPaint { Style = SKPaintStyle.Fill, Color = fillCol, IsAntialias = true };
            canvas.DrawPath(fillPath, fillPaint);

            // Outer dark contrast halo + crisp accent outline (dashed when hidden or clipping mask)
            using var haloPaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                Color = ThemeColors.Neutral(8, 12, 20, 175),
                StrokeWidth = 3.6f,
                StrokeJoin = SKStrokeJoin.Round,
                IsAntialias = true
            };
            using var strokePaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                Color = accent,
                StrokeWidth = 1.6f,
                StrokeJoin = SKStrokeJoin.Round,
                IsAntialias = true
            };
            if (isHidden || isMask)
            {
                using var dash = SKPathEffect.CreateDash(new[] { 6f, 4f }, 0f);
                strokePaint.PathEffect = dash;
                canvas.DrawPath(outlinePath, haloPaint);
                canvas.DrawPath(outlinePath, strokePaint);
            }
            else
            {
                canvas.DrawPath(outlinePath, haloPaint);
                canvas.DrawPath(outlinePath, strokePaint);
            }

            if (!showHandlesAndBadge) return;

            // Crisp corner handles on quad RegionAttachments
            if (cornerHandles != null)
            {
                using var hFill = new SKPaint { Style = SKPaintStyle.Fill, Color = ThemeColors.Neutral(241, 245, 249, 245), IsAntialias = true };
                using var hStroke = new SKPaint { Style = SKPaintStyle.Stroke, Color = accent, StrokeWidth = 1.4f, IsAntialias = true };
                for (int i = 0; i < cornerHandles.Length; i++)
                {
                    var r = new SKRect(cornerHandles[i].X - 2.6f, cornerHandles[i].Y - 2.6f, cornerHandles[i].X + 2.6f, cornerHandles[i].Y + 2.6f);
                    canvas.DrawRect(r, hFill);
                    canvas.DrawRect(r, hStroke);
                }
            }

            // Compact floating layer name badge clamped inside viewport bounds
            string tag = isHidden ? $"{slot.Data.Name} (hidden)" : slot.Data.Name;
            using var textPaint = new SKPaint
            {
                Color = isHover && !isMask
                    ? new SKColor(254, 243, 199)
                    : (isMask ? new SKColor(233, 213, 255) : new SKColor(224, 242, 254)),
                TextSize = 10.5f,
                IsAntialias = true,
                FakeBoldText = true
            };
            float tw = textPaint.MeasureText(tag);
            float padX = 6f;
            float pillW = tw + padX * 2f;
            float pillH = 18f;
            float px = Math.Clamp(minX, 8f, Math.Max(8f, vw - pillW - 8f));
            float py = minY - pillH - 6f;
            if (py < 8f) py = Math.Clamp(minY + 6f, 8f, Math.Max(8f, vh - pillH - 8f));

            var pill = new SKRect(px, py, px + pillW, py + pillH);
            using var pillBg = new SKPaint { Style = SKPaintStyle.Fill, Color = ThemeColors.Neutral(15, 20, 32, 225), IsAntialias = true };
            using var pillBorder = new SKPaint { Style = SKPaintStyle.Stroke, Color = accent.WithAlpha(185), StrokeWidth = 1f, IsAntialias = true };
            canvas.DrawRoundRect(pill, 4f, 4f, pillBg);
            canvas.DrawRoundRect(pill, 4f, 4f, pillBorder);
            canvas.DrawText(tag, px + padX, py + 12.8f, textPaint);
        }

        private void DrawMeshAndWeightOverlay(SKCanvas canvas, float vw, float vh)
        {
            if (_rig == null) return;
            int sIdx = _options.SelectedSlotIndex;
            SlotState? activeSlot = sIdx >= 0 && sIdx < _rig.Slots.Length ? _rig.Slots[sIdx] : null;
            MeshAttachment? activeMesh = activeSlot?.Attachment as MeshAttachment;

            // 0. Draw subtle outlines for all OTHER visible meshes so user sees what is clickable
            using var otherHullPaint = new SKPaint { Color = new SKColor(56, 189, 248, 65), StrokeWidth = 1f, IsAntialias = true };
            for (int d = 0; d < _rig.DrawOrder.Length; d++)
            {
                var otherSlot = _rig.DrawOrder[d];
                if (otherSlot == activeSlot || otherSlot.Color.A <= 0.01f || otherSlot.Attachment is not MeshAttachment otherMesh)
                    continue;
                var ow = MeshEditor.ComputeWorldVertices(_rig, otherSlot, otherMesh);
                int ov = ow.Length / 2;
                int ohull = Math.Clamp(otherMesh.HullLength, 0, ov);
                if (ohull >= 3)
                {
                    for (int i = 0; i < ohull; i++)
                    {
                        int ni = (i + 1) % ohull;
                        canvas.DrawLine(
                            W2S(ow[i * 2], ow[i * 2 + 1], vw, vh),
                            W2S(ow[ni * 2], ow[ni * 2 + 1], vw, vh),
                            otherHullPaint);
                    }
                }
            }

            // 1. Active mesh triangulation, hull, and vertex handles / weight pies
            if (activeSlot != null && activeMesh != null)
            {
                var world = MeshEditor.ComputeWorldVertices(_rig, activeSlot, activeMesh);
                int vCount = world.Length / 2;
                if (vCount > 0)
                {
                    var screenPts = new SKPoint[vCount];
                    for (int i = 0; i < vCount; i++)
                        screenPts[i] = W2S(world[i * 2], world[i * 2 + 1], vw, vh);

                    var table = _tool == ViewportTool.Weights ? WeightEditor.ExtractWeightTable(activeMesh, activeSlot.Bone.Data.Index) : null;
                    var bound = WeightEditor.GetBoundBoneIndices(activeMesh);
                    if (bound.Count == 0) bound.Add(activeSlot.Bone.Data.Index);
                    SKColor BoneColor(int bone) => WeightColor(bound.IndexOf(bone));

                    // Shade the mesh with the colors of the bones that move it
                    if (table != null)
                    {
                        var shades = new SKColor[vCount];
                        for (int i = 0; i < vCount; i++)
                        {
                            float r = 0f, g = 0f, b = 0f;
                            foreach (var (bone, weight) in table[i])
                            {
                                var c = BoneColor(bone);
                                (r, g, b) = (r + c.Red * weight, g + c.Green * weight, b + c.Blue * weight);
                            }
                            shades[i] = new SKColor((byte)Math.Clamp(r, 0f, 255f), (byte)Math.Clamp(g, 0f, 255f), (byte)Math.Clamp(b, 0f, 255f), 165);
                        }
                        using var shadeVerts = SKVertices.CreateCopy(SKVertexMode.Triangles, screenPts, null, shades, activeMesh.Triangles);
                        using var shadePaint = new SKPaint { Color = SKColors.White };
                        canvas.DrawVertices(shadeVerts, SKBlendMode.Modulate, shadePaint);
                    }

                    // Triangle wireframe
                    using var triPaint = new SKPaint { Color = new SKColor(56, 189, 248, 175), StrokeWidth = 1.25f, IsAntialias = true };
                    var tris = activeMesh.Triangles;
                    for (int i = 0; i + 2 < tris.Length; i += 3)
                    {
                        int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                        if (a < vCount && b < vCount && c < vCount)
                        {
                            canvas.DrawLine(screenPts[a], screenPts[b], triPaint);
                            canvas.DrawLine(screenPts[b], screenPts[c], triPaint);
                            canvas.DrawLine(screenPts[c], screenPts[a], triPaint);
                        }
                    }

                    // Hull outline
                    int hull = Math.Clamp(activeMesh.HullLength, 0, vCount);
                    if (hull >= 3)
                    {
                        using var hullPaint = new SKPaint { Color = new SKColor(251, 191, 36, 235), StrokeWidth = 2.2f, IsAntialias = true };
                        for (int i = 0; i < hull; i++)
                            canvas.DrawLine(screenPts[i], screenPts[(i + 1) % hull], hullPaint);
                    }

                    // Vertices (handles in EditMesh; color-coded bone weight pie charts in Weights)
                    if (_tool == ViewportTool.EditMesh)
                    {
                        using var vFill = new SKPaint { Color = new SKColor(253, 224, 71), IsAntialias = true };
                        using var vIntFill = new SKPaint { Color = new SKColor(56, 189, 248), IsAntialias = true };
                        using var vStroke = new SKPaint { Color = ThemeColors.Neutral(15, 23, 42), Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, IsAntialias = true };
                        for (int i = 0; i < vCount; i++)
                        {
                            var p = screenPts[i];
                            float r = i < hull ? 4.8f : 4.0f;
                            canvas.DrawCircle(p.X, p.Y, r, i < hull ? vFill : vIntFill);
                            canvas.DrawCircle(p.X, p.Y, r, vStroke);
                        }
                    }
                    else if (table != null)
                    {
                        // The mesh's bones, in the same colors as the shading, the pies and the bone list; the selected one has a white outline
                        using var boneBack = new SKPaint { StrokeWidth = 6.5f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                        using var boneLine = new SKPaint { StrokeWidth = 3.5f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                        foreach (int bone in bound)
                        {
                            var b = _rig.Bones[bone];
                            b.LocalToWorld(b.Data.Length, 0f, out float tipX, out float tipY);
                            SKPoint from = W2S(b.WorldX, b.WorldY, vw, vh), to = W2S(tipX, tipY, vw, vh);
                            boneLine.Color = BoneColor(bone);
                            boneBack.Color = bone == _options.SelectedBoneIndex ? SKColors.White : ThemeColors.Neutral(15, 23, 42);
                            canvas.DrawLine(from, to, boneBack);
                            canvas.DrawCircle(from, 7f, boneBack);
                            canvas.DrawLine(from, to, boneLine);
                            canvas.DrawCircle(from, 5f, boneLine);
                        }

                        using var pieStroke = new SKPaint { Color = ThemeColors.Neutral(15, 23, 42, 225), Style = SKPaintStyle.Stroke, StrokeWidth = 1.3f, IsAntialias = true };
                        using var pieFill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
                        for (int i = 0; i < vCount; i++)
                        {
                            var p = screenPts[i];
                            float pr = i == _weightVertex ? 12f : 5f;
                            var rect = new SKRect(p.X - pr, p.Y - pr, p.X + pr, p.Y + pr);
                            float startAngle = -90f;
                            foreach (var kv in table[i])
                            {
                                float sweep = kv.Value * 360f;
                                if (sweep < 1f) continue;
                                pieFill.Color = BoneColor(kv.Key);
                                canvas.DrawArc(rect, startAngle, sweep, true, pieFill);
                                startAngle += sweep;
                            }
                            canvas.DrawCircle(p.X, p.Y, pr, pieStroke);
                        }
                    }

                    if (_hoveredVertex >= 0 && _hoveredVertex < vCount)
                    {
                        float r = table != null && _hoveredVertex == _weightVertex ? 14.5f : 8f;
                        using var ring = new SKPaint { Color = ThemeColors.Neutral(15, 23, 42), Style = SKPaintStyle.Stroke, StrokeWidth = 4.5f, IsAntialias = true };
                        canvas.DrawCircle(screenPts[_hoveredVertex], r, ring);
                        (ring.Color, ring.StrokeWidth) = (SKColors.White, 2.2f); // the dark edge keeps it visible on bright pictures
                        canvas.DrawCircle(screenPts[_hoveredVertex], r, ring);
                    }
                }
            }

            // 2. Radial brush cursor ring
            if (_tool == ViewportTool.Weights && _brushMode != WeightBrushMode.Direct && _hoverPtr.X > 1 && _hoverPtr.Y > 1)
            {
                using var brushPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    Color = _brushMode == WeightBrushMode.Remove
                        ? new SKColor(248, 113, 113, 210)
                        : new SKColor(253, 224, 71, 210),
                    StrokeWidth = 1.8f,
                    IsAntialias = true
                };
                canvas.DrawCircle((float)_hoverPtr.X, (float)_hoverPtr.Y, _brushRadiusPx, brushPaint);
            }
        }

        private void DrawAutoIkChainOverlay(SKCanvas canvas, float vw, float vh)
        {
            if (_rig == null || _autoIkChain.Length == 0 ||
                _autoIkEffectorIndex < 0 || _autoIkEffectorIndex >= _rig.Bones.Length)
                return;

            var effBone = _rig.Bones[_autoIkEffectorIndex];
            var prevPt = W2S(effBone.WorldX, effBone.WorldY, vw, vh);

            using var dashEffect = SKPathEffect.CreateDash(new[] { 6f, 4f }, 0f);
            using var chainLinePaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = _isDraggingIk ? 2.6f : 1.9f,
                IsAntialias = true,
                PathEffect = _isDraggingIk ? null : dashEffect
            };
            using var jointRingPaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.8f,
                IsAntialias = true
            };
            using var jointFillPaint = new SKPaint
            {
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };

            for (int i = 0; i < _autoIkChain.Length; i++)
            {
                int bIdx = _autoIkChain[i];
                if (bIdx < 0 || bIdx >= _rig.Bones.Length) break;

                var joint = _rig.Bones[bIdx];
                var pt = W2S(joint.WorldX, joint.WorldY, vw, vh);

                float weight = ChainIkSolver.ComputeJointWeight(i, _ikTolerance);
                byte alpha = (byte)Math.Clamp((int)((_isDraggingIk ? 110f : 75f) + 145f * weight), 60, 255);
                var segColor = new SKColor(167, 139, 250, alpha); // Studio violet-cyan chain accent

                chainLinePaint.Color = segColor;
                canvas.DrawLine(prevPt, pt, chainLinePaint);

                float ringR = 5.5f + 5.5f * weight;
                jointFillPaint.Color = new SKColor(56, 189, 248, (byte)(alpha * 0.25f));
                jointRingPaint.Color = new SKColor(56, 189, 248, alpha);
                canvas.DrawCircle(pt.X, pt.Y, ringR, jointFillPaint);
                canvas.DrawCircle(pt.X, pt.Y, ringR, jointRingPaint);

                prevPt = pt;
            }

            // While actively dragging, draw tether + crosshair at the IK target cursor
            if (_isDraggingIk)
            {
                var effPt = W2S(effBone.WorldX, effBone.WorldY, vw, vh);
                var tgtPt = W2S(_ikTargetWx, _ikTargetWy, vw, vh);

                using var tetherPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    Color = new SKColor(56, 189, 248, 195),
                    StrokeWidth = 1.5f,
                    IsAntialias = true,
                    PathEffect = dashEffect
                };
                canvas.DrawLine(effPt, tgtPt, tetherPaint);

                using var crossPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    Color = new SKColor(56, 189, 248, 240),
                    StrokeWidth = 1.8f,
                    IsAntialias = true
                };
                canvas.DrawCircle(tgtPt.X, tgtPt.Y, 7f, crossPaint);
                canvas.DrawLine(tgtPt.X - 11f, tgtPt.Y, tgtPt.X + 11f, tgtPt.Y, crossPaint);
                canvas.DrawLine(tgtPt.X, tgtPt.Y - 11f, tgtPt.X, tgtPt.Y + 11f, crossPaint);
            }
        }

        private void DrawCreateBonePreview(SKCanvas canvas, float vw, float vh)
        {
            var p0 = W2S(_cbX0, _cbY0, vw, vh);
            var p1 = W2S(_cbX1, _cbY1, vw, vh);
            using var line = new SKPaint { Color = new SKColor(74, 222, 128, 240), StrokeWidth = 3f, IsAntialias = true };
            using var fill = new SKPaint { Color = new SKColor(74, 222, 128, 240), IsAntialias = true };
            canvas.DrawLine(p0, p1, line);
            canvas.DrawCircle(p0, 5f, fill);
            canvas.DrawCircle(p1, 4f, fill);
        }

        private static void DrawBackground(SKCanvas canvas, float w, float h, ViewportBackgroundMode mode)
        {
            using var plain = new SKPaint
            {
                Color = mode switch
                {
                    ViewportBackgroundMode.Black => ThemeColors.Neutral(8, 9, 12),
                    ViewportBackgroundMode.Light => ThemeColors.Neutral(225, 228, 235),
                    _ => ThemeColors.Neutral(22, 24, 31)
                }
            };
            canvas.DrawRect(0, 0, w, h, mode is ViewportBackgroundMode.Black or ViewportBackgroundMode.Dark or ViewportBackgroundMode.Light
                ? plain
                : ThemeColors.Checker(ThemeColors.Neutral(24, 26, 32), ThemeColors.Neutral(31, 34, 42), 20));
        }

        private static void DrawEmptyPlaceholder(SKCanvas canvas, float w, float h)
        {
            using var paint = new SKPaint
            {
                Color = ThemeColors.Neutral(140, 150, 170, 180),
                TextSize = 15f,
                IsAntialias = true,
                TextAlign = SKTextAlign.Center
            };
            canvas.DrawText("Select a Spine asset from the Explorer or open a UE .json file", w * 0.5f, h * 0.5f, paint);
        }
    }
}
