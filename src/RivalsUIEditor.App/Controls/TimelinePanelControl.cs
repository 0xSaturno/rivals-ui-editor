using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.App.Services;
using SkiaSharp;

namespace RivalsUIEditor.App.Controls;

public enum TimelineViewMode
{
    Dopesheet,
    CurveGraph
}

public readonly record struct TimelineKeyRef(TimelineData Timeline, int FrameIndex);

public sealed partial class TimelinePanelControl : Control
{
    private const float GutterWidth = 212f;
    private const float RulerHeight = 24f;
    private const float RowHeight = 22f;

    private enum RowKind
    {
        Master,
        MotionTrack,
        MediaTrack,
        BoneGroup,
        BoneChannel,
        OtherGroup,
        OtherChannel
    }

    private sealed class TrackRow
    {
        public RowKind Kind { get; init; }
        public string Label { get; init; } = string.Empty;
        public string? BadgeText { get; init; }
        public TimelineData? Timeline { get; init; }
        public List<TimelineData>? GroupTimelines { get; init; }
        public List<GifMediaClip>? MediaClips { get; init; }
        public MotionLayer? Motion { get; init; }
        public int BoneIndex { get; init; } = -1;
        public bool IsExpanded { get; init; }
        public float[] Times { get; init; } = Array.Empty<float>();
        public CurveType[]? CurveTypes { get; init; }
    }

    private enum DragKind
    {
        None,
        ScrubPlayhead,
        Pan,
        MarqueeBox,
        DopeKey,
        MediaMove,
        MediaTrimLeft,
        MediaTrimRight,
        MediaStretchLeft,
        MediaStretchRight,
        MotionMove,
        MotionTrimLeft,
        MotionTrimRight,
        WorkAreaStart,
        WorkAreaEnd,
        GraphKey,
        GraphHandle1,
        GraphHandle2
    }

    private RigDocument? _doc;
    private AnimationData? _anim;
    private float _currentTime;
    private float _fps = 30f;
    private bool _workAreaEnabled;
    private float _workAreaStart;
    private float _workAreaEnd;
    private int _selectedBoneIndex = -1;
    private bool _filterToSelectedBone;
    private TimelineViewMode _viewMode = TimelineViewMode.Dopesheet;

    // Blender-style layer grouping state (collapsed by default for compact view)
    private readonly HashSet<int> _expandedBones = new();
    private bool _otherGroupExpanded;
    private bool _allExpanded;

    private float _scrollX; // in seconds
    private float _pixelsPerSecond = 140f;
    private float _scrollRowY;

    // Curve graph value range
    private float _valMin = -50f;
    private float _valMax = 50f;
    private bool _autoFrameGraph = true;

    private readonly List<TrackRow> _rows = new();

    // Primary + Multi-Keyframe Selection + Active GIF Media Clip
    private BoneTimeline? _selectedTimeline;
    private int _selectedFrameIndex = -1;
    private int _selectedChannel = 0;
    private readonly HashSet<TimelineKeyRef> _selectedKeys = new();
    private TimelineClipboardData _keyClipboard = TimelineClipboardData.Empty;
    private GifMediaClip? _selectedMediaClip;
    private GifMediaClip? _dragMediaClip;
    private GifMediaClip? _dragMediaBefore;
    private MotionLayer? _selectedMotionLayer;
    private MotionLayer? _dragMotion;
    private MotionLayer? _dragMotionBefore;

    // Active drag & Marquee Box state
    private DragKind _dragKind = DragKind.None;
    private Point _dragStartPtr;
    private Point _marqueeCurrentPtr;
    private bool _marqueeDidDrag;
    private bool _marqueeAdditive;
    private HashSet<TimelineKeyRef>? _marqueeBaseSelection;
    private float _dragStartScrollX;
    private float _dragStartScrollY;
    private float _dragAnchorTime;
    private BoneTimelineSnapshot? _dragStartSnapshot;
    private bool _dragWasTimelinePresent;
    private Dictionary<TimelineData, object>? _multiDragSnapshots;
    private Dictionary<TimelineData, List<int>>? _multiDragIndices;
    private float _multiDragMinInitialTime;

    public event Action<float>? PlayheadScrubbed;
    public event Action<int>? BoneSelectedFromTimeline;
    public event Action<BoneTimeline?, int>? KeySelectionChanged;
    public event Action<GifMediaClip?>? MediaClipSelected;
    public event Action<GifMediaClip>? MediaClipDeleteRequested;
    public event Action<MotionLayer?>? MotionLayerSelected;
    public event Action<float, float, bool>? WorkAreaChanged;
    public event Action<BoneTimeline, bool, BoneTimelineSnapshot, BoneTimelineSnapshot, string>? TimelineMutationCommitted;
    public event Action<IEditorCommand, string>? TimelineBatchMutationCommitted;
    /// <summary>Apart from the other edits because it shows no toast: fitting a clip takes many small drags and cuts.</summary>
    public event Action<IEditorCommand, string>? MediaClipEditCommitted;
    public event Action? TimelineLiveUpdated;

    public BoneTimeline? SelectedTimeline => _selectedTimeline;
    public int SelectedFrameIndex => _selectedFrameIndex;
    public int SelectedKeyCount => _selectedKeys.Count;

    /// <summary>A key that can have an easing curve is selected.</summary>
    public static readonly StyledProperty<bool> HasEasedKeySelectedProperty =
        AvaloniaProperty.Register<TimelinePanelControl, bool>(nameof(HasEasedKeySelected));
    public bool HasEasedKeySelected { get => GetValue(HasEasedKeySelectedProperty); private set => SetValue(HasEasedKeySelectedProperty, value); }
    public bool HasCopiedKeys => !_keyClipboard.IsEmpty;
    public GifMediaClip? SelectedMediaClip => _selectedMediaClip;

    public void SetSelectedMotionLayer(MotionLayer? layer)
    {
        _selectedMotionLayer = layer;
        InvalidateVisual();
    }

    public void SetSelectedMediaClip(GifMediaClip? clip)
    {
        _selectedMediaClip = clip;
        InvalidateVisual();
    }

    public void SetWorkArea(bool enabled, float start, float end)
    {
        _workAreaEnabled = enabled;
        _workAreaStart = MathF.Max(0f, start);
        _workAreaEnd = MathF.Max(_workAreaStart + 0.05f, end);
        InvalidateVisual();
    }

    private (float Start, float End) GetEffectiveVisualWorkArea()
    {
        if (_workAreaEnabled && _workAreaEnd > _workAreaStart + 0.02f)
            return (_workAreaStart, _workAreaEnd);
        float content = _doc != null ? _doc.ComputeContentDuration(_anim) : (_anim?.Duration ?? 0f);
        return (0f, MathF.Max(0.5f, content));
    }

    public bool RazorSplitClipAtPlayhead()
    {
        if (_doc == null || _anim == null || _doc.MediaClips.Count == 0) return false;

        // Prefer currently selected clip if playhead is inside it; otherwise pick first clip under playhead
        GifMediaClip? target = null;
        if (_selectedMediaClip != null &&
            _doc.MediaClips.Contains(_selectedMediaClip) &&
            string.Equals(_selectedMediaClip.AnimationName, _anim.Name, StringComparison.Ordinal) &&
            _currentTime > _selectedMediaClip.TimelineStart + 0.04f &&
            _currentTime < _selectedMediaClip.TimelineEnd - 0.04f)
        {
            target = _selectedMediaClip;
        }
        else
        {
            target = _doc.MediaClips.FirstOrDefault(c =>
                string.Equals(c.AnimationName, _anim.Name, StringComparison.Ordinal) &&
                _currentTime > c.TimelineStart + 0.04f &&
                _currentTime < c.TimelineEnd - 0.04f);
        }

        if (target == null) return false;

        var cmd = GifClipManager.BuildRazorSplitCommand(_doc, target, _currentTime, out var rightClip);
        if (cmd == null) return false;

        cmd.Execute();
        _selectedMediaClip = rightClip ?? target;
        MediaClipSelected?.Invoke(_selectedMediaClip);
        MediaClipEditCommitted?.Invoke(cmd, $"Split clip '{target.Name}' at {_currentTime:F2}s");
        RebuildRows();
        InvalidateVisual();
        return true;
    }

    private void SelectMotionLayer(MotionLayer layer, TrackRow row)
    {
        _selectedMotionLayer = layer;
        _selectedMediaClip = null;
        _selectedKeys.Clear();
        MotionLayerSelected?.Invoke(layer);
        if (row.BoneIndex >= 0) BoneSelectedFromTimeline?.Invoke(row.BoneIndex);
    }

    private static IEditorCommand ExecuteNow(IEditorCommand cmd)
    {
        cmd.Execute();
        return cmd;
    }

    public TimelinePanelControl()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    public void SetContext(RigDocument? doc, AnimationData? anim, int selectedBoneIndex, bool filterSelectedBone)
    {
        bool docChanged = !ReferenceEquals(_doc, doc);
        bool animChanged = !ReferenceEquals(_anim, anim) || docChanged;
        bool boneChanged = selectedBoneIndex != _selectedBoneIndex;
        _doc = doc;
        _anim = anim;
        _fps = doc?.Header.Fps > 0 ? doc.Header.Fps : 30f;
        _selectedBoneIndex = selectedBoneIndex;
        _filterToSelectedBone = filterSelectedBone;

        if (docChanged)
            _keyClipboard = TimelineClipboardData.Empty;

        if (animChanged)
        {
            _scrollX = 0f;
            _scrollRowY = 0f;
            _selectedTimeline = null;
            _selectedFrameIndex = -1;
            _selectedKeys.Clear();
            _expandedBones.Clear();
            _otherGroupExpanded = false;
            _allExpanded = false;
        }
        else
        {
            PruneInvalidSelectedKeys();
        }

        RebuildRows();

        if (animChanged)
            FitTimelineHorizontal();

        if (_selectedTimeline == null || (_anim != null && !_anim.Timelines.Contains(_selectedTimeline)) ||
            (boneChanged && selectedBoneIndex >= 0 && _selectedTimeline.BoneIndex != selectedBoneIndex))
        {
            var nextTl = PickDefaultBoneTimeline();
            if (nextTl != null)
            {
                _selectedTimeline = nextTl;
                _selectedFrameIndex = _selectedTimeline.Times.Length > 0 ? 0 : -1;
                _autoFrameGraph = true;
            }
        }

        if ((boneChanged || animChanged) && selectedBoneIndex >= 0)
            ScrollToBone(selectedBoneIndex);

        if (_autoFrameGraph)
            FitGraphVertical();

        InvalidateVisual();
    }

    public void ScrollToBone(int boneIndex)
    {
        if (boneIndex < 0 || _anim == null) return;
        float viewHeight = (float)Bounds.Height - RulerHeight;
        if (viewHeight <= RowHeight) return;

        int targetIndex = -1;
        int totalRows;

        if (_viewMode == TimelineViewMode.CurveGraph)
        {
            var tls = GetVisibleBoneTimelines().ToList();
            totalRows = tls.Count;
            for (int i = 0; i < tls.Count; i++)
            {
                if (tls[i].BoneIndex == boneIndex)
                {
                    targetIndex = i;
                    break;
                }
            }
        }
        else
        {
            totalRows = _rows.Count;
            for (int i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].BoneIndex == boneIndex)
                {
                    targetIndex = i;
                    break;
                }
            }
        }

        if (targetIndex < 0) return;

        float rowTop = targetIndex * RowHeight;
        float rowBottom = rowTop + RowHeight;
        if (rowTop < _scrollRowY || rowBottom > _scrollRowY + viewHeight)
        {
            float maxScroll = MathF.Max(0f, totalRows * RowHeight - viewHeight);
            _scrollRowY = Math.Clamp(rowTop - (viewHeight - RowHeight) * 0.4f, 0f, maxScroll);
        }
    }

    public void SetCurrentTime(float time)
    {
        _currentTime = time;
        InvalidateVisual();
    }

    public void SetViewMode(TimelineViewMode mode)
    {
        _viewMode = mode;
        if (mode == TimelineViewMode.CurveGraph)
        {
            if (_selectedTimeline == null)
                _selectedTimeline = PickDefaultBoneTimeline();
            FitGraphVertical();
        }
        if (_selectedBoneIndex >= 0)
            ScrollToBone(_selectedBoneIndex);
        InvalidateVisual();
    }

    public void ToggleExpandAllTracks()
    {
        if (_anim == null) return;
        _allExpanded = !_allExpanded;
        _expandedBones.Clear();
        if (_allExpanded)
        {
            foreach (var bt in _anim.Timelines.OfType<BoneTimeline>())
                _expandedBones.Add(bt.BoneIndex);
            _otherGroupExpanded = true;
        }
        else
        {
            _otherGroupExpanded = false;
        }
        RebuildRows();
        ClampVerticalScroll();
        InvalidateVisual();
    }

    public int SelectAllVisibleKeys()
    {
        if (_anim == null) return 0;
        _selectedKeys.Clear();

        foreach (var bt in GetVisibleBoneTimelines())
        {
            for (int f = 0; f < bt.Times.Length; f++)
                _selectedKeys.Add(new TimelineKeyRef(bt, f));
        }

        if (!_filterToSelectedBone)
        {
            foreach (var tl in _anim.Timelines)
            {
                if (tl is SlotAttachmentTimeline sat)
                {
                    for (int f = 0; f < sat.Times.Length; f++)
                        _selectedKeys.Add(new TimelineKeyRef(sat, f));
                }
                else if (tl is SlotColorTimeline sct)
                {
                    for (int f = 0; f < sct.Times.Length; f++)
                        _selectedKeys.Add(new TimelineKeyRef(sct, f));
                }
            }
        }

        if (_selectedKeys.Count > 0)
        {
            var firstBone = _selectedKeys.FirstOrDefault(k => k.Timeline is BoneTimeline);
            if (firstBone.Timeline is BoneTimeline firstBt)
            {
                _selectedTimeline = firstBt;
                _selectedFrameIndex = firstBone.FrameIndex;
                KeySelectionChanged?.Invoke(_selectedTimeline, _selectedFrameIndex);
            }
        }

        InvalidateVisual();
        return _selectedKeys.Count;
    }

    public void ClearKeySelection()
    {
        if (_selectedKeys.Count == 0) return;
        _selectedKeys.Clear();
        InvalidateVisual();
    }

    public void FitTimelineHorizontal()
    {
        if (_anim == null || Bounds.Width <= GutterWidth + 40) return;
        float dur = MathF.Max(0.5f, _anim.Duration);
        float avail = (float)Bounds.Width - GutterWidth - 36f;
        _pixelsPerSecond = Math.Clamp(avail / dur, 20f, 800f);
        _scrollX = 0f;
        InvalidateVisual();
    }

    public void FitGraphVertical()
    {
        if (_selectedTimeline == null || _selectedTimeline.Times.Length == 0)
        {
            _valMin = -45f;
            _valMax = 45f;
            return;
        }

        float min = float.MaxValue, max = float.MinValue;
        foreach (float v in _selectedTimeline.Values)
        {
            if (v < min) min = v;
            if (v > max) max = v;
        }
        foreach (var bez in _selectedTimeline.Beziers)
        {
            if (bez == null) continue;
            foreach (var h in bez)
            {
                if (h.Cy1 < min) min = h.Cy1;
                if (h.Cy1 > max) max = h.Cy1;
                if (h.Cy2 < min) min = h.Cy2;
                if (h.Cy2 > max) max = h.Cy2;
            }
        }

        if (min == float.MaxValue) { min = -10f; max = 10f; }
        float span = max - min;
        if (span < 1f) { float mid = (min + max) * 0.5f; min = mid - 10f; max = mid + 10f; }
        else { float pad = span * 0.18f; min -= pad; max += pad; }

        _valMin = min;
        _valMax = max;
        _autoFrameGraph = false;
    }

    public int ApplyPresetToSelected(BezierPreset preset)
    {
        if (_anim == null) return 0;

        var targets = GetEffectiveSelectedKeys();
        if (targets.Count == 0) return 0;

        var grouped = targets
            .GroupBy(k => k.Timeline)
            .ToList();

        var cmds = new List<IEditorCommand>();
        int totalSegments = 0;

        foreach (var group in grouped)
        {
            var tl = group.Key;
            float[] times = GetTimelineTimes(tl);
            if (times.Length < 2) continue;
            if (tl is not (BoneTimeline or SlotColorTimeline)) continue;

            var segSet = new HashSet<int>();
            var frames = group.Select(k => k.FrameIndex).Distinct().OrderBy(i => i).ToList();
            foreach (int f in frames)
            {
                if (f >= 0 && f < times.Length - 1)
                    segSet.Add(f);
            }
            // If only the very last keyframe on this timeline was selected, apply to its incoming segment
            if (segSet.Count == 0 && frames.Count == 1 && frames[0] == times.Length - 1 && times.Length >= 2)
                segSet.Add(times.Length - 2);

            if (segSet.Count == 0) continue;

            if (tl is BoneTimeline bt)
            {
                var before = TimelineEditor.Snapshot(bt);
                foreach (int seg in segSet)
                    TimelineEditor.ApplyCurvePreset(bt, seg, preset);
                var after = TimelineEditor.Snapshot(bt);
                cmds.Add(new BoneTimelineMutationCommand($"Curve {preset}", _anim, bt, true, before, after));
            }
            else if (tl is SlotColorTimeline sct)
            {
                var before = TimelineEditor.Snapshot(sct);
                foreach (int seg in segSet)
                    TimelineEditor.ApplyCurvePreset(sct, seg, preset);
                var after = TimelineEditor.Snapshot(sct);
                cmds.Add(new SlotColorTimelineMutationCommand($"Curve {preset}", _anim, sct, true, before, after));
            }
            totalSegments += segSet.Count;
        }

        if (cmds.Count == 0) return 0;

        string desc = totalSegments == 1
            ? $"Curve {preset}"
            : $"Curve {preset} ({totalSegments} segments)";

        if (cmds.Count == 1 && cmds[0] is BoneTimelineMutationCommand && TimelineBatchMutationCommitted == null && grouped[0].Key is BoneTimeline singleBt)
        {
            TimelineMutationCommitted?.Invoke(singleBt, true, TimelineEditor.Snapshot(singleBt), TimelineEditor.Snapshot(singleBt), desc);
        }
        else
        {
            IEditorCommand batch = cmds.Count == 1 ? cmds[0] : new CompositeCommand(desc, cmds);
            TimelineBatchMutationCommitted?.Invoke(batch, desc);
        }

        RebuildRows();
        FitGraphVertical();
        InvalidateVisual();
        return totalSegments;
    }

    public int DeleteSelectedKey()
    {
        if (_anim == null) return 0;

        var targets = GetEffectiveSelectedKeys();
        if (targets.Count == 0)
        {
            if (_selectedMotionLayer != null && _doc != null && _doc.MotionLayers.Contains(_selectedMotionLayer))
            {
                var layer = _selectedMotionLayer;
                _selectedMotionLayer = null;
                TimelineBatchMutationCommitted?.Invoke(ExecuteNow(AnimationPresets.BuildRemoveLayerCommand(_doc, _anim, layer)),
                    $"Deleted {layer.KindLabel} motion layer");
                MotionLayerSelected?.Invoke(null);
                RebuildRows();
                InvalidateVisual();
                return 1;
            }
            if (_selectedMediaClip != null && _doc != null && _doc.MediaClips.Contains(_selectedMediaClip))
            {
                var toDel = _selectedMediaClip;
                _selectedMediaClip = null;
                MediaClipDeleteRequested?.Invoke(toDel);
                return 1;
            }
            return 0;
        }

        var cmds = new List<IEditorCommand>();
        int deletedCount = 0;

        foreach (var group in targets.GroupBy(k => k.Timeline))
        {
            var tl = group.Key;
            float[] times = GetTimelineTimes(tl);
            var framesDesc = group.Select(k => k.FrameIndex)
                .Where(i => i >= 0 && i < times.Length)
                .Distinct()
                .OrderByDescending(i => i)
                .ToList();
            if (framesDesc.Count == 0) continue;

            var before = SnapshotTimeline(tl);
            if (before == null) continue;
            foreach (int f in framesDesc)
            {
                if (DeleteTimelineKey(tl, f))
                    deletedCount++;
            }
            var after = SnapshotTimeline(tl);
            if (after == null) continue;
            if (GetTimelineTimes(tl).Length == 0)
                _anim.Timelines.Remove(tl);
            var cmd = CreateTimelineMutationCommand($"Delete {framesDesc.Count} key(s)", _anim, tl, before, after);
            if (cmd != null) cmds.Add(cmd);
        }

        if (deletedCount == 0 || cmds.Count == 0) return 0;

        _anim.RecomputeDuration();
        _selectedKeys.Clear();
        if (_selectedTimeline != null && _selectedFrameIndex >= _selectedTimeline.Times.Length)
            _selectedFrameIndex = _selectedTimeline.Times.Length - 1;

        string desc = deletedCount == 1 ? "Delete Keyframe" : $"Delete {deletedCount} Keyframes";
        IEditorCommand batch = cmds.Count == 1 ? cmds[0] : new CompositeCommand(desc, cmds);
        TimelineBatchMutationCommitted?.Invoke(batch, desc);

        RebuildRows();
        InvalidateVisual();
        return deletedCount;
    }

    public int CopySelectedKeys()
    {
        if (_anim == null) return 0;
        var targets = GetEffectiveSelectedKeys();
        if (targets.Count == 0) return 0;

        _keyClipboard = TimelineEditor.CopyKeyframes(targets.Select(k => (k.Timeline, k.FrameIndex)));
        return _keyClipboard.TotalCount;
    }

    public int PasteCopiedKeysAtPlayhead()
    {
        if (_anim == null || _keyClipboard.IsEmpty) return 0;

        int maxBones = _doc?.Bones.Count ?? int.MaxValue;
        int maxSlots = _doc?.Slots.Count ?? int.MaxValue;
        var (cmd, pastedRefs) = TimelineEditor.PasteKeyframes(
            _anim,
            _keyClipboard,
            _currentTime,
            _fps,
            maxBones,
            maxSlots);

        if (cmd == null || pastedRefs.Count == 0) return 0;

        _selectedKeys.Clear();
        foreach (var (tl, f) in pastedRefs)
            _selectedKeys.Add(new TimelineKeyRef(tl, f));

        var firstBone = pastedRefs.FirstOrDefault(k => k.Timeline is BoneTimeline);
        if (firstBone.Timeline is BoneTimeline firstBt)
        {
            _selectedTimeline = firstBt;
            _selectedFrameIndex = firstBone.FrameIndex;
            KeySelectionChanged?.Invoke(_selectedTimeline, _selectedFrameIndex);
        }

        string desc = pastedRefs.Count == 1
            ? $"Paste Keyframe at {_currentTime:F2}s"
            : $"Paste {pastedRefs.Count} Keyframes at {_currentTime:F2}s";
        TimelineBatchMutationCommitted?.Invoke(cmd, desc);

        RebuildRows();
        if (_viewMode == TimelineViewMode.CurveGraph)
            FitGraphVertical();
        ClampVerticalScroll();
        InvalidateVisual();
        return pastedRefs.Count;
    }

    private List<TimelineKeyRef> GetEffectiveSelectedKeys()
    {
        PruneInvalidSelectedKeys();
        return _selectedKeys.ToList();
    }

    private void PruneInvalidSelectedKeys()
    {
        if (_anim == null)
        {
            _selectedKeys.Clear();
            return;
        }
        _selectedKeys.RemoveWhere(k =>
            !_anim.Timelines.Contains(k.Timeline) ||
            k.FrameIndex < 0 ||
            k.FrameIndex >= GetTimelineTimes(k.Timeline).Length);
    }

    private static float[] GetTimelineTimes(TimelineData tl) => tl switch
    {
        BoneTimeline bt => bt.Times,
        SlotAttachmentTimeline sat => sat.Times,
        SlotColorTimeline sct => sct.Times,
        _ => Array.Empty<float>()
    };

    private static object? SnapshotTimeline(TimelineData tl) => tl switch
    {
        BoneTimeline bt => TimelineEditor.Snapshot(bt),
        SlotAttachmentTimeline sat => TimelineEditor.Snapshot(sat),
        SlotColorTimeline sct => TimelineEditor.Snapshot(sct),
        _ => null
    };

    private static void RestoreTimeline(TimelineData tl, object snap)
    {
        switch (tl)
        {
            case BoneTimeline bt when snap is BoneTimelineSnapshot bs:
                TimelineEditor.Restore(bt, bs);
                break;
            case SlotAttachmentTimeline sat when snap is SlotAttachmentTimelineSnapshot sas:
                TimelineEditor.Restore(sat, sas);
                break;
            case SlotColorTimeline sct when snap is SlotColorTimelineSnapshot scs:
                TimelineEditor.Restore(sct, scs);
                break;
        }
    }

    private static void MoveTimelineKey(TimelineData tl, int frameIndex, float newTime)
    {
        switch (tl)
        {
            case BoneTimeline bt: TimelineEditor.MoveBoneKey(bt, frameIndex, newTime); break;
            case SlotAttachmentTimeline sat: TimelineEditor.MoveSlotAttachmentKey(sat, frameIndex, newTime); break;
            case SlotColorTimeline sct: TimelineEditor.MoveSlotColorKey(sct, frameIndex, newTime); break;
        }
    }

    private static bool DeleteTimelineKey(TimelineData tl, int frameIndex) => tl switch
    {
        BoneTimeline bt => TimelineEditor.DeleteBoneKey(bt, frameIndex),
        SlotAttachmentTimeline sat => TimelineEditor.DeleteSlotAttachmentKey(sat, frameIndex),
        SlotColorTimeline sct => TimelineEditor.DeleteSlotColorKey(sct, frameIndex),
        _ => false
    };

    private static IEditorCommand? CreateTimelineMutationCommand(string desc, AnimationData anim, TimelineData tl, object before, object after) => tl switch
    {
        BoneTimeline bt when before is BoneTimelineSnapshot b && after is BoneTimelineSnapshot a =>
            new BoneTimelineMutationCommand(desc, anim, bt, true, b, a),
        SlotAttachmentTimeline sat when before is SlotAttachmentTimelineSnapshot b && after is SlotAttachmentTimelineSnapshot a =>
            new SlotAttachmentTimelineMutationCommand(desc, anim, sat, true, b, a),
        SlotColorTimeline sct when before is SlotColorTimelineSnapshot b && after is SlotColorTimelineSnapshot a =>
            new SlotColorTimelineMutationCommand(desc, anim, sct, true, b, a),
        _ => null
    };

    private static bool SnapshotTimesChanged(object before, object after)
    {
        float[] bt = before switch
        {
            BoneTimelineSnapshot s => s.Times,
            SlotAttachmentTimelineSnapshot s => s.Times,
            SlotColorTimelineSnapshot s => s.Times,
            _ => Array.Empty<float>()
        };
        float[] at = after switch
        {
            BoneTimelineSnapshot s => s.Times,
            SlotAttachmentTimelineSnapshot s => s.Times,
            SlotColorTimelineSnapshot s => s.Times,
            _ => Array.Empty<float>()
        };
        if (bt.Length != at.Length) return true;
        for (int i = 0; i < bt.Length; i++)
            if (MathF.Abs(bt[i] - at[i]) > 1e-5f) return true;
        return false;
    }

    private IEnumerable<BoneTimeline> GetVisibleBoneTimelines()
    {
        if (_anim == null) yield break;
        foreach (var bt in _anim.Timelines.OfType<BoneTimeline>()
                     .Where(bt => !_filterToSelectedBone || _selectedBoneIndex < 0 || bt.BoneIndex == _selectedBoneIndex)
                     .OrderBy(bt => bt.BoneIndex)
                     .ThenBy(bt => bt.Kind))
        {
            yield return bt;
        }
    }

    private BoneTimeline? PickDefaultBoneTimeline()
    {
        if (_anim == null) return null;
        if (_selectedBoneIndex >= 0)
        {
            var match = _anim.Timelines.OfType<BoneTimeline>().FirstOrDefault(b => b.BoneIndex == _selectedBoneIndex);
            if (match != null) return match;
        }
        return _anim.Timelines.OfType<BoneTimeline>().FirstOrDefault();
    }

    private static float[] CollectMergedTimes(IEnumerable<float[]> timeArrays)
    {
        var all = new List<float>();
        foreach (var arr in timeArrays)
            for (int i = 0; i < arr.Length; i++)
                all.Add(arr[i]);
        if (all.Count == 0) return Array.Empty<float>();
        all.Sort();
        var merged = new List<float>(all.Count) { all[0] };
        for (int i = 1; i < all.Count; i++)
        {
            if (all[i] - merged[^1] > TimelineEditor.TimeEpsilon)
                merged.Add(all[i]);
        }
        return merged.ToArray();
    }

    private static CurveType[] CollectSummaryCurveTypes(IReadOnlyList<BoneTimeline> tls, float[] summaryTimes)
    {
        var result = new CurveType[summaryTimes.Length];
        for (int i = 0; i < summaryTimes.Length; i++)
        {
            float t = summaryTimes[i];
            CurveType best = CurveType.Linear;
            for (int j = 0; j < tls.Count; j++)
            {
                int fi = TimelineEditor.FindFrameIndex(tls[j].Times, t);
                if (fi >= 0 && fi < tls[j].CurveTypes.Length)
                {
                    var ct = tls[j].CurveTypes[fi];
                    if (ct == CurveType.Bezier) { best = CurveType.Bezier; break; }
                    if (ct == CurveType.Stepped) best = CurveType.Stepped;
                }
            }
            result[i] = best;
        }
        return result;
    }

    private void RebuildRows()
    {
        _rows.Clear();
        if (_doc == null || _anim == null) return;

        var visibleBoneTls = GetVisibleBoneTimelines().ToList();

        // Row 0: Master Summary across visible bone + slot tracks
        var masterTls = new List<TimelineData>(visibleBoneTls);
        if (!_filterToSelectedBone)
        {
            foreach (var tl in _anim.Timelines)
                if (tl is SlotAttachmentTimeline or SlotColorTimeline)
                    masterTls.Add(tl);
        }
        _rows.Add(new TrackRow
        {
            Kind = RowKind.Master,
            Label = $"Summary ({_anim.Name})",
            BadgeText = $"{visibleBoneTls.Select(b => b.BoneIndex).Distinct().Count()}B",
            GroupTimelines = masterTls,
            Times = CollectMergedTimes(masterTls.Select(GetTimelineTimes)),
            IsExpanded = _allExpanded
        });

        // Motion preset adjustment layers: one bar per layer, above every keyframe track
        foreach (var layer in _doc.MotionLayers)
        {
            if (!string.Equals(layer.AnimationName, _anim.Name, StringComparison.Ordinal)) continue;
            if (_filterToSelectedBone && _selectedBoneIndex >= 0 && (layer.TargetsSlot || layer.BoneIndex != _selectedBoneIndex)) continue;
            _rows.Add(new TrackRow
            {
                Kind = RowKind.MotionTrack,
                Label = $"{layer.KindLabel} · {layer.TargetName(_doc)}",
                BadgeText = layer.Enabled ? "FX" : "OFF",
                BoneIndex = layer.TargetsSlot ? -1 : layer.BoneIndex,
                Motion = layer
            });
        }

        // Premiere Pro–style GIF Media Clip Tracks (each GIF bone gets a media clip row + expandable transform channels!)
        var mediaBoneIndices = new HashSet<int>();
        var animMediaClips = _doc.MediaClips
            .Where(c => string.Equals(c.AnimationName, _anim.Name, StringComparison.Ordinal))
            .Where(c => !_filterToSelectedBone || _selectedBoneIndex < 0 || c.BoneIndex == _selectedBoneIndex)
            .GroupBy(c => c.BoneIndex)
            .OrderBy(g => g.Key)
            .ToList();

        foreach (var mg in animMediaClips)
        {
            int boneIdx = mg.Key;
            mediaBoneIndices.Add(boneIdx);
            var clips = mg.OrderBy(c => c.TimelineStart).ToList();
            var boneTlsForMedia = visibleBoneTls.Where(b => b.BoneIndex == boneIdx).OrderBy(b => b.Kind).ToList();
            string bName = boneIdx >= 0 && boneIdx < _doc.Bones.Count
                ? _doc.Bones[boneIdx].Name
                : clips[0].Name;
            bool expanded = _expandedBones.Contains(boneIdx) || (_filterToSelectedBone && _selectedBoneIndex == boneIdx);

            _rows.Add(new TrackRow
            {
                Kind = RowKind.MediaTrack,
                Label = bName,
                BadgeText = _doc.FindGifSource(clips[0].SourceId)?.IsVideo == true ? "VID" : "GIF",
                BoneIndex = boneIdx,
                MediaClips = clips,
                GroupTimelines = boneTlsForMedia.Cast<TimelineData>().ToList(),
                Timeline = boneTlsForMedia.FirstOrDefault(),
                IsExpanded = expanded,
                Times = CollectMergedTimes(boneTlsForMedia.Select(b => b.Times))
            });

            if (expanded)
            {
                foreach (var bt in boneTlsForMedia)
                {
                    _rows.Add(new TrackRow
                    {
                        Kind = RowKind.BoneChannel,
                        Label = bt.Kind.ToString(),
                        Timeline = bt,
                        BoneIndex = bt.BoneIndex,
                        Times = bt.Times,
                        CurveTypes = bt.CurveTypes
                    });
                }
            }
        }

        // Blender-style grouped Bone Layers (collapsed by default -> 1 compact row per bone!)
        foreach (var boneGroup in visibleBoneTls.GroupBy(b => b.BoneIndex).OrderBy(g => g.Key))
        {
            int boneIdx = boneGroup.Key;
            if (mediaBoneIndices.Contains(boneIdx)) continue;
            var groupTls = boneGroup.OrderBy(b => b.Kind).ToList();
            string bName = boneIdx >= 0 && boneIdx < _doc.Bones.Count
                ? _doc.Bones[boneIdx].Name
                : $"bone#{boneIdx}";

            // Auto-expand when filtering to a single selected bone so all its channels are immediately visible
            bool expanded = _expandedBones.Contains(boneIdx) || (_filterToSelectedBone && _selectedBoneIndex == boneIdx);
            var mergedTimes = CollectMergedTimes(groupTls.Select(b => b.Times));
            var summaryCurves = CollectSummaryCurveTypes(groupTls, mergedTimes);

            _rows.Add(new TrackRow
            {
                Kind = RowKind.BoneGroup,
                Label = bName,
                BadgeText = groupTls.Count.ToString(),
                BoneIndex = boneIdx,
                GroupTimelines = groupTls.Cast<TimelineData>().ToList(),
                Timeline = groupTls[0],
                IsExpanded = expanded,
                Times = mergedTimes,
                CurveTypes = summaryCurves
            });

            if (expanded)
            {
                foreach (var bt in groupTls)
                {
                    _rows.Add(new TrackRow
                    {
                        Kind = RowKind.BoneChannel,
                        Label = bt.Kind.ToString(),
                        Timeline = bt,
                        BoneIndex = bt.BoneIndex,
                        Times = bt.Times,
                        CurveTypes = bt.CurveTypes
                    });
                }
            }
        }

        // Collapsible group for non-bone timelines (Slots, Colors, Deforms, DrawOrder)
        if (!_filterToSelectedBone)
        {
            var otherRows = new List<TrackRow>();
            foreach (var tl in _anim.Timelines)
            {
                if (tl is BoneTimeline) continue;
                switch (tl)
                {
                    case SlotAttachmentTimeline sat:
                    {
                        string sName = sat.SlotIndex >= 0 && sat.SlotIndex < _doc.Slots.Count ? _doc.Slots[sat.SlotIndex].Name : $"slot#{sat.SlotIndex}";
                        otherRows.Add(new TrackRow { Kind = RowKind.OtherChannel, Label = $"{sName} · Attach", Timeline = sat, Times = sat.Times });
                        break;
                    }
                    case SlotColorTimeline sct:
                    {
                        string sName = sct.SlotIndex >= 0 && sct.SlotIndex < _doc.Slots.Count ? _doc.Slots[sct.SlotIndex].Name : $"slot#{sct.SlotIndex}";
                        otherRows.Add(new TrackRow { Kind = RowKind.OtherChannel, Label = $"{sName} · {sct.Kind}", Timeline = sct, Times = sct.Times, CurveTypes = sct.CurveTypes });
                        break;
                    }
                    case DeformTimeline dt:
                    {
                        string sName = dt.SlotIndex >= 0 && dt.SlotIndex < _doc.Slots.Count ? _doc.Slots[dt.SlotIndex].Name : $"slot#{dt.SlotIndex}";
                        otherRows.Add(new TrackRow { Kind = RowKind.OtherChannel, Label = $"Deform · {sName}", Timeline = dt, Times = dt.Times, CurveTypes = dt.CurveTypes });
                        break;
                    }
                    case DrawOrderTimeline dot:
                        otherRows.Add(new TrackRow { Kind = RowKind.OtherChannel, Label = "Draw Order", Timeline = dot, Times = dot.Keys.Select(k => k.Time).ToArray() });
                        break;
                }
            }

            if (otherRows.Count > 0)
            {
                var editableOtherTls = otherRows
                    .Select(r => r.Timeline)
                    .Where(t => t is SlotAttachmentTimeline or SlotColorTimeline)
                    .Cast<TimelineData>()
                    .ToList();
                _rows.Add(new TrackRow
                {
                    Kind = RowKind.OtherGroup,
                    Label = "Slots & Deforms",
                    BadgeText = otherRows.Count.ToString(),
                    GroupTimelines = editableOtherTls,
                    IsExpanded = _otherGroupExpanded,
                    Times = CollectMergedTimes(otherRows.Select(r => r.Times))
                });
                if (_otherGroupExpanded)
                    _rows.AddRange(otherRows);
            }
        }
    }

    private void ClampVerticalScroll()
    {
        float maxScroll = MathF.Max(0f, _rows.Count * RowHeight - MathF.Max(1f, (float)Bounds.Height - RulerHeight));
        _scrollRowY = Math.Clamp(_scrollRowY, 0f, maxScroll);
    }

    private float TimeToX(float t) => GutterWidth + (t - _scrollX) * _pixelsPerSecond;
    private float XToTime(float x) => MathF.Max(0f, _scrollX + (x - GutterWidth) / _pixelsPerSecond);

    private float ValueToY(float v)
    {
        float top = RulerHeight + 14f;
        float bottom = (float)Bounds.Height - 14f;
        float span = MathF.Max(1e-4f, _valMax - _valMin);
        float norm = (v - _valMin) / span;
        return bottom - norm * (bottom - top);
    }

    private float YToValue(float y)
    {
        float top = RulerHeight + 14f;
        float bottom = (float)Bounds.Height - 14f;
        float h = MathF.Max(1f, bottom - top);
        float norm = (bottom - y) / h;
        return _valMin + norm * (_valMax - _valMin);
    }

    /// <summary>Resolves all underlying editable (TimelineData, FrameIndex) pairs represented by a diamond on a row.</summary>
    private static List<TimelineKeyRef> ResolveKeysForRowDiamond(TrackRow row, int diamondIndex)
    {
        var keys = new List<TimelineKeyRef>();
        if (diamondIndex < 0 || diamondIndex >= row.Times.Length) return keys;

        if ((row.Kind == RowKind.BoneChannel || row.Kind == RowKind.OtherChannel) &&
            row.Timeline is BoneTimeline or SlotAttachmentTimeline or SlotColorTimeline)
        {
            var times = GetTimelineTimes(row.Timeline);
            if (diamondIndex < times.Length)
                keys.Add(new TimelineKeyRef(row.Timeline, diamondIndex));
            return keys;
        }

        if ((row.Kind is RowKind.BoneGroup or RowKind.Master or RowKind.OtherGroup) && row.GroupTimelines != null)
        {
            float t = row.Times[diamondIndex];
            for (int i = 0; i < row.GroupTimelines.Count; i++)
            {
                var gtl = row.GroupTimelines[i];
                int fi = TimelineEditor.FindFrameIndex(GetTimelineTimes(gtl), t);
                if (fi >= 0)
                    keys.Add(new TimelineKeyRef(gtl, fi));
            }
        }

        return keys;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var pt = e.GetCurrentPoint(this);
        var pos = pt.Position;
        var props = pt.Properties;

        if (props.IsRightButtonPressed || props.IsMiddleButtonPressed)
        {
            _panFromRightClick = props.IsRightButtonPressed;
            _dragKind = DragKind.Pan;
            _dragStartPtr = pos;
            _dragStartScrollX = _scrollX;
            _dragStartScrollY = _scrollRowY;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed || _anim == null) return;

        // 1. Clicking top ruler: check draggable Work Area [In / Out] handles first, else scrub playhead
        if (pos.X >= GutterWidth && pos.Y <= RulerHeight)
        {
            var (waStart, waEnd) = GetEffectiveVisualWorkArea();
            float startX = TimeToX(waStart);
            float endX = TimeToX(waEnd);
            float px = (float)pos.X;

            // Prioritize End handle when close to both, or whichever is closer within 9px
            bool hitEnd = MathF.Abs(px - endX) <= 9f;
            bool hitStart = MathF.Abs(px - startX) <= 9f;
            if (hitEnd && (!hitStart || MathF.Abs(px - endX) <= MathF.Abs(px - startX)))
            {
                _workAreaStart = waStart;
                _workAreaEnd = waEnd;
                _workAreaEnabled = true;
                _dragKind = DragKind.WorkAreaEnd;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }
            if (hitStart)
            {
                _workAreaStart = waStart;
                _workAreaEnd = waEnd;
                _workAreaEnabled = true;
                _dragKind = DragKind.WorkAreaStart;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }

            _dragKind = DragKind.ScrubPlayhead;
            float t = XToTime(px);
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                t = TimelineEditor.SnapToFrame(t, _fps);
            PlayheadScrubbed?.Invoke(t);
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (_viewMode == TimelineViewMode.Dopesheet)
            HandleDopesheetPointerDown(pos, e);
        else
            HandleGraphPointerDown(pos, e);
    }

    private void HandleDopesheetPointerDown(Point pos, PointerPressedEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        // Ctrl + Drag anywhere inside the Dopesheet track area -> Marquee Box Selection (or Ctrl+Click toggle on a key)
        if (ctrl && pos.X >= GutterWidth && pos.Y > RulerHeight)
        {
            _dragKind = DragKind.MarqueeBox;
            _dragStartPtr = pos;
            _marqueeCurrentPtr = pos;
            _marqueeDidDrag = false;
            _marqueeAdditive = shift;
            _marqueeBaseSelection = new HashSet<TimelineKeyRef>(_selectedKeys);
            e.Pointer.Capture(this);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        int rowIdx = (int)MathF.Floor(((float)pos.Y - RulerHeight + _scrollRowY) / RowHeight);
        if (rowIdx < 0 || rowIdx >= _rows.Count)
        {
            if (pos.X >= GutterWidth)
            {
                _selectedKeys.Clear();
                BeginScrubPlayhead(pos, shift, e);
            }
            return;
        }

        var row = _rows[rowIdx];

        // Click on left gutter: expand/collapse bone group or select bone/track
        if (pos.X < GutterWidth)
        {
            if (row.Kind == RowKind.Master && pos.X < 24)
            {
                ToggleExpandAllTracks();
                e.Handled = true;
                return;
            }
            if (row.Kind == RowKind.OtherGroup)
            {
                _otherGroupExpanded = !_otherGroupExpanded;
                RebuildRows();
                ClampVerticalScroll();
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (row.Kind == RowKind.MotionTrack && row.Motion is { } gl)
            {
                SelectMotionLayer(gl, row);
                // Badge toggles the layer on/off
                if (pos.X >= GutterWidth - 34)
                {
                    var before = gl.Clone();
                    gl.Enabled = !gl.Enabled;
                    TimelineBatchMutationCommitted?.Invoke(AnimationPresets.BuildEditLayerCommand(
                        $"{(gl.Enabled ? "Enable" : "Disable")} {gl.KindLabel} layer", _anim, gl, before),
                        $"{gl.KindLabel} layer {(gl.Enabled ? "on" : "off")}");
                    MotionLayerSelected?.Invoke(gl);
                    RebuildRows();
                }
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (row.Kind is RowKind.BoneGroup or RowKind.MediaTrack)
            {
                bool hitChevron = pos.X <= 24 || e.ClickCount == 2;
                if (hitChevron)
                {
                    if (!_expandedBones.Remove(row.BoneIndex))
                        _expandedBones.Add(row.BoneIndex);
                    RebuildRows();
                    ClampVerticalScroll();
                }

                if (row.Kind == RowKind.MediaTrack && row.MediaClips is { Count: > 0 })
                {
                    _selectedMediaClip = row.MediaClips[0];
                    MediaClipSelected?.Invoke(_selectedMediaClip);
                }

                if (row.Timeline is BoneTimeline firstBt)
                {
                    _selectedTimeline = firstBt;
                    _selectedFrameIndex = firstBt.Times.Length > 0 ? 0 : -1;
                    _autoFrameGraph = true;
                    KeySelectionChanged?.Invoke(_selectedTimeline, _selectedFrameIndex);
                }
                if (row.BoneIndex >= 0) BoneSelectedFromTimeline?.Invoke(row.BoneIndex);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (row.Timeline is BoneTimeline bt)
            {
                _selectedTimeline = bt;
                _selectedFrameIndex = bt.Times.Length > 0 ? 0 : -1;
                _autoFrameGraph = true;
                KeySelectionChanged?.Invoke(_selectedTimeline, _selectedFrameIndex);
                if (row.BoneIndex >= 0) BoneSelectedFromTimeline?.Invoke(row.BoneIndex);
                InvalidateVisual();
            }
            e.Handled = true;
            return;
        }

        // Motion layer bar: body = move, edges = trim
        if (row.Kind == RowKind.MotionTrack && row.Motion is { } ml)
        {
            float px = (float)pos.X;
            float x0 = TimeToX(ml.Start);
            float x1 = TimeToX(ml.End);
            SelectMotionLayer(ml, row);
            if (px >= x0 - 4f && px <= x1 + 4f)
            {
                float edgeTol = MathF.Min(8f, MathF.Max(4f, (x1 - x0) * 0.2f));
                _dragKind = MathF.Abs(px - x0) <= edgeTol ? DragKind.MotionTrimLeft
                    : MathF.Abs(px - x1) <= edgeTol ? DragKind.MotionTrimRight
                    : DragKind.MotionMove;
                _dragMotion = ml;
                _dragMotionBefore = ml.Clone();
                _dragStartPtr = pos;
                _dragAnchorTime = XToTime(px);
                e.Pointer.Capture(this);
            }
            else
            {
                BeginScrubPlayhead(pos, e.KeyModifiers.HasFlag(KeyModifiers.Shift), e);
            }
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        // Premiere Pro–style GIF Media Clip hit-test (Body = Move, Left/Right edge = Trim, Alt+Edge = Rate Stretch!)
        if (row.Kind == RowKind.MediaTrack && row.MediaClips != null)
        {
            float px = (float)pos.X;
            bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            for (int i = row.MediaClips.Count - 1; i >= 0; i--)
            {
                var clip = row.MediaClips[i];
                float x0 = TimeToX(clip.TimelineStart);
                float x1 = TimeToX(clip.TimelineEnd);
                if (px < x0 - 4f || px > x1 + 4f) continue;

                _selectedMediaClip = clip;
                MediaClipSelected?.Invoke(clip);
                if (row.BoneIndex >= 0) BoneSelectedFromTimeline?.Invoke(row.BoneIndex);
                if (row.Timeline is BoneTimeline bt)
                {
                    _selectedTimeline = bt;
                    _selectedFrameIndex = bt.Times.Length > 0 ? 0 : -1;
                }

                float edgeTol = MathF.Min(8f, MathF.Max(4f, (x1 - x0) * 0.2f));
                if (MathF.Abs(px - x0) <= edgeTol)
                    _dragKind = alt ? DragKind.MediaStretchLeft : DragKind.MediaTrimLeft;
                else if (MathF.Abs(px - x1) <= edgeTol)
                    _dragKind = alt ? DragKind.MediaStretchRight : DragKind.MediaTrimRight;
                else
                    _dragKind = DragKind.MediaMove;

                _dragMediaClip = clip;
                _dragMediaBefore = clip.Clone();
                _dragStartPtr = pos;
                _dragAnchorTime = XToTime(px);
                e.Pointer.Capture(this);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
        }

        // Hit-test key diamonds in row (Master, BoneGroup, BoneChannel, OtherGroup, or OtherChannel)
        if (row.Kind is RowKind.Master or RowKind.BoneGroup or RowKind.BoneChannel or RowKind.OtherGroup or RowKind.OtherChannel)
        {
            int hitDiamond = FindHitDiamond(row, (float)pos.X, tolerancePx: 9f);
            if (hitDiamond >= 0)
            {
                var hitKeys = ResolveKeysForRowDiamond(row, hitDiamond);
                if (hitKeys.Count > 0)
                {
                    var primary = hitKeys[0];
                    if (primary.Timeline is BoneTimeline primaryBt)
                    {
                        _selectedTimeline = primaryBt;
                        _selectedFrameIndex = primary.FrameIndex;
                        _autoFrameGraph = true;
                        KeySelectionChanged?.Invoke(_selectedTimeline, _selectedFrameIndex);
                    }
                    if (row.BoneIndex >= 0) BoneSelectedFromTimeline?.Invoke(row.BoneIndex);

                    bool alreadySelected = hitKeys.All(k => _selectedKeys.Contains(k));
                    if (!alreadySelected)
                    {
                        if (!shift) _selectedKeys.Clear();
                        foreach (var k in hitKeys) _selectedKeys.Add(k);
                    }

                    if (e.ClickCount == 2)
                    {
                        PlayheadScrubbed?.Invoke(row.Times[hitDiamond]);
                    }
                    else
                    {
                        BeginMultiKeyDrag(pos, row.Times[hitDiamond], e);
                    }

                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
            }
        }

        // Click on empty space in track area -> clear multi-selection & scrub playhead
        _selectedKeys.Clear();
        BeginScrubPlayhead(pos, shift, e);
    }

    private void BeginScrubPlayhead(Point pos, bool freeTime, PointerPressedEventArgs e)
    {
        _dragKind = DragKind.ScrubPlayhead;
        float t = XToTime((float)pos.X);
        if (!freeTime) t = TimelineEditor.SnapToFrame(t, _fps);
        PlayheadScrubbed?.Invoke(t);
        e.Pointer.Capture(this);
        InvalidateVisual();
        e.Handled = true;
    }

    private void BeginMultiKeyDrag(Point pos, float anchorTime, PointerPressedEventArgs e)
    {
        var active = GetEffectiveSelectedKeys();
        if (active.Count == 0) return;

        _dragKind = DragKind.DopeKey;
        _dragStartPtr = pos;
        _dragAnchorTime = anchorTime;
        _multiDragSnapshots = new Dictionary<TimelineData, object>();
        _multiDragIndices = new Dictionary<TimelineData, List<int>>();
        _multiDragMinInitialTime = float.MaxValue;

        foreach (var group in active.GroupBy(k => k.Timeline))
        {
            var tl = group.Key;
            var times = GetTimelineTimes(tl);
            var idxs = group.Select(k => k.FrameIndex)
                .Where(i => i >= 0 && i < times.Length)
                .Distinct()
                .OrderBy(i => i)
                .ToList();
            if (idxs.Count == 0) continue;

            var snap = SnapshotTimeline(tl);
            if (snap == null) continue;
            _multiDragSnapshots[tl] = snap;
            _multiDragIndices[tl] = idxs;
            foreach (int i in idxs)
            {
                if (times[i] < _multiDragMinInitialTime)
                    _multiDragMinInitialTime = times[i];
            }
        }

        if (_multiDragMinInitialTime == float.MaxValue)
            _multiDragMinInitialTime = 0f;

        e.Pointer.Capture(this);
    }

    private int FindHitDiamond(TrackRow row, float pointerX, float tolerancePx)
    {
        int best = -1;
        float bestDx = tolerancePx;
        for (int f = 0; f < row.Times.Length; f++)
        {
            float dx = MathF.Abs(pointerX - TimeToX(row.Times[f]));
            if (dx < bestDx)
            {
                bestDx = dx;
                best = f;
            }
        }
        return best;
    }

    private void UpdateMarqueeSelection(Point startPt, Point curPt)
    {
        float x0 = (float)Math.Min(startPt.X, curPt.X);
        float x1 = (float)Math.Max(startPt.X, curPt.X);
        float y0 = (float)Math.Min(startPt.Y, curPt.Y);
        float y1 = (float)Math.Max(startPt.Y, curPt.Y);

        _selectedKeys.Clear();
        if (_marqueeAdditive && _marqueeBaseSelection != null)
        {
            foreach (var k in _marqueeBaseSelection)
                _selectedKeys.Add(k);
        }

        for (int r = 0; r < _rows.Count; r++)
        {
            var row = _rows[r];
            if (row.Kind is not (RowKind.Master or RowKind.BoneGroup or RowKind.BoneChannel or RowKind.OtherGroup or RowKind.OtherChannel))
                continue;

            float rowTop = RulerHeight + r * RowHeight - _scrollRowY;
            float rowMid = rowTop + RowHeight * 0.5f;
            if (rowMid + 5f < y0 || rowMid - 5f > y1) continue;

            for (int f = 0; f < row.Times.Length; f++)
            {
                float kx = TimeToX(row.Times[f]);
                if (kx + 5f < x0 || kx - 5f > x1) continue;

                foreach (var k in ResolveKeysForRowDiamond(row, f))
                    _selectedKeys.Add(k);
            }
        }

        if (_selectedKeys.Count > 0)
        {
            var firstBone = _selectedKeys.FirstOrDefault(k => k.Timeline is BoneTimeline);
            if (firstBone.Timeline is BoneTimeline firstBt)
            {
                _selectedTimeline = firstBt;
                _selectedFrameIndex = firstBone.FrameIndex;
            }
        }
    }

    private void PickGraphKey(BoneTimeline tl, int frame, int channel)
    {
        (_selectedFrameIndex, _selectedChannel) = (frame, channel);
        _selectedKeys.Clear();
        _selectedKeys.Add(new TimelineKeyRef(tl, frame));
    }

    private void HandleGraphPointerDown(Point pos, PointerPressedEventArgs e)
    {
        // Left gutter in Curve Graph always lists all visible BoneTimeline channels directly
        if (pos.X < GutterWidth)
        {
            int rowIdx = (int)MathF.Floor(((float)pos.Y - RulerHeight + _scrollRowY) / RowHeight);
            var allBoneTls = GetVisibleBoneTimelines().ToList();
            if (rowIdx >= 0 && rowIdx < allBoneTls.Count)
            {
                var bt = allBoneTls[rowIdx];
                _selectedTimeline = bt;
                _selectedFrameIndex = bt.Times.Length > 0 ? 0 : -1;
                _selectedKeys.Clear();
                if (_selectedFrameIndex >= 0) _selectedKeys.Add(new TimelineKeyRef(bt, _selectedFrameIndex));
                FitGraphVertical();
                KeySelectionChanged?.Invoke(_selectedTimeline, _selectedFrameIndex);
                if (bt.BoneIndex >= 0) BoneSelectedFromTimeline?.Invoke(bt.BoneIndex);
                InvalidateVisual();
            }
            e.Handled = true;
            return;
        }

        if (_selectedTimeline == null || _selectedTimeline.Times.Length == 0) return;

        var tl = _selectedTimeline;
        int ch = tl.ChannelCount;
        float px = (float)pos.X, py = (float)pos.Y;

        // 1. Hit-test Bezier handles first
        for (int seg = 0; seg < tl.Times.Length - 1; seg++)
        {
            if (tl.CurveTypes[seg] != CurveType.Bezier || tl.Beziers[seg] is not { } bez) continue;
            for (int c = 0; c < ch; c++)
            {
                var h = bez[c];
                float hx1 = TimeToX(h.Cx1), hy1 = ValueToY(h.Cy1);
                if (float.Hypot(px - hx1, py - hy1) <= 9f)
                {
                    PickGraphKey(tl, seg, c);
                    _dragKind = DragKind.GraphHandle1;
                    _dragStartSnapshot = TimelineEditor.Snapshot(tl);
                    _dragWasTimelinePresent = true;
                    e.Pointer.Capture(this);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }

                float hx2 = TimeToX(h.Cx2), hy2 = ValueToY(h.Cy2);
                if (float.Hypot(px - hx2, py - hy2) <= 9f)
                {
                    PickGraphKey(tl, seg, c);
                    _dragKind = DragKind.GraphHandle2;
                    _dragStartSnapshot = TimelineEditor.Snapshot(tl);
                    _dragWasTimelinePresent = true;
                    e.Pointer.Capture(this);
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
            }
        }

        // 2. Hit-test key points
        int bestF = -1, bestC = 0;
        float bestD = 11f;
        for (int f = 0; f < tl.Times.Length; f++)
        {
            float kx = TimeToX(tl.Times[f]);
            for (int c = 0; c < ch; c++)
            {
                float ky = ValueToY(tl.Values[f * ch + c]);
                float d = float.Hypot(px - kx, py - ky);
                if (d < bestD) { bestD = d; bestF = f; bestC = c; }
            }
        }

        if (bestF >= 0)
        {
            PickGraphKey(tl, bestF, bestC);
            KeySelectionChanged?.Invoke(tl, bestF);
            _dragKind = DragKind.GraphKey;
            _dragStartSnapshot = TimelineEditor.Snapshot(tl);
            _dragWasTimelinePresent = true;
            e.Pointer.Capture(this);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        // Fallback: scrub playhead
        BeginScrubPlayhead(pos, e.KeyModifiers.HasFlag(KeyModifiers.Shift), e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);

        if (_dragKind == DragKind.None)
        {
            UpdateHoverCursor(pos);
            return;
        }
        bool freeTime = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        switch (_dragKind)
        {
            case DragKind.ScrubPlayhead:
            {
                float t = XToTime((float)pos.X);
                if (!freeTime) t = TimelineEditor.SnapToFrame(t, _fps);
                PlayheadScrubbed?.Invoke(t);
                e.Handled = true;
                break;
            }
            case DragKind.WorkAreaStart:
            {
                float t = XToTime((float)pos.X);
                if (!freeTime) t = TimelineEditor.SnapToFrame(t, _fps);
                _workAreaStart = Math.Clamp(t, 0f, MathF.Max(0f, _workAreaEnd - 0.05f));
                _workAreaEnabled = true;
                WorkAreaChanged?.Invoke(_workAreaStart, _workAreaEnd, true);
                InvalidateVisual();
                e.Handled = true;
                break;
            }
            case DragKind.WorkAreaEnd:
            {
                float t = XToTime((float)pos.X);
                if (!freeTime) t = TimelineEditor.SnapToFrame(t, _fps);
                _workAreaEnd = MathF.Max(_workAreaStart + 0.05f, t);
                _workAreaEnabled = true;
                WorkAreaChanged?.Invoke(_workAreaStart, _workAreaEnd, true);
                InvalidateVisual();
                e.Handled = true;
                break;
            }
            case DragKind.Pan:
            {
                float dx = (float)(pos.X - _dragStartPtr.X);
                float dy = (float)(pos.Y - _dragStartPtr.Y);
                _scrollX = MathF.Max(0f, _dragStartScrollX - dx / _pixelsPerSecond);
                _scrollRowY = MathF.Max(0f, _dragStartScrollY - dy);
                ClampVerticalScroll();
                InvalidateVisual();
                e.Handled = true;
                break;
            }
            case DragKind.MarqueeBox:
            {
                _marqueeCurrentPtr = pos;
                if (!_marqueeDidDrag && float.Hypot((float)(pos.X - _dragStartPtr.X), (float)(pos.Y - _dragStartPtr.Y)) > 4f)
                    _marqueeDidDrag = true;
                if (_marqueeDidDrag)
                    UpdateMarqueeSelection(_dragStartPtr, _marqueeCurrentPtr);
                InvalidateVisual();
                e.Handled = true;
                break;
            }
            case DragKind.MotionMove or DragKind.MotionTrimLeft or DragKind.MotionTrimRight
                when _dragMotion != null && _dragMotionBefore != null:
            {
                float delta = XToTime((float)pos.X) - _dragAnchorTime;
                if (!freeTime && _fps > 0f)
                    delta = MathF.Round(delta * _fps) / _fps;
                var b = _dragMotionBefore;
                var m = _dragMotion;
                const float minDur = 0.1f;
                switch (_dragKind)
                {
                    case DragKind.MotionMove:
                        m.Start = MathF.Max(0f, b.Start + delta);
                        break;
                    case DragKind.MotionTrimLeft:
                    {
                        float clamped = Math.Clamp(delta, -b.Start, b.Duration - minDur);
                        m.Start = b.Start + clamped;
                        m.Duration = b.Duration - clamped;
                        break;
                    }
                    case DragKind.MotionTrimRight:
                        m.Duration = MathF.Max(minDur, b.Duration + delta);
                        break;
                }
                if (_anim != null && m.End > _anim.Duration)
                    _anim.Duration = m.End;
                MotionLayerSelected?.Invoke(m);
                TimelineLiveUpdated?.Invoke();
                InvalidateVisual();
                e.Handled = true;
                break;
            }
            case DragKind.MediaMove or DragKind.MediaTrimLeft or DragKind.MediaTrimRight or DragKind.MediaStretchLeft or DragKind.MediaStretchRight
                when _dragMediaClip != null && _dragMediaBefore != null:
            {
                float curT = XToTime((float)pos.X);
                float delta = curT - _dragAnchorTime;
                if (!freeTime && _fps > 0f)
                    delta = MathF.Round(delta * _fps) / _fps;

                var b = _dragMediaBefore;
                var c = _dragMediaClip;
                var src = _doc?.FindGifSource(c.SourceId);
                float srcTotal = src?.TotalDurationSec ?? MathF.Max(0.1f, b.SourceOut);

                switch (_dragKind)
                {
                    case DragKind.MediaMove:
                        c.TimelineStart = MathF.Max(0f, b.TimelineStart + delta);
                        break;

                    case DragKind.MediaTrimLeft:
                    {
                        float maxDelta = b.TimelineDuration - 0.08f;
                        float clamped = Math.Clamp(delta, -b.TimelineStart, maxDelta);
                        c.TimelineStart = b.TimelineStart + clamped;
                        c.TimelineDuration = MathF.Max(0.08f, b.TimelineDuration - clamped);
                        float newSrcIn = b.SourceIn + clamped * b.Speed;
                        c.SourceIn = Math.Clamp(newSrcIn, 0f, MathF.Max(0f, b.SourceOut - 0.02f));
                        break;
                    }

                    case DragKind.MediaTrimRight:
                    {
                        float newDur = MathF.Max(0.08f, b.TimelineDuration + delta);
                        if (!b.Loop)
                        {
                            float maxDur = MathF.Max(0.08f, (srcTotal - b.SourceIn) / MathF.Max(0.05f, b.Speed));
                            newDur = MathF.Min(newDur, maxDur);
                            c.SourceOut = Math.Clamp(b.SourceIn + newDur * b.Speed, b.SourceIn + 0.02f, srcTotal);
                        }
                        c.TimelineDuration = newDur;
                        break;
                    }

                    case DragKind.MediaStretchRight:
                    {
                        float newDur = MathF.Max(0.08f, b.TimelineDuration + delta);
                        float ratio = b.TimelineDuration / newDur;
                        c.TimelineDuration = newDur;
                        c.Speed = Math.Clamp(b.Speed * ratio, 0.1f, 8.0f);
                        break;
                    }

                    case DragKind.MediaStretchLeft:
                    {
                        float rightEdge = b.TimelineStart + b.TimelineDuration;
                        float newStart = Math.Clamp(b.TimelineStart + delta, 0f, rightEdge - 0.08f);
                        float newDur = MathF.Max(0.08f, rightEdge - newStart);
                        float ratio = b.TimelineDuration / newDur;
                        c.TimelineStart = newStart;
                        c.TimelineDuration = newDur;
                        c.Speed = Math.Clamp(b.Speed * ratio, 0.1f, 8.0f);
                        break;
                    }
                }

                if (_anim != null && c.TimelineEnd > _anim.Duration)
                    _anim.Duration = c.TimelineEnd;

                MediaClipSelected?.Invoke(c);
                TimelineLiveUpdated?.Invoke();
                InvalidateVisual();
                e.Handled = true;
                break;
            }
            case DragKind.DopeKey when _multiDragSnapshots != null && _multiDragIndices != null:
            {
                float rawTarget = XToTime((float)pos.X);
                float delta = rawTarget - _dragAnchorTime;
                if (!freeTime && _fps > 0f)
                    delta = MathF.Round(delta * _fps) / _fps;
                if (_multiDragMinInitialTime + delta < 0f)
                    delta = -_multiDragMinInitialTime;

                foreach (var (tl, beforeSnap) in _multiDragSnapshots)
                {
                    RestoreTimeline(tl, beforeSnap);
                    if (!_multiDragIndices.TryGetValue(tl, out var idxs)) continue;
                    var times = GetTimelineTimes(tl);

                    if (delta >= 0f)
                    {
                        for (int i = idxs.Count - 1; i >= 0; i--)
                        {
                            int fi = idxs[i];
                            MoveTimelineKey(tl, fi, times[fi] + delta);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < idxs.Count; i++)
                        {
                            int fi = idxs[i];
                            MoveTimelineKey(tl, fi, times[fi] + delta);
                        }
                    }
                }

                _anim?.RecomputeDuration();
                RebuildRows();
                TimelineLiveUpdated?.Invoke();
                InvalidateVisual();
                e.Handled = true;
                break;
            }
            case DragKind.GraphKey when _selectedTimeline != null && _selectedFrameIndex >= 0:
            {
                var tl = _selectedTimeline;
                float t = XToTime((float)pos.X);
                if (!freeTime) t = TimelineEditor.SnapToFrame(t, _fps);
                float val = YToValue((float)pos.Y);
                int ch = tl.ChannelCount;
                var vals = new float[ch];
                for (int c = 0; c < ch; c++)
                    vals[c] = c == _selectedChannel ? val : tl.Values[_selectedFrameIndex * ch + c];

                TimelineEditor.MoveBoneKey(tl, _selectedFrameIndex, t, vals);
                _anim?.RecomputeDuration();
                TimelineLiveUpdated?.Invoke();
                InvalidateVisual();
                e.Handled = true;
                break;
            }
            case DragKind.GraphHandle1 or DragKind.GraphHandle2 when _selectedTimeline != null && _selectedFrameIndex >= 0 && _selectedFrameIndex < _selectedTimeline.Times.Length - 1:
            {
                var tl = _selectedTimeline;
                var bezArr = tl.Beziers[_selectedFrameIndex];
                if (bezArr != null && _selectedChannel < bezArr.Length)
                {
                    var cur = bezArr[_selectedChannel];
                    float ht = XToTime((float)pos.X);
                    float hv = YToValue((float)pos.Y);
                    var updated = _dragKind == DragKind.GraphHandle1
                        ? cur with { Cx1 = ht, Cy1 = hv }
                        : cur with { Cx2 = ht, Cy2 = hv };
                    TimelineEditor.SetBezierHandle(tl, _selectedFrameIndex, _selectedChannel, updated);
                    TimelineLiveUpdated?.Invoke();
                    InvalidateVisual();
                }
                e.Handled = true;
                break;
            }
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragKind == DragKind.None) return;

        var kind = _dragKind;
        _dragKind = DragKind.None;
        e.Pointer.Capture(null);

        // A right click that did not pan opens the key menu
        if (kind == DragKind.Pan && _panFromRightClick)
        {
            var up = e.GetPosition(this);
            if (float.Hypot((float)(up.X - _dragStartPtr.X), (float)(up.Y - _dragStartPtr.Y)) < 4f)
                OpenKeyContextMenu(_dragStartPtr);
            e.Handled = true;
            return;
        }

        if (kind is DragKind.MotionMove or DragKind.MotionTrimLeft or DragKind.MotionTrimRight
            && _dragMotion != null && _dragMotionBefore != null)
        {
            var layer = _dragMotion;
            var before = _dragMotionBefore;
            _dragMotion = null;
            _dragMotionBefore = null;
            if (MathF.Abs(before.Start - layer.Start) > 1e-4f || MathF.Abs(before.Duration - layer.Duration) > 1e-4f)
            {
                string verb = kind == DragKind.MotionMove ? $"Move {layer.KindLabel} layer" : $"Trim {layer.KindLabel} layer";
                TimelineBatchMutationCommitted?.Invoke(AnimationPresets.BuildEditLayerCommand(verb, _anim, layer, before), verb);
                RebuildRows();
                InvalidateVisual();
            }
            e.Handled = true;
            return;
        }

        if (kind is DragKind.MediaMove or DragKind.MediaTrimLeft or DragKind.MediaTrimRight or DragKind.MediaStretchLeft or DragKind.MediaStretchRight
            && _dragMediaClip != null && _dragMediaBefore != null)
        {
            var clip = _dragMediaClip;
            var before = _dragMediaBefore;
            var after = clip.Clone();
            _dragMediaClip = null;
            _dragMediaBefore = null;

            bool changed =
                MathF.Abs(before.TimelineStart - after.TimelineStart) > 1e-4f ||
                MathF.Abs(before.TimelineDuration - after.TimelineDuration) > 1e-4f ||
                MathF.Abs(before.SourceIn - after.SourceIn) > 1e-4f ||
                MathF.Abs(before.SourceOut - after.SourceOut) > 1e-4f ||
                MathF.Abs(before.Speed - after.Speed) > 1e-4f;

            if (changed)
            {
                string verb = kind switch
                {
                    DragKind.MediaMove => $"Move clip '{clip.Name}'",
                    DragKind.MediaStretchLeft or DragKind.MediaStretchRight => $"Stretch clip '{clip.Name}' ({clip.Speed:0.00}×)",
                    _ => $"Trim clip '{clip.Name}'"
                };
                var cmd = GifClipManager.BuildEditClipCommand(verb, clip, before, after);
                MediaClipEditCommitted?.Invoke(cmd, verb);
                MediaClipSelected?.Invoke(clip);
                RebuildRows();
                InvalidateVisual();
            }
            e.Handled = true;
            return;
        }

        if (kind == DragKind.MarqueeBox)
        {
            if (!_marqueeDidDrag)
            {
                // Ctrl + Click without dragging: toggle the clicked diamond's keys in/out of selection
                int rowIdx = (int)MathF.Floor(((float)_dragStartPtr.Y - RulerHeight + _scrollRowY) / RowHeight);
                if (rowIdx >= 0 && rowIdx < _rows.Count)
                {
                    var row = _rows[rowIdx];
                    int hit = FindHitDiamond(row, (float)_dragStartPtr.X, tolerancePx: 9f);
                    if (hit >= 0)
                    {
                        var keys = ResolveKeysForRowDiamond(row, hit);
                        if (keys.Count > 0)
                        {
                            bool allIn = keys.All(k => _selectedKeys.Contains(k));
                            if (allIn)
                            {
                                foreach (var k in keys) _selectedKeys.Remove(k);
                            }
                            else
                            {
                                foreach (var k in keys) _selectedKeys.Add(k);
                                if (keys[0].Timeline is BoneTimeline firstBt)
                                {
                                    _selectedTimeline = firstBt;
                                    _selectedFrameIndex = keys[0].FrameIndex;
                                    KeySelectionChanged?.Invoke(_selectedTimeline, _selectedFrameIndex);
                                }
                                if (row.BoneIndex >= 0) BoneSelectedFromTimeline?.Invoke(row.BoneIndex);
                            }
                        }
                    }
                }
            }
            _marqueeBaseSelection = null;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (kind == DragKind.DopeKey && _multiDragSnapshots != null && _anim != null)
        {
            var cmds = new List<IEditorCommand>();
            int movedCount = 0;

            foreach (var (tl, beforeSnap) in _multiDragSnapshots)
            {
                var afterSnap = SnapshotTimeline(tl);
                if (afterSnap == null || !SnapshotTimesChanged(beforeSnap, afterSnap)) continue;

                var cmd = CreateTimelineMutationCommand("Retime Keyframe", _anim, tl, beforeSnap, afterSnap);
                if (cmd != null) cmds.Add(cmd);
                if (_multiDragIndices != null && _multiDragIndices.TryGetValue(tl, out var idxs))
                    movedCount += idxs.Count;
            }

            if (cmds.Count > 0)
            {
                string desc = movedCount <= 1 ? "Retime Keyframe" : $"Retime {movedCount} Keyframes";
                IEditorCommand batch = cmds.Count == 1 ? cmds[0] : new CompositeCommand(desc, cmds);
                TimelineBatchMutationCommitted?.Invoke(batch, desc);
                RebuildRows();
                InvalidateVisual();
            }

            _multiDragSnapshots = null;
            _multiDragIndices = null;
            e.Handled = true;
            return;
        }

        if ((kind is DragKind.GraphKey or DragKind.GraphHandle1 or DragKind.GraphHandle2)
            && _selectedTimeline != null && _dragStartSnapshot != null)
        {
            var after = TimelineEditor.Snapshot(_selectedTimeline);
            string desc = kind == DragKind.GraphKey ? "Edit Graph Keyframe" : "Edit Bezier Handle";
            TimelineMutationCommitted?.Invoke(_selectedTimeline, _dragWasTimelinePresent, _dragStartSnapshot, after, desc);
            RebuildRows();
            InvalidateVisual();
        }

        _dragStartSnapshot = null;
        e.Handled = true;
    }

    private void UpdateHoverCursor(Point pos)
    {
        if (pos.X >= GutterWidth && pos.Y <= RulerHeight && _anim != null)
        {
            var (waStart, waEnd) = GetEffectiveVisualWorkArea();
            float px = (float)pos.X;
            if (MathF.Abs(px - TimeToX(waStart)) <= 9f || MathF.Abs(px - TimeToX(waEnd)) <= 9f)
            {
                Cursor = new Cursor(StandardCursorType.SizeWestEast);
                return;
            }
            Cursor = Cursor.Default;
            return;
        }
        if (_viewMode != TimelineViewMode.Dopesheet || pos.X < GutterWidth || pos.Y <= RulerHeight)
        {
            Cursor = Cursor.Default;
            return;
        }
        int rowIdx = (int)MathF.Floor(((float)pos.Y - RulerHeight + _scrollRowY) / RowHeight);
        if (rowIdx >= 0 && rowIdx < _rows.Count && _rows[rowIdx].Motion is { } hm)
        {
            float px = (float)pos.X, x0 = TimeToX(hm.Start), x1 = TimeToX(hm.End);
            float edgeTol = MathF.Min(8f, MathF.Max(4f, (x1 - x0) * 0.2f));
            Cursor = MathF.Abs(px - x0) <= edgeTol || MathF.Abs(px - x1) <= edgeTol
                ? new Cursor(StandardCursorType.SizeWestEast)
                : px > x0 && px < x1 ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
            return;
        }
        if (rowIdx >= 0 && rowIdx < _rows.Count && _rows[rowIdx].Kind == RowKind.MediaTrack && _rows[rowIdx].MediaClips is { } clips)
        {
            float px = (float)pos.X;
            foreach (var c in clips)
            {
                float x0 = TimeToX(c.TimelineStart);
                float x1 = TimeToX(c.TimelineEnd);
                float edgeTol = MathF.Min(8f, MathF.Max(4f, (x1 - x0) * 0.2f));
                if (MathF.Abs(px - x0) <= edgeTol || MathF.Abs(px - x1) <= edgeTol)
                {
                    Cursor = new Cursor(StandardCursorType.SizeWestEast);
                    return;
                }
                if (px > x0 && px < x1)
                {
                    Cursor = new Cursor(StandardCursorType.Hand);
                    return;
                }
            }
        }
        Cursor = Cursor.Default;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var pos = e.GetPosition(this);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || pos.Y <= RulerHeight)
        {
            float focusT = XToTime((float)pos.X);
            float factor = MathF.Pow(1.18f, (float)e.Delta.Y);
            _pixelsPerSecond = Math.Clamp(_pixelsPerSecond * factor, 15f, 1200f);
            _scrollX = MathF.Max(0f, focusT - ((float)pos.X - GutterWidth) / _pixelsPerSecond);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        int rowCount = _viewMode == TimelineViewMode.CurveGraph
            ? GetVisibleBoneTimelines().Count()
            : _rows.Count;
        float maxScroll = MathF.Max(0f, rowCount * RowHeight - MathF.Max(1f, (float)Bounds.Height - RulerHeight));
        _scrollRowY = Math.Clamp(_scrollRowY - (float)e.Delta.Y * 32f, 0f, maxScroll);
        InvalidateVisual();
        e.Handled = true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;

        // Every selection change repaints, and other controls may not change while painting.
        bool eased = _selectedKeys.Any(k => k.Timeline is BoneTimeline or SlotColorTimeline);
        if (eased != HasEasedKeySelected) Dispatcher.UIThread.Post(() => HasEasedKeySelected = eased);

        context.Custom(new TimelineDrawOp(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            this));
    }

    private sealed class TimelineDrawOp : ICustomDrawOperation
    {
        private readonly TimelinePanelControl _owner;
        public Rect Bounds { get; }

        public TimelineDrawOp(Rect bounds, TimelinePanelControl owner)
        {
            Bounds = bounds;
            _owner = owner;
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
            canvas.Clear(ThemeColors.Neutral(18, 20, 26));

            if (_owner._anim == null)
            {
                using var p = new SKPaint { Color = ThemeColors.Neutral(130, 140, 160), TextSize = 12f, IsAntialias = true, TextAlign = SKTextAlign.Center };
                canvas.DrawText("No animation loaded", w * 0.5f, h * 0.5f, p);
                canvas.Restore();
                return;
            }

            if (_owner._viewMode == TimelineViewMode.Dopesheet)
                DrawDopesheet(canvas, w, h);
            else
                DrawCurveGraph(canvas, w, h);

            DrawRuler(canvas, w, h);
            DrawPlayhead(canvas, w, h);

            // Marquee selection box overlay
            if (_owner._viewMode == TimelineViewMode.Dopesheet && _owner._dragKind == DragKind.MarqueeBox && _owner._marqueeDidDrag)
                DrawMarqueeBox(canvas, w, h);

            canvas.Restore();
        }

        private void DrawMarqueeBox(SKCanvas canvas, float w, float h)
        {
            float x0 = Math.Clamp((float)Math.Min(_owner._dragStartPtr.X, _owner._marqueeCurrentPtr.X), GutterWidth, w);
            float x1 = Math.Clamp((float)Math.Max(_owner._dragStartPtr.X, _owner._marqueeCurrentPtr.X), GutterWidth, w);
            float y0 = Math.Clamp((float)Math.Min(_owner._dragStartPtr.Y, _owner._marqueeCurrentPtr.Y), RulerHeight, h);
            float y1 = Math.Clamp((float)Math.Max(_owner._dragStartPtr.Y, _owner._marqueeCurrentPtr.Y), RulerHeight, h);

            var rect = new SKRect(x0, y0, x1, y1);
            using var fill = new SKPaint { Color = new SKColor(56, 189, 248, 42) };
            using var stroke = new SKPaint
            {
                Color = new SKColor(56, 189, 248, 225),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.4f,
                IsAntialias = true
            };
            canvas.DrawRect(rect, fill);
            canvas.DrawRect(rect, stroke);
        }

        private void DrawRuler(SKCanvas canvas, float w, float h)
        {
            using var rulerBg = new SKPaint { Color = ThemeColors.Neutral(26, 29, 38) };
            canvas.DrawRect(0, 0, w, RulerHeight, rulerBg);

            using var sep = new SKPaint { Color = ThemeColors.Neutral(52, 58, 74), StrokeWidth = 1f };
            canvas.DrawLine(0, RulerHeight, w, RulerHeight, sep);
            canvas.DrawLine(GutterWidth, 0, GutterWidth, h, sep);

            using var headerText = new SKPaint { Color = ThemeColors.Neutral(165, 175, 195), TextSize = 11f, IsAntialias = true };
            string title = _owner._viewMode == TimelineViewMode.Dopesheet ? "LAYERS / TRACKS" : "CURVE GRAPH TRACKS";
            canvas.DrawText(title, 10f, 16f, headerText);

            canvas.Save();
            canvas.ClipRect(new SKRect(GutterWidth, 0, w, h));

            float fps = _owner._fps;
            float pxPerFrame = _owner._pixelsPerSecond / fps;
            int stepFrames = pxPerFrame < 4f ? 30 : pxPerFrame < 8f ? 15 : pxPerFrame < 16f ? 5 : 1;

            int firstFrame = Math.Max(0, (int)MathF.Floor(_owner._scrollX * fps / stepFrames) * stepFrames);
            float endTime = _owner.XToTime(w) + 0.2f;
            int lastFrame = (int)MathF.Ceiling(endTime * fps);

            using var tickPaint = new SKPaint { Color = ThemeColors.Neutral(75, 85, 105), StrokeWidth = 1f };
            using var gridPaint = new SKPaint { Color = ThemeColors.Neutral(32, 36, 46), StrokeWidth = 1f };
            using var lblPaint = new SKPaint { Color = ThemeColors.Neutral(150, 160, 180), TextSize = 10f, IsAntialias = true };

            for (int fr = firstFrame; fr <= lastFrame; fr += stepFrames)
            {
                float t = fr / fps;
                float x = _owner.TimeToX(t);
                bool major = (fr % (stepFrames * 2) == 0) || stepFrames >= 15;
                canvas.DrawLine(x, RulerHeight, x, h, gridPaint);
                canvas.DrawLine(x, major ? 6f : 14f, x, RulerHeight, tickPaint);
                if (major)
                    canvas.DrawText($"{fr}f", x + 3f, 15f, lblPaint);
            }

            // Work Area / Export Region shading & draggable [In / Out] bracket handles
            if (_owner._anim != null)
            {
                var (waStart, waEnd) = _owner.GetEffectiveVisualWorkArea();
                float waX0 = _owner.TimeToX(waStart);
                float waX1 = _owner.TimeToX(waEnd);

                if (_owner._workAreaEnabled)
                {
                    // Dim out-of-region tracks so the loop/export span stands out immediately
                    using var outDim = new SKPaint { Color = ThemeColors.Neutral(6, 8, 14, 118) };
                    if (waX0 > GutterWidth)
                        canvas.DrawRect(GutterWidth, RulerHeight, waX0 - GutterWidth, h - RulerHeight, outDim);
                    if (waX1 < w)
                        canvas.DrawRect(MathF.Max(GutterWidth, waX1), RulerHeight, w - MathF.Max(GutterWidth, waX1), h - RulerHeight, outDim);

                    // Top Work Area ribbon inside ruler
                    using var ribbon = new SKPaint { Color = new SKColor(45, 212, 191, 95) };
                    canvas.DrawRect(MathF.Max(GutterWidth, waX0), 0f, MathF.Max(0f, waX1 - MathF.Max(GutterWidth, waX0)), 5f, ribbon);

                    using var boundLine = new SKPaint { Color = new SKColor(45, 212, 191, 165), StrokeWidth = 1.4f };
                    canvas.DrawLine(waX0, RulerHeight, waX0, h, boundLine);
                    canvas.DrawLine(waX1, RulerHeight, waX1, h, boundLine);
                }
                else
                {
                    // Full-span duration end marker
                    float durX = _owner.TimeToX(_owner._anim.Duration);
                    using var endPaint = new SKPaint { Color = new SKColor(248, 113, 113, 130), StrokeWidth = 1.5f };
                    canvas.DrawLine(durX, RulerHeight, durX, h, endPaint);
                }

                // Always draw draggable [ In ] and [ Out ] handle brackets on the ruler so users can drag them anytime!
                SKColor handleCol = _owner._workAreaEnabled ? new SKColor(45, 212, 191) : ThemeColors.Neutral(148, 163, 184, 175);
                using var hFill = new SKPaint { Color = handleCol, IsAntialias = true };
                using var hDark = new SKPaint { Color = ThemeColors.Neutral(15, 23, 42, 220), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };

                // Left bracket [ at waX0
                using (var leftBracket = new SKPath())
                {
                    leftBracket.MoveTo(waX0, 1f);
                    leftBracket.LineTo(waX0 + 8f, 1f);
                    leftBracket.LineTo(waX0 + 8f, 6f);
                    leftBracket.LineTo(waX0 + 3f, 11f);
                    leftBracket.LineTo(waX0, 11f);
                    leftBracket.Close();
                    canvas.DrawPath(leftBracket, hFill);
                    canvas.DrawPath(leftBracket, hDark);
                }

                // Right bracket ] at waX1
                using (var rightBracket = new SKPath())
                {
                    rightBracket.MoveTo(waX1, 1f);
                    rightBracket.LineTo(waX1 - 8f, 1f);
                    rightBracket.LineTo(waX1 - 8f, 6f);
                    rightBracket.LineTo(waX1 - 3f, 11f);
                    rightBracket.LineTo(waX1, 11f);
                    rightBracket.Close();
                    canvas.DrawPath(rightBracket, hFill);
                    canvas.DrawPath(rightBracket, hDark);
                }
            }

            // Selected keyframe count pill on right side of ruler
            int selCount = _owner._selectedKeys.Count;
            if (_owner._viewMode == TimelineViewMode.Dopesheet && selCount > 0)
            {
                string pillTxt = selCount == 1 ? "1 key selected" : $"{selCount} keys selected";
                using var txtP = new SKPaint { Color = new SKColor(253, 224, 71), TextSize = 10.5f, IsAntialias = true, FakeBoldText = true };
                float tw = txtP.MeasureText(pillTxt);
                var pill = new SKRect(w - tw - 22f, 4f, w - 8f, RulerHeight - 4f);
                if (pill.Left > GutterWidth + 24f)
                {
                    using var pillBg = new SKPaint { Color = ThemeColors.Neutral(30, 36, 52, 235), IsAntialias = true };
                    using var pillBorder = new SKPaint { Color = new SKColor(253, 224, 71, 145), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
                    canvas.DrawRoundRect(pill, 4f, 4f, pillBg);
                    canvas.DrawRoundRect(pill, 4f, 4f, pillBorder);
                    canvas.DrawText(pillTxt, pill.Left + 7f, pill.Top + 12f, txtP);
                }
            }

            canvas.Restore();
        }

        private void DrawDopesheet(SKCanvas canvas, float w, float h)
        {
            canvas.Save();
            canvas.ClipRect(new SKRect(0, RulerHeight, w, h));

            using var altBg = new SKPaint { Color = ThemeColors.Neutral(22, 25, 33) };
            using var channelBg = new SKPaint { Color = ThemeColors.Neutral(15, 18, 24) };
            using var selRowBg = new SKPaint { Color = new SKColor(56, 189, 248, 28) };
            using var masterBg = new SKPaint { Color = ThemeColors.Neutral(33, 40, 56) };
            using var textPaint = new SKPaint { Color = ThemeColors.Neutral(218, 226, 240), TextSize = 11f, IsAntialias = true };
            using var dimText = new SKPaint { Color = ThemeColors.Neutral(145, 155, 175), TextSize = 10.5f, IsAntialias = true };
            using var badgeBg = new SKPaint { Color = ThemeColors.Neutral(42, 50, 68), IsAntialias = true };
            using var badgeTxt = new SKPaint { Color = ThemeColors.Neutral(148, 163, 184), TextSize = 9.5f, IsAntialias = true, TextAlign = SKTextAlign.Center };
            using var chevPaint = new SKPaint { Color = ThemeColors.Neutral(148, 163, 184), IsAntialias = true };
            using var treeLine = new SKPaint { Color = ThemeColors.Neutral(52, 62, 82), StrokeWidth = 1f };
            using var rowLine = new SKPaint { Color = ThemeColors.Neutral(32, 36, 46), StrokeWidth = 1f };

            for (int i = 0; i < _owner._rows.Count; i++)
            {
                float y = RulerHeight + i * RowHeight - _owner._scrollRowY;
                if (y + RowHeight < RulerHeight) continue;
                if (y > h) break;

                var row = _owner._rows[i];
                bool isSelBone = row.BoneIndex >= 0 && row.BoneIndex == _owner._selectedBoneIndex;
                bool isSelChannel = row.Kind == RowKind.BoneChannel && ReferenceEquals(row.Timeline, _owner._selectedTimeline);

                if (row.Kind == RowKind.Master)
                    canvas.DrawRect(0, y, w, RowHeight, masterBg);
                else if (isSelChannel || (row.Kind == RowKind.BoneGroup && isSelBone))
                    canvas.DrawRect(0, y, w, RowHeight, selRowBg);
                else if (row.Kind is RowKind.BoneChannel or RowKind.OtherChannel)
                    canvas.DrawRect(0, y, w, RowHeight, channelBg);
                else if (i % 2 == 1)
                    canvas.DrawRect(0, y, w, RowHeight, altBg);

                canvas.DrawLine(0, y + RowHeight, w, y + RowHeight, rowLine);

                // Left gutter label & tree hierarchy visuals
                canvas.Save();
                canvas.ClipRect(new SKRect(0, y, GutterWidth - 3, y + RowHeight));
                float midY = y + RowHeight * 0.5f;

                if (row.Kind == RowKind.MotionTrack && row.Motion is { } gm)
                {
                    using var fxTxt = new SKPaint { Color = gm.Enabled ? new SKColor(251, 191, 36) : new SKColor(168, 162, 158), TextSize = 11f, IsAntialias = true, FakeBoldText = true };
                    canvas.Save();
                    canvas.ClipRect(new SKRect(8f, y, GutterWidth - 36f, y + RowHeight));
                    canvas.DrawText(row.Label, 10f, y + 15f, fxTxt);
                    canvas.Restore();
                    var br = new SKRect(GutterWidth - 32f, y + 4f, GutterWidth - 6f, y + RowHeight - 4f);
                    using var fBg = new SKPaint { Color = gm.Enabled ? new SKColor(146, 64, 14, 210) : new SKColor(68, 64, 60, 210), IsAntialias = true };
                    using var fTx = new SKPaint { Color = new SKColor(254, 243, 199), TextSize = 9f, IsAntialias = true, FakeBoldText = true, TextAlign = SKTextAlign.Center };
                    canvas.DrawRoundRect(br, 4f, 4f, fBg);
                    canvas.DrawText(row.BadgeText ?? "", br.MidX, y + 14f, fTx);
                }
                else if (row.Kind is RowKind.Master or RowKind.MediaTrack or RowKind.BoneGroup or RowKind.OtherGroup)
                {
                    DrawChevron(canvas, 13f, midY, row.IsExpanded, chevPaint);
                    float lblMaxX = !string.IsNullOrEmpty(row.BadgeText) ? GutterWidth - 36f : GutterWidth - 6f;
                    canvas.Save();
                    canvas.ClipRect(new SKRect(22f, y, lblMaxX, y + RowHeight));
                    if (row.Kind == RowKind.MediaTrack)
                    {
                        using var mediaTxt = new SKPaint { Color = new SKColor(94, 234, 212), TextSize = 11f, IsAntialias = true, FakeBoldText = true };
                        canvas.DrawText(row.Label, 23f, y + 15f, mediaTxt);
                    }
                    else
                    {
                        canvas.DrawText(row.Label, 23f, y + 15f, row.Kind == RowKind.OtherGroup ? dimText : textPaint);
                    }
                    canvas.Restore();

                    if (!string.IsNullOrEmpty(row.BadgeText))
                    {
                        var br = new SKRect(GutterWidth - 32f, y + 4f, GutterWidth - 6f, y + RowHeight - 4f);
                        if (row.Kind == RowKind.MediaTrack)
                        {
                            using var gBg = new SKPaint { Color = new SKColor(15, 118, 110, 195), IsAntialias = true };
                            using var gTxt = new SKPaint { Color = new SKColor(204, 251, 241), TextSize = 9f, IsAntialias = true, FakeBoldText = true, TextAlign = SKTextAlign.Center };
                            canvas.DrawRoundRect(br, 4f, 4f, gBg);
                            canvas.DrawText(row.BadgeText, br.MidX, y + 14f, gTxt);
                        }
                        else
                        {
                            canvas.DrawRoundRect(br, 4f, 4f, badgeBg);
                            canvas.DrawText(row.BadgeText, br.MidX, y + 14.5f, badgeTxt);
                        }
                    }
                }
                else
                {
                    // Indented child track with tree branch line
                    canvas.DrawLine(13f, y, 13f, y + RowHeight, treeLine);
                    canvas.DrawLine(13f, midY, 22f, midY, treeLine);

                    if (row.Kind == RowKind.BoneChannel && row.Timeline is BoneTimeline bt)
                    {
                        using var chPaint = new SKPaint
                        {
                            Color = bt.Kind switch
                            {
                                BoneTimelineKind.Rotate => new SKColor(125, 211, 252),
                                BoneTimelineKind.Translate or BoneTimelineKind.TranslateX or BoneTimelineKind.TranslateY => new SKColor(110, 231, 183),
                                BoneTimelineKind.Scale or BoneTimelineKind.ScaleX or BoneTimelineKind.ScaleY => new SKColor(253, 230, 138),
                                _ => new SKColor(216, 180, 254)
                            },
                            TextSize = 10.5f,
                            IsAntialias = true
                        };
                        canvas.DrawText(row.Label, 26f, y + 14.5f, chPaint);
                    }
                    else
                    {
                        canvas.DrawText(row.Label, 26f, y + 14.5f, dimText);
                    }
                }
                canvas.Restore();

                // Premiere Pro–style Media Clip Blocks OR Keyframe Diamonds
                canvas.Save();
                canvas.ClipRect(new SKRect(GutterWidth, y, w, y + RowHeight));
                if (row.Motion != null)
                {
                    DrawMotionLayerBar(canvas, row.Motion, y, w);
                }
                else if (row.Kind == RowKind.MediaTrack && row.MediaClips != null)
                {
                    DrawMediaClipRow(canvas, row.MediaClips, y, w);
                }
                else
                {
                    for (int f = 0; f < row.Times.Length; f++)
                    {
                        float kx = _owner.TimeToX(row.Times[f]);
                        if (kx < GutterWidth - 10 || kx > w + 10) continue;

                        var selState = GetDiamondSelectionState(row, f);
                        bool isAnySel = selState != 0;
                        bool isFullSel = selState == 2;
                        var curve = row.CurveTypes != null && f < row.CurveTypes.Length ? row.CurveTypes[f] : CurveType.Linear;

                        SKColor col = isFullSel
                            ? new SKColor(253, 224, 71)
                            : isAnySel
                                ? new SKColor(251, 191, 36)
                                : row.Kind == RowKind.Master
                                    ? ThemeColors.Neutral(148, 163, 184)
                                    : row.Timeline is SlotAttachmentTimeline satRow
                                        ? (f < satRow.AttachmentNames.Length && string.IsNullOrEmpty(satRow.AttachmentNames[f])
                                            ? new SKColor(248, 113, 113)
                                            : new SKColor(52, 211, 153))
                                        : row.Timeline is SlotColorTimeline
                                            ? new SKColor(167, 139, 250)
                                            : row.Kind is RowKind.OtherGroup or RowKind.OtherChannel
                                                ? ThemeColors.Neutral(100, 116, 139)
                                                : curve switch
                                                {
                                                    CurveType.Bezier => new SKColor(192, 132, 252),
                                                    CurveType.Stepped => new SKColor(251, 191, 36),
                                                    _ => new SKColor(56, 189, 248)
                                                };

                        float radius = row.Kind == RowKind.BoneGroup
                            ? (isAnySel ? 5.6f : 4.6f)
                            : (isAnySel ? 5.2f : 4.0f);

                        DrawDiamond(canvas, kx, midY, radius, col, isAnySel);
                    }
                }
                canvas.Restore();
            }

            canvas.Restore();
        }

        /// <summary>Returns 0=unselected, 1=partially selected (group summary), 2=fully selected.</summary>
        private int GetDiamondSelectionState(TrackRow row, int diamondIdx)
        {
            if (_owner._selectedKeys.Count == 0) return 0;

            if ((row.Kind == RowKind.BoneChannel || row.Kind == RowKind.OtherChannel) &&
                row.Timeline is BoneTimeline or SlotAttachmentTimeline or SlotColorTimeline)
                return _owner._selectedKeys.Contains(new TimelineKeyRef(row.Timeline, diamondIdx)) ? 2 : 0;

            if ((row.Kind is RowKind.BoneGroup or RowKind.Master or RowKind.OtherGroup) && row.GroupTimelines != null)
            {
                float t = row.Times[diamondIdx];
                int total = 0, sel = 0;
                for (int i = 0; i < row.GroupTimelines.Count; i++)
                {
                    var gtl = row.GroupTimelines[i];
                    int fi = TimelineEditor.FindFrameIndex(GetTimelineTimes(gtl), t);
                    if (fi >= 0)
                    {
                        total++;
                        if (_owner._selectedKeys.Contains(new TimelineKeyRef(gtl, fi)))
                            sel++;
                    }
                }
                if (sel == 0) return 0;
                return sel == total ? 2 : 1;
            }

            return 0;
        }

        private void DrawMotionLayerBar(SKCanvas canvas, MotionLayer layer, float rowY, float viewportW)
        {
            float x0 = _owner.TimeToX(layer.Start);
            float x1 = _owner.TimeToX(layer.End);
            if (x1 < GutterWidth - 4 || x0 > viewportW + 4) return;
            float bw = MathF.Max(8f, x1 - x0);
            var rect = new SKRect(x0, rowY + 3f, x0 + bw, rowY + RowHeight - 3f);
            bool isSel = ReferenceEquals(layer, _owner._selectedMotionLayer);

            using var fill = new SKPaint { IsAntialias = true, Color = !layer.Enabled ? new SKColor(68, 64, 60, 150) : isSel ? new SKColor(180, 83, 9, 235) : new SKColor(120, 53, 15, 215) };
            using var stroke = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true, StrokeWidth = isSel ? 1.6f : 1f, Color = isSel ? new SKColor(252, 211, 77) : new SKColor(245, 158, 11, 150) };
            using var tick = new SKPaint { Color = new SKColor(254, 243, 199, 90), StrokeWidth = 1f };
            using var handle = new SKPaint { Color = new SKColor(254, 243, 199, 210), IsAntialias = true };
            using var label = new SKPaint { Color = new SKColor(255, 251, 235), TextSize = 10.5f, IsAntialias = true, FakeBoldText = true };

            canvas.DrawRoundRect(rect, 4f, 4f, fill);
            int cycles = Math.Max(1, layer.Cycles);
            for (int c = 1; c < cycles; c++)
            {
                float lx = _owner.TimeToX(layer.Start + layer.Duration * c / cycles);
                canvas.DrawLine(lx, rect.Top + 2f, lx, rect.Bottom - 2f, tick);
            }
            canvas.DrawRoundRect(rect, 4f, 4f, stroke);
            if (bw >= 18f)
            {
                canvas.DrawRoundRect(new SKRect(rect.Left + 2f, rect.Top + 4f, rect.Left + 4.5f, rect.Bottom - 4f), 1f, 1f, handle);
                canvas.DrawRoundRect(new SKRect(rect.Right - 4.5f, rect.Top + 4f, rect.Right - 2f, rect.Bottom - 4f), 1f, 1f, handle);
            }
            if (bw >= 28f)
            {
                canvas.Save();
                canvas.ClipRect(new SKRect(rect.Left + 7f, rect.Top, rect.Right - 7f, rect.Bottom));
                canvas.DrawText($"{layer.KindLabel} · {layer.Intensity:0.##}× · {cycles}↻", rect.Left + 8f, rowY + 14.5f, label);
                canvas.Restore();
            }
        }

        private void DrawMediaClipRow(SKCanvas canvas, List<GifMediaClip> clips, float rowY, float viewportW)
        {
            using var barFill = new SKPaint { IsAntialias = true };
            using var barStroke = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var topStripe = new SKPaint { Color = new SKColor(45, 212, 191, 210), IsAntialias = true };
            using var loopTick = new SKPaint { Color = new SKColor(204, 251, 241, 95), StrokeWidth = 1f };
            using var handlePaint = new SKPaint { Color = new SKColor(240, 253, 250, 210), IsAntialias = true };
            using var labelPaint = new SKPaint { Color = new SKColor(240, 253, 250), TextSize = 10.5f, IsAntialias = true, FakeBoldText = true };

            for (int i = 0; i < clips.Count; i++)
            {
                var clip = clips[i];
                float x0 = _owner.TimeToX(clip.TimelineStart);
                float x1 = _owner.TimeToX(clip.TimelineEnd);
                if (x1 < GutterWidth - 4 || x0 > viewportW + 4) continue;

                float bw = MathF.Max(8f, x1 - x0);
                var rect = new SKRect(x0, rowY + 2f, x0 + bw, rowY + RowHeight - 2f);
                bool isSel = ReferenceEquals(clip, _owner._selectedMediaClip);

                barFill.Color = !clip.Enabled
                    ? ThemeColors.Neutral(51, 65, 85, 145)
                    : isSel
                        ? new SKColor(13, 148, 136, 235)
                        : new SKColor(17, 94, 89, 220);
                barStroke.Color = isSel ? new SKColor(94, 234, 212, 255) : new SKColor(45, 212, 191, 145);
                barStroke.StrokeWidth = isSel ? 1.6f : 1f;

                canvas.DrawRoundRect(rect, 4f, 4f, barFill);
                canvas.DrawRoundRect(new SKRect(rect.Left + 1f, rect.Top + 1f, rect.Right - 1f, rect.Top + 3f), 2f, 2f, topStripe);

                // Loop cycle wrap markers inside bar
                if (clip.Loop && clip.Speed > 0.01f)
                {
                    float cycleSec = MathF.Max(0.05f, (clip.SourceOut - clip.SourceIn) / clip.Speed);
                    for (float lt = clip.TimelineStart + cycleSec; lt < clip.TimelineEnd - 0.02f; lt += cycleSec)
                    {
                        float lx = _owner.TimeToX(lt);
                        canvas.DrawLine(lx, rect.Top + 3f, lx, rect.Bottom - 2f, loopTick);
                    }
                }

                canvas.DrawRoundRect(rect, 4f, 4f, barStroke);

                // Left & Right trim handles
                if (bw >= 18f)
                {
                    canvas.DrawRoundRect(new SKRect(rect.Left + 2f, rect.Top + 5f, rect.Left + 4.5f, rect.Bottom - 5f), 1f, 1f, handlePaint);
                    canvas.DrawRoundRect(new SKRect(rect.Right - 4.5f, rect.Top + 5f, rect.Right - 2f, rect.Bottom - 5f), 1f, 1f, handlePaint);
                }

                // Clip title + speed/loop badge
                if (bw >= 28f)
                {
                    canvas.Save();
                    canvas.ClipRect(new SKRect(rect.Left + 7f, rect.Top, rect.Right - 7f, rect.Bottom));
                    string speedTag = MathF.Abs(clip.Speed - 1f) > 0.02f ? $" · {clip.Speed:0.##}×" : "";
                    string loopTag = clip.Loop ? " ↻" : "";
                    canvas.DrawText($"{clip.Name}{speedTag}{loopTag}", rect.Left + 8f, rowY + 14.5f, labelPaint);
                    canvas.Restore();
                }
            }
        }

        private static void DrawChevron(SKCanvas canvas, float cx, float cy, bool expanded, SKPaint paint)
        {
            using var path = new SKPath();
            if (expanded)
            {
                path.MoveTo(cx - 4f, cy - 2f);
                path.LineTo(cx + 4f, cy - 2f);
                path.LineTo(cx, cy + 3f);
            }
            else
            {
                path.MoveTo(cx - 2f, cy - 4f);
                path.LineTo(cx + 3f, cy);
                path.LineTo(cx - 2f, cy + 4f);
            }
            path.Close();
            canvas.DrawPath(path, paint);
        }

        private void DrawCurveGraph(SKCanvas canvas, float w, float h)
        {
            canvas.Save();
            canvas.ClipRect(new SKRect(0, RulerHeight, w, h));

            var allBoneTls = _owner.GetVisibleBoneTimelines().ToList();
            using var selBg = new SKPaint { Color = new SKColor(56, 189, 248, 38) };
            using var labelPaint = new SKPaint { Color = ThemeColors.Neutral(210, 218, 232), TextSize = 11f, IsAntialias = true };

            canvas.Save();
            canvas.ClipRect(new SKRect(0, RulerHeight, GutterWidth - 2, h));
            for (int i = 0; i < allBoneTls.Count; i++)
            {
                float y = RulerHeight + i * RowHeight - _owner._scrollRowY;
                if (y + RowHeight < RulerHeight) continue;
                if (y > h) break;
                var bt = allBoneTls[i];
                if (ReferenceEquals(bt, _owner._selectedTimeline))
                    canvas.DrawRect(0, y, GutterWidth, RowHeight, selBg);

                string bName = _owner._doc != null && bt.BoneIndex >= 0 && bt.BoneIndex < _owner._doc.Bones.Count
                    ? _owner._doc.Bones[bt.BoneIndex].Name
                    : $"bone#{bt.BoneIndex}";
                canvas.DrawText($"{bName} · {bt.Kind}", 8f, y + 15f, labelPaint);
            }
            canvas.Restore();

            // Right graph area
            canvas.Save();
            canvas.ClipRect(new SKRect(GutterWidth, RulerHeight, w, h));

            using var hGrid = new SKPaint { Color = ThemeColors.Neutral(34, 38, 50), StrokeWidth = 1f };
            using var zeroLine = new SKPaint { Color = ThemeColors.Neutral(75, 85, 110), StrokeWidth = 1.2f };
            using var valLbl = new SKPaint { Color = ThemeColors.Neutral(135, 145, 165), TextSize = 9.5f, IsAntialias = true };

            for (int g = 0; g <= 4; g++)
            {
                float v = _owner._valMin + (_owner._valMax - _owner._valMin) * (g / 4f);
                float gy = _owner.ValueToY(v);
                canvas.DrawLine(GutterWidth, gy, w, gy, hGrid);
                canvas.DrawText($"{v:F1}", GutterWidth + 5f, gy - 2f, valLbl);
            }
            if (_owner._valMin < 0f && _owner._valMax > 0f)
            {
                float zy = _owner.ValueToY(0f);
                canvas.DrawLine(GutterWidth, zy, w, zy, zeroLine);
            }

            var tl = _owner._selectedTimeline;
            if (tl != null && tl.Times.Length > 0)
            {
                int ch = tl.ChannelCount;
                SKColor[] chColors = { new SKColor(248, 113, 113), new SKColor(74, 222, 128), new SKColor(96, 165, 250) };

                for (int c = 0; c < ch; c++)
                {
                    var col = chColors[c % chColors.Length];
                    using var curvePaint = new SKPaint
                    {
                        Color = col,
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 2f,
                        IsAntialias = true
                    };
                    using var path = new SKPath();
                    for (int f = 0; f < tl.Times.Length; f++)
                    {
                        float x0 = _owner.TimeToX(tl.Times[f]);
                        float y0 = _owner.ValueToY(tl.Values[f * ch + c]);
                        if (f == 0) path.MoveTo(x0, y0);

                        if (f < tl.Times.Length - 1)
                        {
                            float x1 = _owner.TimeToX(tl.Times[f + 1]);
                            float y1 = _owner.ValueToY(tl.Values[(f + 1) * ch + c]);
                            var ct = tl.CurveTypes[f];

                            if (ct == CurveType.Stepped)
                            {
                                path.LineTo(x1, y0);
                                path.LineTo(x1, y1);
                            }
                            else if (ct == CurveType.Bezier && tl.Beziers[f] is { } bez && c < bez.Length)
                            {
                                var bh = bez[c];
                                path.CubicTo(
                                    _owner.TimeToX(bh.Cx1), _owner.ValueToY(bh.Cy1),
                                    _owner.TimeToX(bh.Cx2), _owner.ValueToY(bh.Cy2),
                                    x1, y1);
                            }
                            else
                            {
                                path.LineTo(x1, y1);
                            }
                        }
                    }
                    canvas.DrawPath(path, curvePaint);

                    using var armPaint = new SKPaint { Color = ThemeColors.Neutral(226, 232, 240, 130), StrokeWidth = 1.2f, IsAntialias = true };
                    using var handleFill = new SKPaint { Color = new SKColor(192, 132, 252), IsAntialias = true };
                    for (int seg = 0; seg < tl.Times.Length - 1; seg++)
                    {
                        if (tl.CurveTypes[seg] != CurveType.Bezier || tl.Beziers[seg] is not { } bez || c >= bez.Length)
                            continue;
                        var bh = bez[c];
                        float kx0 = _owner.TimeToX(tl.Times[seg]), ky0 = _owner.ValueToY(tl.Values[seg * ch + c]);
                        float kx1 = _owner.TimeToX(tl.Times[seg + 1]), ky1 = _owner.ValueToY(tl.Values[(seg + 1) * ch + c]);
                        float hx1 = _owner.TimeToX(bh.Cx1), hy1 = _owner.ValueToY(bh.Cy1);
                        float hx2 = _owner.TimeToX(bh.Cx2), hy2 = _owner.ValueToY(bh.Cy2);

                        canvas.DrawLine(kx0, ky0, hx1, hy1, armPaint);
                        canvas.DrawLine(kx1, ky1, hx2, hy2, armPaint);
                        canvas.DrawCircle(hx1, hy1, 4.2f, handleFill);
                        canvas.DrawCircle(hx2, hy2, 4.2f, handleFill);
                    }

                    for (int f = 0; f < tl.Times.Length; f++)
                    {
                        float kx = _owner.TimeToX(tl.Times[f]);
                        float ky = _owner.ValueToY(tl.Values[f * ch + c]);
                        bool sel = _owner._selectedKeys.Contains(new TimelineKeyRef(tl, f));
                        DrawDiamond(canvas, kx, ky, sel ? 6f : 4.5f, sel ? new SKColor(253, 224, 71) : col, sel);
                    }
                }
            }

            canvas.Restore();
            canvas.Restore();
        }

        private void DrawPlayhead(SKCanvas canvas, float w, float h)
        {
            float px = _owner.TimeToX(_owner._currentTime);
            if (px < GutterWidth || px > w) return;

            using var line = new SKPaint { Color = new SKColor(251, 191, 36, 220), StrokeWidth = 1.6f };
            canvas.DrawLine(px, 0, px, h, line);

            using var head = new SKPath();
            head.MoveTo(px - 6, 0);
            head.LineTo(px + 6, 0);
            head.LineTo(px + 6, 10);
            head.LineTo(px, 16);
            head.LineTo(px - 6, 10);
            head.Close();
            using var fill = new SKPaint { Color = new SKColor(251, 191, 36), IsAntialias = true };
            canvas.DrawPath(head, fill);
        }

        private static void DrawDiamond(SKCanvas canvas, float cx, float cy, float r, SKColor color, bool outline)
        {
            using var path = new SKPath();
            path.MoveTo(cx, cy - r);
            path.LineTo(cx + r, cy);
            path.LineTo(cx, cy + r);
            path.LineTo(cx - r, cy);
            path.Close();
            using var fill = new SKPaint { Color = color, IsAntialias = true };
            canvas.DrawPath(path, fill);
            if (outline)
            {
                using var stroke = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
                canvas.DrawPath(path, stroke);
            }
        }
    }
}
