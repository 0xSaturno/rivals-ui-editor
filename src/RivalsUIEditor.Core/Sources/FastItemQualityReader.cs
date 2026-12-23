using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UAssetAPI;
using UAssetAPI.UnrealTypes;
using UAssetAPI.Unversioned;
using UAssetTool.ZenPackage;

namespace RivalsUIEditor.Core.Sources;

/// <summary>
/// High-speed, low-allocation binary reader for UE5.3 unversioned <c>MarvelItemTable</c> DataTables.
/// Extracts ONLY <c>(RowKey, ItemQuality)</c> without allocating hundreds of thousands of <c>PropertyData</c>
/// objects — typically ~50–80x faster than full <c>UAssetAPI</c> deserialization (~120 ms vs ~11,000 ms).
/// </summary>
internal static class FastItemQualityReader
{
    private readonly record struct ResolvedSchema(string Name, UsmapProperty?[] Props, int TotalProps);

    private static readonly HashSet<string> KnownFixedStructs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Vector", "Vector3f", "Rotator", "Rotator3f", "Quat", "Quat4f",
        "Vector2D", "Vector2f", "Vector4", "Vector4f", "LinearColor", "Color",
        "Guid", "DateTime", "Timespan", "FrameNumber", "IntPoint", "IntVector",
        "GameplayTag", "SoftObjectPath", "SoftClassPath", "TopLevelAssetPath",
        "PrimaryAssetId", "PrimaryAssetType"
    };

    public static bool TryReadMarvelItemQualities(
        FZenPackageContext context,
        ulong packageId,
        Usmap usmap,
        Dictionary<string, ItemQuality> output)
    {
        try
        {
            var bundle = new ZenToLegacyConverter(context, packageId).Convert(skipBulkData: true);
            if (bundle.AssetData.Length == 0 || bundle.ExportsData.Length == 0)
                return false;

            var combined = new byte[bundle.AssetData.Length + bundle.ExportsData.Length];
            Buffer.BlockCopy(bundle.AssetData, 0, combined, 0, bundle.AssetData.Length);
            Buffer.BlockCopy(bundle.ExportsData, 0, combined, bundle.AssetData.Length, bundle.ExportsData.Length);

            var asset = new UAsset { Mappings = usmap, UseSeparateBulkDataFiles = true };
            asset.SetEngineVersion(EngineVersion.VER_UE5_3);

            using var stream = new MemoryStream(combined, writable: false);
            using var reader = new AssetBinaryReader(stream, asset);
            asset.Read(reader, manualSkips: [0, 1, 2, 3, 4]);

            if (!asset.HasUnversionedProperties || asset.Exports == null || asset.Exports.Count == 0)
                return false;

            // Find the DataTable export
            var dtExport = asset.Exports.FirstOrDefault(e =>
                e.ClassIndex.IsImport() &&
                (e.ClassIndex.ToImport(asset).ObjectName?.Value?.Value?.Contains("DataTable", StringComparison.OrdinalIgnoreCase) ?? false))
                ?? asset.Exports[0];

            if (dtExport.SerialOffset < 0 || dtExport.SerialOffset >= combined.Length)
                return false;

            var schemaCache = new Dictionary<string, ResolvedSchema>(StringComparer.OrdinalIgnoreCase);
            stream.Position = dtExport.SerialOffset;

            // 1. Read DataTable export's own unversioned properties to find RowStruct
            string? rowStructName = null;
            var dtSchema = GetResolvedSchema(usmap, "DataTable", schemaCache);
            ReadAndSkipUnversionedStruct(reader, asset, usmap, dtSchema, schemaCache, onProperty: (prop, isZero) =>
            {
                if (!isZero && prop.Name.Equals("RowStruct", StringComparison.OrdinalIgnoreCase) &&
                    prop.PropertyData.Type == EPropertyType.ObjectProperty)
                {
                    int objIdx = reader.ReadInt32();
                    var fpi = new UAssetAPI.UnrealTypes.FPackageIndex(objIdx);
                    if (fpi.IsImport())
                        rowStructName = fpi.ToImport(asset).ObjectName?.Value?.Value;
                    return true; // consumed
                }
                return false;
            });

            // Skip optional 4-byte GUID flag on NormalExport (bHasPropertyGuid / ExtraZero)
            if (reader.ReadInt32() != 0)
                stream.Position += 16;

            if (string.IsNullOrEmpty(rowStructName))
                rowStructName = "MarvelItemTable";

            var rowSchema = GetResolvedSchema(usmap, rowStructName, schemaCache);
            int qualityPropIdx = -1;
            UsmapEnumData? qualityEnumData = null;
            for (int i = 0; i < rowSchema.Props.Length; i++)
            {
                var p = rowSchema.Props[i];
                if (p != null && p.Name.StartsWith("ItemQuality", StringComparison.OrdinalIgnoreCase))
                {
                    qualityPropIdx = i;
                    qualityEnumData = p.PropertyData as UsmapEnumData;
                    break;
                }
            }
            if (qualityPropIdx < 0)
                return false;

            // Precompute enum byte -> ItemQuality lookup table for O(1) mapping
            var qualityLookup = BuildEnumQualityTable(usmap, qualityEnumData);

            int numEntries = reader.ReadInt32();
            if (numEntries < 0 || numEntries > 500_000)
                return false;

            var parsed = new Dictionary<string, ItemQuality>(numEntries, StringComparer.OrdinalIgnoreCase);

            for (int r = 0; r < numEntries; r++)
            {
                long rowStart = stream.Position;
                int nameIdx = reader.ReadInt32();
                int nameNum = reader.ReadInt32();
                ItemQuality rowQuality = ItemQuality.None;

                try
                {
                    ReadAndSkipUnversionedStruct(reader, asset, usmap, rowSchema, schemaCache, onProperty: (prop, isZero) =>
                    {
                        if (prop.SchemaIndex == qualityPropIdx && !isZero)
                        {
                            long enumVal = ReadEnumRawValue(reader, prop.PropertyData);
                            if (qualityLookup.TryGetValue(enumVal, out var q))
                                rowQuality = q;
                            return true;
                        }
                        return false;
                    });
                }
                catch (Exception rowEx)
                {
                    string rn = asset.GetNameReference(nameIdx)?.Value ?? "?";
                    throw new InvalidDataException($"Row {r}/{numEntries} ('{rn}_{nameNum}', start={rowStart}): {rowEx.Message}", rowEx);
                }

                if (rowQuality == ItemQuality.None)
                    continue;

                string baseName = asset.GetNameReference(nameIdx)?.Value ?? string.Empty;
                if (string.IsNullOrEmpty(baseName)) continue;
                string rowKey = nameNum > 0 ? $"{baseName}_{nameNum - 1}" : baseName;

                parsed[rowKey] = rowQuality;
                if (rowKey.StartsWith("Slot_", StringComparison.OrdinalIgnoreCase))
                {
                    string stripped = rowKey["Slot_".Length..];
                    parsed.TryAdd(stripped, rowQuality);
                    string trimmed = stripped.TrimStart('0');
                    if (trimmed.Length > 0)
                        parsed.TryAdd(trimmed, rowQuality);
                }
            }

            foreach (var kv in parsed)
                output[kv.Key] = kv.Value;

            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[FastItemQualityReader] Fallback: {ex.Message}");
            LastError = ex.ToString();
            return false;
        }
    }

    internal static string? LastError { get; private set; }

    private static Dictionary<long, ItemQuality> BuildEnumQualityTable(Usmap usmap, UsmapEnumData? enumData)
    {
        var map = new Dictionary<long, ItemQuality>();
        if (enumData != null && !string.IsNullOrEmpty(enumData.Name) &&
            usmap.EnumMap.TryGetValue(enumData.Name, out var ueEnum))
        {
            foreach (var kv in ueEnum.Values)
            {
                string raw = kv.Value ?? string.Empty;
                var q = ParseQualityName(raw);
                if (q != ItemQuality.None)
                    map[kv.Key] = q;
            }
        }
        if (map.Count == 0)
        {
            map[1] = ItemQuality.Blue;
            map[2] = ItemQuality.Purple;
            map[3] = ItemQuality.Orange;
            map[4] = ItemQuality.Red;
        }
        return map;
    }

    private static ItemQuality ParseQualityName(string raw)
    {
        if (raw.EndsWith("BLUE", StringComparison.OrdinalIgnoreCase)) return ItemQuality.Blue;
        if (raw.EndsWith("PURPLE", StringComparison.OrdinalIgnoreCase)) return ItemQuality.Purple;
        if (raw.EndsWith("ORANGE", StringComparison.OrdinalIgnoreCase)) return ItemQuality.Orange;
        if (raw.EndsWith("RED", StringComparison.OrdinalIgnoreCase) || raw.EndsWith("COLORFUL", StringComparison.OrdinalIgnoreCase)) return ItemQuality.Red;
        return ItemQuality.None;
    }

    private static long ReadEnumRawValue(BinaryReader reader, UsmapPropertyData pd)
    {
        var inner = (pd as UsmapEnumData)?.InnerType?.Type ?? EPropertyType.ByteProperty;
        return inner switch
        {
            EPropertyType.ByteProperty => reader.ReadByte(),
            EPropertyType.Int8Property => reader.ReadSByte(),
            EPropertyType.UInt16Property => reader.ReadUInt16(),
            EPropertyType.Int16Property => reader.ReadInt16(),
            EPropertyType.UInt32Property => reader.ReadUInt32(),
            EPropertyType.IntProperty => reader.ReadInt32(),
            EPropertyType.Int64Property => reader.ReadInt64(),
            EPropertyType.UInt64Property => (long)reader.ReadUInt64(),
            _ => reader.ReadByte()
        };
    }

    private static ResolvedSchema GetResolvedSchema(Usmap usmap, string schemaName, Dictionary<string, ResolvedSchema> cache)
    {
        if (cache.TryGetValue(schemaName, out var cached))
            return cached;

        // Collect hierarchy derived -> base
        var chain = new List<UsmapSchema>();
        var cur = usmap.GetSchemaFromName(schemaName, null, null, throwExceptions: false);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (cur != null && seen.Add(cur.Name))
        {
            chain.Add(cur);
            cur = usmap.GetSuperSchema(cur, null, throwExceptions: false);
        }

        // Total prop slots across hierarchy (derived props at index 0..PropCount-1, matching MainSerializer.Read!)
        int total = 0;
        for (int i = 0; i < chain.Count; i++) total += chain[i].PropCount;

        var flat = new UsmapProperty?[total];
        int offset = 0;
        for (int i = 0; i < chain.Count; i++)
        {
            foreach (var kv in chain[i].Properties)
            {
                int idx = offset + kv.Key;
                if (idx >= 0 && idx < total)
                    flat[idx] = kv.Value;
            }
            offset += chain[i].PropCount;
        }

        var resolved = new ResolvedSchema(schemaName, flat, total);
        cache[schemaName] = resolved;
        return resolved;
    }

    private static void ReadAndSkipUnversionedStruct(
        AssetBinaryReader reader,
        UAsset asset,
        Usmap usmap,
        ResolvedSchema schema,
        Dictionary<string, ResolvedSchema> schemaCache,
        Func<UsmapProperty, bool, bool>? onProperty = null)
    {
        var frags = new FFragment[32];
        int fragCount = 0;
        int firstNum = 0;
        uint zeroMaskBits = 0;

        FFragment frag;
        do
        {
            frag = FFragment.Unpack(reader.ReadUInt16());
            frag.FirstNum = firstNum + frag.SkipNum;
            firstNum = firstNum + frag.SkipNum + frag.ValueNum;
            if (fragCount < frags.Length)
                frags[fragCount++] = frag;
            else
                throw new InvalidDataException("Too many unversioned fragments.");

            if (frag.bHasAnyZeroes)
                zeroMaskBits += (uint)frag.ValueNum;
        }
        while (!frag.bIsLast);

        // Read zero mask into stack buffer (up to 256 bits = 32 bytes)
        Span<byte> zeroMaskBytes = stackalloc byte[32];
        if (zeroMaskBits > 0)
        {
            int byteCount = zeroMaskBits <= 8 ? 1 : zeroMaskBits <= 16 ? 2 : ((int)(zeroMaskBits + 31) / 32) * 4;
            if (byteCount > zeroMaskBytes.Length)
                throw new InvalidDataException("ZeroMask too large.");
            reader.Read(zeroMaskBytes[..byteCount]);
        }

        int zeroIdx = 0;
        for (int fi = 0; fi < fragCount; fi++)
        {
            var f = frags[fi];
            for (int pIdx = f.FirstNum; pIdx <= f.LastNum; pIdx++)
            {
                bool isZero = false;
                if (f.bHasAnyZeroes)
                {
                    isZero = (zeroMaskBytes[zeroIdx >> 3] & (1 << (zeroIdx & 7))) != 0;
                    zeroIdx++;
                }

                if (pIdx < 0 || pIdx >= schema.Props.Length || schema.Props[pIdx] is not { } prop)
                    throw new InvalidDataException($"Unknown property index {pIdx} in '{schema.Name}' (total={schema.TotalProps}, pos={reader.BaseStream.Position}).");

                if (onProperty != null && onProperty(prop, isZero))
                    continue;

                if (!isZero)
                    SkipPropertyValue(reader, asset, usmap, prop.PropertyData, schemaCache);
            }
        }
    }

    private static void SkipPropertyValue(
        AssetBinaryReader reader,
        UAsset asset,
        Usmap usmap,
        UsmapPropertyData pd,
        Dictionary<string, ResolvedSchema> schemaCache,
        bool inContainer = false)
    {
        var s = reader.BaseStream;
        switch (pd.Type)
        {
            case EPropertyType.BoolProperty:
            case EPropertyType.ByteProperty:
            case EPropertyType.Int8Property:
                s.Position += 1;
                return;

            case EPropertyType.Int16Property:
            case EPropertyType.UInt16Property:
                s.Position += 2;
                return;

            case EPropertyType.IntProperty:
            case EPropertyType.UInt32Property:
            case EPropertyType.FloatProperty:
            case EPropertyType.ObjectProperty:
            case EPropertyType.WeakObjectProperty:
            case EPropertyType.LazyObjectProperty:
                s.Position += 4;
                return;

            case EPropertyType.Int64Property:
            case EPropertyType.UInt64Property:
            case EPropertyType.DoubleProperty:
            case EPropertyType.NameProperty:
                s.Position += 8;
                return;

            case EPropertyType.EnumProperty:
                if (inContainer)
                    s.Position += 8; // FName inside Array/Set/Map
                else
                    _ = ReadEnumRawValue(reader, pd);
                return;

            case EPropertyType.StrProperty:
                SkipFString(reader);
                return;

            case EPropertyType.SoftObjectProperty:
            case EPropertyType.AssetObjectProperty:
                // UE5.3 FSoftObjectPath: TopLevelAssetPath (PackageName FName + AssetName FName = 16 bytes) + SubPath FString
                s.Position += 16;
                SkipFString(reader);
                return;

            case EPropertyType.TextProperty:
                SkipFText(reader);
                return;

            case EPropertyType.ArrayProperty:
            {
                var inner = (pd as UsmapArrayData)?.InnerType
                    ?? throw new InvalidDataException("Missing Array InnerType.");
                int count = reader.ReadInt32();
                if (count < 0 || count > 1_000_000) throw new InvalidDataException("Invalid array count.");
                for (int i = 0; i < count; i++)
                    SkipPropertyValue(reader, asset, usmap, inner, schemaCache, inContainer: true);
                return;
            }

            case EPropertyType.SetProperty:
            {
                var inner = (pd as UsmapArrayData)?.InnerType
                    ?? throw new InvalidDataException("Missing Set InnerType.");
                int numRemove = reader.ReadInt32();
                for (int i = 0; i < numRemove; i++)
                    SkipPropertyValue(reader, asset, usmap, inner, schemaCache, inContainer: true);
                int count = reader.ReadInt32();
                if (count < 0 || count > 1_000_000) throw new InvalidDataException("Invalid set count.");
                for (int i = 0; i < count; i++)
                    SkipPropertyValue(reader, asset, usmap, inner, schemaCache, inContainer: true);
                return;
            }

            case EPropertyType.MapProperty:
            {
                var md = pd as UsmapMapData ?? throw new InvalidDataException("Missing MapData.");
                int numKeysToRemove = reader.ReadInt32();
                for (int i = 0; i < numKeysToRemove; i++)
                    SkipPropertyValue(reader, asset, usmap, md.InnerType, schemaCache, inContainer: true);
                int count = reader.ReadInt32();
                if (count < 0 || count > 1_000_000) throw new InvalidDataException("Invalid map count.");
                for (int i = 0; i < count; i++)
                {
                    SkipPropertyValue(reader, asset, usmap, md.InnerType, schemaCache, inContainer: true);
                    SkipPropertyValue(reader, asset, usmap, md.ValueType, schemaCache, inContainer: true);
                }
                return;
            }

            case EPropertyType.StructProperty:
            {
                string st = (pd as UsmapStructData)?.StructType ?? string.Empty;
                SkipStruct(reader, asset, usmap, st, schemaCache);
                return;
            }

            default:
                throw new NotSupportedException($"Unsupported property type {pd.Type} in fast scanner.");
        }
    }

    private static void SkipStruct(
        AssetBinaryReader reader,
        UAsset asset,
        Usmap usmap,
        string structType,
        Dictionary<string, ResolvedSchema> schemaCache)
    {
        var s = reader.BaseStream;
        switch (structType)
        {
            case "InstancedStruct":
            {
                s.Position += 4; // FPackageIndex StructIndex
                int instSize = reader.ReadInt32();
                if (instSize < 0) throw new InvalidDataException("Invalid InstancedStruct size.");
                s.Position += instSize;
                return;
            }
            case "GameplayTagContainer":
            {
                int n = reader.ReadInt32();
                s.Position += (long)n * 8;
                return;
            }
            case "SoftObjectPath":
            case "SoftClassPath":
                s.Position += 16;
                SkipFString(reader);
                return;
            case "TopLevelAssetPath":
            case "PrimaryAssetId":
                s.Position += 16;
                return;
            case "Guid":
            case "LinearColor":
            case "Vector4f":
            case "Quat4f":
                s.Position += 16;
                return;
            case "Vector2f":
            case "IntPoint":
            case "DateTime":
            case "Timespan":
                s.Position += 8;
                return;
            case "Vector2D":
                s.Position += 16; // UE5 double
                return;
            case "Vector3f":
            case "Rotator3f":
            case "IntVector":
                s.Position += 12;
                return;
            case "Vector":
            case "Rotator":
                s.Position += 24; // UE5 double
                return;
            case "Vector4":
            case "Quat":
                s.Position += 32; // UE5 double
                return;
            case "Color":
            case "FrameNumber":
                s.Position += 4;
                return;
            default:
                var nested = GetResolvedSchema(usmap, structType, schemaCache);
                ReadAndSkipUnversionedStruct(reader, asset, usmap, nested, schemaCache);
                return;
        }
    }

    private static void SkipFString(BinaryReader reader)
    {
        int len = reader.ReadInt32();
        if (len == 0) return;
        if (len > 0) reader.BaseStream.Position += len;
        else reader.BaseStream.Position += (long)(-len) * 2;
    }

    private static void SkipFText(AssetBinaryReader reader)
    {
        reader.BaseStream.Position += 4; // Flags
        sbyte historyType = reader.ReadSByte();
        switch (historyType)
        {
            case -1: // None
                if (reader.ReadInt32() != 0)
                    SkipFString(reader);
                return;
            case 0: // Base
                SkipFString(reader); // Namespace
                SkipFString(reader); // Key
                SkipFString(reader); // SourceString
                return;
            case 11: // StringTableEntry
                reader.BaseStream.Position += 8; // TableId FName
                SkipFString(reader); // Key
                return;
            default:
                throw new NotSupportedException($"Unsupported FText historyType {historyType}.");
        }
    }
}
