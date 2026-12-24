using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Models;
using SkiaSharp;

namespace RivalsUIEditor.Core.Export;

public sealed class ProjectPageMeta
{
    public int PageIndex { get; set; }
    public string Name { get; set; } = string.Empty;
    public int DeclaredWidth { get; set; }
    public int DeclaredHeight { get; set; }
    public int PhysicalWidth { get; set; }
    public int PhysicalHeight { get; set; }
    public string PixelFormat { get; set; } = "RGBA8888";
    public string TextureObjectName { get; set; } = string.Empty;
    public string TexturePackagePath { get; set; } = string.Empty;
    public string TextureObjectPath { get; set; } = string.Empty;
}

public sealed class ProjectWorkspaceState
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
    public string? SelectedAnimationName { get; set; }
    public string? SelectedSkinName { get; set; }
    public double CurrentTime { get; set; }
    public double PlaybackSpeed { get; set; } = 1.0;
    public bool IsLooping { get; set; } = true;
    public bool GhostingEnabled { get; set; }
    public int GhostBeforeCount { get; set; } = 3;
    public int GhostAfterCount { get; set; } = 3;
    public int GhostStepFrames { get; set; } = 3;
    public UeBundleMetadata? UeMetadata { get; set; }
    public List<ProjectPageMeta> Pages { get; set; } = new();
    public List<ProjectPageMeta> VanillaPages { get; set; } = new();
    public bool HasVanillaSnapshot { get; set; }
    public bool WorkAreaEnabled { get; set; }
    public float WorkAreaStart { get; set; }
    public float WorkAreaEnd { get; set; }
    public List<string> HiddenSlotNames { get; set; } = new();
    public List<RulerGuide> Guides { get; set; } = new();
}

public sealed record LoadedProjectWorkspace(
    RigDocument Document,
    RigDocument? VanillaDocument,
    ProjectWorkspaceState State);

/// <summary>
/// Saves and loads self-contained .ruiproj workspace archives (ZIP) preserving
/// edited Spine v4.0 .skel, .atlas, RGBA textures, UE5.3 package metadata,
/// editor playback/ghosting state, and an optional vanilla snapshot for live comparison.
/// </summary>
public static class ProjectWorkspace
{
    public const string FileExtension = ".ruiproj";

    /// <summary>Extension used before the Rivals UI Editor rename; same format, still opened and saved in place.</summary>
    public const string LegacyFileExtension = ".rsproj";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static void SaveProject(
        string filePath,
        RigDocument document,
        RigDocument? vanillaSnapshot,
        ProjectWorkspaceState state)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(state);

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        state.SchemaVersion = ProjectWorkspaceState.CurrentSchemaVersion;
        state.SavedAtUtc = DateTime.UtcNow;
        state.UeMetadata = document.UeMetadata;
        state.Pages = BuildPageMetadataList(document);
        state.HasVanillaSnapshot = vanillaSnapshot != null;
        state.VanillaPages = vanillaSnapshot != null ? BuildPageMetadataList(vanillaSnapshot) : new();
        state.WorkAreaEnabled = document.WorkAreaEnabled;
        state.WorkAreaStart = document.WorkAreaStart;
        state.WorkAreaEnd = document.WorkAreaEnd;
        state.Guides = new List<RulerGuide>(document.Guides);
        state.HiddenSlotNames = new List<string>();
        foreach (var slot in document.Slots)
            if (slot.IsHidden) state.HiddenSlotNames.Add(slot.Name);

        // Write beside the target and swap, so a failed save never destroys the existing project.
        string tmpPath = filePath + ".tmp";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                // 1. Manifest JSON
                WriteTextEntry(zip, "manifest.json", JsonSerializer.Serialize(state, JsonOpts));

                // 2. Edited Rig (.skel + .atlas + PNG pages)
                WriteRigBundle(zip, "", document);

                // 3. Optional Vanilla Reference Snapshot
                if (vanillaSnapshot != null)
                    WriteRigBundle(zip, "vanilla/", vanillaSnapshot);
            }
            File.Move(tmpPath, filePath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    public static LoadedProjectWorkspace LoadProject(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"Project file not found: {filePath}", filePath);

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        string manifestJson = ReadTextEntry(zip, "manifest.json")
            ?? throw new InvalidDataException("Invalid .ruiproj archive: missing manifest.json.");
        var state = JsonSerializer.Deserialize<ProjectWorkspaceState>(manifestJson)
            ?? throw new InvalidDataException("Invalid .ruiproj archive: corrupt manifest.json.");

        var doc = ReadRigBundle(zip, "", state.Pages, state.UeMetadata);
        doc.WorkAreaEnabled = state.WorkAreaEnabled;
        doc.WorkAreaStart = state.WorkAreaStart;
        doc.WorkAreaEnd = state.WorkAreaEnd;
        doc.Guides = state.Guides ?? new();
        if (state.HiddenSlotNames is { Count: > 0 })
        {
            var hiddenSet = new HashSet<string>(state.HiddenSlotNames, StringComparer.Ordinal);
            foreach (var slot in doc.Slots)
                if (hiddenSet.Contains(slot.Name))
                    slot.IsHidden = true;
        }
        RigDocument? vanilla = null;
        if (state.HasVanillaSnapshot && zip.GetEntry("vanilla/rig.skel") != null)
            vanilla = ReadRigBundle(zip, "vanilla/", state.VanillaPages, state.UeMetadata);

        return new LoadedProjectWorkspace(doc, vanilla, state);
    }

    /// <summary>
    /// Creates an isolated in-memory clone of a RigDocument (skeleton + atlas) that later edits to the
    /// original don't reach: used as the Vanilla reference for comparison and as the copy a background save reads.
    /// </summary>
    /// <param name="copyAtlas">False shares the atlas object itself with <paramref name="src"/>.</param>
    public static RigDocument CloneRigDocument(RigDocument src, bool copyAtlas = true)
    {
        byte[] skelBytes = SkelBinaryWriter.Write(src, applyHiddenSlots: false);
        var clone = SkelBinaryCodec.Read(skelBytes);
        for (int i = 0; i < Math.Min(src.Slots.Count, clone.Slots.Count); i++)
            clone.Slots[i].IsHidden = src.Slots[i].IsHidden;
        // A length set by hand can be longer than the last key, which is all the .skel format stores.
        for (int i = 0; i < Math.Min(src.Animations.Count, clone.Animations.Count); i++)
            clone.Animations[i].Duration = src.Animations[i].Duration;
        clone.UeMetadata = src.UeMetadata;

        if (src.Atlas != null && !copyAtlas)
        {
            clone.Atlas = src.Atlas;
            clone.BindAtlasRegions();
        }
        else if (src.Atlas != null)
        {
            var atlasClone = AtlasTextCodec.Parse(src.Atlas.RawAtlasText);
            for (int i = 0; i < Math.Min(src.Atlas.Pages.Count, atlasClone.Pages.Count); i++)
            {
                var sp = src.Atlas.Pages[i];
                var dp = atlasClone.Pages[i];
                dp.PhysicalWidth = sp.PhysicalWidth;
                dp.PhysicalHeight = sp.PhysicalHeight;
                dp.PixelFormat = sp.PixelFormat;
                dp.TextureObjectName = sp.TextureObjectName;
                dp.TexturePackagePath = sp.TexturePackagePath;
                dp.TextureObjectPath = sp.TextureObjectPath;
                dp.TextureLoadError = sp.TextureLoadError;
                dp.RgbaBytes = sp.RgbaBytes; // shared: edits swap in a new array and never write into this one
            }
            clone.Atlas = atlasClone;
            clone.BindAtlasRegions();
        }

        // Preserve non-destructive GIF media sources & clips + work area
        clone.WorkAreaEnabled = src.WorkAreaEnabled;
        clone.WorkAreaStart = src.WorkAreaStart;
        clone.WorkAreaEnd = src.WorkAreaEnd;
        clone.Guides = src.Guides;
        foreach (var gs in src.GifSources)
            clone.GifSources.Add(gs);
        foreach (var clip in src.MediaClips)
            clone.MediaClips.Add(clip.Clone());
        foreach (var layer in src.MotionLayers)
            clone.MotionLayers.Add(layer.Clone());

        return clone;
    }

    private static List<ProjectPageMeta> BuildPageMetadataList(RigDocument doc)
    {
        var list = new List<ProjectPageMeta>();
        if (doc.Atlas == null) return list;
        for (int i = 0; i < doc.Atlas.Pages.Count; i++)
        {
            var p = doc.Atlas.Pages[i];
            list.Add(new ProjectPageMeta
            {
                PageIndex = i,
                Name = p.Name,
                DeclaredWidth = p.DeclaredWidth,
                DeclaredHeight = p.DeclaredHeight,
                PhysicalWidth = p.PhysicalWidth,
                PhysicalHeight = p.PhysicalHeight,
                PixelFormat = p.PixelFormat,
                TextureObjectName = p.TextureObjectName,
                TexturePackagePath = p.TexturePackagePath,
                TextureObjectPath = p.TextureObjectPath
            });
        }
        return list;
    }

    private static void WriteRigBundle(ZipArchive zip, string prefix, RigDocument doc)
    {
        byte[] skelBytes = SkelBinaryWriter.Write(doc, applyHiddenSlots: false);
        SkelBinaryCodec.Read(skelBytes); // throws here, before the good file on disk is replaced by one that can't be opened
        WriteBytesEntry(zip, prefix + "rig.skel", skelBytes);

        if (doc.Atlas != null)
        {
            WriteTextEntry(zip, prefix + "rig.atlas", doc.Atlas.RawAtlasText);
            for (int i = 0; i < doc.Atlas.Pages.Count; i++)
            {
                var page = doc.Atlas.Pages[i];
                if (page.RgbaBytes == null || page.PhysicalWidth <= 0 || page.PhysicalHeight <= 0)
                    continue;
                byte[] png = AtlasUnpacker.EncodePng(page.RgbaBytes, page.PhysicalWidth, page.PhysicalHeight);
                WriteBytesEntry(zip, $"{prefix}textures/page_{i}.png", png);
            }
        }

        // Persist non-destructive GIF sources & timeline media clips losslessly
        if (doc.GifSources.Count > 0 || doc.MediaClips.Count > 0)
        {
            var sourceMetas = new List<ProjectGifSourceMeta>();
            foreach (var src in doc.GifSources)
            {
                if (src.RawGifBytes.Length == 0) continue;
                sourceMetas.Add(new ProjectGifSourceMeta { Id = src.Id, FileName = src.FileName });
                WriteBytesEntry(zip, $"{prefix}media/sources/{src.Id}.gif", src.RawGifBytes);
            }
            WriteTextEntry(zip, $"{prefix}media/sources.json", JsonSerializer.Serialize(sourceMetas, JsonOpts));
            WriteTextEntry(zip, $"{prefix}media/clips.json", JsonSerializer.Serialize(doc.MediaClips, JsonOpts));
        }

        if (doc.MotionLayers.Count > 0)
            WriteTextEntry(zip, $"{prefix}motion_layers.json", JsonSerializer.Serialize(doc.MotionLayers, JsonOpts));

        // The .skel only stores key times; a length set by hand, a clip or a layer can be longer.
        WriteTextEntry(zip, $"{prefix}durations.json", JsonSerializer.Serialize(doc.Animations.ConvertAll(a => a.Duration)));
    }

    private sealed class ProjectGifSourceMeta
    {
        public string Id { get; set; } = string.Empty;
        public string FileName { get; set; } = "clip.gif";
    }

    private static RigDocument ReadRigBundle(ZipArchive zip, string prefix, List<ProjectPageMeta> pageMetas, UeBundleMetadata? ueMeta)
    {
        byte[] skelBytes = ReadBytesEntry(zip, prefix + "rig.skel")
            ?? throw new InvalidDataException($"Missing '{prefix}rig.skel' inside .ruiproj.");
        var doc = SkelBinaryCodec.Read(skelBytes);
        doc.UeMetadata = ueMeta;

        string? atlasText = ReadTextEntry(zip, prefix + "rig.atlas");
        if (!string.IsNullOrEmpty(atlasText))
        {
            var atlas = AtlasTextCodec.Parse(atlasText);
            for (int i = 0; i < atlas.Pages.Count; i++)
            {
                var page = atlas.Pages[i];
                var meta = pageMetas.Find(m => m.PageIndex == i);
                if (meta != null)
                {
                    page.TextureObjectName = meta.TextureObjectName;
                    page.TexturePackagePath = meta.TexturePackagePath;
                    page.TextureObjectPath = meta.TextureObjectPath;
                    page.PixelFormat = meta.PixelFormat;
                }

                byte[]? pngBytes = ReadBytesEntry(zip, $"{prefix}textures/page_{i}.png");
                if (pngBytes != null)
                {
                    var image = DecodePng(pngBytes);
                    page.RgbaBytes = image.RgbaBytes;
                    page.PhysicalWidth = image.Width;
                    page.PhysicalHeight = image.Height;
                }
            }
            doc.Atlas = atlas;
            doc.BindAtlasRegions();
        }

        // Restore non-destructive GIF sources & timeline media clips when present
        string? sourcesJson = ReadTextEntry(zip, $"{prefix}media/sources.json");
        if (!string.IsNullOrEmpty(sourcesJson))
        {
            var sourceMetas = JsonSerializer.Deserialize<List<ProjectGifSourceMeta>>(sourcesJson);
            if (sourceMetas != null)
            {
                foreach (var meta in sourceMetas)
                {
                    byte[]? gifBytes = ReadBytesEntry(zip, $"{prefix}media/sources/{meta.Id}.gif");
                    if (gifBytes == null || gifBytes.Length == 0) continue;
                    try
                    {
                        var decoded = GifDecoder.Decode(gifBytes, meta.FileName, forcedId: meta.Id);
                        doc.GifSources.Add(decoded);
                    }
                    catch
                    {
                        // Ignore corrupt optional media entry so the rest of the workspace still opens
                    }
                }
            }
        }

        string? clipsJson = ReadTextEntry(zip, $"{prefix}media/clips.json");
        if (!string.IsNullOrEmpty(clipsJson))
        {
            var clips = JsonSerializer.Deserialize<List<GifMediaClip>>(clipsJson);
            if (clips != null)
                doc.MediaClips.AddRange(clips);
        }

        string? layersJson = ReadTextEntry(zip, $"{prefix}motion_layers.json");
        if (!string.IsNullOrEmpty(layersJson))
        {
            var layers = JsonSerializer.Deserialize<List<MotionLayer>>(layersJson);
            if (layers != null)
            {
                doc.MotionLayers.AddRange(layers);
                // The .skel only stores key times, so an animation driven only by layers loads with length 0
                foreach (var l in layers)
                    if (doc.FindAnimation(l.AnimationName) is { } a && l.End > a.Duration)
                        a.Duration = l.End;
            }
        }

        string? durationsJson = ReadTextEntry(zip, $"{prefix}durations.json");
        if (!string.IsNullOrEmpty(durationsJson))
        {
            var durations = JsonSerializer.Deserialize<List<float>>(durationsJson)!;
            for (int i = 0; i < Math.Min(durations.Count, doc.Animations.Count); i++)
                doc.Animations[i].Duration = durations[i];
        }
        else
        {
            // Projects saved before lengths were stored
            foreach (var clip in doc.MediaClips)
                if (doc.FindAnimation(clip.AnimationName) is { } a && clip.TimelineEnd > a.Duration)
                    a.Duration = clip.TimelineEnd;
        }

        return doc;
    }

    private static DecodedAtlasTexture DecodePng(byte[] pngBytes)
    {
        using var data = SKData.CreateCopy(pngBytes);
        using var codec = SKCodec.Create(data);
        return AtlasTextureLoader.DecodeWithSkia(codec, "PNG")
            ?? throw new InvalidDataException("Failed to decode texture PNG inside .ruiproj.");
    }

    private static void WriteTextEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        sw.Write(content);
    }

    private static void WriteBytesEntry(ZipArchive zip, string entryName, byte[] data)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
        using var s = entry.Open();
        s.Write(data, 0, data.Length);
    }

    private static string? ReadTextEntry(ZipArchive zip, string entryName)
    {
        var entry = zip.GetEntry(entryName);
        if (entry == null) return null;
        using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
        return sr.ReadToEnd();
    }

    private static byte[]? ReadBytesEntry(ZipArchive zip, string entryName)
    {
        var entry = zip.GetEntry(entryName);
        if (entry == null) return null;
        using var ms = new MemoryStream();
        using var s = entry.Open();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
