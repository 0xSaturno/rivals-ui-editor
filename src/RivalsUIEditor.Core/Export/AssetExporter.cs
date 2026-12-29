using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Sources;
using SkiaSharp;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.ExportTypes.Texture;
using UAssetAPI.PropertyTypes.Objects;
using UAssetAPI.UnrealTypes;
using UAssetAPI.Unversioned;
using UAssetTool.Spine;
using UAssetTool.Texture;
using UAssetTool.ZenPackage;

namespace RivalsUIEditor.Core.Export;

public sealed class UAssetExportOptions
{
    public bool IncludeSkeleton { get; set; } = true;
    public bool IncludeAtlas { get; set; } = true;
    public bool IncludeTextures { get; set; } = true;
    /// <summary>When true, writes files under their full Marvel/Content/... relative path; when false, writes flat into the chosen folder.</summary>
    public bool PreserveContentHierarchy { get; set; } = true;
    /// <summary>BC7 compression speed/quality preset. Fast is ~15-30x faster than BestQuality with near-identical UI quality.</summary>
    public TextureEncodeQuality TextureQuality { get; set; } = TextureEncodeQuality.BestQuality;
    /// <summary>
    /// Optional target in-game asset to replace (retargeting a Template or edited rig onto a chosen donor game asset).
    /// When set, the donor's UE5.3 SpineSkeletonDataAsset, SpineAtlasAsset, and Texture2D packages are patched with the edited content.
    /// </summary>
    public NameplateCatalogEntry? TargetOverride { get; set; }
}

public sealed class UiTextureExportOptions
{
    public bool PreserveContentHierarchy { get; set; } = true;
    public TextureEncodeQuality TextureQuality { get; set; } = TextureEncodeQuality.BestQuality;
}

public sealed class UAssetExportResult
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public string OutputDirectory { get; set; } = string.Empty;
    public List<string> WrittenFiles { get; } = new();
    /// <summary>Textures left out of an otherwise successful export, with the reason. Always show these to the user.</summary>
    public List<string> SkippedTextures { get; } = new();
}

/// <summary>
/// Exports modified SpineAnim (SpineSkeletonDataAsset + SpineAtlasAsset) and referenced Texture2D assets
/// directly as patched UE5.3 .uasset/.uexp files (or raw v4.0.45 .skel + .atlas + .png bundles).
/// </summary>
public static class AssetExporter
{
    /// <summary>
    /// Exports raw v4.0.45 .skel, .atlas, and atlas page PNGs to a directory.
    /// </summary>
    public static RigValidationResult ExportRawBundle(RigDocument doc, string outputDirectory, string baseName)
    {
        var validation = RigValidator.ValidateAndSerialize(doc);
        if (validation.HasErrors || validation.SerializedSkelBytes == null)
            return validation;

        Directory.CreateDirectory(outputDirectory);
        File.WriteAllBytes(Path.Combine(outputDirectory, baseName + ".skel"), validation.SerializedSkelBytes);

        if (doc.Atlas != null)
        {
            File.WriteAllText(Path.Combine(outputDirectory, baseName + ".atlas"), doc.Atlas.RawAtlasText);
            for (int i = 0; i < doc.Atlas.Pages.Count; i++)
            {
                var page = doc.Atlas.Pages[i];
                if (page.RgbaBytes == null || page.PhysicalWidth <= 0 || page.PhysicalHeight <= 0) continue;
                string pngName = string.IsNullOrWhiteSpace(page.Name)
                    ? $"{baseName}{(i == 0 ? "" : (i + 1).ToString())}.png"
                    : page.Name;
                if (!pngName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) pngName += ".png";
                AtlasUnpacker.SavePng(page.RgbaBytes, page.PhysicalWidth, page.PhysicalHeight, AtlasUnpacker.CombineInside(outputDirectory, pngName));
            }
        }

        return validation;
    }

    /// <summary>
    /// Patches the original SpineSkeletonDataAsset, SpineAtlasAsset, and referenced Texture2D(s) from Game Paks
    /// and writes them out as ready-to-use legacy .uasset/.uexp files (plus .ubulk/.uptnl if multi-mip).
    /// </summary>
    public static UAssetExportResult ExportPatchedUAssets(
        RigDocument doc,
        GamePaksSource paksSource,
        string outputRootDirectory,
        UAssetExportOptions? options = null,
        IProgress<string>? progress = null)
    {
        options ??= new UAssetExportOptions();
        var result = new UAssetExportResult { OutputDirectory = outputRootDirectory };

        var context = paksSource.MountedContext;
        if (context == null)
        {
            result.ErrorMessage = "Game Paks must be mounted before exporting patched .uasset files.";
            return result;
        }

        var meta = doc.UeMetadata;
        IReadOnlyList<string>? donorPageNames = null;

        if (options.TargetOverride != null)
        {
            progress?.Report($"Resolving target game asset '{options.TargetOverride.DisplayName}'...");
            try
            {
                (meta, donorPageNames) = paksSource.ResolveTargetPackageMetadata(options.TargetOverride);
            }
            catch (Exception ex)
            {
                result.ErrorMessage = $"Failed to resolve target game asset '{options.TargetOverride.DisplayName}': {ex.Message}";
                return result;
            }
        }

        if (meta == null || meta.SkeletonPackageId == 0)
        {
            result.ErrorMessage = "Select a target in-game asset to replace before exporting patched .uasset files.";
            return result;
        }

        if (options.IncludeTextures && doc.Atlas != null && doc.Atlas.Pages.Count > meta.AtlasPages.Count && meta.AtlasPages.Count > 0)
        {
            result.ErrorMessage =
                $"Target asset '{meta.DisplayName}' only has {meta.AtlasPages.Count} texture page(s), " +
                $"but this project has {doc.Atlas.Pages.Count}. Repack your atlas into {meta.AtlasPages.Count} page(s) or choose a target with enough pages.";
            return result;
        }

        // 1. Validate & serialize v4.0.45 binary .skel
        byte[]? skelBytes = null;
        if (options.IncludeSkeleton)
        {
            progress?.Report("Validating & serializing v4.0.45 .skel...");
            var validation = RigValidator.ValidateAndSerialize(doc);
            if (validation.HasErrors || validation.SerializedSkelBytes == null)
            {
                result.ErrorMessage = "Pre-export validation failed: " + string.Join("; ", validation.Issues.Where(i => i.IsError));
                return result;
            }
            skelBytes = validation.SerializedSkelBytes;
        }

        string tempOrigRoot = Path.Combine(Path.GetTempPath(), "RivalsNameplateTexBase_" + Guid.NewGuid().ToString("N")[..10]);

        try
        {
            Directory.CreateDirectory(outputRootDirectory);
            var usmap = paksSource.LoadedUsmap;

            // 2. Export Patched SpineSkeletonDataAsset (.uasset/.uexp)
            if (options.IncludeSkeleton && skelBytes != null)
            {
                progress?.Report($"Exporting {meta.SkeletonName}.uasset...");
                string outUasset = BuildOutputUAssetPath(outputRootDirectory, context, meta.SkeletonPackageId, meta.SkeletonPackage, options.PreserveContentHierarchy, isTexture: false);
                Directory.CreateDirectory(Path.GetDirectoryName(outUasset)!);

                var skelAsset = SpineAssetReader.LoadUAssetFromZen(context, meta.SkeletonPackageId, usmap, skipBulkData: true);
                skelAsset.UseSeparateBulkDataFiles = true;
                PatchSkeletonAsset(skelAsset, skelBytes);
                skelAsset.Write(outUasset);
                RecordWrittenBundle(outUasset, result.WrittenFiles);
            }

            // 3. Export Patched SpineAtlasAsset (.uasset/.uexp)
            if (options.IncludeAtlas && doc.Atlas != null && meta.AtlasPackageId != 0)
            {
                progress?.Report($"Exporting {meta.AtlasName}.uasset...");
                string outUasset = BuildOutputUAssetPath(outputRootDirectory, context, meta.AtlasPackageId, meta.AtlasPackage, options.PreserveContentHierarchy, isTexture: false);
                Directory.CreateDirectory(Path.GetDirectoryName(outUasset)!);

                var atlasAsset = SpineAssetReader.LoadUAssetFromZen(context, meta.AtlasPackageId, usmap, skipBulkData: true);
                atlasAsset.UseSeparateBulkDataFiles = true;
                string atlasTextToWrite = donorPageNames is { Count: > 0 }
                    ? RewriteAtlasPageNames(doc.Atlas.RawAtlasText, donorPageNames)
                    : doc.Atlas.RawAtlasText;
                PatchAtlasAsset(atlasAsset, atlasTextToWrite);
                atlasAsset.Write(outUasset);
                RecordWrittenBundle(outUasset, result.WrittenFiles);
            }

            // 4. Export Patched Referenced Texture2D (.uasset/.uexp[/ubulk/uptnl])
            if (options.IncludeTextures && doc.Atlas != null)
            {
                int pageCount = doc.Atlas.Pages.Count;
                for (int i = 0; i < pageCount; i++)
                {
                    var page = doc.Atlas.Pages[i];
                    if (i >= meta.AtlasPages.Count)
                    {
                        result.SkippedTextures.Add($"Texture page {i + 1}: the target has no matching texture.");
                        continue;
                    }
                    var pageRef = meta.AtlasPages[i];
                    if (page.RgbaBytes == null || page.PhysicalWidth <= 0 || page.PhysicalHeight <= 0)
                    {
                        result.SkippedTextures.Add($"Texture page {i + 1}: no image data loaded.");
                        continue;
                    }

                    ulong? texPkgId = paksSource.LookupPackageId(pageRef.PackagePath);
                    if (!texPkgId.HasValue)
                    {
                        result.SkippedTextures.Add($"Texture page {i + 1}: package '{pageRef.PackagePath}' not found in Paks.");
                        continue;
                    }

                    progress?.Report($"Encoding & exporting Texture2D {i + 1}/{pageCount} ({page.PhysicalWidth}×{page.PhysicalHeight})...");

                    Directory.CreateDirectory(tempOrigRoot);
                    string origTexPath = Path.Combine(tempOrigRoot, $"orig_tex_{i}.uasset");
                    string outTexPath = BuildOutputUAssetPath(outputRootDirectory, context, texPkgId.Value, pageRef.PackagePath, options.PreserveContentHierarchy, isTexture: true);
                    Directory.CreateDirectory(Path.GetDirectoryName(outTexPath)!);

                    string? error = ReplaceTexture(context, usmap, texPkgId.Value, page.RgbaBytes, page.PhysicalWidth, page.PhysicalHeight,
                        origTexPath, outTexPath, options.TextureQuality);
                    if (error != null)
                    {
                        result.ErrorMessage = $"Texture export failed for {pageRef.PackagePath}: {error}";
                        return result;
                    }

                    RecordWrittenBundle(outTexPath, result.WrittenFiles);
                }
            }

            if (result.WrittenFiles.Count == 0)
            {
                result.ErrorMessage = "No assets were selected or generated for export. " + string.Join(" ", result.SkippedTextures);
                return result;
            }

            result.Success = true;
            progress?.Report($"Exported {result.WrittenFiles.Count} UE asset file(s) to {outputRootDirectory}");
            return result;
        }
        catch (Exception ex)
        {
            result.ErrorMessage = $"UAsset export failed: {ex.Message}";
            return result;
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempOrigRoot))
                    Directory.Delete(tempOrigRoot, recursive: true);
            }
            catch { }
        }
    }

    /// <summary>
    /// Exports a UI Texture Bundle (Static Banner, Spray, or Emoji + all enabled paired resolutions/icons)
    /// directly as patched UE5.3 .uasset/.uexp[/ubulk/uptnl] files.
    /// </summary>
    public static UAssetExportResult ExportUiTextureBundleUAssets(
        UiTextureDocument doc,
        GamePaksSource paksSource,
        string outputRootDirectory,
        UiTextureExportOptions? options = null,
        IProgress<string>? progress = null,
        UiTextureCatalogEntry? targetOverride = null)
    {
        options ??= new UiTextureExportOptions();
        var result = new UAssetExportResult { OutputDirectory = outputRootDirectory };

        var context = paksSource.MountedContext;
        if (context == null)
        {
            result.ErrorMessage = "Game Paks must be mounted before exporting patched .uasset files.";
            return result;
        }

        var usmap = paksSource.LoadedUsmap;
        Directory.CreateDirectory(outputRootDirectory);
        string tempOrigRoot = Path.Combine(Path.GetTempPath(), "RivalsUIEditor_UiTex_" + Guid.NewGuid().ToString("N"));

        try
        {
            var exportSlots = doc.Slots.Where(s => s.IsIncludedInExport && !string.IsNullOrWhiteSpace(s.PackagePath)).ToList();
            if (exportSlots.Count == 0)
            {
                result.ErrorMessage = "No texture slots are enabled for export.";
                return result;
            }

            bool retarget = targetOverride != null &&
                            !string.Equals(targetOverride.Id, doc.Entry.Id, StringComparison.OrdinalIgnoreCase);

            Directory.CreateDirectory(tempOrigRoot);
            for (int i = 0; i < exportSlots.Count; i++)
            {
                var slot = exportSlots[i];
                var rgba = slot.ActiveRgbaBytes;
                if (rgba == null || slot.Width <= 0 || slot.Height <= 0)
                {
                    result.SkippedTextures.Add($"{slot.Role}: no image data loaded.");
                    continue;
                }

                string targetPkgPath = retarget
                    ? ResolveRetargetedPackagePath(doc.Entry, targetOverride!, slot)
                    : slot.PackagePath;

                if (string.IsNullOrWhiteSpace(targetPkgPath))
                {
                    result.SkippedTextures.Add($"{slot.Role}: target '{targetOverride?.DisplayName}' has no matching slot.");
                    continue;
                }

                ulong? texPkgId = paksSource.LookupPackageId(targetPkgPath);
                if (!texPkgId.HasValue)
                {
                    result.SkippedTextures.Add($"{slot.Role}: package '{targetPkgPath}' not found in Paks.");
                    continue;
                }

                if (retarget && slot.OriginalDrawing != null != (paksSource.TryReadVectorDrawing(targetPkgPath) != null))
                {
                    result.SkippedTextures.Add($"{slot.Role}: only one of the two textures is a vector drawing.");
                    continue;
                }

                progress?.Report($"Exporting {slot.Role} ({i + 1}/{exportSlots.Count}, {slot.Width}×{slot.Height})...");

                string origTexPath = Path.Combine(tempOrigRoot, $"orig_ui_{i}.uasset");
                string outTexPath = BuildOutputUAssetPath(outputRootDirectory, context, texPkgId.Value, targetPkgPath, options.PreserveContentHierarchy, isTexture: true);
                Directory.CreateDirectory(Path.GetDirectoryName(outTexPath)!);

                byte[]? drawing = slot.OriginalDrawing == null || !slot.IsModified
                    ? slot.OriginalDrawing
                    : slot.EditedDrawing ?? VectorSilhouette.Encode(rgba, slot.Width, slot.OriginalDrawing, slot.MaskRgbaBytes);
                string? error = ReplaceTexture(context, usmap, texPkgId.Value, rgba, slot.Width, slot.Height,
                    origTexPath, outTexPath, options.TextureQuality, drawing);
                if (error != null)
                {
                    result.ErrorMessage = $"Texture export failed for {slot.Role} ({slot.PackagePath}): {error}";
                    return result;
                }

                RecordWrittenBundle(outTexPath, result.WrittenFiles);
            }

            if (result.WrittenFiles.Count == 0)
            {
                result.ErrorMessage = "No texture assets were generated for export. " + string.Join(" ", result.SkippedTextures);
                return result;
            }

            result.Success = true;
            progress?.Report($"Exported {result.WrittenFiles.Count} UE texture file(s) to {outputRootDirectory}");
            return result;
        }
        catch (Exception ex)
        {
            result.ErrorMessage = $"UI Texture export failed: {ex.Message}";
            return result;
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempOrigRoot))
                    Directory.Delete(tempOrigRoot, recursive: true);
            }
            catch { }
        }
    }

    internal static string ResolveRetargetedPackagePath(
        UiTextureCatalogEntry source,
        UiTextureCatalogEntry target,
        UiTextureSlotInfo slot)
    {
        if (slot.IsPrimary || string.Equals(slot.PackagePath, source.PrimaryTexturePackage, StringComparison.OrdinalIgnoreCase))
            return target.PrimaryTexturePackage;
        if (!string.IsNullOrWhiteSpace(source.SecondaryTexturePackage) &&
            string.Equals(slot.PackagePath, source.SecondaryTexturePackage, StringComparison.OrdinalIgnoreCase))
            return target.SecondaryTexturePackage ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(source.TertiaryTexturePackage) &&
            string.Equals(slot.PackagePath, source.TertiaryTexturePackage, StringComparison.OrdinalIgnoreCase))
            return target.TertiaryTexturePackage ?? string.Empty;
        if (slot.IsThumbnail ||
            (!string.IsNullOrWhiteSpace(source.ThumbnailTexturePackage) &&
             string.Equals(slot.PackagePath, source.ThumbnailTexturePackage, StringComparison.OrdinalIgnoreCase)))
            return target.ThumbnailTexturePackage ?? target.SecondaryTexturePackage ?? string.Empty;
        return string.Empty;
    }

    /// <summary>
    /// Rewrites atlas page header filenames in <paramref name="rawAtlasText"/> so page i matches
    /// the donor SpineAtlasAsset's original page name (required when retargeting templates onto a game asset).
    /// </summary>
    public static string RewriteAtlasPageNames(string rawAtlasText, IReadOnlyList<string> targetPageNames)
    {
        if (string.IsNullOrEmpty(rawAtlasText) || targetPageNames.Count == 0)
            return rawAtlasText;

        string lineEnding = rawAtlasText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = rawAtlasText.Replace("\r\n", "\n").Split('\n');
        int pageIdx = 0;
        bool expectPageHeader = true;

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Length == 0)
            {
                expectPageHeader = true;
                continue;
            }

            if (expectPageHeader)
            {
                if (pageIdx < targetPageNames.Count && !string.IsNullOrWhiteSpace(targetPageNames[pageIdx]))
                    lines[i] = targetPageNames[pageIdx];
                pageIdx++;
                expectPageHeader = false;
            }
        }

        return string.Join(lineEnding, lines);
    }

    private static void RecordWrittenBundle(string uassetPath, List<string> written)
    {
        foreach (string ext in new[] { ".uasset", ".uexp", ".ubulk", ".uptnl", ".m.ubulk" })
        {
            string p = Path.ChangeExtension(uassetPath, ext);
            if (File.Exists(p)) written.Add(p);
        }
    }

    private static string BuildOutputUAssetPath(
        string outputRoot,
        FZenPackageContext context,
        ulong packageId,
        string gamePackagePath,
        bool preserveHierarchy,
        bool isTexture)
    {
        if (preserveHierarchy)
        {
            string relVfs = GetRelativeVfsPath(context, packageId, gamePackagePath);
            return AtlasUnpacker.CombineInside(outputRoot, relVfs + ".uasset");
        }

        string leaf = gamePackagePath;
        int slash = leaf.LastIndexOf('/');
        if (slash >= 0) leaf = leaf[(slash + 1)..];
        return AtlasUnpacker.CombineInside(outputRoot, (isTexture ? "Textures/" : "") + leaf + ".uasset");
    }

    private static void PatchSkeletonAsset(UAsset asset, byte[] skelBytes)
    {
        var export = asset.Exports.OfType<NormalExport>()
            .FirstOrDefault(e => string.Equals(e.GetExportClassType()?.Value?.Value, "SpineSkeletonDataAsset", StringComparison.OrdinalIgnoreCase))
            ?? asset.Exports.OfType<NormalExport>().FirstOrDefault()
            ?? throw new InvalidDataException("No NormalExport found in skeleton asset.");

        bool patchedRaw = false;
        bool patchedFormat = false;
        bool hasLegacyFileName = false;
        foreach (var prop in export.Data)
        {
            string? name = prop.Name?.Value?.Value;
            if (string.IsNullOrEmpty(name)) continue;

            if (name.Equals("rawData", StringComparison.OrdinalIgnoreCase) && prop is ArrayPropertyData arr)
            {
                arr.RawByteArray = skelBytes;
                arr.Value = Array.Empty<PropertyData>();
                patchedRaw = true;
            }
            else if (name.Equals("SkeletonDataFormat", StringComparison.OrdinalIgnoreCase))
            {
                // S11.5+ replaced skeletonDataFileName with ESpineSkeletonDataFormat (Unknown=0, Json=1, Binary=2).
                // Enforce Binary so UE Spine runtime parses our exported binary .skel payload (even if donor asset was Json).
                if (prop is EnumPropertyData ep)
                {
                    string enumTypeName = ep.EnumType?.Value?.Value ?? "ESpineSkeletonDataFormat";
                    if (asset.HasUnversionedProperties)
                    {
                        string binaryEntry = ResolveUnversionedBinaryEnumName(asset, enumTypeName);
                        ep.Value = FName.DefineDummy(asset, binaryEntry);
                    }
                    else
                    {
                        string oldVal = ep.Value?.Value?.Value ?? string.Empty;
                        string newVal = oldVal.Contains("::", StringComparison.Ordinal)
                            ? $"{enumTypeName}::Binary"
                            : "Binary";
                        ep.Value = new FName(asset, newVal);
                    }
                    patchedFormat = true;
                }
                else if (prop is BytePropertyData bp)
                {
                    bp.Value = 2; // ESpineSkeletonDataFormat::Binary
                    if (bp.EnumValue != null)
                    {
                        string oldVal = bp.EnumValue.Value?.Value ?? string.Empty;
                        string newVal = oldVal.Contains("::", StringComparison.Ordinal)
                            ? "ESpineSkeletonDataFormat::Binary"
                            : "Binary";
                        bp.EnumValue = asset.HasUnversionedProperties
                            ? FName.DefineDummy(asset, "Binary")
                            : new FName(asset, newVal);
                    }
                    patchedFormat = true;
                }
            }
            else if (name.Equals("skeletonDataFileName", StringComparison.OrdinalIgnoreCase))
            {
                hasLegacyFileName = true;
                // Legacy (<S11.5): enforce .skel extension so UE Spine runtime uses the binary parser (docs/01 §2.3)
                if (prop is NamePropertyData np && np.Value?.Value?.Value is string oldName && !oldName.EndsWith(".skel", StringComparison.OrdinalIgnoreCase))
                {
                    np.Value = new FName(asset, Path.ChangeExtension(oldName, ".skel"));
                }
                else if (prop is StrPropertyData sp && sp.Value?.Value is string oldStr && !oldStr.EndsWith(".skel", StringComparison.OrdinalIgnoreCase))
                {
                    sp.Value = new FString(Path.ChangeExtension(oldStr, ".skel"));
                }
            }
        }

        // If an S11.5+ asset omitted SkeletonDataFormat (default Unknown=0), explicitly add Binary
        if (!patchedFormat && !hasLegacyFileName &&
            asset.HasUnversionedProperties &&
            asset.Mappings?.EnumMap != null &&
            asset.Mappings.EnumMap.ContainsKey("ESpineSkeletonDataFormat"))
        {
            string binaryEntry = ResolveUnversionedBinaryEnumName(asset, "ESpineSkeletonDataFormat");
            var fmtProp = new EnumPropertyData(FName.DefineDummy(asset, "SkeletonDataFormat"))
            {
                EnumType = FName.DefineDummy(asset, "ESpineSkeletonDataFormat"),
                InnerType = FName.DefineDummy(asset, "ByteProperty"),
                Value = FName.DefineDummy(asset, binaryEntry)
            };
            export.Data.Add(fmtProp);
        }

        if (!patchedRaw)
            throw new InvalidDataException("Could not find 'rawData' ArrayPropertyData in SpineSkeletonDataAsset.");
    }

    private static string ResolveUnversionedBinaryEnumName(UAsset asset, string enumTypeName)
    {
        if (asset.Mappings?.EnumMap != null &&
            asset.Mappings.EnumMap.TryGetValue(enumTypeName, out var enumSchema) &&
            enumSchema.Values != null)
        {
            if (enumSchema.Values.TryGetValue(2, out var valAt2) &&
                valAt2.EndsWith("Binary", StringComparison.OrdinalIgnoreCase))
                return valAt2;

            foreach (var kvp in enumSchema.Values)
            {
                if (kvp.Value.EndsWith("Binary", StringComparison.OrdinalIgnoreCase))
                    return kvp.Value;
            }
        }
        return "Binary";
    }

    private static void PatchAtlasAsset(UAsset asset, string atlasText)
    {
        var export = asset.Exports.OfType<NormalExport>()
            .FirstOrDefault(e => string.Equals(e.GetExportClassType()?.Value?.Value, "SpineAtlasAsset", StringComparison.OrdinalIgnoreCase))
            ?? asset.Exports.OfType<NormalExport>().FirstOrDefault()
            ?? throw new InvalidDataException("No NormalExport found in atlas asset.");

        bool patchedRaw = false;
        foreach (var prop in export.Data)
        {
            string? name = prop.Name?.Value?.Value;
            if (name != null && name.Equals("rawData", StringComparison.OrdinalIgnoreCase) && prop is StrPropertyData sp)
            {
                sp.Value = new FString(atlasText);
                patchedRaw = true;
            }
        }

        if (!patchedRaw)
            throw new InvalidDataException("Could not find 'rawData' StrPropertyData in SpineAtlasAsset.");
    }

    /// <summary>
    /// Writes a game texture with new pixels, keeping its mip layout (1 mip -> inline single mip, several -> full chain).
    /// Returns the error message, or null when it worked.
    /// </summary>
    private static string? ReplaceTexture(
        FZenPackageContext context, Usmap? usmap, ulong packageId,
        byte[] rgba, int width, int height,
        string tempOriginalPath, string outputPath, TextureEncodeQuality quality, byte[]? drawing = null)
    {
        var bundle = new ZenToLegacyConverter(context, packageId).Convert(skipBulkData: false);
        File.WriteAllBytes(tempOriginalPath, bundle.AssetData);
        if (bundle.ExportsData.Length > 0)
            File.WriteAllBytes(Path.ChangeExtension(tempOriginalPath, ".uexp"), bundle.ExportsData);
        if (bundle.BulkData != null && bundle.BulkData.Length > 0)
            File.WriteAllBytes(Path.ChangeExtension(tempOriginalPath, ".ubulk"), bundle.BulkData);
        if (bundle.OptionalBulkData != null && bundle.OptionalBulkData.Length > 0)
            File.WriteAllBytes(Path.ChangeExtension(tempOriginalPath, ".uptnl"), bundle.OptionalBulkData);

        if (drawing != null)
        {
            var put = TextureInjector.InjectObjectModelFromMipData(
                tempOriginalPath, drawing, VectorSilhouette.TextureSize, VectorSilhouette.TextureSize, outputPath, usmap);
            return put.Success ? null : put.ErrorMessage ?? "unknown error";
        }

        bool originalHadMultipleMips = false;
        try
        {
            var original = SpineAssetReader.LoadUAssetFromBundle(bundle, usmap);
            originalHadMultipleMips = original.Exports.OfType<TextureExport>().FirstOrDefault()?.PlatformData?.Mips.Count > 1;
        }
        catch { }

        var injected = TextureInjector.InjectObjectModelFromRgba(
            tempOriginalPath, rgba, width, height, outputPath,
            generateMips: originalHadMultipleMips, preloadedMappings: usmap, quality: quality);
        return injected.Success ? null : injected.ErrorMessage ?? "unknown error";
    }

    private static string GetRelativeVfsPath(FZenPackageContext context, ulong packageId, string gamePackagePath)
    {
        string? containerPath = context.GetContainerPath(packageId);
        if (!string.IsNullOrEmpty(containerPath))
        {
            string clean = containerPath.Replace('\\', '/').TrimStart('/');
            if (clean.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
                clean = clean[..^7];
            return clean;
        }
        if (gamePackagePath.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase))
            return "Marvel/Content/" + gamePackagePath["/Game/".Length..];
        return gamePackagePath.TrimStart('/');
    }
}
