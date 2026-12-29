using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Editing;

/// <summary>
/// Non-destructive Premiere-style GIF media clip authoring commands:
/// Add GIF layer (Bone + Slot + MediaClip), Edit/Trim/Stretch, Razor Split at playhead, and Delete.
/// </summary>
public static class GifClipManager
{
    public const string PlaceholderRegionName = "__gif_placeholder";

    /// <summary>
    /// Imports a decoded <see cref="GifSourceAsset"/> as a live non-destructive media layer on <paramref name="doc"/>.
    /// Creates a dedicated Bone (with Translate/Rotate tracks) + Slot (inside the card's clipping mask) + GifMediaClip.
    /// </summary>
    public static GifMediaClip AddGifLayer(
        RigDocument doc,
        AnimationData anim,
        GifSourceAsset source,
        SlotBlendMode blendMode = SlotBlendMode.Normal)
    {
        if (doc.FindGifSource(source.Id) == null)
            doc.GifSources.Add(source);

        string baseName = SanitizeIdentifier(Path.GetFileNameWithoutExtension(source.FileName));
        if (string.IsNullOrEmpty(baseName)) baseName = "clip";
        baseName = (source.IsVideo ? "video_" : "gif_") + baseName;

        string boneName = MakeUniqueName(doc.Bones.Select(b => b.Name), baseName);
        string slotName = MakeUniqueName(doc.Slots.Select(s => s.Name), baseName);

        // Fit display size cleanly inside the canonical 848x192 nameplate safe frame while preserving aspect ratio
        float aspect = source.Height > 0 ? (float)source.Width / source.Height : 1f;
        float dispH = MathF.Min(NameplateTemplateFactory.SafeFrameHeight, MathF.Max(80f, source.Height));
        float dispW = dispH * aspect;
        if (dispW > NameplateTemplateFactory.SafeFrameWidth)
        {
            dispW = NameplateTemplateFactory.SafeFrameWidth;
            dispH = dispW / MathF.Max(0.05f, aspect);
        }

        int newBoneIdx = doc.Bones.Count;
        var gifBone = NameplateTemplateFactory.CreateCenteredBone(newBoneIdx, boneName, dispW);
        NameplateTemplateFactory.AttachToContentBone(doc, gifBone, anim);
        doc.Bones.Add(gifBone);

        PngLayerImporter.EndMasksBelowNewLayers(doc);
        int newSlotIdx = doc.Slots.Count;
        doc.Slots.Add(new SlotData
        {
            Index = newSlotIdx,
            Name = slotName,
            BoneIndex = newBoneIdx,
            AttachmentName = PlaceholderRegionName,
            BlendMode = blendMode,
            Color = Color4.White
        });

        var skin = doc.DefaultSkin ?? doc.Skins.FirstOrDefault();
        if (skin == null)
        {
            skin = new SkinData { Name = "default" };
            doc.DefaultSkin = skin;
            doc.Skins.Add(skin);
        }

        var placeholder = new RegionAttachment
        {
            Name = PlaceholderRegionName,
            Path = PlaceholderRegionName,
            Width = dispW,
            Height = dispH,
            Color = Color4.White
        };
        placeholder.UpdateRegion(null);
        skin.SetAttachment(newSlotIdx, PlaceholderRegionName, placeholder);

        float clipDur = anim.Duration > 0.1f ? anim.Duration : MathF.Max(1.0f, source.TotalDurationSec);
        var clip = new GifMediaClip
        {
            Name = Path.GetFileNameWithoutExtension(source.FileName),
            SourceId = source.Id,
            AnimationName = anim.Name,
            BoneIndex = newBoneIdx,
            SlotIndex = newSlotIdx,
            TimelineStart = 0f,
            TimelineDuration = clipDur,
            SourceIn = 0f,
            SourceOut = source.TotalDurationSec,
            Speed = 1.0f,
            Loop = true,
            Enabled = true,
            DisplayWidth = dispW,
            DisplayHeight = dispH,
            TargetFps = Math.Clamp(MathF.Round(source.NativeFps), 8f, 24f),
            ResolutionScale = 1.0f,
            DedupThreshold = 0.015f
        };
        doc.MediaClips.Add(clip);

        // Add starter frame-0 Translate + Rotate keyframes so the bone immediately appears in the Dopesheet
        anim.Timelines.Add(new BoneTimeline
        {
            BoneIndex = newBoneIdx,
            Kind = BoneTimelineKind.Translate,
            ChannelCount = 2,
            Times = new[] { 0f },
            Values = new[] { 0f, 0f },
            CurveTypes = new[] { CurveType.Linear },
            Beziers = new BezierHandles[]?[] { null }
        });
        anim.Timelines.Add(new BoneTimeline
        {
            BoneIndex = newBoneIdx,
            Kind = BoneTimelineKind.Rotate,
            ChannelCount = 1,
            Times = new[] { 0f },
            Values = new[] { 0f },
            CurveTypes = new[] { CurveType.Linear },
            Beziers = new BezierHandles[]?[] { null }
        });

        if (clip.TimelineEnd > anim.Duration)
            anim.Duration = clip.TimelineEnd;

        return clip;
    }

    /// <summary>Undoable <see cref="AddGifLayer"/>; the new clip is the last one in <c>doc.MediaClips</c> once executed.</summary>
    public static IEditorCommand BuildAddGifLayerCommand(RigDocument doc, string animationName, GifSourceAsset source)
        => RigDeletionManager.BuildStructuralCommand(doc, $"Import '{source.FileName}'", d => AddGifLayer(
            d,
            d.FindAnimation(animationName) ?? throw new InvalidOperationException($"Animation '{animationName}' no longer exists."),
            source));

    /// <summary>
    /// Builds an undoable Premiere-style Razor Split command that cuts <paramref name="clip"/> at <paramref name="splitTime"/>
    /// into two independent clips sharing the same source GIF, bone, and slot.
    /// </summary>
    public static IEditorCommand? BuildRazorSplitCommand(RigDocument doc, GifMediaClip clip, float splitTime, out GifMediaClip? rightClip)
    {
        rightClip = null;
        if (splitTime <= clip.TimelineStart + 0.04f || splitTime >= clip.TimelineEnd - 0.04f)
            return null;

        var beforeLeft = clip.Clone();
        var afterLeft = clip.Clone();

        float leftDur = splitTime - clip.TimelineStart;
        float rightDur = clip.TimelineEnd - splitTime;
        float trimSpan = MathF.Max(0.01f, clip.SourceOut - clip.SourceIn);
        float consumedSrc = leftDur * Math.Clamp(clip.Speed, 0.05f, 16f);

        afterLeft.TimelineDuration = leftDur;
        if (!afterLeft.Loop)
            afterLeft.SourceOut = Math.Clamp(afterLeft.SourceIn + consumedSrc, afterLeft.SourceIn + 0.01f, clip.SourceOut);

        float rightSrcIn = clip.Loop
            ? clip.SourceIn + (consumedSrc % trimSpan)
            : Math.Clamp(clip.SourceIn + consumedSrc, clip.SourceIn, MathF.Max(clip.SourceIn, clip.SourceOut - 0.01f));

        var right = clip.Clone();
        right.Id = Guid.NewGuid().ToString("N")[..10];
        right.Name = clip.Name.EndsWith(" (2)", StringComparison.Ordinal) ? clip.Name + "+" : clip.Name + " (2)";
        right.TimelineStart = splitTime;
        right.TimelineDuration = rightDur;
        right.SourceIn = rightSrcIn;
        right.SourceOut = clip.SourceOut;

        rightClip = right;
        return new RazorSplitGifClipCommand(doc, clip, beforeLeft, afterLeft, right);
    }

    public static IEditorCommand BuildEditClipCommand(string description, GifMediaClip clip, GifMediaClip before, GifMediaClip after)
        => new EditGifClipCommand(description, clip, before, after);

    private static void CopyClipValues(GifMediaClip src, GifMediaClip dst)
    {
        dst.Name = src.Name;
        dst.TimelineStart = src.TimelineStart;
        dst.TimelineDuration = src.TimelineDuration;
        dst.SourceIn = src.SourceIn;
        dst.SourceOut = src.SourceOut;
        dst.Speed = src.Speed;
        dst.Loop = src.Loop;
        dst.Enabled = src.Enabled;
        dst.DisplayWidth = src.DisplayWidth;
        dst.DisplayHeight = src.DisplayHeight;
        dst.TargetFps = src.TargetFps;
        dst.ResolutionScale = src.ResolutionScale;
        dst.DedupThreshold = src.DedupThreshold;
        dst.QuantizeColors = src.QuantizeColors;
    }

    private sealed class EditGifClipCommand : IEditorCommand
    {
        private readonly GifMediaClip _clip;
        private readonly GifMediaClip _before;
        private readonly GifMediaClip _after;
        public string Description { get; }

        public EditGifClipCommand(string description, GifMediaClip clip, GifMediaClip before, GifMediaClip after)
        {
            Description = description;
            _clip = clip;
            _before = before.Clone();
            _after = after.Clone();
        }

        public void Execute() => CopyClipValues(_after, _clip);
        public void Undo() => CopyClipValues(_before, _clip);
    }

    private sealed class RazorSplitGifClipCommand : IEditorCommand
    {
        private readonly RigDocument _doc;
        private readonly GifMediaClip _left;
        private readonly GifMediaClip _beforeLeft;
        private readonly GifMediaClip _afterLeft;
        private readonly GifMediaClip _right;
        public string Description => $"Split Clip '{_beforeLeft.Name}'";

        public RazorSplitGifClipCommand(RigDocument doc, GifMediaClip left, GifMediaClip beforeLeft, GifMediaClip afterLeft, GifMediaClip right)
        {
            _doc = doc;
            _left = left;
            _beforeLeft = beforeLeft;
            _afterLeft = afterLeft;
            _right = right;
        }

        public void Execute()
        {
            CopyClipValues(_afterLeft, _left);
            if (!_doc.MediaClips.Contains(_right))
                _doc.MediaClips.Add(_right);
        }

        public void Undo()
        {
            _doc.MediaClips.Remove(_right);
            CopyClipValues(_beforeLeft, _left);
        }
    }

    private static string SanitizeIdentifier(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var chars = raw.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        return new string(chars).Trim('_');
    }

    private static string MakeUniqueName(IEnumerable<string> existing, string desired)
    {
        var set = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        if (!set.Contains(desired)) return desired;
        for (int i = 2; i < 1000; i++)
        {
            string candidate = $"{desired}_{i}";
            if (!set.Contains(candidate)) return candidate;
        }
        return desired + "_" + Guid.NewGuid().ToString("N")[..4];
    }
}
