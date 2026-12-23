using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.PropertyTypes.Objects;
using UAssetAPI.UnrealTypes;
using UAssetAPI.Unversioned;
using UAssetTool.Texture;
using UAssetTool.ZenPackage;
using UAssetFPackageIndex = UAssetAPI.UnrealTypes.FPackageIndex;

namespace UAssetTool.Spine;

public sealed class SpineSkeletonAssetInfo
{
    public string ClassName { get; set; } = "SpineSkeletonDataAsset";
    public string ExportName { get; set; } = string.Empty;
    public string PackagePath { get; set; } = string.Empty;
    public string ObjectFlags { get; set; } = string.Empty;
    public byte[] RawData { get; set; } = Array.Empty<byte>();
    public string SkeletonDataFileName { get; set; } = string.Empty;
    public string SkeletonDataFormat { get; set; } = string.Empty;
    public float DefaultMix { get; set; }
    public List<string> ImportedPackages { get; } = new();
}

public sealed class SpineTextureReference
{
    public string ObjectName { get; set; } = string.Empty;
    public string PackagePath { get; set; } = string.Empty;
    public string ObjectPath { get; set; } = string.Empty;
}

public sealed class SpineAtlasAssetInfo
{
    public string ClassName { get; set; } = "SpineAtlasAsset";
    public string ExportName { get; set; } = string.Empty;
    public string PackagePath { get; set; } = string.Empty;
    public string ObjectFlags { get; set; } = string.Empty;
    public string RawData { get; set; } = string.Empty;
    public string AtlasFileName { get; set; } = string.Empty;
    public List<SpineTextureReference> AtlasPages { get; } = new();
}

/// <summary>
/// Optimized in-memory parser for Marvel Rivals Spine VX nameplate assets
/// (SpineSkeletonDataAsset, SpineAtlasAsset, and referenced Texture2D packages).
/// </summary>
public static class SpineAssetReader
{
    private static string? NameStr(FName? name) => name?.Value?.Value;

    public static UAsset LoadUAssetFromBundle(LegacyAssetBundle bundle, Usmap? mappings = null)
    {
        bool hasUexp = bundle.ExportsData != null && bundle.ExportsData.Length > 0;
        byte[] combined;
        if (hasUexp)
        {
            combined = new byte[bundle.AssetData.Length + bundle.ExportsData!.Length];
            Buffer.BlockCopy(bundle.AssetData, 0, combined, 0, bundle.AssetData.Length);
            Buffer.BlockCopy(bundle.ExportsData, 0, combined, bundle.AssetData.Length, bundle.ExportsData.Length);
        }
        else
        {
            combined = bundle.AssetData;
        }

        using var ms = new MemoryStream(combined, writable: false);
        var reader = new AssetBinaryReader(ms);
        return new UAsset(reader, EngineVersion.VER_UE5_3, mappings, useSeparateBulkDataFiles: hasUexp);
    }

    public static UAsset LoadUAssetFromZen(FZenPackageContext context, ulong packageId, Usmap? mappings = null, bool skipBulkData = true)
    {
        var converter = new ZenToLegacyConverter(context, packageId);
        var bundle = converter.Convert(skipBulkData: skipBulkData);
        return LoadUAssetFromBundle(bundle, mappings);
    }

    public static SpineSkeletonAssetInfo ExtractSkeletonData(UAsset asset, string? packagePathOverride = null)
    {
        var info = new SpineSkeletonAssetInfo
        {
            PackagePath = packagePathOverride ?? asset.FolderName?.Value ?? string.Empty
        };

        CollectImportedGamePackages(asset, info.ImportedPackages);

        var export = FindPrimaryNormalExport(asset, "SpineSkeletonDataAsset");
        if (export == null)
            throw new InvalidDataException("No NormalExport found for SpineSkeletonDataAsset.");

        info.ClassName = NameStr(export.GetExportClassType()) ?? "SpineSkeletonDataAsset";
        info.ExportName = NameStr(export.ObjectName) ?? string.Empty;
        info.ObjectFlags = export.ObjectFlags.ToString();

        foreach (var prop in export.Data)
        {
            string? propName = NameStr(prop.Name);
            if (string.IsNullOrEmpty(propName)) continue;

            if (propName.Equals("rawData", StringComparison.OrdinalIgnoreCase))
            {
                info.RawData = ExtractByteArrayProperty(prop);
            }
            else if (propName.Equals("skeletonDataFileName", StringComparison.OrdinalIgnoreCase))
            {
                info.SkeletonDataFileName = ExtractStringLikeProperty(prop) ?? string.Empty;
            }
            else if (propName.Equals("SkeletonDataFormat", StringComparison.OrdinalIgnoreCase))
            {
                info.SkeletonDataFormat = ExtractEnumLikeProperty(prop) ?? string.Empty;
            }
            else if (propName.Equals("DefaultMix", StringComparison.OrdinalIgnoreCase))
            {
                if (prop is FloatPropertyData fp) info.DefaultMix = fp.Value;
                else if (prop is DoublePropertyData dp) info.DefaultMix = (float)dp.Value;
            }
        }

        return info;
    }

    public static SpineAtlasAssetInfo ExtractAtlasData(UAsset asset, string? packagePathOverride = null)
    {
        var info = new SpineAtlasAssetInfo
        {
            PackagePath = packagePathOverride ?? asset.FolderName?.Value ?? string.Empty
        };

        var export = FindPrimaryNormalExport(asset, "SpineAtlasAsset");
        if (export == null)
            throw new InvalidDataException("No NormalExport found for SpineAtlasAsset.");

        info.ClassName = NameStr(export.GetExportClassType()) ?? "SpineAtlasAsset";
        info.ExportName = NameStr(export.ObjectName) ?? string.Empty;
        info.ObjectFlags = export.ObjectFlags.ToString();

        foreach (var prop in export.Data)
        {
            string? propName = NameStr(prop.Name);
            if (string.IsNullOrEmpty(propName)) continue;

            if (propName.Equals("rawData", StringComparison.OrdinalIgnoreCase))
            {
                info.RawData = ExtractStringLikeProperty(prop) ?? string.Empty;
            }
            else if (propName.Equals("atlasFileName", StringComparison.OrdinalIgnoreCase))
            {
                info.AtlasFileName = ExtractStringLikeProperty(prop) ?? string.Empty;
            }
            else if (propName.Equals("atlasPages", StringComparison.OrdinalIgnoreCase) && prop is ArrayPropertyData arr && arr.Value != null)
            {
                foreach (var elem in arr.Value)
                {
                    if (elem is ObjectPropertyData objProp && objProp.Value != null)
                    {
                        var texRef = ResolveObjectProperty(asset, objProp.Value);
                        if (texRef != null)
                            info.AtlasPages.Add(texRef);
                    }
                }
            }
        }

        // Fallback: if atlasPages wasn't populated (e.g. missing usmap), inspect Texture2D imports directly
        if (info.AtlasPages.Count == 0 && asset.Imports != null)
        {
            foreach (var imp in asset.Imports)
            {
                string? cls = NameStr(imp.ClassName);
                if (cls != null && cls.Equals("Texture2D", StringComparison.OrdinalIgnoreCase))
                {
                    var resolved = ResolveImport(asset, imp);
                    if (resolved != null)
                        info.AtlasPages.Add(resolved);
                }
            }
        }

        return info;
    }

    public static TextureExtractionResult DecodeTextureFromDisk(
        string uassetPath,
        Usmap? mappings = null,
        int maxDimension = 0,
        bool encodePng = false)
    {
        if (!File.Exists(uassetPath))
            return new TextureExtractionResult { Success = false, ErrorMessage = $"Texture asset not found: {uassetPath}" };

        try
        {
            var asset = new UAsset(uassetPath, EngineVersion.VER_UE5_3, mappings);
            string uexpPath = Path.ChangeExtension(uassetPath, ".uexp");
            string ubulkPath = Path.ChangeExtension(uassetPath, ".ubulk");
            string uptnlPath = Path.ChangeExtension(uassetPath, ".uptnl");
            string mubulkPath = Path.ChangeExtension(uassetPath, ".m.ubulk");

            byte[]? uexpBytes = File.Exists(uexpPath) ? File.ReadAllBytes(uexpPath) : null;
            byte[]? ubulkBytes = File.Exists(ubulkPath) ? File.ReadAllBytes(ubulkPath) : null;
            byte[]? uptnlBytes = File.Exists(uptnlPath) ? File.ReadAllBytes(uptnlPath) : null;
            byte[]? mubulkBytes = File.Exists(mubulkPath) ? File.ReadAllBytes(mubulkPath) : null;

            return TextureExtractor.ExtractFromMemory(
                asset,
                uexpBytes: uexpBytes,
                ubulkBytes: ubulkBytes,
                uptnlBytes: uptnlBytes,
                memoryMappedBulkBytes: mubulkBytes,
                mipIndex: 0,
                maxDimension: maxDimension,
                encodePng: encodePng);
        }
        catch (Exception ex)
        {
            return new TextureExtractionResult { Success = false, ErrorMessage = ex.Message };
        }
    }

    public static TextureExtractionResult DecodeTextureFromZen(
        FZenPackageContext context,
        ulong packageId,
        Usmap? mappings = null,
        int maxDimension = 0,
        bool encodePng = false)
    {
        try
        {
            var converter = new ZenToLegacyConverter(context, packageId);
            // When downsampling for thumbnails/icons, try inline .uexp mips first to avoid reading multi-MB .ubulk chunks
            bool trySkipBulk = maxDimension > 0;
            var bundle = converter.Convert(skipBulkData: trySkipBulk);
            var asset = LoadUAssetFromBundle(bundle, mappings);
            var res = TextureExtractor.ExtractFromMemory(
                asset,
                uexpBytes: bundle.ExportsData,
                ubulkBytes: bundle.BulkData,
                uptnlBytes: bundle.OptionalBulkData,
                memoryMappedBulkBytes: bundle.MemoryMappedBulkData,
                mipIndex: 0,
                maxDimension: maxDimension,
                encodePng: encodePng);

            if (!res.Success && trySkipBulk)
            {
                bundle = converter.Convert(skipBulkData: false);
                asset = LoadUAssetFromBundle(bundle, mappings);
                res = TextureExtractor.ExtractFromMemory(
                    asset,
                    uexpBytes: bundle.ExportsData,
                    ubulkBytes: bundle.BulkData,
                    uptnlBytes: bundle.OptionalBulkData,
                    memoryMappedBulkBytes: bundle.MemoryMappedBulkData,
                    mipIndex: 0,
                    maxDimension: maxDimension,
                    encodePng: encodePng);
            }

            return res;
        }
        catch (Exception ex)
        {
            return new TextureExtractionResult { Success = false, ErrorMessage = ex.Message };
        }
    }

    public static LegacyAssetBundle ReadZenBundle(
        FZenPackageContext context,
        ulong packageId,
        bool skipBulkData = false)
    {
        var converter = new ZenToLegacyConverter(context, packageId);
        return converter.Convert(skipBulkData: skipBulkData);
    }

    public static TextureExtractionResult DecodeTextureCellFromBundle(
        LegacyAssetBundle bundle,
        int gridCols,
        int gridRows,
        int cellCol = 0,
        int cellRow = 0,
        int maxCellDimension = 200,
        Usmap? mappings = null)
    {
        try
        {
            var asset = LoadUAssetFromBundle(bundle, mappings);
            return TextureExtractor.ExtractCellFromMemory(
                asset,
                gridCols: gridCols,
                gridRows: gridRows,
                cellCol: cellCol,
                cellRow: cellRow,
                maxCellDimension: maxCellDimension,
                uexpBytes: bundle.ExportsData,
                ubulkBytes: bundle.BulkData,
                uptnlBytes: bundle.OptionalBulkData,
                memoryMappedBulkBytes: bundle.MemoryMappedBulkData);
        }
        catch (Exception ex)
        {
            return new TextureExtractionResult { Success = false, ErrorMessage = ex.Message };
        }
    }

    private static NormalExport? FindPrimaryNormalExport(UAsset asset, string expectedClass)
    {
        NormalExport? fallback = null;
        foreach (var exp in asset.Exports)
        {
            if (exp is NormalExport ne)
            {
                string? cls = NameStr(ne.GetExportClassType());
                if (cls != null && cls.Equals(expectedClass, StringComparison.OrdinalIgnoreCase))
                    return ne;
                fallback ??= ne;
            }
        }
        return fallback;
    }

    private static byte[] ExtractByteArrayProperty(PropertyData prop)
    {
        if (prop is ArrayPropertyData arr)
        {
            if (arr.RawByteArray != null)
                return arr.RawByteArray;
            if (arr.Value != null)
            {
                var bytes = new byte[arr.Value.Length];
                for (int i = 0; i < arr.Value.Length; i++)
                {
                    if (arr.Value[i] is BytePropertyData bp)
                        bytes[i] = bp.Value;
                    else if (arr.Value[i] is Int8PropertyData sbp)
                        bytes[i] = unchecked((byte)sbp.Value);
                }
                return bytes;
            }
        }
        if (prop is BytePropertyData singleByte)
            return new[] { singleByte.Value };
        return Array.Empty<byte>();
    }

    private static string? ExtractStringLikeProperty(PropertyData prop)
    {
        return prop switch
        {
            StrPropertyData sp => sp.Value?.Value,
            NamePropertyData np => np.Value?.Value?.Value,
            TextPropertyData tp => tp.Value?.Value,
            _ => null
        };
    }

    private static string? ExtractEnumLikeProperty(PropertyData prop)
    {
        return prop switch
        {
            EnumPropertyData ep => ep.Value?.Value?.Value,
            BytePropertyData bp => bp.EnumValue?.Value?.Value ?? bp.Value switch
            {
                0 => "Unknown",
                1 => "Json",
                2 => "Binary",
                _ => bp.Value.ToString()
            },
            _ => ExtractStringLikeProperty(prop)
        };
    }

    private static SpineTextureReference? ResolveObjectProperty(UAsset asset, UAssetFPackageIndex idx)
    {
        if (idx.IsImport())
        {
            var imp = idx.ToImport(asset);
            return imp != null ? ResolveImport(asset, imp) : null;
        }
        if (idx.IsExport())
        {
            var exp = idx.ToExport(asset);
            if (exp == null) return null;
            string name = NameStr(exp.ObjectName) ?? string.Empty;
            string pkg = asset.FolderName?.Value ?? string.Empty;
            return new SpineTextureReference
            {
                ObjectName = $"Texture2D'{name}'",
                PackagePath = pkg,
                ObjectPath = string.IsNullOrEmpty(pkg) ? name : $"{pkg}.{name}"
            };
        }
        return null;
    }

    private static SpineTextureReference? ResolveImport(UAsset asset, Import imp)
    {
        string objName = NameStr(imp.ObjectName) ?? string.Empty;
        string pkgPath = string.Empty;
        var outer = imp.OuterIndex;
        int guard = 0;
        while (outer != null && outer.IsImport() && guard++ < 16)
        {
            var outerImp = outer.ToImport(asset);
            if (outerImp == null) break;
            string? outerCls = NameStr(outerImp.ClassName);
            if (outerCls != null && outerCls.Equals("Package", StringComparison.OrdinalIgnoreCase))
            {
                pkgPath = NameStr(outerImp.ObjectName) ?? string.Empty;
                break;
            }
            outer = outerImp.OuterIndex;
        }

        if (string.IsNullOrEmpty(objName) && string.IsNullOrEmpty(pkgPath))
            return null;

        return new SpineTextureReference
        {
            ObjectName = $"Texture2D'{objName}'",
            PackagePath = pkgPath,
            ObjectPath = string.IsNullOrEmpty(pkgPath) ? objName : $"{pkgPath}.0"
        };
    }

    private static void CollectImportedGamePackages(UAsset asset, List<string> target)
    {
        if (asset.Imports == null) return;
        foreach (var imp in asset.Imports)
        {
            string? cls = NameStr(imp.ClassName);
            if (cls != null && cls.Equals("Package", StringComparison.OrdinalIgnoreCase))
            {
                string? name = NameStr(imp.ObjectName);
                if (!string.IsNullOrEmpty(name) && name.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase))
                    target.Add(name);
            }
        }
    }
}
