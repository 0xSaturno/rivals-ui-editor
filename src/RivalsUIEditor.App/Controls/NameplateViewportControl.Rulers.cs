using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;
using SkiaSharp;
using Vector = Avalonia.Vector;

namespace RivalsUIEditor.App.Controls;

/// <summary>Rulers along the top and left, guides dragged out of them, what a move snaps to, and the tape measure.</summary>
public sealed partial class NameplateViewportControl
{
    public const double RulerLeft = 36, RulerTop = 20;
    private const float SnapReachPx = 7f;

    public static readonly StyledProperty<bool> ShowRulersProperty =
        AvaloniaProperty.Register<NameplateViewportControl, bool>(nameof(ShowRulers));
    public bool ShowRulers { get => GetValue(ShowRulersProperty); set => SetValue(ShowRulersProperty, value); }

    /// <summary>Whether the nameplate's outline is drawn and snapped to.</summary>
    public static readonly StyledProperty<bool> PlateOutlineFitsProperty =
        AvaloniaProperty.Register<NameplateViewportControl, bool>(nameof(PlateOutlineFits), true);
    public bool PlateOutlineFits { get => GetValue(PlateOutlineFitsProperty); set => SetValue(PlateOutlineFitsProperty, value); }

    /// <summary>The whole new list of guides, and what was done to it.</summary>
    public event Action<IReadOnlyList<RulerGuide>, string>? GuidesChanged;

    private readonly record struct GuideDrag(int Index, RulerGuide Guide, bool Remove);
    private GuideDrag? _guideDrag; // Index -1: a new guide
    private KeyModifiers _dragKeys;
    private Vector2 _snapPivot;
    private readonly List<Vector2> _snapShape = new();
    private readonly List<SnapLine> _snapImages = new(); // edges and centres of the images that stay put
    private readonly List<SnapLine> _snapHits = new();
    private (Vector2 From, Vector2 To)? _tape; // in world space, so it stays put while the view pans and zooms
    private Rect _tapeClose; // the × on its label, where it was last drawn
    private int _tapeEnd = -1; // the end being dragged: 0 From, 1 To
    private Vector2? _tapeAt; // where the Measure tool's mouse was pulled to, or null when it is free
    private readonly List<Vector2[]> _snapBoxes = new(); // corners of the layers the tape has met

    private static readonly Cursor SizeXCursor = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor SizeYCursor = new(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor MeasureCursor = new(StandardCursorType.Cross);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly IBrush RulerBrush = new SolidColorBrush(Color.Parse("#F0151923")).ToImmutable();
    private static readonly IBrush RulerTextBrush = new SolidColorBrush(Color.Parse("#94A3B8")).ToImmutable();
    private static readonly IBrush RulerSizeBrush = new SolidColorBrush(Color.Parse("#5538BDF8")).ToImmutable();
    private static readonly IBrush RulerMouseBrush = new SolidColorBrush(Color.Parse("#DC2626")).ToImmutable();
    private static readonly IBrush GuideBrush = new SolidColorBrush(Color.Parse("#22D3EE")).ToImmutable();
    private static readonly IPen RulerTickPen = new Pen(Color.Parse("#64748B").ToUInt32()).ToImmutable();
    private static readonly IPen GuidePen = new Pen(GuideBrush).ToImmutable();
    private static readonly IPen PlatePen = new Pen(Color.Parse("#9038BDF8").ToUInt32()).ToImmutable();
    private static readonly IPen CrosshairPen = new Pen(Color.Parse("#D0EF4444").ToUInt32()).ToImmutable();
    private static readonly IPen TapePen = new Pen(Color.Parse("#A78BFA").ToUInt32(), 2).ToImmutable();
    private static readonly IPen TapeClosePen = new Pen(RulerTextBrush, 1.5).ToImmutable();
    private static readonly IPen TapeOutlinePen = new Pen(Color.Parse("#B0151923").ToUInt32(), 4).ToImmutable();
    private static readonly IPen TapeLabelPen = new Pen(Color.Parse("#66A78BFA").ToUInt32()).ToImmutable();
    private static readonly IPen SnapPen = new Pen(Color.Parse("#F472B6").ToUInt32(), 1.5).ToImmutable();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ShowRulersProperty) return;
        Cursor = ToolCursor;
        InvalidateVisual();
    }

    private bool RulersActive => ShowRulers && !IsReadOnlyPreview && _rigState != null;

    // ---- Guides ----

    /// <summary>Guide under the mouse, or -1. Its marker on the ruler always works; the line itself only with the Select tool, so it never takes a click from an edit tool.</summary>
    private int GuideAt(Point pos)
    {
        bool top = pos.Y < RulerTop, left = pos.X < RulerLeft, inView = !top && !left;
        if (top && left || inView && (_activeTool != ViewportTool.Select || _options.ShowBones && HitTestBone(pos) >= 0)) return -1;
        var guides = _rigState!.Document.Guides;
        int best = -1;
        double bestDistance = inView ? 4 : 6;
        for (int i = 0; i < guides.Count; i++)
        {
            if (guides[i].IsVertical ? left : top) continue; // its marker is on the other ruler
            var at = WorldToScreen(guides[i].Position, guides[i].Position);
            double distance = Math.Abs(guides[i].IsVertical ? pos.X - at.X : pos.Y - at.Y);
            if (distance <= bestDistance) (best, bestDistance) = (i, distance);
        }
        return best;
    }

    private bool PressRulers(PointerPressedEventArgs e, Point pos)
    {
        if (!RulersActive) return false;
        bool top = pos.Y < RulerTop, left = pos.X < RulerLeft;
        int hit = GuideAt(pos);
        if (hit < 0 && !top && !left) return false;
        e.Handled = true;
        if (hit < 0 && top && left) return true; // the corner
        if (hit >= 0 && e.ClickCount == 2)
        {
            TypeGuidePosition(hit);
            return true;
        }
        _guideDrag = hit >= 0 ? new(hit, _rigState!.Document.Guides[hit], false) : new(-1, new RulerGuide(left, 0f), true);
        _pressStartPos = pos;
        e.Pointer.Capture(this);
        InvalidateVisual();
        return true;
    }

    private void MoveGuide(Point pos)
    {
        var (index, guide, _) = _guideDrag!.Value;
        if (index >= 0 && Point.Distance(pos, _pressStartPos) < 3) return; // a click keeps a typed position exact
        var (wx, wy) = ScreenToWorld(pos);
        bool remove = guide.IsVertical ? pos.X < RulerLeft || pos.X > Bounds.Width : pos.Y < RulerTop || pos.Y > Bounds.Height;
        _guideDrag = new(index, guide with { Position = MathF.Round(guide.IsVertical ? wx : wy) }, remove);
    }

    private void ReleaseGuide()
    {
        var (index, guide, remove) = _guideDrag!.Value;
        _guideDrag = null;
        CommitGuide(index, remove ? null : guide);
    }

    private void CommitGuide(int index, RulerGuide? guide)
    {
        InvalidateVisual();
        var before = _rigState?.Document.Guides;
        if (before == null || index >= before.Count) return; // undone or closed meanwhile
        var after = before.ToList();
        if (index >= 0) after.RemoveAt(index);
        if (guide is { } g) after.Insert(index >= 0 ? index : after.Count, g);
        if (!after.SequenceEqual(before))
            GuidesChanged?.Invoke(after, index < 0 ? "Add Guide" : guide == null ? "Remove Guide" : "Move Guide");
    }

    private void TypeGuidePosition(int index)
    {
        var guide = _rigState!.Document.Guides[index];
        var box = new TextBox { Text = guide.Position.ToString("0.###", CultureInfo.InvariantCulture), Width = 90 };
        var label = new TextBlock { Text = guide.IsVertical ? "X" : "Y", VerticalAlignment = VerticalAlignment.Center };
        var flyout = new Flyout { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { label, box } } };
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (!float.TryParse(box.Text?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out float typed) || !float.IsFinite(typed)) return;
            flyout.Hide();
            CommitGuide(index, guide with { Position = typed });
        };
        flyout.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        flyout.ShowAt(this, showAtPointer: true);
    }

    /// <summary>True while the mouse is on a ruler, where nothing beneath should react.</summary>
    private bool HoverRulers(Point pos)
    {
        int hit = RulersActive ? GuideAt(pos) : -1;
        Cursor = hit < 0 ? ToolCursor : _rigState!.Document.Guides[hit].IsVertical ? SizeXCursor : SizeYCursor;
        if (!RulersActive || pos.Y >= RulerTop && pos.X >= RulerLeft) return false;
        SetHoveredSlot(-1);
        return true;
    }

    // ---- Snapping ----

    private Vector2[] WorldPoints(SlotState slot)
    {
        float[] xy;
        if (slot.Attachment is MeshAttachment mesh) xy = MeshEditor.ComputeWorldVertices(_rigState!, slot, mesh);
        else if (slot.Attachment is RegionAttachment region) RigEvaluator.ComputeRegionWorldVertices(region, slot.Bone, xy = new float[8]);
        else return Array.Empty<Vector2>();
        var points = new Vector2[xy.Length / 2];
        for (int i = 0; i < points.Length; i++) points[i] = new Vector2(xy[i * 2], xy[i * 2 + 1]);
        return points;
    }

    /// <summary>Remembers what is about to move and what stays put.</summary>
    /// <param name="bones">Bones being dragged, or null when the picked images move without their bones.</param>
    private void BeginSnap(float pivotX, float pivotY, IReadOnlyCollection<int>? bones)
    {
        _snapPivot = new Vector2(pivotX, pivotY);
        _snapShape.Clear();
        _snapImages.Clear();
        _snapHits.Clear();
        if (!RulersActive || _activeTool != ViewportTool.Translate) return;

        bool Follows(BoneState? bone)
        {
            for (; bone != null; bone = bone.Parent)
                if (bones!.Contains(bone.Data.Index)) return true;
            return false;
        }

        foreach (var slot in _rigState!.Slots)
        {
            if (!slot.Visible || slot.Color.A <= 0.01f) continue;
            var points = WorldPoints(slot);
            if (points.Length == 0) continue;
            bool picked = Array.IndexOf(_selectedSlotIndices, slot.Data.Index) >= 0;
            bool anyMoves = picked, allMoves = picked;
            if (bones != null)
            {
                var owners = slot.Attachment is MeshAttachment { VertexData.IsWeighted: true } mesh
                    ? WeightEditor.GetBoundBoneIndices(mesh).Select(b => _rigState.Bones[b]).ToList()
                    : new List<BoneState> { slot.Bone };
                (anyMoves, allMoves) = (owners.Any(Follows), owners.All(Follows));
            }
            if (picked && allMoves) _snapShape.AddRange(points);
            if (anyMoves) continue;

            var (min, max) = (points.Aggregate(Vector2.Min), points.Aggregate(Vector2.Max));
            foreach (float x in new[] { min.X, (min.X + max.X) * 0.5f, max.X }) _snapImages.Add(SnapLine.Vertical(x));
            foreach (float y in new[] { min.Y, (min.Y + max.Y) * 0.5f, max.Y }) _snapImages.Add(SnapLine.Horizontal(y));
        }
    }

    /// <summary>Guides and the plate, while the rulers show them.</summary>
    private List<SnapLine> ShownLines()
    {
        var lines = new List<SnapLine>();
        if (!RulersActive) return lines;
        lines.AddRange(_rigState!.Document.Guides.Select(g => g.IsVertical ? SnapLine.Vertical(g.Position) : SnapLine.Horizontal(g.Position)));
        if (PlateOutlineFits) lines.AddRange(SnapSolver.PlateLines);
        return lines;
    }

    /// <summary>Pulls a world-space move onto a nearby guide or plate line. Ctrl turns that off, Alt adds the other images: a nameplate has so many that they would always catch.</summary>
    private (float X, float Y) SnapMove(float dx, float dy, bool wholeNumbers)
    {
        _snapHits.Clear();
        if (!RulersActive || wholeNumbers || _dragKeys.HasFlag(KeyModifiers.Control)) return (dx, dy);
        var lines = ShownLines();
        if (_dragKeys.HasFlag(KeyModifiers.Alt)) lines.AddRange(_snapImages);
        Vector2? axis = _activeHandle switch
        {
            GizmoHandle.AxisX => new Vector2(_dragAxisX_WX, _dragAxisX_WY),
            GizmoHandle.AxisY => new Vector2(_dragAxisY_WX, _dragAxisY_WY),
            _ => null
        };
        var move = SnapSolver.Snap(_snapPivot, _snapShape, lines, new Vector2(dx, dy), SnapReachPx / _zoom, axis, _snapHits);
        return (move.X, move.Y);
    }

    // ---- Tape measure ----

    private Cursor? ToolCursor => _tapeClose.Contains(_lastHoverPointer) ? HandCursor : _activeTool == ViewportTool.Measure ? MeasureCursor : null;

    /// <summary>The × works with every tool, because the line stays when the tool changes.</summary>
    private bool PressTapeClose(PointerPressedEventArgs e, Point pos)
    {
        if (!_tapeClose.Contains(pos)) return false;
        (_tape, _tapeClose) = (null, default);
        Cursor = ToolCursor;
        e.Handled = true;
        InvalidateVisual();
        return true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (e.Root is not Interactive window) return;
        window.AddHandler(KeyDownEvent, OnTapeKey, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(KeyUpEvent, OnTapeKey, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>Alt, Ctrl and Shift take effect at once, also while the mouse rests.</summary>
    private void OnTapeKey(object? sender, KeyEventArgs e)
    {
        var key = e.Key switch
        {
            Key.LeftAlt or Key.RightAlt => KeyModifiers.Alt,
            Key.LeftCtrl or Key.RightCtrl => KeyModifiers.Control,
            Key.LeftShift or Key.RightShift => KeyModifiers.Shift,
            _ => KeyModifiers.None
        };
        if (key == KeyModifiers.None) return;
        _dragKeys = e.RoutedEvent == KeyDownEvent ? _dragKeys | key : _dragKeys & ~key;
        FollowTape();
    }

    /// <summary>Measures again to where the mouse is now, after a key or the zoom changed under it.</summary>
    private void FollowTape()
    {
        if (_activeTool != ViewportTool.Measure || IsReadOnlyPreview || _rigState == null || !IsPointerOver) return;
        if (_tapeEnd >= 0) MoveTape(_lastHoverPointer);
        else if (!HoverRulers(_lastHoverPointer)) HoverTape(_lastHoverPointer);
    }

    /// <summary>Shows where a press would start measuring.</summary>
    private void HoverTape(Point pos)
    {
        var (wx, wy) = ScreenToWorld(pos);
        SnapTape(new Vector2(wx, wy), null);
        RequestDeferredRedraw();
    }

    /// <summary>
    /// Pulls a point onto a nearby guide or plate line, and while Alt is held onto the box around any visible layer.
    /// Unlike a moved image it only meets the box itself, not its sides drawn out across the whole view.
    /// </summary>
    private Vector2 SnapTape(Vector2 at, Vector2? axis)
    {
        _snapHits.Clear();
        _snapBoxes.Clear();
        _tapeAt = null;
        int layer = -1;
        if (!_dragKeys.HasFlag(KeyModifiers.Control))
        {
            float reach = SnapReachPx / _zoom;
            var lines = ShownLines();
            var sides = new List<(SnapLine Line, Vector2[] Box, int Layer)>(); // the front-most layer last
            if (_dragKeys.HasFlag(KeyModifiers.Alt))
                foreach (var slot in _rigState!.DrawOrder)
                {
                    if (!slot.Visible || slot.Color.A <= 0.01f || LayerBox(slot) is not { } box) continue;
                    for (int i = 0; i < 4; i++)
                    {
                        Vector2 a = box[i], b = box[(i + 1) % 4];
                        if (Vector2.Distance(a, b) > 0.01f && DistancePointToSegment(at.X, at.Y, a.X, a.Y, b.X, b.Y) <= reach)
                            sides.Add((SnapLine.Through(a, b), box, slot.Data.Index));
                    }
                }
            lines.AddRange(sides.Select(s => s.Line));
            at = SnapSolver.Snap(Vector2.Zero, Array.Empty<Vector2>(), lines, at, reach, axis, _snapHits);
            if (_snapHits.Count > 0) _tapeAt = at;

            foreach (var hit in _snapHits.ToArray())
            {
                int side = sides.FindLastIndex(s => s.Line == hit);
                if (side < 0) continue;
                _snapHits.Remove(hit); // its box is drawn instead of an endless line
                if (!_snapBoxes.Contains(sides[side].Box)) _snapBoxes.Add(sides[side].Box);
                layer = sides[side].Layer;
            }
        }
        SetHoveredSlot(layer); // its name and outline
        return at;
    }

    /// <summary>Corners of the box around a layer: an image's own, turned with it, or the upright one around a mesh.</summary>
    private Vector2[]? LayerBox(SlotState slot)
    {
        var points = WorldPoints(slot);
        if (points.Length == 0 || slot.Attachment is RegionAttachment) return points.Length == 4 ? points : null;
        var (min, max) = (points.Aggregate(Vector2.Min), points.Aggregate(Vector2.Max));
        return new[] { min, new Vector2(min.X, max.Y), max, new Vector2(max.X, min.Y) };
    }

    private void PressTape(PointerPressedEventArgs e, Point pos)
    {
        _dragKeys = e.KeyModifiers;
        _pressStartPos = pos;
        _tapeEnd = -1;
        if (_tape is { } old)
        {
            double from = Point.Distance(pos, ToPoint(WorldToScreen(old.From.X, old.From.Y)));
            double to = Point.Distance(pos, ToPoint(WorldToScreen(old.To.X, old.To.Y)));
            if (Math.Min(from, to) <= 9) _tapeEnd = from < to ? 0 : 1;
        }
        if (_tapeEnd < 0)
        {
            var (wx, wy) = ScreenToWorld(pos);
            var start = SnapTape(new Vector2(wx, wy), null);
            (_tape, _tapeEnd) = ((start, start), 1);
        }
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    private void MoveTape(Point pos)
    {
        if (_tape is not { } tape || Point.Distance(pos, _pressStartPos) < 3) return; // a click moves nothing
        var anchor = _tapeEnd == 0 ? tape.To : tape.From;
        var (wx, wy) = ScreenToWorld(pos);
        var at = new Vector2(wx, wy);
        Vector2? axis = null;
        if (_dragKeys.HasFlag(KeyModifiers.Shift))
        {
            float turn = MathF.Round(MathF.Atan2(at.Y - anchor.Y, at.X - anchor.X) / (MathF.PI / 4f)) * (MathF.PI / 4f);
            axis = new Vector2(MathF.Cos(turn), MathF.Sin(turn));
            at = anchor + axis.Value * Vector2.Dot(at - anchor, axis.Value);
        }
        at = SnapTape(at, axis);
        _tape = _tapeEnd == 0 ? (at, tape.To) : (tape.From, at);
        RequestDeferredRedraw();
    }

    private void ReleaseTape()
    {
        _tapeEnd = -1;
        if (_tape is { } tape && tape.From == tape.To) _tape = null; // a click on empty space puts the tape away
        InvalidateVisual();
    }

    private void DrawTape(DrawingContext context)
    {
        _tapeClose = default;
        if (IsReadOnlyPreview || _rigState == null) return;
        double left = ShowRulers ? RulerLeft : 0, top = ShowRulers ? RulerTop : 0;
        var view = new Rect(left, top, Math.Max(0, Bounds.Width - left), Math.Max(0, Bounds.Height - top));
        using var clip = context.PushClip(view);
        void DrawEnd(Point at)
        {
            context.DrawEllipse(null, TapeOutlinePen, at, 4.5, 4.5);
            context.DrawEllipse(Brushes.White, TapePen, at, 4, 4);
        }

        if (_tapeAt is { } met)
        {
            foreach (var corners in _snapBoxes)
            {
                var p = corners.Select(c => ToPoint(WorldToScreen(c.X, c.Y))).ToArray();
                for (int i = 0; i < 4; i++) context.DrawLine(SnapPen, p[i], p[(i + 1) % 4]);
            }
            DrawEnd(ToPoint(WorldToScreen(met.X, met.Y)));
        }
        if (_tape is not { } tape || tape.From == tape.To) return;

        Point a = ToPoint(WorldToScreen(tape.From.X, tape.From.Y)), b = ToPoint(WorldToScreen(tape.To.X, tape.To.Y));
        context.DrawLine(TapeOutlinePen, a, b); // keeps the line readable on bright artwork
        context.DrawLine(TapePen, a, b);
        DrawEnd(a);
        DrawEnd(b);
        if (!view.Intersects(new Rect(a, b).Normalize().Inflate(8))) return; // its label would stick to the edge of the view

        var size = tape.To - tape.From;
        size = new Vector2(MathF.Round(size.X, 1) + 0f, MathF.Round(size.Y, 1) + 0f); // + 0 turns -0 into 0, which would also flip 180° to -180°
        var distance = RulerText(Vector2.Distance(tape.From, tape.To).ToString("0.0", CultureInfo.InvariantCulture) + " px", Brushes.White, 12, FontWeight.SemiBold);
        var details = RulerText(string.Create(CultureInfo.InvariantCulture, $"{MathF.Atan2(size.Y, size.X) * 180f / MathF.PI:0.0}°    X {size.X:0.0}    Y {size.Y:0.0}"), RulerTextBrush, 11);
        double w = distance.Width + details.Width + 54, h = distance.Height + 10;
        // Past the dragged end, so it never covers the line, and always inside the view.
        double length = Math.Max(Point.Distance(a, b), 0.001);
        var along = (b - a) / length;
        var center = b + along * (Math.Abs(along.X) * w / 2 + Math.Abs(along.Y) * h / 2 + 14);
        var box = new Rect(
            Math.Clamp(center.X - w / 2, left + 4, Math.Max(left + 4, Bounds.Width - w - 4)),
            Math.Clamp(center.Y - h / 2, top + 4, Math.Max(top + 4, Bounds.Height - h - 4)), w, h);
        context.DrawRectangle(RulerBrush, TapeLabelPen, box, 8, 8);
        context.DrawText(distance, box.Position + new Vector(10, 5));
        context.DrawText(details, new Point(box.X + 22 + distance.Width, box.Center.Y - details.Height / 2));
        _tapeClose = new Rect(box.Right - h, box.Y, h, h);
        var x = _tapeClose.Center;
        context.DrawLine(TapeClosePen, x + new Vector(-3.5, -3.5), x + new Vector(3.5, 3.5));
        context.DrawLine(TapeClosePen, x + new Vector(-3.5, 3.5), x + new Vector(3.5, -3.5));
    }

    // ---- Drawing ----

    /// <summary>World distance between two numbered ticks: 1, 2 or 5 times a power of ten, at least 64 px apart.</summary>
    public static (float Step, int Parts) RulerStep(float zoom)
    {
        double wanted = 64.0 / zoom, power = Math.Pow(10, Math.Floor(Math.Log10(wanted)));
        return (wanted / power) switch
        {
            <= 1.0001 => ((float)power, 5),
            <= 2 => ((float)(2 * power), 4),
            <= 5 => ((float)(5 * power), 5),
            _ => ((float)(10 * power), 5)
        };
    }

    private static FormattedText RulerText(string text, IBrush brush, double size = 9, FontWeight weight = FontWeight.Normal) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default, weight: weight), size, brush);

    private static Point ToPoint(SKPoint p) => new(p.X, p.Y);

    private void DrawSnapLine(DrawingContext context, IPen pen, SnapLine line)
    {
        // From the point of the line nearest to the middle of the view, past both ends of the view.
        var (cx, cy) = ScreenToWorld(new Point(Bounds.Width / 2, Bounds.Height / 2));
        var middle = new Vector2(cx, cy);
        middle += line.Normal * (line.Offset - Vector2.Dot(middle, line.Normal));
        var half = new Vector2(-line.Normal.Y, line.Normal.X) * (float)(Bounds.Width + Bounds.Height) / _zoom;
        context.DrawLine(pen, ToPoint(WorldToScreen(middle.X - half.X, middle.Y - half.Y)), ToPoint(WorldToScreen(middle.X + half.X, middle.Y + half.Y)));
    }

    private void DrawRulers(DrawingContext context)
    {
        if (!RulersActive) return;
        double w = Bounds.Width, h = Bounds.Height;

        if (PlateOutlineFits && !_options.ShowNameplateFrame)
        {
            var p = NameplateTemplateFactory.InGameCutoutPolygon;
            for (int i = 0; i < p.Length; i += 2)
                context.DrawLine(PlatePen, ToPoint(WorldToScreen(p[i], p[i + 1])), ToPoint(WorldToScreen(p[(i + 2) % p.Length], p[(i + 3) % p.Length])));
        }

        var guides = _rigState!.Document.Guides.ToList();
        if (_guideDrag is { } drag)
        {
            if (drag.Index >= 0 && drag.Index < guides.Count) guides.RemoveAt(drag.Index);
            if (!drag.Remove) guides.Add(drag.Guide);
        }
        foreach (var guide in guides)
            DrawSnapLine(context, GuidePen, guide.IsVertical ? SnapLine.Vertical(guide.Position) : SnapLine.Horizontal(guide.Position));
        if (_isDraggingGizmo || _tapeAt != null)
            foreach (var hit in _snapHits) DrawSnapLine(context, SnapPen, hit);

        var mouse = _tapeAt is { } met ? ToPoint(WorldToScreen(met.X, met.Y)) : _lastHoverPointer;
        if (IsPointerOver)
        {
            // From the marks on both rulers across the view, so the eye finds the mouse
            context.DrawLine(CrosshairPen, new Point(mouse.X, RulerTop), new Point(mouse.X, h));
            context.DrawLine(CrosshairPen, new Point(RulerLeft, mouse.Y), new Point(w, mouse.Y));
        }

        context.FillRectangle(RulerBrush, new Rect(0, 0, w, RulerTop));
        context.FillRectangle(RulerBrush, new Rect(0, RulerTop, RulerLeft, h - RulerTop));

        // How wide and high the picked images are
        var picked = _selectedSlotIndices.Where(i => i >= 0 && i < _rigState.Slots.Length).SelectMany(i => WorldPoints(_rigState.Slots[i])).ToList();
        if (picked.Count > 0)
        {
            var (min, max) = (picked.Aggregate(Vector2.Min), picked.Aggregate(Vector2.Max));
            var size = new Rect(ToPoint(WorldToScreen(min.X, min.Y)), ToPoint(WorldToScreen(max.X, max.Y))).Normalize();
            context.FillRectangle(RulerSizeBrush, new Rect(size.X, 0, size.Width, RulerTop));
            context.FillRectangle(RulerSizeBrush, new Rect(0, size.Y, RulerLeft, size.Height));
        }

        DrawTicks(context, vertical: false);
        DrawTicks(context, vertical: true);

        foreach (var guide in guides)
        {
            var at = WorldToScreen(guide.Position, guide.Position);
            context.FillRectangle(GuideBrush, guide.IsVertical ? new Rect(at.X - 3, RulerTop - 8, 6, 8) : new Rect(RulerLeft - 8, at.Y - 3, 8, 6));
        }

        if (IsPointerOver || _guideDrag != null)
        {
            var (wx, wy) = ScreenToWorld(mouse);
            var x = RulerText(wx.ToString("0", CultureInfo.InvariantCulture), Brushes.White);
            var y = RulerText(wy.ToString("0", CultureInfo.InvariantCulture), Brushes.White);
            context.FillRectangle(RulerMouseBrush, new Rect(mouse.X - 0.5, 0, 1, RulerTop));
            context.FillRectangle(RulerMouseBrush, new Rect(0, mouse.Y - 0.5, RulerLeft, 1));
            var xTag = new Rect(mouse.X - x.Width / 2 - 3, 0, x.Width + 6, x.Height + 1);
            var yTag = new Rect(0, mouse.Y - y.Height / 2 - 0.5, y.Width + 6, y.Height + 1);
            context.FillRectangle(RulerMouseBrush, xTag, 2);
            context.FillRectangle(RulerMouseBrush, yTag, 2);
            context.DrawText(x, xTag.Position + new Vector(3, 0.5));
            context.DrawText(y, yTag.Position + new Vector(3, 0.5));
        }

        context.FillRectangle(RulerBrush, new Rect(0, 0, RulerLeft, RulerTop));
        context.DrawText(RulerText("World", RulerTextBrush), new Point(5, 4)); // the X/Y boxes count from the parent bone instead

        if (_guideDrag is { Remove: false } shown)
        {
            var text = RulerText($"{(shown.Guide.IsVertical ? "X" : "Y")} {shown.Guide.Position:0}", Brushes.White);
            var tag = new Rect(_lastHoverPointer + new Vector(12, 12), new Size(text.Width + 10, text.Height + 6));
            context.FillRectangle(RulerBrush, tag, 4);
            context.DrawText(text, tag.Position + new Vector(5, 3));
        }
    }

    private void DrawTicks(DrawingContext context, bool vertical)
    {
        var (step, parts) = RulerStep(_zoom);
        float minor = step / parts;
        var from = ScreenToWorld(new Point(RulerLeft, Bounds.Height));
        var to = ScreenToWorld(new Point(Bounds.Width, RulerTop));
        float first = vertical ? from.wy : MathF.Min(from.wx, to.wx), last = vertical ? to.wy : MathF.Max(from.wx, to.wx);
        for (int i = (int)MathF.Ceiling(first / minor); i <= last / minor; i++)
        {
            bool numbered = i % parts == 0;
            var at = WorldToScreen(i * minor, i * minor);
            double p = Math.Round(vertical ? at.Y : at.X) + 0.5, length = numbered ? 6 : 3;
            context.DrawLine(RulerTickPen,
                vertical ? new Point(RulerLeft - length, p) : new Point(p, RulerTop - length),
                vertical ? new Point(RulerLeft, p) : new Point(p, RulerTop));
            if (!numbered) continue;
            var text = RulerText((i / parts * step).ToString("0", CultureInfo.InvariantCulture), RulerTextBrush);
            context.DrawText(text, vertical ? new Point(RulerLeft - 8 - text.Width, p - text.Height / 2) : new Point(p - text.Width / 2, 1));
        }
    }
}
