using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Kari.UI.Controls;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.App.Controls;

/// <summary>Right-click key menu: Edit Value (with a temporary preview) and Go to Keyframe.</summary>
public sealed partial class TimelinePanelControl
{
    private bool _panFromRightClick;
    private Flyout? _keyFlyout;          // only one key editor at a time
    private ContextMenu? _keyMenu;

    private void OpenKeyContextMenu(Point pos)
    {
        if (_viewMode != TimelineViewMode.Dopesheet || _anim == null || pos.X < GutterWidth || pos.Y <= RulerHeight) return;
        int rowIdx = (int)MathF.Floor(((float)pos.Y - RulerHeight + _scrollRowY) / RowHeight);
        if (rowIdx < 0 || rowIdx >= _rows.Count) return;
        var row = _rows[rowIdx];
        int hit = FindHitDiamond(row, (float)pos.X, tolerancePx: 9f);
        if (hit < 0) return;
        float time = row.Times[hit];

        // A channel row edits its own key; a group/summary row edits every channel keyed at that time
        var candidates = row.Kind is RowKind.BoneChannel or RowKind.OtherChannel && row.Timeline != null
            ? new List<TimelineData> { row.Timeline }
            : row.GroupTimelines ?? new List<TimelineData>();
        var targets = new List<(TimelineData Tl, int Frame)>();
        foreach (var tl in candidates)
        {
            if (tl is not (BoneTimeline or SlotColorTimeline)) continue;
            int f = TimelineEditor.FindFrameIndex(GetTimelineTimes(tl), time);
            if (f >= 0) targets.Add((tl, f));
        }

        var edit = new MenuItem { Header = "Edit Value…", IsEnabled = targets.Count > 0 };
        edit.Click += (_, _) => OpenKeyValueEditor(targets, time);
        var go = new MenuItem { Header = $"Go to Keyframe ({KeyTimeLabel(time)})" };
        go.Click += (_, _) => PlayheadScrubbed?.Invoke(time);
        _keyFlyout?.Hide();
        _keyMenu?.Close();
        _keyMenu = new ContextMenu { ItemsSource = new[] { edit, go } };
        _keyMenu.Open(this);
    }

    private void OpenKeyValueEditor(List<(TimelineData Tl, int Frame)> targets, float keyTime)
    {
        var anim = _anim;
        if (anim == null || targets.Count == 0) return;
        _keyFlyout?.Hide(); // reverts that editor's preview before this one snapshots the keys

        var before = targets.ToDictionary(t => t.Tl, t => SnapshotTimeline(t.Tl)!);
        var boxes = new List<(TimelineData Tl, int Frame, int Ch, ScrubNumberBox Box)>();
        float restoreTime = _currentTime;
        bool previewing = false, applied = false;

        var panel = new StackPanel { Spacing = 8, MinWidth = 220 };
        var close = new Button { Classes = { "searchClearBtn" }, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(close, "Close without applying");
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new TextBlock { Text = $"Key at {KeyTimeLabel(keyTime)}", Classes = { "cardTitle" } });
        Grid.SetColumn(close, 1);
        header.Children.Add(close);
        panel.Children.Add(header);
        foreach (var (tl, f) in targets)
        {
            panel.Children.Add(new TextBlock { Text = TargetLabel(tl), Classes = { "fieldLabel" } });
            var (values, names) = KeyValues(tl);
            int ch = names.Length;
            var line = new WrapPanel { Orientation = Orientation.Horizontal };
            for (int c = 0; c < ch; c++)
            {
                var box = new ScrubNumberBox
                {
                    Label = names[c], Value = values[f * ch + c], Width = 92, Margin = new Thickness(0, 0, 4, 4),
                    Step = tl is SlotColorTimeline ? 0.01 : 1, FormatString = tl is SlotColorTimeline ? "0.###" : "0.##",
                    Minimum = tl is SlotColorTimeline ? 0 : -1e6, Maximum = tl is SlotColorTimeline ? 1 : 1e6
                };
                box.PropertyChanged += (_, e) => { if (e.Property == ScrubNumberBox.ValueProperty && previewing) WriteValues(); };
                boxes.Add((tl, f, c, box));
                line.Children.Add(box);
            }
            panel.Children.Add(line);
        }

        var preview = new CheckBox { Content = "Preview on layer", VerticalAlignment = VerticalAlignment.Center };
        var apply = new Button { Content = "Apply", Classes = { "gridActionBtn" }, HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 72 };
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(apply, 1);
        footer.Children.Add(preview);
        footer.Children.Add(apply);
        panel.Children.Add(footer);

        var flyout = new Flyout { Content = panel, Placement = PlacementMode.Pointer };
        _keyFlyout = flyout;
        flyout.FlyoutPresenterClasses.Add("studioFlyout");
        close.Click += (_, _) => flyout.Hide(); // Closed reverts any preview

        // Writes the box values over the original keys; bezier handles shift with their key to keep each curve's shape
        void WriteValues()
        {
            foreach (var (tl, snap) in before) RestoreTimeline(tl, snap);
            foreach (var (tl, f, c, box) in boxes)
                SetKeyChannel(tl, f, c, (float)box.Value);
            foreach (var tl in before.Keys)
                if (tl is BoneTimeline bt) TimelineEditor.RebuildBezierLuts(bt);
                else if (tl is SlotColorTimeline sct) TimelineEditor.RebuildBezierLuts(sct);
            TimelineLiveUpdated?.Invoke();
            InvalidateVisual();
        }

        void Revert()
        {
            foreach (var (tl, snap) in before) RestoreTimeline(tl, snap);
            TimelineLiveUpdated?.Invoke();
        }

        preview.IsCheckedChanged += (_, _) =>
        {
            previewing = preview.IsChecked == true;
            if (previewing)
            {
                PlayheadScrubbed?.Invoke(keyTime); // show the key's own frame
                WriteValues();
            }
            else
            {
                Revert();
                PlayheadScrubbed?.Invoke(restoreTime);
            }
        };

        apply.Click += (_, _) =>
        {
            WriteValues();
            var cmds = before
                .Select(kv => CreateTimelineMutationCommand("Edit key value", anim, kv.Key, kv.Value, SnapshotTimeline(kv.Key)!))
                .OfType<IEditorCommand>()
                .ToList();
            applied = true;
            TimelineBatchMutationCommitted?.Invoke(new CompositeCommand($"Edit key value at {keyTime:0.###}s", cmds), $"Edited key at {keyTime:0.###}s");
            flyout.Hide();
        };

        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_keyFlyout, flyout)) _keyFlyout = null;
            if (!applied) Revert();
            if (previewing) PlayheadScrubbed?.Invoke(restoreTime); // the preview was temporary
            InvalidateVisual();
        };

        flyout.ShowAt(this, showAtPointer: true);
    }

    private string KeyTimeLabel(float time) => $"{time:0.###}s · f{(int)MathF.Round(time * _fps)}";

    private string TargetLabel(TimelineData tl) => tl switch
    {
        BoneTimeline bt => $"{(_doc != null && bt.BoneIndex >= 0 && bt.BoneIndex < _doc.Bones.Count ? _doc.Bones[bt.BoneIndex].Name : $"bone#{bt.BoneIndex}")} · {bt.Kind}",
        SlotColorTimeline sct => $"{(_doc != null && sct.SlotIndex >= 0 && sct.SlotIndex < _doc.Slots.Count ? _doc.Slots[sct.SlotIndex].Name : $"slot#{sct.SlotIndex}")} · {sct.Kind}",
        _ => string.Empty
    };

    private static (float[] Values, string[] Names) KeyValues(TimelineData tl) => tl switch
    {
        BoneTimeline bt => (bt.Values, bt.Kind switch
        {
            BoneTimelineKind.Rotate => new[] { "R" },
            BoneTimelineKind.Translate => new[] { "X", "Y" },
            BoneTimelineKind.TranslateX => new[] { "X" },
            BoneTimelineKind.TranslateY => new[] { "Y" },
            BoneTimelineKind.Scale => new[] { "SX", "SY" },
            BoneTimelineKind.ScaleX => new[] { "SX" },
            BoneTimelineKind.ScaleY => new[] { "SY" },
            BoneTimelineKind.Shear => new[] { "ShX", "ShY" },
            BoneTimelineKind.ShearX => new[] { "ShX" },
            BoneTimelineKind.ShearY => new[] { "ShY" },
            _ => Enumerable.Range(0, bt.ChannelCount).Select(i => $"V{i}").ToArray()
        }),
        SlotColorTimeline sct => (sct.Values, sct.Kind switch
        {
            SlotColorTimelineKind.Alpha => new[] { "A" },
            SlotColorTimelineKind.Rgb => new[] { "R", "G", "B" },
            SlotColorTimelineKind.Rgba => new[] { "R", "G", "B", "A" },
            SlotColorTimelineKind.Rgba2 => new[] { "R", "G", "B", "A", "R2", "G2", "B2" },
            SlotColorTimelineKind.Rgb2 => new[] { "R", "G", "B", "R2", "G2", "B2" },
            _ => Enumerable.Range(0, sct.ChannelCount).Select(i => $"V{i}").ToArray()
        }),
        _ => (Array.Empty<float>(), Array.Empty<string>())
    };

    private static void SetKeyChannel(TimelineData tl, int f, int c, float value)
    {
        var (values, beziers, ch) = tl switch
        {
            BoneTimeline bt => (bt.Values, bt.Beziers, bt.ChannelCount),
            SlotColorTimeline sct => (sct.Values, sct.Beziers, sct.ChannelCount),
            _ => (null, null, 0)
        };
        if (values == null || beziers == null || c >= ch || (f + 1) * ch > values.Length) return;

        float dv = value - values[f * ch + c];
        values[f * ch + c] = value;
        if (f < beziers.Length && beziers[f] is { } outgoing && c < outgoing.Length)
            outgoing[c] = outgoing[c] with { Cy1 = outgoing[c].Cy1 + dv };
        if (f > 0 && f - 1 < beziers.Length && beziers[f - 1] is { } incoming && c < incoming.Length)
            incoming[c] = incoming[c] with { Cy2 = incoming[c].Cy2 + dv };
    }
}
