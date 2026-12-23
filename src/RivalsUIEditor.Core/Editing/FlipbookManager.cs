using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Models;
using SkiaSharp;

namespace RivalsUIEditor.Core.Editing;

public sealed class FlipbookSequenceInfo
{
    public int SlotIndex { get; init; }
    public string SlotName { get; init; } = string.Empty;
    public string AnimationName { get; init; } = string.Empty;
    public int FrameKeyCount { get; init; }
    public int UniqueAttachmentCount { get; init; }
    public float StartTime { get; init; }
    public float EndTime { get; init; }
    public SlotBlendMode BlendMode { get; init; }
    public string PrefixSample { get; init; } = string.Empty;

    public string Summary => $"{FrameKeyCount} keys ({UniqueAttachmentCount} frames) · {StartTime:F2}s–{EndTime:F2}s · {BlendMode}";
}

public sealed class FlipbookImportOptions
{
    public int SlotIndex { get; set; }
    public string RegionPrefix { get; set; } = "vfx_custom";
    public float Fps { get; set; } = 30f;
    public float StartTime { get; set; } = 0f;
    public bool LoopToAnimationDuration { get; set; } = true;
    public bool ClearAfterEnd { get; set; } = false;
    public SlotBlendMode BlendMode { get; set; } = SlotBlendMode.Additive;
    public float Scale { get; set; } = 1f;
}

/// <summary>
/// Marvel Rivals VFX Flipbook / Sprite Sequence Manager (docs/04 §9.4):
/// Detects frame-by-frame SlotAttachmentTimeline VFX sequences and imports PNG sequence folders
/// directly into a slot's RegionAttachments + SlotAttachmentTimeline + repacked AtlasDocument.
/// </summary>
public static class FlipbookManager
{
    /// <summary>Orders frame files the way people number them: 2.png before 10.png.</summary>
    public static IEnumerable<string> InFrameOrder(IEnumerable<string> files) => files.OrderBy(
        f => Regex.Replace(Path.GetFileName(f), "[0-9]+", m => m.Value.PadLeft(20, '0')), StringComparer.OrdinalIgnoreCase);

    public static List<FlipbookSequenceInfo> DetectFlipbooks(RigDocument doc, AnimationData? anim)
    {
        var list = new List<FlipbookSequenceInfo>();
        if (anim == null) return list;

        foreach (var tl in anim.Timelines)
        {
            if (tl is not SlotAttachmentTimeline sat || sat.Times.Length < 2) continue;
            if (sat.SlotIndex < 0 || sat.SlotIndex >= doc.Slots.Count) continue;

            var slot = doc.Slots[sat.SlotIndex];
            var unique = sat.AttachmentNames.Where(a => !string.IsNullOrEmpty(a)).Distinct().ToList();
            list.Add(new FlipbookSequenceInfo
            {
                SlotIndex = sat.SlotIndex,
                SlotName = slot.Name,
                AnimationName = anim.Name,
                FrameKeyCount = sat.Times.Length,
                UniqueAttachmentCount = unique.Count,
                StartTime = sat.Times[0],
                EndTime = sat.Times[^1],
                BlendMode = slot.BlendMode,
                PrefixSample = unique.FirstOrDefault() ?? "(none)"
            });
        }

        return list.OrderByDescending(f => f.FrameKeyCount).ToList();
    }

    /// <summary>
    /// Undoable <see cref="ImportPngSequenceToSlot"/>. Safe to call off the UI thread: it works on a copy of the document.
    /// </summary>
    public static IEditorCommand BuildImportPngSequenceCommand(
        RigDocument doc,
        string animationName,
        string pngFolder,
        FlipbookImportOptions options,
        out int frameCount)
    {
        int count = 0;
        var cmd = RigDeletionManager.BuildStructuralCommand(doc, $"Import Flipbook '{options.RegionPrefix}'", d =>
        {
            var anim = d.FindAnimation(animationName)
                ?? throw new InvalidOperationException($"Animation '{animationName}' no longer exists.");
            count = ImportPngSequenceToSlot(d, anim, pngFolder, options).FrameCount;
        });
        frameCount = count;
        return cmd;
    }

    /// <summary>
    /// Imports a folder of PNG frames onto a target slot:
    /// 1. Unpacks existing atlas sprites so nothing is lost.
    /// 2. Adds each PNG frame as a new atlas sprite under RegionPrefix/0000..NNNN.
    /// 3. Repacks the atlas cleanly with MaxRectsAtlasPacker.
    /// 4. Creates RegionAttachments in DefaultSkin and replaces/creates the SlotAttachmentTimeline on anim.
    /// </summary>
    public static (AtlasDocument NewAtlas, int FrameCount) ImportPngSequenceToSlot(
        RigDocument doc,
        AnimationData anim,
        string pngFolder,
        FlipbookImportOptions options)
    {
        if (options.SlotIndex < 0 || options.SlotIndex >= doc.Slots.Count)
            throw new ArgumentOutOfRangeException(nameof(options.SlotIndex));
        if (!Directory.Exists(pngFolder))
            throw new DirectoryNotFoundException(pngFolder);

        var pngFiles = InFrameOrder(Directory.EnumerateFiles(pngFolder, "*.png", SearchOption.TopDirectoryOnly)).ToList();
        if (pngFiles.Count == 0)
            throw new InvalidOperationException("No PNG files found in the selected flipbook folder.");

        // 1. Gather existing sprites from current atlas
        var spriteList = doc.Atlas != null
            ? AtlasUnpacker.UnpackAllToMemory(doc.Atlas, restoreOriginalSize: true)
            : new List<UnpackedSprite>();

        var spriteMap = new Dictionary<string, UnpackedSprite>(StringComparer.Ordinal);
        foreach (var s in spriteList) spriteMap[s.Name] = s;

        string prefix = string.IsNullOrWhiteSpace(options.RegionPrefix)
            ? $"fx_{doc.Slots[options.SlotIndex].Name}"
            : options.RegionPrefix.Trim().Replace('\\', '/').Trim('/');

        // 2. Decode new PNG frames and add/replace in spriteMap
        var packOpts = AtlasPackOptions.ForRepack(doc.Atlas);
        var frameRegionNames = new List<string>(pngFiles.Count);
        var frameSizes = new List<(int W, int H)>(pngFiles.Count);
        for (int i = 0; i < pngFiles.Count; i++)
        {
            string regionName = $"{prefix}/{i:D4}";
            var sprite = AtlasUnpacker.LoadSpriteFromImageFile(pngFiles[i], regionName, packOpts.PremultiplyAlpha);
            spriteMap[regionName] = sprite;
            frameRegionNames.Add(regionName);
            frameSizes.Add((sprite.Width, sprite.Height));
        }

        // 3. Repack atlas
        var newAtlas = MaxRectsAtlasPacker.Pack(spriteMap.Values.ToList(), packOpts);

        // 4. Create RegionAttachments on default skin
        var skin = doc.DefaultSkin ?? doc.Skins.FirstOrDefault();
        if (skin == null)
        {
            skin = new SkinData { Name = "default" };
            doc.DefaultSkin = skin;
            doc.Skins.Add(skin);
        }

        // Inherit existing transform from slot's current RegionAttachment if present
        float baseX = 0, baseY = 0, baseRot = 0, baseSx = options.Scale, baseSy = options.Scale;
        var slot = doc.Slots[options.SlotIndex];
        if (!string.IsNullOrEmpty(slot.AttachmentName) &&
            skin.GetAttachment(options.SlotIndex, slot.AttachmentName) is RegionAttachment existingReg)
        {
            baseX = existingReg.X;
            baseY = existingReg.Y;
            baseRot = existingReg.Rotation;
            baseSx = existingReg.ScaleX * options.Scale;
            baseSy = existingReg.ScaleY * options.Scale;
        }

        slot.BlendMode = options.BlendMode;
        slot.AttachmentName = frameRegionNames[0];

        for (int i = 0; i < frameRegionNames.Count; i++)
        {
            string rName = frameRegionNames[i];
            var (w, h) = frameSizes[i];
            var reg = new RegionAttachment
            {
                Name = rName,
                Path = rName,
                X = baseX,
                Y = baseY,
                Rotation = baseRot,
                ScaleX = baseSx,
                ScaleY = baseSy,
                Width = w,
                Height = h,
                Color = Color4.White
            };
            skin.SetAttachment(options.SlotIndex, rName, reg);
        }

        // 5. Build SlotAttachmentTimeline keys
        float fps = Math.Clamp(options.Fps, 1f, 120f);
        float step = 1f / fps;
        float targetEnd = options.LoopToAnimationDuration && anim.Duration > options.StartTime + step
            ? anim.Duration
            : options.StartTime + frameRegionNames.Count * step;

        var times = new List<float>();
        var names = new List<string?>();
        float t = MathF.Max(0f, options.StartTime);
        int idx = 0;
        while (true)
        {
            times.Add(t);
            names.Add(frameRegionNames[idx % frameRegionNames.Count]);
            idx++;
            t = options.StartTime + idx * step;
            if (!options.LoopToAnimationDuration && idx >= frameRegionNames.Count) break;
            if (options.LoopToAnimationDuration && t >= targetEnd - 0.0005f) break;
            if (idx > 600) break; // safety guard
        }

        if (options.ClearAfterEnd && !options.LoopToAnimationDuration)
        {
            times.Add(t);
            names.Add(null);
        }

        // Replace or add SlotAttachmentTimeline
        SlotAttachmentTimeline? sat = anim.Timelines
            .OfType<SlotAttachmentTimeline>()
            .FirstOrDefault(x => x.SlotIndex == options.SlotIndex);
        if (sat == null)
        {
            sat = new SlotAttachmentTimeline { SlotIndex = options.SlotIndex };
            anim.Timelines.Add(sat);
        }
        sat.Times = times.ToArray();
        sat.AttachmentNames = names.ToArray();
        anim.RecomputeDuration();

        // Bind new atlas to document
        doc.LinkToGameTextures(newAtlas);
        doc.Atlas = newAtlas;
        doc.BindAtlasRegions();

        return (newAtlas, frameRegionNames.Count);
    }
}
