using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Models;
using SkiaSharp;

namespace RivalsUIEditor.Core.Sources;

/// <summary>
/// Loads Marvel Rivals UE JSON nameplate bundles (like asset_examples/SP_AnimSpine_1015210_VX.json + _Atlas.json + Textures/*.png).
/// </summary>
public sealed class UeJsonBundleLoader : INameplateAssetSource
{
    private readonly string _rootDirectory;

    public UeJsonBundleLoader(string rootDirectory)
    {
        _rootDirectory = rootDirectory;
    }

    public AssetSourceKind Kind => AssetSourceKind.UeJsonBundle;
    public string SourceLabel => $"JSON Folder: {_rootDirectory}";

    public Task<IReadOnlyList<NameplateCatalogEntry>> DiscoverAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<NameplateCatalogEntry>>(() =>
        {
            var entries = new List<NameplateCatalogEntry>();
            if (!Directory.Exists(_rootDirectory)) return entries;

            var atlasFiles = Directory.GetFiles(_rootDirectory, "*_Atlas.json", SearchOption.AllDirectories);
            foreach (string atlasFile in atlasFiles)
            {
                ct.ThrowIfCancellationRequested();
                string dir = Path.GetDirectoryName(atlasFile)!;
                string atlasStem = Path.GetFileNameWithoutExtension(atlasFile);
                string baseStem = atlasStem[..^"_Atlas".Length];

                string? skelFile = FindSiblingSkeletonJson(dir, baseStem);
                if (skelFile == null) continue;

                entries.Add(new NameplateCatalogEntry
                {
                    Id = skelFile,
                    DisplayName = baseStem,
                    Category = "JSON Bundle",
                    SubGroup = Path.GetFileName(dir),
                    SkeletonPath = skelFile,
                    AtlasPath = atlasFile,
                    SourceKind = AssetSourceKind.UeJsonBundle
                });
            }

            entries.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
            return entries;
        }, ct);
    }

    public Task<RigDocument> LoadNameplateAsync(NameplateCatalogEntry entry, int maxTextureDimension = 0, CancellationToken ct = default)
    {
        return Task.Run(() => LoadFromJsonFiles(entry.SkeletonPath, entry.AtlasPath), ct);
    }

    public static RigDocument LoadFromJsonFiles(string skeletonJsonPath, string? atlasJsonPath = null)
    {
        string dir = Path.GetDirectoryName(skeletonJsonPath)!;
        if (string.IsNullOrEmpty(atlasJsonPath))
        {
            string stem = Path.GetFileNameWithoutExtension(skeletonJsonPath);
            if (stem.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
                stem = stem[..^"_Data".Length];
            string candidate = Path.Combine(dir, stem + "_Atlas.json");
            if (File.Exists(candidate)) atlasJsonPath = candidate;
            else atlasJsonPath = Directory.GetFiles(dir, "*_Atlas.json").FirstOrDefault();
        }

        using var skelDoc = JsonDocument.Parse(File.ReadAllText(skeletonJsonPath));
        var skelObj = skelDoc.RootElement[0];
        var skelProps = skelObj.GetProperty("Properties");
        var rawDataElem = skelProps.GetProperty("rawData");

        byte[] skelBytes = new byte[rawDataElem.GetArrayLength()];
        int idx = 0;
        foreach (var b in rawDataElem.EnumerateArray())
            skelBytes[idx++] = b.GetByte();

        string skelDataFileName = skelProps.TryGetProperty("skeletonDataFileName", out var sf0) ? sf0.GetString() ?? "" : "";
        string skelDataFormat = skelProps.TryGetProperty("SkeletonDataFormat", out var sdf0) ? sdf0.GetString() ?? "" : "";
        var rig = SkelCodecDispatcher.Read(skelBytes, skelDataFileName, skeletonDataFormat: skelDataFormat);
        var meta = new UeBundleMetadata
        {
            SourceKind = "UeJson",
            DisplayName = Path.GetFileNameWithoutExtension(skeletonJsonPath),
            Category = "JSON Bundle",
            SkeletonClass = skelObj.TryGetProperty("Type", out var t) ? t.GetString() ?? "" : "",
            SkeletonName = skelObj.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "",
            SkeletonPackage = skelObj.TryGetProperty("Package", out var p) ? p.GetString() ?? "" : "",
            SkeletonFlags = skelObj.TryGetProperty("Flags", out var f) ? f.GetString() ?? "" : "",
            SkeletonDataFileName = skelDataFileName,
            SkeletonDataFormat = skelDataFormat
        };
        rig.UeMetadata = meta;

        if (!string.IsNullOrEmpty(atlasJsonPath) && File.Exists(atlasJsonPath))
        {
            using var atlasDoc = JsonDocument.Parse(File.ReadAllText(atlasJsonPath));
            var atlasObj = atlasDoc.RootElement[0];
            var atlasProps = atlasObj.GetProperty("Properties");
            string atlasText = atlasProps.GetProperty("rawData").GetString() ?? string.Empty;

            meta.AtlasClass = atlasObj.TryGetProperty("Type", out var at) ? at.GetString() ?? "" : "";
            meta.AtlasName = atlasObj.TryGetProperty("Name", out var an) ? an.GetString() ?? "" : "";
            meta.AtlasPackage = atlasObj.TryGetProperty("Package", out var ap) ? ap.GetString() ?? "" : "";
            meta.AtlasFlags = atlasObj.TryGetProperty("Flags", out var af) ? af.GetString() ?? "" : "";
            meta.AtlasFileName = atlasProps.TryGetProperty("atlasFileName", out var afn) ? afn.GetString() ?? "" : "";

            var atlas = AtlasTextCodec.Parse(atlasText);
            if (atlasProps.TryGetProperty("atlasPages", out var pagesArr) && pagesArr.ValueKind == JsonValueKind.Array)
            {
                int pageIdx = 0;
                foreach (var pageRef in pagesArr.EnumerateArray())
                {
                    string objName = pageRef.TryGetProperty("ObjectName", out var on) ? on.GetString() ?? "" : "";
                    string objPath = pageRef.TryGetProperty("ObjectPath", out var op) ? op.GetString() ?? "" : "";
                    string pkgPath = objPath.EndsWith(".0") ? objPath[..^2] : objPath;

                    meta.AtlasPages.Add(new UeAtlasPageReference
                    {
                        ObjectName = objName,
                        PackagePath = pkgPath,
                        ObjectPath = objPath
                    });

                    if (pageIdx < atlas.Pages.Count)
                    {
                        var page = atlas.Pages[pageIdx];
                        page.TextureObjectName = objName;
                        page.TexturePackagePath = pkgPath;
                        page.TextureObjectPath = objPath;

                        string texLeaf = ExtractTextureLeafName(objName, pkgPath);
                        string? pngPath = FindTexturePng(dir, texLeaf, page.Name);
                        if (pngPath != null)
                            LoadPngIntoPage(page, pngPath);
                        else
                            page.TextureLoadError = $"PNG not found for {texLeaf}";
                    }
                    pageIdx++;
                }
            }

            rig.Atlas = atlas;
            rig.BindAtlasRegions();
        }

        return rig;
    }

    private static string? FindSiblingSkeletonJson(string dir, string baseStem)
    {
        string[] candidates =
        {
            Path.Combine(dir, baseStem + ".json"),
            Path.Combine(dir, baseStem + "_Data.json")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string ExtractTextureLeafName(string objectName, string packagePath)
    {
        int q1 = objectName.IndexOf('\'');
        int q2 = objectName.LastIndexOf('\'');
        if (q1 >= 0 && q2 > q1) return objectName[(q1 + 1)..q2];
        int slash = packagePath.LastIndexOf('/');
        return slash >= 0 ? packagePath[(slash + 1)..] : packagePath;
    }

    private static string? FindTexturePng(string bundleDir, string texLeaf, string pageFileName)
    {
        string[] candidates =
        {
            Path.Combine(bundleDir, "Textures", texLeaf + ".png"),
            Path.Combine(bundleDir, texLeaf + ".png"),
            Path.Combine(bundleDir, "Textures", pageFileName),
            Path.Combine(bundleDir, pageFileName)
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public static void LoadPngIntoPage(AtlasPage page, string pngPath)
    {
        using var codec = SKCodec.Create(pngPath);
        if (codec == null)
        {
            page.TextureLoadError = $"Failed to decode PNG: {pngPath}";
            return;
        }
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        byte[] rgba = new byte[info.BytesSize];
        var handle = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try
        {
            codec.GetPixels(info, handle.AddrOfPinnedObject());
        }
        finally
        {
            handle.Free();
        }
        page.PhysicalWidth = info.Width;
        page.PhysicalHeight = info.Height;
        page.PixelFormat = "PNG (RGBA8888)";
        page.RgbaBytes = rgba;
    }

    public void Dispose() { }
}
