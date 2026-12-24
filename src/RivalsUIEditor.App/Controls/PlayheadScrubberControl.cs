using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using RivalsUIEditor.App.Services;
using SkiaSharp;

namespace RivalsUIEditor.App.Controls;

/// <summary>
/// Custom Adobe Premiere / After Effects style timeline playhead scrubber control.
/// Replaces the standard Slider with frame ticks, keyframe markers, played-range bar,
/// hover time preview, and a draggable pentagon playhead needle.
/// </summary>
public sealed class PlayheadScrubberControl : Control
{
    public static readonly StyledProperty<double> CurrentTimeProperty =
        AvaloniaProperty.Register<PlayheadScrubberControl, double>(
            nameof(CurrentTime), 0.0, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> DurationProperty =
        AvaloniaProperty.Register<PlayheadScrubberControl, double>(nameof(Duration), 1.0);

    public static readonly StyledProperty<float> FpsProperty =
        AvaloniaProperty.Register<PlayheadScrubberControl, float>(nameof(Fps), 30f);

    public static readonly StyledProperty<float[]?> KeyTimesProperty =
        AvaloniaProperty.Register<PlayheadScrubberControl, float[]?>(nameof(KeyTimes));

    public static readonly StyledProperty<bool> WorkAreaEnabledProperty =
        AvaloniaProperty.Register<PlayheadScrubberControl, bool>(nameof(WorkAreaEnabled), false);

    public static readonly StyledProperty<double> WorkAreaStartProperty =
        AvaloniaProperty.Register<PlayheadScrubberControl, double>(nameof(WorkAreaStart), 0.0);

    public static readonly StyledProperty<double> WorkAreaEndProperty =
        AvaloniaProperty.Register<PlayheadScrubberControl, double>(nameof(WorkAreaEnd), 0.0);

    public double CurrentTime
    {
        get => GetValue(CurrentTimeProperty);
        set => SetValue(CurrentTimeProperty, value);
    }

    public double Duration
    {
        get => GetValue(DurationProperty);
        set => SetValue(DurationProperty, value);
    }

    public float Fps
    {
        get => GetValue(FpsProperty);
        set => SetValue(FpsProperty, value);
    }

    public float[]? KeyTimes
    {
        get => GetValue(KeyTimesProperty);
        set => SetValue(KeyTimesProperty, value);
    }

    public bool WorkAreaEnabled
    {
        get => GetValue(WorkAreaEnabledProperty);
        set => SetValue(WorkAreaEnabledProperty, value);
    }

    public double WorkAreaStart
    {
        get => GetValue(WorkAreaStartProperty);
        set => SetValue(WorkAreaStartProperty, value);
    }

    public double WorkAreaEnd
    {
        get => GetValue(WorkAreaEndProperty);
        set => SetValue(WorkAreaEndProperty, value);
    }

    public event Action? ScrubStarted;

    private const float PadX = 10f;
    private bool _isDragging;
    private bool _isHovering;
    private float _hoverX;

    static PlayheadScrubberControl()
    {
        AffectsRender<PlayheadScrubberControl>(
            CurrentTimeProperty, DurationProperty, FpsProperty, KeyTimesProperty,
            WorkAreaEnabledProperty, WorkAreaStartProperty, WorkAreaEndProperty);
    }

    public PlayheadScrubberControl()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);
        MinHeight = 30;
        Height = 32;
    }

    private float TimeToX(double t)
    {
        float w = MathF.Max(1f, (float)Bounds.Width - PadX * 2f);
        double dur = Math.Max(0.0001, Duration);
        float norm = (float)Math.Clamp(t / dur, 0.0, 1.0);
        return PadX + norm * w;
    }

    private double XToTime(float x, bool snapToFrame)
    {
        float w = MathF.Max(1f, (float)Bounds.Width - PadX * 2f);
        double dur = Math.Max(0.0, Duration);
        if (dur <= 0.0001) return 0.0;
        double norm = Math.Clamp((x - PadX) / w, 0.0, 1.0);
        double t = norm * dur;
        if (snapToFrame && Fps > 0f)
            t = Math.Min(Math.Round(t * Fps), Math.Floor(dur * Fps + 0.2)) / Fps; // 0.2: an Out point is rounded to 2 decimals
        return t;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEnabled || Duration <= 0.0001) return;
        var pt = e.GetCurrentPoint(this);
        if (!pt.Properties.IsLeftButtonPressed) return;

        _isDragging = true;
        _hoverX = (float)pt.Position.X;
        ScrubStarted?.Invoke();
        SetCurrentValue(CurrentTimeProperty, XToTime(_hoverX, !e.KeyModifiers.HasFlag(KeyModifiers.Shift)));
        e.Pointer.Capture(this);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        _isHovering = true;
        _hoverX = (float)pos.X;

        if (_isDragging && Duration > 0.0001)
        {
            SetCurrentValue(CurrentTimeProperty, XToTime(_hoverX, !e.KeyModifiers.HasFlag(KeyModifiers.Shift)));
            e.Handled = true;
        }
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_isDragging)
        {
            _isDragging = false;
            e.Pointer.Capture(null);
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _isHovering = false;
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!IsEnabled || Duration <= 0.0001) return;
        float fps = Fps > 0f ? Fps : 30f;
        ScrubStarted?.Invoke(); // pauses, which moves the playhead to a whole frame
        double frame = Math.Round(CurrentTime * fps) + (e.Delta.Y > 0 ? 1.0 : -1.0);
        SetCurrentValue(CurrentTimeProperty, Math.Clamp(frame, 0.0, Math.Floor(Duration * fps + 0.2)) / fps);
        e.Handled = true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 4 || Bounds.Height <= 4) return;
        context.Custom(new ScrubberDrawOp(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            CurrentTime,
            Duration,
            Fps,
            KeyTimes,
            WorkAreaEnabled,
            WorkAreaStart,
            WorkAreaEnd,
            _isHovering,
            _isDragging,
            _hoverX));
    }

    private sealed class ScrubberDrawOp : ICustomDrawOperation
    {
        private readonly double _currentTime;
        private readonly double _duration;
        private readonly float _fps;
        private readonly float[]? _keyTimes;
        private readonly bool _workAreaEnabled;
        private readonly double _workAreaStart;
        private readonly double _workAreaEnd;
        private readonly bool _isHovering;
        private readonly bool _isDragging;
        private readonly float _hoverX;

        public Rect Bounds { get; }

        public ScrubberDrawOp(
            Rect bounds,
            double currentTime,
            double duration,
            float fps,
            float[]? keyTimes,
            bool workAreaEnabled,
            double workAreaStart,
            double workAreaEnd,
            bool isHovering,
            bool isDragging,
            float hoverX)
        {
            Bounds = bounds;
            _currentTime = currentTime;
            _duration = duration;
            _fps = fps;
            _keyTimes = keyTimes;
            _workAreaEnabled = workAreaEnabled;
            _workAreaStart = workAreaStart;
            _workAreaEnd = workAreaEnd;
            _isHovering = isHovering;
            _isDragging = isDragging;
            _hoverX = hoverX;
        }

        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => Bounds.Contains(p);

        private float TimeToX(double t, float trackL, float trackW, double dur)
        {
            double safeDur = Math.Max(0.0001, dur);
            float norm = (float)Math.Clamp(t / safeDur, 0.0, 1.0);
            return trackL + norm * trackW;
        }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature == null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;

            float w = (float)Bounds.Width;
            float h = (float)Bounds.Height;
            float trackL = PadX;
            float trackR = MathF.Max(trackL + 1f, w - PadX);
            float trackW = trackR - trackL;

            var bgRect = new SKRect(0.5f, 1.5f, w - 0.5f, h - 1.5f);
            using var bgFill = new SKPaint { Color = ThemeColors.Neutral(17, 20, 28), IsAntialias = true };
            using var bgStroke = new SKPaint { Color = ThemeColors.Neutral(97, 109, 137), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
            canvas.DrawRoundRect(bgRect, 6f, 6f, bgFill);
            canvas.DrawRoundRect(bgRect, 6f, 6f, bgStroke);

            double dur = _duration;
            float fps = _fps > 0f ? _fps : 30f;

            // Work Area / Export Region highlight & dimmed outside zones
            if (_workAreaEnabled && dur > 0.0001 && _workAreaEnd > _workAreaStart + 0.01)
            {
                float waX0 = TimeToX(_workAreaStart, trackL, trackW, dur);
                float waX1 = TimeToX(_workAreaEnd, trackL, trackW, dur);
                using var dimPaint = new SKPaint { Color = ThemeColors.Neutral(6, 8, 14, 130) };
                if (waX0 > trackL + 1f)
                    canvas.DrawRect(trackL, 2f, waX0 - trackL, h - 4f, dimPaint);
                if (waX1 < trackR - 1f)
                    canvas.DrawRect(waX1, 2f, trackR - waX1, h - 4f, dimPaint);

                using var waSpan = new SKPaint { Color = new SKColor(45, 212, 191, 48) };
                canvas.DrawRect(waX0, 2f, MathF.Max(2f, waX1 - waX0), h - 4f, waSpan);
                using var waEdge = new SKPaint { Color = new SKColor(45, 212, 191, 220), StrokeWidth = 2f };
                canvas.DrawLine(waX0, 2f, waX0, h - 2f, waEdge);
                canvas.DrawLine(waX1, 2f, waX1, h - 2f, waEdge);
            }

            // Played progress rail
            float playX = TimeToX(_currentTime, trackL, trackW, dur);
            float railY = h - 7f;
            using var railBg = new SKPaint { Color = ThemeColors.Neutral(34, 40, 56), IsAntialias = true };
            canvas.DrawRoundRect(new SKRect(trackL, railY - 2f, trackR, railY + 2f), 2f, 2f, railBg);

            if (dur > 0.0001)
            {
                float fillStart = _workAreaEnabled ? TimeToX(_workAreaStart, trackL, trackW, dur) : trackL;
                float fillEnd = MathF.Max(fillStart + 2f, playX);
                using var railFill = new SKPaint { Color = new SKColor(56, 189, 248, 210), IsAntialias = true };
                canvas.DrawRoundRect(new SKRect(fillStart, railY - 2f, fillEnd, railY + 2f), 2f, 2f, railFill);
            }

            // Ruler frame ticks & labels
            if (dur > 0.0001)
            {
                int totalFrames = Math.Max(1, (int)Math.Round(dur * fps));
                float pxPerFrame = trackW / totalFrames;
                int minorStep = pxPerFrame < 2.2f ? 15 : pxPerFrame < 5f ? 5 : 1;
                int majorStep = minorStep == 1 ? 10 : minorStep * 2;
                if (trackW / (totalFrames / (float)majorStep) < 38f) majorStep *= 2;

                using var minorTick = new SKPaint { Color = ThemeColors.Neutral(68, 78, 100), StrokeWidth = 1f };
                using var majorTick = new SKPaint { Color = ThemeColors.Neutral(115, 130, 158), StrokeWidth = 1f };
                using var lblPaint = new SKPaint { Color = ThemeColors.Neutral(148, 163, 184), TextSize = 9.5f, IsAntialias = true };

                for (int f = 0; f <= totalFrames; f += minorStep)
                {
                    float x = trackL + (f / (float)totalFrames) * trackW;
                    bool isMajor = f % majorStep == 0 || f == totalFrames;
                    canvas.DrawLine(x, isMajor ? 3f : 8f, x, 14f, isMajor ? majorTick : minorTick);
                    if (isMajor && x < trackR - 18f)
                        canvas.DrawText($"{f}f", x + 3f, 12f, lblPaint);
                }
            }

            // Keyframe tick markers along the rail
            var keys = _keyTimes;
            if (keys != null && keys.Length > 0 && dur > 0.0001)
            {
                using var keyPaint = new SKPaint { Color = new SKColor(192, 132, 252, 200), IsAntialias = true };
                float lastDrawnX = -100f;
                for (int i = 0; i < keys.Length; i++)
                {
                    float kx = TimeToX(keys[i], trackL, trackW, dur);
                    if (kx - lastDrawnX < 3f) continue;
                    lastDrawnX = kx;
                    canvas.DrawCircle(kx, railY, 2.2f, keyPaint);
                }
            }

            // Hover ghost hairline + time badge
            if (_isHovering && !_isDragging && dur > 0.0001)
            {
                float hx = Math.Clamp(_hoverX, trackL, trackR);
                using var ghostLine = new SKPaint { Color = ThemeColors.Neutral(226, 232, 240, 80), StrokeWidth = 1f };
                canvas.DrawLine(hx, 3f, hx, h - 3f, ghostLine);
            }

            // Adobe-style Playhead Head (inverted pentagon) + vertical needle
            using var needlePaint = new SKPaint { Color = new SKColor(251, 191, 36), StrokeWidth = 1.8f, IsAntialias = true };
            canvas.DrawLine(playX, 11f, playX, h - 2f, needlePaint);

            using var head = new SKPath();
            head.MoveTo(playX - 6f, 2f);
            head.LineTo(playX + 6f, 2f);
            head.LineTo(playX + 6f, 9f);
            head.LineTo(playX, 14.5f);
            head.LineTo(playX - 6f, 9f);
            head.Close();
            using var headFill = new SKPaint { Color = _isDragging ? new SKColor(253, 224, 71) : new SKColor(251, 191, 36), IsAntialias = true };
            using var headStroke = new SKPaint { Color = ThemeColors.Neutral(15, 23, 42, 210), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
            canvas.DrawPath(head, headFill);
            canvas.DrawPath(head, headStroke);
        }
    }
}
