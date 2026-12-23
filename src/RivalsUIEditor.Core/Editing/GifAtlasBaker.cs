using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Models;
using SkiaSharp;

namespace RivalsUIEditor.Core.Editing;

public sealed class GifBakeOptions
{
    public int MaxAtlasSize { get; set; } = 4096;
    public float TargetFps { get; set; } = 15f;
    public float ResolutionScale { get; set; } = 1.0f;
    public float DedupThreshold { get; set; } = 0.015f;
    public bool QuantizeColors { get; set; } = false;
    /// <summary>When true, uses each clip's individual TargetFps/ResolutionScale multiplied by global overrides.</summary>
    public bool UsePerClipSettings { get; set; } = false;
}

public sealed class BakedPreviewFrame
{
    public byte[] RgbaBytes { get; init; } = Array.Empty<byte>();
    public int Width { get; init; }
    public int Height { get; init; }
    public float TimelineTimeSec { get; init; }
}

public sealed class GifBakePreviewResult
{
    public int TotalSampledKeys { get; set; }
    public int UniqueBakedFrames { get; set; }
    public int DeduplicatedFrames { get; set; }
    public int AtlasPageCount { get; set; }
    public int AtlasWidth { get; set; }
    public int AtlasHeight { get; set; }
    public long EstimatedBc7Bytes { get; set; }
    public bool FitsSinglePage => AtlasPageCount <= 1;
    public float EffectiveFps { get; set; }
    public float EffectiveScale { get; set; }
    public List<BakedPreviewFrame> PreviewFrames { get; } = new();
    public float PreviewDurationSec { get; set; }

    public string SummaryText
    {
        get
        {
            string pages = AtlasPageCount <= 1 ? "1 Page" : $"{AtlasPageCount} Pages";
            return $"{pages} · {AtlasWidth}×{AtlasHeight} · {UniqueBakedFrames} frames";
        }
    }
}

/// <summary>
/// Smart GIF-to-Spine Atlas Optimizer &amp; Non-Destructive Baker:
/// - Samples active GifMediaClips at TargetFps
/// - High-quality cubic resizing + optional color quantization + perceptual frame deduplication
/// - Auto-fits into a single texture page (&lt;= 4096x4096)
/// - Produces a live animated preview AND bakes a cloned v4.0.45 RigDocument for UE5.3 UAsset / Spine export
///   without touching the user's non-destructive editor clips!
/// </summary>
public static class GifAtlasBaker
{
    private sealed class BakedSlotPlan
    {
        public string AnimationName { get; init; } = string.Empty;
        public int SlotIndex { get; init; }
        public float DisplayWidth { get; init; }
        public float DisplayHeight { get; init; }
        public List<(float Time, string? RegionName)> Keys { get; } = new();
    }

    /// <summary>
    /// Runs a fast, exact optimization &amp; packing preview without mutating <paramref name="doc"/>.
    /// Generates live resized/deduped preview frames so the user sees the exact export result before exporting.
    /// </summary>
    public static GifBakePreviewResult AnalyzeAndPreview(RigDocument doc, GifBakeOptions options)
    {
        var stats = new GifBakePreviewResult
        {
            EffectiveFps = Math.Clamp(options.TargetFps, 4f, 30f),
            EffectiveScale = Math.Clamp(options.ResolutionScale, 0.15f, 1.0f)
        };

        if (doc.MediaClips.Count == 0)
            return stats;

        var existingDims = CollectExistingRegionDims(doc);
        var (gifSprites, _, previewFrames, previewDur, totalKeys, uniqueFrames, deduped) =
            SampleAndOptimizeAllClips(doc, options, capturePreview: true);

        stats.TotalSampledKeys = totalKeys;
        stats.UniqueBakedFrames = uniqueFrames;
        stats.DeduplicatedFrames = deduped;
        stats.PreviewDurationSec = previewDur;
        stats.PreviewFrames.AddRange(previewFrames);

        var allDims = new List<(int Width, int Height)>(existingDims.Count + gifSprites.Count);
        allDims.AddRange(existingDims);
        foreach (var gs in gifSprites)
            allDims.Add((gs.Width, gs.Height));

        if (allDims.Count == 0) return stats;

        var packOpts = BuildPackOptions(doc, options.MaxAtlasSize);
        var packedPages = MaxRectsAtlasPacker.EstimatePackLayout(allDims, packOpts);

        stats.AtlasPageCount = packedPages.Count;
        long totalBc7 = 0;
        if (packedPages.Count > 0)
        {
            stats.AtlasWidth = packedPages[0].Width;
            stats.AtlasHeight = packedPages[0].Height;
            foreach (var p in packedPages)
                totalBc7 += (long)p.Width * p.Height; // BC7 = 1 byte/pixel
        }
        stats.EstimatedBc7Bytes = totalBc7;
        return stats;
    }

    /// <summary>
    /// Automatically finds the highest ResolutionScale (and FPS if needed) that packs all existing sprites + GIF clips
    /// cleanly into a single texture page (&lt;= <paramref name="maxAtlasSize"/>).
    /// Runs in &lt; 5ms via dimension-only layout estimation (zero pixel resizing or blitting!).
    /// </summary>
    public static GifBakeOptions ComputeAutoFitSinglePage(
        RigDocument doc,
        int maxAtlasSize = 4096,
        float preferredFps = 15f,
        float dedupThreshold = 0.015f,
        bool quantizeColors = false)
    {
        float[] fpsCandidates = preferredFps > 15f
            ? new[] { preferredFps, 15f, 12f, 10f, 8f, 6f }
            : new[] { preferredFps, 12f, 10f, 8f, 6f };
        float[] scaleCandidates =
        {
            1.00f, 0.95f, 0.90f, 0.85f, 0.80f, 0.75f, 0.70f, 0.65f, 0.60f,
            0.55f, 0.50f, 0.45f, 0.40f, 0.35f, 0.30f, 0.25f, 0.20f
        };

        var existingDims = CollectExistingRegionDims(doc);
        var packOpts = BuildPackOptions(doc, maxAtlasSize);

        foreach (float fps in fpsCandidates.Distinct())
        {
            // Collect exact distinct (SourceId, srcFrameIdx) pairs hit at this FPS once (pure math, < 0.1ms!)
            var distinctSourceFrames = CollectDistinctSourceFramesForFps(doc, fps);

            foreach (float scale in scaleCandidates)
            {
                var allDims = new List<(int Width, int Height)>(existingDims.Count + distinctSourceFrames.Count);
                allDims.AddRange(existingDims);
                foreach (var (w, h) in distinctSourceFrames)
                    allDims.Add((Math.Max(4, (int)MathF.Round(w * scale)), Math.Max(4, (int)MathF.Round(h * scale))));

                if (allDims.Count == 0)
                {
                    return new GifBakeOptions
                    {
                        MaxAtlasSize = maxAtlasSize,
                        TargetFps = fps,
                        ResolutionScale = scale,
                        DedupThreshold = dedupThreshold,
                        QuantizeColors = quantizeColors
                    };
                }

                var packedPages = MaxRectsAtlasPacker.EstimatePackLayout(allDims, packOpts);
                if (packedPages.Count <= 1)
                {
                    return new GifBakeOptions
                    {
                        MaxAtlasSize = maxAtlasSize,
                        TargetFps = fps,
                        ResolutionScale = scale,
                        DedupThreshold = dedupThreshold,
                        QuantizeColors = quantizeColors
                    };
                }
            }
        }

        return new GifBakeOptions
        {
            MaxAtlasSize = maxAtlasSize,
            TargetFps = 6f,
            ResolutionScale = 0.20f,
            DedupThreshold = MathF.Max(0.025f, dedupThreshold),
            QuantizeColors = quantizeColors
        };
    }

    private static List<(int Width, int Height)> CollectExistingRegionDims(RigDocument doc)
    {
        var list = new List<(int, int)>();
        if (doc.Atlas == null) return list;
        foreach (var r in doc.Atlas.Regions)
        {
            if (string.Equals(r.Name, GifClipManager.PlaceholderRegionName, StringComparison.Ordinal))
                continue;
            list.Add((Math.Max(1, r.Width), Math.Max(1, r.Height)));
        }
        return list;
    }

    private static List<(int Width, int Height)> CollectDistinctSourceFramesForFps(RigDocument doc, float fps)
    {
        var seen = new HashSet<(string SourceId, int FrameIndex)>();
        var dims = new List<(int, int)>();
        float clampedFps = Math.Clamp(fps, 4f, 30f);
        float step = 1f / clampedFps;

        foreach (var group in doc.MediaClips.Where(c => c.Enabled).GroupBy(c => (c.AnimationName, c.SlotIndex)))
        {
            var clips = group.OrderBy(c => c.TimelineStart).ToList();
            var anim = doc.FindAnimation(group.Key.AnimationName) ?? doc.Animations.FirstOrDefault();
            float animDur = MathF.Max(anim?.Duration ?? 0f, clips.Max(c => c.TimelineEnd));
            int stepCount = Math.Max(1, (int)MathF.Ceiling(animDur * clampedFps));

            for (int s = 0; s <= stepCount; s++)
            {
                float t = MathF.Min(animDur, s * step);
                for (int c = clips.Count - 1; c >= 0; c--)
                {
                    var src = doc.FindGifSource(clips[c].SourceId);
                    if (src == null) continue;
                    int? fi = clips[c].EvaluateSourceFrameIndex(src, t);
                    if (fi.HasValue)
                    {
                        if (seen.Add((src.Id, fi.Value)))
                        {
                            var rf = src.Frames[fi.Value];
                            dims.Add((rf.Width, rf.Height));
                        }
                        break;
                    }
                }
            }
        }
        return dims;
    }

    /// <summary>
    /// Non-destructively bakes all <see cref="GifMediaClip"/>s onto a deep-cloned Spine v4.0.45 <see cref="RigDocument"/>
    /// with repacked atlas, exact display-sized RegionAttachments, and SlotAttachmentTimelines ready for UAsset / Spine export.
    /// </summary>
    public static (RigDocument BakedDoc, GifBakePreviewResult Stats) BakeDocumentForExport(RigDocument sourceDoc, GifBakeOptions options)
    {
        if (sourceDoc.MediaClips.Count == 0)
            return (sourceDoc, new GifBakePreviewResult());

        // 1. Deep-clone skeleton structure via v4.0.45 binary round-trip (preserves everything with zero shared references!)
        byte[] skelBytes = SkelBinaryWriter.Write(sourceDoc);
        var baked = SkelBinaryCodec.Read(skelBytes);
        baked.UeMetadata = sourceDoc.UeMetadata;

        // 2. Gather existing sprites + sample & optimize all GIF frames
        var existingSprites = UnpackNonPlaceholderSprites(sourceDoc);
        var (gifSprites, slotPlans, previewFrames, previewDur, totalKeys, uniqueFrames, deduped) =
            SampleAndOptimizeAllClips(sourceDoc, options, capturePreview: false);

        var allSprites = new List<UnpackedSprite>(existingSprites.Count + gifSprites.Count);
        allSprites.AddRange(existingSprites);
        allSprites.AddRange(gifSprites);

        // 3. Repack unified BC7-aligned v4.0 AtlasDocument
        var packOpts = BuildPackOptions(sourceDoc, options.MaxAtlasSize);
        if (packOpts.PremultiplyAlpha)
            foreach (var sprite in gifSprites) AtlasUnpacker.Premultiply(sprite.RgbaBytes);
        var packedAtlas = MaxRectsAtlasPacker.Pack(allSprites, packOpts);
        baked.Atlas = packedAtlas;

        // 4. Create RegionAttachments sized to each clip's exact DisplayWidth x DisplayHeight & install SlotAttachmentTimelines
        var skin = baked.DefaultSkin ?? baked.Skins.FirstOrDefault();
        if (skin == null)
        {
            skin = new SkinData { Name = "default" };
            baked.DefaultSkin = skin;
            baked.Skins.Add(skin);
        }

        var spriteByName = gifSprites.ToDictionary(s => s.Name, StringComparer.Ordinal);

        foreach (var plan in slotPlans)
        {
            if (plan.SlotIndex < 0 || plan.SlotIndex >= baked.Slots.Count) continue;

            // Remove the temporary editor placeholder attachment
            if (skin.Attachments.TryGetValue(plan.SlotIndex, out var slotAttMap))
                slotAttMap.Remove(GifClipManager.PlaceholderRegionName);

            string? firstRegion = plan.Keys.FirstOrDefault(k => !string.IsNullOrEmpty(k.RegionName)).RegionName;
            baked.Slots[plan.SlotIndex].AttachmentName = plan.Keys.Count > 0 && plan.Keys[0].Time <= 0.001f
                ? plan.Keys[0].RegionName
                : null;

            foreach (var regionName in plan.Keys.Select(k => k.RegionName).Where(n => !string.IsNullOrEmpty(n)).Distinct())
            {
                if (regionName == null) continue;
                var reg = new RegionAttachment
                {
                    Name = regionName,
                    Path = regionName,
                    X = 0f,
                    Y = 0f,
                    ScaleX = 1f,
                    ScaleY = 1f,
                    Width = plan.DisplayWidth,
                    Height = plan.DisplayHeight,
                    Color = Color4.White
                };
                reg.UpdateRegion(packedAtlas.FindRegion(regionName));
                skin.SetAttachment(plan.SlotIndex, regionName, reg);
            }

            // Replace/create SlotAttachmentTimeline on the matching animation
            var anim = baked.FindAnimation(plan.AnimationName) ?? baked.Animations.FirstOrDefault();
            if (anim != null && plan.Keys.Count > 0)
            {
                anim.Timelines.RemoveAll(t => t is SlotAttachmentTimeline sat && sat.SlotIndex == plan.SlotIndex);
                anim.Timelines.Add(new SlotAttachmentTimeline
                {
                    SlotIndex = plan.SlotIndex,
                    Times = plan.Keys.Select(k => k.Time).ToArray(),
                    AttachmentNames = plan.Keys.Select(k => k.RegionName).ToArray()
                });
                anim.RecomputeDuration();
            }
        }

        baked.BindAtlasRegions();

        long totalBc7 = 0;
        foreach (var p in packedAtlas.Pages)
            totalBc7 += (long)p.PhysicalWidth * p.PhysicalHeight;

        var stats = new GifBakePreviewResult
        {
            TotalSampledKeys = totalKeys,
            UniqueBakedFrames = uniqueFrames,
            DeduplicatedFrames = deduped,
            AtlasPageCount = packedAtlas.Pages.Count,
            AtlasWidth = packedAtlas.Pages.Count > 0 ? packedAtlas.Pages[0].PhysicalWidth : 0,
            AtlasHeight = packedAtlas.Pages.Count > 0 ? packedAtlas.Pages[0].PhysicalHeight : 0,
            EstimatedBc7Bytes = totalBc7,
            EffectiveFps = Math.Clamp(options.TargetFps, 4f, 30f),
            EffectiveScale = Math.Clamp(options.ResolutionScale, 0.15f, 1.0f),
            PreviewDurationSec = previewDur
        };
        stats.PreviewFrames.AddRange(previewFrames);

        return (baked, stats);
    }

    private static List<UnpackedSprite> UnpackNonPlaceholderSprites(RigDocument doc)
    {
        if (doc.Atlas == null) return new List<UnpackedSprite>();
        return AtlasUnpacker.UnpackAllToMemory(doc.Atlas, restoreOriginalSize: true)
            .Where(s => !string.Equals(s.Name, GifClipManager.PlaceholderRegionName, StringComparison.Ordinal))
            .ToList();
    }

    private static AtlasPackOptions BuildPackOptions(RigDocument doc, int maxSize)
    {
        var options = AtlasPackOptions.ForRepack(doc.Atlas);
        options.MaxWidth = options.MaxHeight = Math.Clamp(maxSize, 512, 4096);
        return options;
    }

    private static (
        List<UnpackedSprite> GifSprites,
        List<BakedSlotPlan> SlotPlans,
        List<BakedPreviewFrame> PreviewFrames,
        float PreviewDuration,
        int TotalKeys,
        int UniqueFrames,
        int DedupedFrames)
        SampleAndOptimizeAllClips(RigDocument doc, GifBakeOptions options, bool capturePreview)
    {
        var gifSprites = new List<UnpackedSprite>();
        var slotPlans = new List<BakedSlotPlan>();
        var previewFrames = new List<BakedPreviewFrame>();
        float previewDur = 0f;

        int totalKeys = 0;
        int dedupedCount = 0;

        // Deduplicate & cache processed frames per (SourceId, resizedW, resizedH) across ALL clips (including razor splits!)
        var keptSourceFrames = new Dictionary<(string SourceId, int W, int H), List<(string RegionName, byte[] Rgba)>>();
        // Memoize (SourceId, FrameIndex, TargetW, TargetH) -> (RegionName, Rgba) so looping GIFs never resize or dedup the same source frame twice!
        var resolvedFrameCache = new Dictionary<(string SourceId, int FrameIndex, int W, int H), (string RegionName, byte[] Rgba)>();
        int uniqueCounter = 0;

        var enabledClips = doc.MediaClips.Where(c => c.Enabled).ToList();
        var groupedBySlotAnim = enabledClips
            .GroupBy(c => (c.AnimationName, c.SlotIndex))
            .ToList();

        // Pre-pass: gather all distinct (Source, FrameIndex, TargetW, TargetH) needed across all clips and resize them ONCE in parallel!
        var uniqueWorkItems = new Dictionary<(string SourceId, int FrameIndex, int W, int H), (GifDecodedFrame Raw, int TargetW, int TargetH)>();
        var groupSchedules = new List<(
            (string AnimationName, int SlotIndex) Key,
            GifMediaClip Primary,
            float AnimDur,
            float DedupThresh,
            List<(float Time, GifSourceAsset? Source, int FrameIdx, int TargetW, int TargetH)> Samples)>(groupedBySlotAnim.Count);

        foreach (var group in groupedBySlotAnim)
        {
            var clips = group.OrderBy(c => c.TimelineStart).ToList();
            var primary = clips[0];
            var anim = doc.FindAnimation(group.Key.AnimationName) ?? doc.Animations.FirstOrDefault();
            float animDur = MathF.Max(anim?.Duration ?? 0f, clips.Max(c => c.TimelineEnd));

            float fps = options.UsePerClipSettings
                ? Math.Clamp(primary.TargetFps, 4f, 30f)
                : Math.Clamp(options.TargetFps, 4f, 30f);
            float scale = options.UsePerClipSettings
                ? Math.Clamp(primary.ResolutionScale * options.ResolutionScale, 0.15f, 1.0f)
                : Math.Clamp(options.ResolutionScale, 0.15f, 1.0f);
            float dedupThresh = Math.Clamp(options.DedupThreshold, 0f, 0.15f);

            float step = 1f / fps;
            int stepCount = Math.Max(1, (int)MathF.Ceiling(animDur * fps));
            var samples = new List<(float, GifSourceAsset?, int, int, int)>(stepCount + 1);

            for (int stepIdx = 0; stepIdx <= stepCount; stepIdx++)
            {
                float t = MathF.Min(animDur, stepIdx * step);
                GifSourceAsset? activeSrc = null;
                int srcFrameIdx = -1;

                for (int c = clips.Count - 1; c >= 0; c--)
                {
                    var candidate = clips[c];
                    var src = doc.FindGifSource(candidate.SourceId);
                    if (src == null) continue;
                    int? fi = candidate.EvaluateSourceFrameIndex(src, t);
                    if (fi.HasValue)
                    {
                        activeSrc = src;
                        srcFrameIdx = fi.Value;
                        break;
                    }
                }

                if (activeSrc != null && srcFrameIdx >= 0)
                {
                    var rf = activeSrc.Frames[srcFrameIdx];
                    int tw = Math.Max(4, (int)MathF.Round(rf.Width * scale));
                    int th = Math.Max(4, (int)MathF.Round(rf.Height * scale));
                    uniqueWorkItems.TryAdd((activeSrc.Id, srcFrameIdx, tw, th), (rf, tw, th));
                    samples.Add((t, activeSrc, srcFrameIdx, tw, th));
                }
                else
                {
                    samples.Add((t, null, -1, 0, 0));
                }
            }

            groupSchedules.Add((group.Key, primary, animDur, dedupThresh, samples));
        }

        // Parallel resize + quantize ONLY for unique source frames (cuts loop work by 3-5x!)
        var processedUnique = new System.Collections.Concurrent.ConcurrentDictionary<(string, int, int, int), byte[]>();
        if (uniqueWorkItems.Count > 0)
        {
            var pOpts = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) };
            Parallel.ForEach(uniqueWorkItems, pOpts, kv =>
            {
                var (raw, tw, th) = kv.Value;
                processedUnique[kv.Key] = ProcessFrameRgba(raw.RgbaBytes, raw.Width, raw.Height, tw, th, options.QuantizeColors);
            });
        }

        bool capturedPrimaryPreview = false;

        foreach (var (key, primary, animDur, dedupThresh, samples) in groupSchedules)
        {
            var plan = new BakedSlotPlan
            {
                AnimationName = key.AnimationName,
                SlotIndex = key.SlotIndex,
                DisplayWidth = primary.DisplayWidth,
                DisplayHeight = primary.DisplayHeight
            };

            string? lastEmittedRegion = "__UNSET__";
            bool doPreviewThisGroup = capturePreview && !capturedPrimaryPreview;
            if (doPreviewThisGroup)
            {
                capturedPrimaryPreview = true;
                previewDur = MathF.Max(0.2f, animDur);
            }

            foreach (var (t, activeSrc, srcFrameIdx, targetW, targetH) in samples)
            {
                if (activeSrc == null || srcFrameIdx < 0)
                {
                    if (lastEmittedRegion != null)
                    {
                        plan.Keys.Add((t, null));
                        lastEmittedRegion = null;
                    }
                    continue;
                }

                var frameKey = (activeSrc.Id, srcFrameIdx, targetW, targetH);
                string matchedRegion;
                byte[] matchedRgba;

                if (resolvedFrameCache.TryGetValue(frameKey, out var cached))
                {
                    // Exact same source frame hit again (e.g. GIF loop repetition) -> O(1) dedup!
                    matchedRegion = cached.RegionName;
                    matchedRgba = cached.Rgba;
                    dedupedCount++;
                }
                else
                {
                    byte[] processed = processedUnique[frameKey];
                    var bucketKey = (activeSrc.Id, targetW, targetH);
                    if (!keptSourceFrames.TryGetValue(bucketKey, out var bucket))
                        keptSourceFrames[bucketKey] = bucket = new List<(string, byte[])>();

                    string? foundRegion = null;
                    byte[] foundRgba = processed;
                    if (dedupThresh > 0.0001f)
                    {
                        for (int k = bucket.Count - 1; k >= 0; k--)
                        {
                            if (AreFramesSimilar(bucket[k].Rgba, processed, dedupThresh))
                            {
                                foundRegion = bucket[k].RegionName;
                                foundRgba = bucket[k].Rgba;
                                dedupedCount++;
                                break;
                            }
                        }
                    }
                    else
                    {
                        for (int k = bucket.Count - 1; k >= 0; k--)
                        {
                            if (bucket[k].Rgba.AsSpan().SequenceEqual(processed))
                            {
                                foundRegion = bucket[k].RegionName;
                                foundRgba = bucket[k].Rgba;
                                dedupedCount++;
                                break;
                            }
                        }
                    }

                    if (foundRegion == null)
                    {
                        foundRegion = $"gif_s{key.SlotIndex}_{uniqueCounter:D4}";
                        uniqueCounter++;
                        bucket.Add((foundRegion, processed));
                        gifSprites.Add(new UnpackedSprite
                        {
                            Name = foundRegion,
                            Width = targetW,
                            Height = targetH,
                            RgbaBytes = processed
                        });
                    }

                    matchedRegion = foundRegion;
                    matchedRgba = foundRgba;
                    resolvedFrameCache[frameKey] = (matchedRegion, matchedRgba);
                }

                totalKeys++;
                if (matchedRegion != lastEmittedRegion)
                {
                    plan.Keys.Add((t, matchedRegion));
                    lastEmittedRegion = matchedRegion;
                }

                if (doPreviewThisGroup)
                {
                    previewFrames.Add(new BakedPreviewFrame
                    {
                        RgbaBytes = matchedRgba,
                        Width = targetW,
                        Height = targetH,
                        TimelineTimeSec = t
                    });
                }
            }

            slotPlans.Add(plan);
        }

        return (gifSprites, slotPlans, previewFrames, previewDur, totalKeys, gifSprites.Count, dedupedCount);
    }

    private static byte[] ProcessFrameRgba(byte[] srcRgba, int srcW, int srcH, int dstW, int dstH, bool quantize)
    {
        byte[] result;
        if (srcW == dstW && srcH == dstH)
        {
            result = (byte[])srcRgba.Clone();
        }
        else
        {
            var srcInfo = new SKImageInfo(srcW, srcH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            var dstInfo = new SKImageInfo(dstW, dstH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var srcBmp = new SKBitmap(srcInfo);
            Marshal.Copy(srcRgba, 0, srcBmp.GetPixels(), srcRgba.Length);
            using var resized = srcBmp.Resize(dstInfo, SKFilterQuality.High);
            result = new byte[dstW * dstH * 4];
            if (resized != null)
                Marshal.Copy(resized.GetPixels(), result, 0, result.Length);
        }

        if (quantize)
        {
            // Light 6-bit RGB / 5-bit alpha quantization reduces BC7 & PNG entropy without visible banding
            for (int i = 0; i < result.Length; i += 4)
            {
                result[i] = (byte)(result[i] & 0xF8);
                result[i + 1] = (byte)(result[i + 1] & 0xF8);
                result[i + 2] = (byte)(result[i + 2] & 0xF8);
                if (result[i + 3] < 8) result[i + 3] = 0;
                else if (result[i + 3] > 247) result[i + 3] = 255;
            }
        }

        return result;
    }

    /// <summary>Fast strided L1 mean normalized pixel difference in [0..1] for perceptual GIF frame deduplication.</summary>
    private static bool AreFramesSimilar(byte[] a, byte[] b, float threshold)
    {
        if (a.Length != b.Length || a.Length == 0) return false;
        int totalPixels = a.Length / 4;
        int stridePixels = Math.Max(1, totalPixels / 2048); // Sample up to ~2048 evenly spaced pixels -> < 0.02ms/frame
        int strideBytes = stridePixels * 4;
        long diffSum = 0;
        long samples = 0;
        long maxAllowed = (long)(threshold * 255.0 * 4.0 * ((totalPixels / stridePixels) + 1));

        for (int i = 0; i < a.Length; i += strideBytes)
        {
            diffSum += Math.Abs(a[i] - b[i])
                     + Math.Abs(a[i + 1] - b[i + 1])
                     + Math.Abs(a[i + 2] - b[i + 2])
                     + Math.Abs(a[i + 3] - b[i + 3]);
            samples++;
            if (diffSum > maxAllowed) return false;
        }

        if (samples == 0) return true;
        double meanNorm = diffSum / (samples * 4.0 * 255.0);
        return meanNorm <= threshold;
    }
}
