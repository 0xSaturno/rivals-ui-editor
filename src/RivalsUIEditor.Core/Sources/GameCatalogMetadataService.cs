using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using UAssetAPI.ExportTypes;
using UAssetAPI.Localization;
using UAssetAPI.PropertyTypes.Objects;
using UAssetAPI.PropertyTypes.Structs;
using UAssetAPI.UnrealTypes;
using UAssetAPI.Unversioned;
using RivalsUIEditor.Core.Models;
using UAssetTool.Spine;
using UAssetTool.ZenPackage;
using PakReader = UAssetTool.IoStore.PakReader;

namespace RivalsUIEditor.Core.Sources;

public sealed class CompositeNameplateLayer
{
    public string Role { get; set; } = string.Empty; // "Background", "Normal", "Normal1", "Broken", etc.
    public string SkeletonPackagePath { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public bool IsBrokenLayer { get; set; }
}

public sealed class CompositeNameplateGroup
{
    public string GroupId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public List<CompositeNameplateLayer> Layers { get; set; } = new();
}

public sealed class NameplateFrameDescriptor
{
    public string RowId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool IsDynamic { get; set; }
    public bool IsDarkBg { get; set; } = true;
    public string StaticImagePackage { get; set; } = string.Empty;
    public string DynamicMainAtlasPackage { get; set; } = string.Empty;
    public string DynamicMainSkeletonPackage { get; set; } = string.Empty;
    public string DynamicDiAtlasPackage { get; set; } = string.Empty;
    public string DynamicDiSkeletonPackage { get; set; } = string.Empty;
    public string DynamicFallbackBarImagePackage { get; set; } = string.Empty;

    public bool HasDiRig =>
        !string.IsNullOrWhiteSpace(DynamicDiAtlasPackage) &&
        !string.IsNullOrWhiteSpace(DynamicDiSkeletonPackage);
}

/// <summary>
/// Reads Marvel Rivals' in-game DataTables (UIHeroTable, UISkinTable, UIHeroNameplateTable, MarvelNameplateFrameTable)
/// and English localization (en/Game.locres) to resolve hero names, skin names, animated
/// nameplate titles, seasonal frames, and 3D multi-layer composite groups, with a local disk cache keyed by global.utoc.
/// </summary>
public sealed class GameCatalogMetadata
{
    public const int CurrentSchemaVersion = 10;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string GameStamp { get; set; } = string.Empty;
    public Dictionary<int, string> Heroes { get; set; } = new();
    public Dictionary<int, string> Skins { get; set; } = new();
    public Dictionary<string, string> NameplateByPackage { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ItemNamesById { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ItemQuality> QualityByPackage { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ItemQuality> ItemQualityById { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CompositeNameplateGroup> CompositeGroups { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PackageToCompositeGroup { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<NameplateFrameDescriptor> NameplateFrames { get; set; } = new();
    public List<UiTextureCatalogEntry> StaticBanners { get; set; } = new();
    public List<UiTextureCatalogEntry> Sprays { get; set; } = new();
    public List<UiTextureCatalogEntry> Emojis { get; set; } = new();
    public List<UiTextureCatalogEntry> ChampionIcons { get; set; } = new();
    /// <summary>The T_Vec_* textures. Found by name on every start, no table lists them.</summary>
    [JsonIgnore] public List<UiTextureCatalogEntry> VectorTextures { get; set; } = new();

    /// <summary>
    /// False when a table gave nothing, as after a scan that lost its game files halfway: every table after that point stays empty.
    /// </summary>
    // shortcut: a game update that really empties a table makes every start scan again, drop that table from this list then
    [JsonIgnore]
    public bool IsComplete =>
        Heroes.Count > 0 && Skins.Count > 0 && ItemQualityById.Count > 0 && NameplateByPackage.Count > 0 && StaticBanners.Count > 0 &&
        Sprays.Count > 0 && Emojis.Count > 0 && ChampionIcons.Count > 0 && NameplateFrames.Count > 0;

    public string? TryGetHeroName(int heroId) =>
        Heroes.TryGetValue(heroId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : null;

    public string? TryGetSkinName(int skinId) =>
        Skins.TryGetValue(skinId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : null;

    public string? TryGetNameplateName(string packagePath) =>
        !string.IsNullOrEmpty(packagePath) && NameplateByPackage.TryGetValue(packagePath, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : null;

    public string? TryGetItemName(string itemId) =>
        !string.IsNullOrEmpty(itemId) && ItemNamesById.TryGetValue(itemId, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : null;

    public ItemQuality TryGetQualityByPackage(string packagePath) =>
        !string.IsNullOrEmpty(packagePath) && QualityByPackage.TryGetValue(packagePath, out var q)
            ? q
            : ItemQuality.None;

    public ItemQuality TryGetQualityByItemId(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return ItemQuality.None;
        if (ItemQualityById.TryGetValue(itemId, out var q) && q != ItemQuality.None) return q;
        if (ItemQualityById.TryGetValue("0" + itemId, out var q0) && q0 != ItemQuality.None) return q0;
        string trimmed = itemId.TrimStart('0');
        if (trimmed.Length > 0 && !string.Equals(trimmed, itemId, StringComparison.Ordinal) &&
            ItemQualityById.TryGetValue(trimmed, out var qt) && qt != ItemQuality.None)
            return qt;
        return ItemQuality.None;
    }

    public CompositeNameplateGroup? TryGetCompositeGroupForPackage(string packagePath, out string? role)
    {
        role = null;
        if (string.IsNullOrEmpty(packagePath)) return null;
        if (!PackageToCompositeGroup.TryGetValue(packagePath, out var gid)) return null;
        if (!CompositeGroups.TryGetValue(gid, out var grp)) return null;
        role = grp.Layers.FirstOrDefault(l => string.Equals(l.SkeletonPackagePath, packagePath, StringComparison.OrdinalIgnoreCase))?.Role;
        return grp;
    }
}

public static class GameCatalogMetadataService
{
    public const string HeroTablePackage = "/Game/Marvel/Data/DataTable/HeroGallery/UIHeroTable";
    public const string SkinTablePackage = "/Game/Marvel/Data/DataTable/HeroGallery/UISkinTable";
    public const string NameplateTablePackage = "/Game/Marvel/Data/DataTable/UI/HeroSkin/UIHeroNameplateTable";
    public const string SprayTablePackage = "/Game/Marvel/Data/DataTable/UI/HeroSkin/UIHeroSprayTable";
    public const string EmojiTablePackage = "/Game/Marvel/Data/DataTable/UI/HeroSkin/UIHeroEmojiTable";
    public const string HeroAvatarTablePackage = "/Game/Marvel/Data/DataTable/UI/HeroSkin/UIHeroAvatarTable";
    public const string NameplateFrameTablePackage = "/Game/Marvel/Data/DataTable/Career/NameplateFrame/MarvelNameplateFrameTable";
    public const string ItemTablePackage = "/Game/Marvel/Data/DataTable/MarvelItemTable";

    private const string LocresPak = "pakchunkLocres-Windows.pak";
    private const string LocresEntry = "en/Game.locres";
    private const int FirstNonPlayableHeroId = 4000;

    /// <summary>The tests point this at their own file.</summary>
    internal static string CacheFilePath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RivalsUIEditor", "catalog-names-cache.json");

    public static string? ComputeGameStamp(string paksFolder)
    {
        try
        {
            var global = new FileInfo(Path.Combine(paksFolder, "global.utoc"));
            return global.Exists ? $"{global.LastWriteTimeUtc.Ticks}:{global.Length}" : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Returns cached hero/skin/nameplate metadata if current for this game build, otherwise parses
    /// UIHeroTable, UISkinTable, UIHeroNameplateTable, and en/Game.locres directly from the mounted
    /// Zen context and persists the cache for instant future startups.
    /// </summary>
    public static GameCatalogMetadata LoadOrBuild(
        FZenPackageContext context,
        Usmap? usmap,
        string paksFolder,
        string aesKey,
        IProgress<string>? progress = null)
    {
        string? stamp = ComputeGameStamp(paksFolder);
        var cached = TryReadCache();
        if (cached != null &&
            cached.SchemaVersion == GameCatalogMetadata.CurrentSchemaVersion &&
            !string.IsNullOrEmpty(stamp) &&
            string.Equals(cached.GameStamp, stamp, StringComparison.Ordinal) &&
            cached.IsComplete)
        {
            return cached;
        }

        if (usmap == null)
            return cached ?? new GameCatalogMetadata();

        progress?.Report("Reading UIHeroTable, UISkinTable & Nameplate localization...");

        var meta = new GameCatalogMetadata
        {
            SchemaVersion = GameCatalogMetadata.CurrentSchemaVersion,
            GameStamp = stamp ?? string.Empty
        };

        var locres = TryLoadLocres(paksFolder, aesKey);
        var itemLookup = BuildItemNameIndex(locres);

        // 1. UIHeroTable -> HeroID -> Hero Display Name (plus per-ShapeID names for multi-form heroes)
        var heroShapeNames = new Dictionary<(int HeroId, int ShapeId), string>();
        ParseHeroTable(context, usmap, locres, meta.Heroes, heroShapeNames);

        // 2. UISkinTable -> SkinItemID (7-digit) -> Skin Display Name
        ParseSkinTable(context, usmap, locres, meta.Skins);

        // 3. MarvelItemTable -> ItemID -> ItemQuality (Rare/Epic/Legendary/Mythic)
        progress?.Report("Reading item quality rankings...");
        var allItemQualities = new Dictionary<string, ItemQuality>(StringComparer.OrdinalIgnoreCase);
        ParseItemQualityTable(context, usmap, allItemQualities);

        // 4. UIHeroNameplateTable, UIHeroSprayTable, UIHeroEmojiTable, UIHeroAvatarTable, MarvelNameplateFrameTable
        progress?.Report("Indexing nameplates, banners, sprays, emojis & champion icons...");
        ParseNameplateTable(context, usmap, itemLookup, allItemQualities, meta.NameplateByPackage, meta.QualityByPackage, meta.CompositeGroups, meta.PackageToCompositeGroup, meta.StaticBanners);
        ParseSprayTable(context, usmap, itemLookup, allItemQualities, meta.Sprays);
        ParseEmojiTable(context, usmap, itemLookup, allItemQualities, meta.Emojis);
        ParseChampionIconTable(context, usmap, meta.Heroes, heroShapeNames, meta.ChampionIcons);
        ParseNameplateFrameTable(context, usmap, itemLookup, allItemQualities, meta.NameplateFrames, meta.QualityByPackage);

        // 6. Preserve relevant item IDs (pendants, nameplates, frames, skins) for direct ID fallback
        foreach (var kv in itemLookup)
        {
            // Keep pendant (38...), nameplate (3...), and frame (027... / 27...) IDs compactly
            if (kv.Key.StartsWith("38", StringComparison.Ordinal) ||
                kv.Key.StartsWith("30", StringComparison.Ordinal) ||
                kv.Key.StartsWith("31", StringComparison.Ordinal) ||
                kv.Key.StartsWith("27", StringComparison.Ordinal) ||
                kv.Key.StartsWith("027", StringComparison.Ordinal))
            {
                meta.ItemNamesById[kv.Key] = kv.Value;
            }
        }

        foreach (var kv in allItemQualities)
        {
            if (kv.Value == ItemQuality.None) continue;
            string k = kv.Key;
            if (k.StartsWith("3", StringComparison.Ordinal) ||
                k.StartsWith("038", StringComparison.Ordinal) ||
                k.StartsWith("27", StringComparison.Ordinal) ||
                k.StartsWith("027", StringComparison.Ordinal) ||
                k.StartsWith("1", StringComparison.Ordinal) ||
                k.StartsWith("mood_", StringComparison.OrdinalIgnoreCase))
            {
                meta.ItemQualityById[k] = kv.Value;
            }
        }

        if (meta.IsComplete) TryWriteCache(meta);
        if (meta.Heroes.Count > 0 || meta.Skins.Count > 0 || meta.NameplateByPackage.Count > 0)
            return meta;

        return cached ?? meta;
    }

    /// <summary>The catalog entry for a T_Vec_* package, or null for any other. The hero ones end in the hero's id.</summary>
    internal static UiTextureCatalogEntry? VectorEntryFor(string packagePath, IReadOnlyDictionary<int, string> heroes)
    {
        const string prefix = "T_Vec_", hero = "Silhouette_";
        string id = packagePath[(packagePath.LastIndexOf('/') + 1)..];
        if (!id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;

        string name = id[prefix.Length..].Replace('_', ' ');
        int heroId = 0;
        if (id[prefix.Length..].StartsWith(hero, StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(id.AsSpan(prefix.Length + hero.Length), NumberStyles.None, CultureInfo.InvariantCulture, out heroId))
            name = heroes.TryGetValue(heroId, out var heroName) && !string.IsNullOrWhiteSpace(heroName) ? heroName : $"Hero {heroId}";
        return new UiTextureCatalogEntry { Id = id, Kind = UiTextureAssetKind.VectorTexture, DisplayName = name, HeroId = heroId, PrimaryTexturePackage = packagePath };
    }

    private static void ParseHeroTable(
        FZenPackageContext context,
        Usmap usmap,
        FTextLocalizationResource? locres,
        Dictionary<int, string> heroes,
        Dictionary<(int HeroId, int ShapeId), string>? heroShapes = null)
    {
        try
        {
            ulong id = FPackageId.FromName(HeroTablePackage);
            if (!context.HasPackage(id)) return;

            var asset = SpineAssetReader.LoadUAssetFromZen(context, id, usmap, skipBulkData: true);
            var table = asset.Exports.OfType<DataTableExport>().FirstOrDefault();
            if (table == null) return;

            var rows = new List<(int HeroId, int ShapeId, string? TableId, string? Key, string? EnName)>();
            foreach (var row in table.Table.Data)
            {
                var heroIdProp = Field<IntPropertyData>(row.Value, "HeroID_");
                if (heroIdProp == null) continue;

                var basic = Field<StructPropertyData>(row.Value, "HeroBasic_")?.Value;
                var tName = basic != null ? Field<TextPropertyData>(basic, "TName_") : null;
                var enName = basic != null ? Field<StrPropertyData>(basic, "EnName_")?.Value?.Value : null;
                int shapeId = Field<IntPropertyData>(row.Value, "ShapeID_")?.Value ?? 0;

                rows.Add((heroIdProp.Value, shapeId, tName?.TableId?.Value?.Value, tName?.Value?.Value, enName));
            }

            foreach (var r in rows.Where(r => r.HeroId > 0 && r.HeroId < FirstNonPlayableHeroId).OrderBy(r => r.ShapeId))
            {
                string? name = Localize(r.TableId, r.Key, locres) ?? UsableFallbackName(r.EnName);
                if (string.IsNullOrWhiteSpace(name)) continue;
                string formatted = FormatDisplayTitle(name);
                heroShapes?.TryAdd((r.HeroId, r.ShapeId), formatted);
                if (!heroes.ContainsKey(r.HeroId))
                    heroes[r.HeroId] = formatted;
            }
        }
        catch
        {
            // Fall back cleanly if table cannot be read
        }
    }

    private static void ParseSkinTable(
        FZenPackageContext context,
        Usmap usmap,
        FTextLocalizationResource? locres,
        Dictionary<int, string> skins)
    {
        try
        {
            ulong id = FPackageId.FromName(SkinTablePackage);
            if (!context.HasPackage(id)) return;

            var asset = SpineAssetReader.LoadUAssetFromZen(context, id, usmap, skipBulkData: true);
            var table = asset.Exports.OfType<DataTableExport>().FirstOrDefault();
            if (table == null) return;

            var rows = new List<(int SkinId, int ShapeId, string? TableId, string? Key)>();
            foreach (var row in table.Table.Data)
            {
                if (!int.TryParse(row.Name.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out int key))
                    continue;

                var nameProp = Field<TextPropertyData>(row.Value, "SkinName");
                rows.Add((key / 10, key % 10, nameProp?.TableId?.Value?.Value, nameProp?.Value?.Value));
            }

            foreach (var r in rows.OrderBy(r => r.ShapeId))
            {
                if (skins.ContainsKey(r.SkinId)) continue;
                string? name = Localize(r.TableId, r.Key, locres);
                if (!string.IsNullOrWhiteSpace(name))
                    skins[r.SkinId] = FormatDisplayTitle(name);
            }
        }
        catch
        {
            // Fall back cleanly if UISkinTable cannot be read
        }
    }

    private static void ParseItemQualityTable(
        FZenPackageContext context,
        Usmap usmap,
        Dictionary<string, ItemQuality> itemQualities)
    {
        try
        {
            ulong id = FPackageId.FromName(ItemTablePackage);
            if (!context.HasPackage(id)) return;

            // Fast zero-allocation binary path (~100-150ms vs ~10,000ms for full UAssetAPI deserialization)
            if (FastItemQualityReader.TryReadMarvelItemQualities(context, id, usmap, itemQualities))
                return;

            var asset = SpineAssetReader.LoadUAssetFromZen(context, id, usmap, skipBulkData: true);
            var table = asset.Exports.OfType<DataTableExport>().FirstOrDefault();
            if (table == null) return;

            foreach (var row in table.Table.Data)
            {
                string rowKey = row.Name.ToString();
                if (string.IsNullOrWhiteSpace(rowKey)) continue;

                var qProp = FieldBeforeUnderscore(row.Value, "ItemQuality");
                ItemQuality q = ParseItemQualityProp(qProp);
                if (q == ItemQuality.None) continue;

                itemQualities[rowKey] = q;

                // Accessories/pendants often live under Slot_038... -> expose normalized 38... and 038... keys too
                if (rowKey.StartsWith("Slot_", StringComparison.OrdinalIgnoreCase))
                {
                    string stripped = rowKey["Slot_".Length..];
                    itemQualities.TryAdd(stripped, q);
                    string trimmed = stripped.TrimStart('0');
                    if (trimmed.Length > 0)
                        itemQualities.TryAdd(trimmed, q);
                }
            }
        }
        catch
        {
            // Fall back cleanly if MarvelItemTable cannot be read
        }
    }

    private static ItemQuality ParseItemQualityProp(PropertyData? prop)
    {
        string raw = prop switch
        {
            EnumPropertyData ep => ep.Value?.Value?.Value ?? string.Empty,
            BytePropertyData bp => bp.EnumValue?.Value?.Value ?? bp.Value.ToString(CultureInfo.InvariantCulture),
            IntPropertyData ip => ip.Value.ToString(CultureInfo.InvariantCulture),
            _ => string.Empty
        };
        if (string.IsNullOrEmpty(raw)) return ItemQuality.None;

        if (raw.EndsWith("BLUE", StringComparison.OrdinalIgnoreCase) || raw == "1") return ItemQuality.Blue;
        if (raw.EndsWith("PURPLE", StringComparison.OrdinalIgnoreCase) || raw == "2") return ItemQuality.Purple;
        if (raw.EndsWith("ORANGE", StringComparison.OrdinalIgnoreCase) || raw == "3") return ItemQuality.Orange;
        if (raw.EndsWith("RED", StringComparison.OrdinalIgnoreCase) || raw.EndsWith("COLORFUL", StringComparison.OrdinalIgnoreCase) || raw == "4") return ItemQuality.Red;
        return ItemQuality.None;
    }

    private static void ParseNameplateTable(
        FZenPackageContext context,
        Usmap usmap,
        Dictionary<string, string> itemLookup,
        Dictionary<string, ItemQuality> itemQualities,
        Dictionary<string, string> nameplateByPackage,
        Dictionary<string, ItemQuality> qualityByPackage,
        Dictionary<string, CompositeNameplateGroup> compositeGroups,
        Dictionary<string, string> packageToCompositeGroup,
        List<UiTextureCatalogEntry> staticBanners)
    {
        try
        {
            ulong id = FPackageId.FromName(NameplateTablePackage);
            if (!context.HasPackage(id)) return;

            var asset = SpineAssetReader.LoadUAssetFromZen(context, id, usmap, skipBulkData: true);
            var table = asset.Exports.OfType<DataTableExport>().FirstOrDefault();
            if (table == null) return;

            foreach (var row in table.Table.Data)
            {
                string rowKey = row.Name.ToString();
                itemLookup.TryGetValue(rowKey, out string? englishName);
                string? formatted = !string.IsNullOrWhiteSpace(englishName) ? FormatDisplayTitle(englishName) : null;
                itemQualities.TryGetValue(rowKey, out ItemQuality rowQuality);

                var threeDLayers = new List<CompositeNameplateLayer>();
                bool hasAnySpine = false;

                // Inspect DynamicCardSpine, DynamicIconSpine, and ThreeD*Spine structs for SkeletonData SoftObjectPaths
                foreach (var prop in row.Value)
                {
                    if (prop is not StructPropertyData sp || sp.Value == null) continue;
                    string pName = sp.Name.Value?.Value ?? string.Empty;
                    if (!pName.Contains("Spine", StringComparison.OrdinalIgnoreCase)) continue;

                    var skelProp = sp.Value.OfType<SoftObjectPropertyData>()
                        .FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "SkeletonData", StringComparison.OrdinalIgnoreCase));
                    string? pkg = skelProp?.Value.AssetPath.PackageName?.Value?.Value;
                    if (string.IsNullOrWhiteSpace(pkg) || pkg.Equals("None", StringComparison.OrdinalIgnoreCase))
                        continue;

                    hasAnySpine = true;
                    if (formatted != null)
                        nameplateByPackage.TryAdd(pkg, formatted);
                    if (rowQuality != ItemQuality.None)
                        qualityByPackage.TryAdd(pkg, rowQuality);

                    if (pName.StartsWith("ThreeD", StringComparison.OrdinalIgnoreCase))
                    {
                        bool isBg = pName.Contains("Background", StringComparison.OrdinalIgnoreCase);
                        bool isBroken = pName.Contains("Broken", StringComparison.OrdinalIgnoreCase);
                        string role = isBg ? "Background"
                            : isBroken ? "Broken"
                            : pName.Replace("ThreeD", "", StringComparison.OrdinalIgnoreCase)
                                   .Replace("Spine", "", StringComparison.OrdinalIgnoreCase);
                        if (string.IsNullOrWhiteSpace(role)) role = "Normal";
                        int order = isBg ? 0 : isBroken ? 20 : 10 + threeDLayers.Count;
                        threeDLayers.Add(new CompositeNameplateLayer
                        {
                            Role = role,
                            SkeletonPackagePath = pkg,
                            SortOrder = order,
                            IsBrokenLayer = isBroken
                        });
                    }
                }

                // Static Banner discovery (Type == STATIC with SlimTexture)
                if (!hasAnySpine)
                {
                    var slimProp = row.Value.OfType<SoftObjectPropertyData>()
                        .FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "SlimTexture", StringComparison.OrdinalIgnoreCase));
                    string? slimPkg = slimProp?.Value.AssetPath.PackageName?.ToString();
                    if (!string.IsNullOrWhiteSpace(slimPkg) && !slimPkg.Equals("None", StringComparison.OrdinalIgnoreCase))
                    {
                        string itemIconPkg = $"/Game/Marvel/UI/Textures/Item/Nameplate/item_nameplate_{rowKey}";
                        staticBanners.Add(new UiTextureCatalogEntry
                        {
                            Id = rowKey,
                            Kind = UiTextureAssetKind.StaticBanner,
                            DisplayName = formatted ?? $"Banner {rowKey}",
                            HeroId = ExtractHeroIdFromItemKey(rowKey),
                            Quality = rowQuality,
                            IsAnimated = false,
                            Columns = 1,
                            Rows = 1,
                            PrimaryTexturePackage = slimPkg,
                            ThumbnailTexturePackage = itemIconPkg
                        });
                    }
                }

                // Deduplicate layers that reference the same package unless they are distinct roles
                if (threeDLayers.Count >= 2 ||
                    (threeDLayers.Count == 1 && threeDLayers.Any(l => l.Role != "Normal")))
                {
                    threeDLayers.Sort((a, b) => a.SortOrder.CompareTo(b.SortOrder));
                    var grp = new CompositeNameplateGroup
                    {
                        GroupId = rowKey,
                        DisplayName = formatted ?? $"3D Nameplate {rowKey}",
                        Layers = threeDLayers
                    };
                    compositeGroups[rowKey] = grp;
                    foreach (var layer in threeDLayers)
                        packageToCompositeGroup.TryAdd(layer.SkeletonPackagePath, rowKey);
                }
            }
        }
        catch
        {
            // Fall back cleanly if UIHeroNameplateTable cannot be read
        }
    }

    private static void ParseSprayTable(
        FZenPackageContext context,
        Usmap usmap,
        Dictionary<string, string> itemLookup,
        Dictionary<string, ItemQuality> itemQualities,
        List<UiTextureCatalogEntry> sprays)
    {
        try
        {
            ulong id = FPackageId.FromName(SprayTablePackage);
            if (!context.HasPackage(id)) return;

            var asset = SpineAssetReader.LoadUAssetFromZen(context, id, usmap, skipBulkData: true);
            var table = asset.Exports.OfType<DataTableExport>().FirstOrDefault();
            if (table == null) return;

            foreach (var row in table.Table.Data)
            {
                string rowKey = row.Name.ToString();
                var sprayProp = row.Value.OfType<SoftObjectPropertyData>()
                    .FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "Spray", StringComparison.OrdinalIgnoreCase));
                string? sprayPkg = sprayProp?.Value.AssetPath.PackageName?.ToString();
                if (string.IsNullOrWhiteSpace(sprayPkg) || sprayPkg.Equals("None", StringComparison.OrdinalIgnoreCase))
                    continue;

                var sprayTypeProp = row.Value.OfType<EnumPropertyData>()
                    .FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "SprayType", StringComparison.OrdinalIgnoreCase));
                string? sprayTypeStr = sprayTypeProp?.Value?.ToString();
                bool isSequenceSpray = !string.IsNullOrEmpty(sprayTypeStr) &&
                                       sprayTypeStr.Contains("Sequences", StringComparison.OrdinalIgnoreCase);

                int rawCols = Math.Max(1, row.Value.OfType<IntPropertyData>()
                    .FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "USequences", StringComparison.OrdinalIgnoreCase))?.Value ?? 1);
                int rawRows = Math.Max(1, row.Value.OfType<IntPropertyData>()
                    .FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "VSequences", StringComparison.OrdinalIgnoreCase))?.Value ?? 1);
                float animLen = row.Value.OfType<FloatPropertyData>()
                    .FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "AnimLength", StringComparison.OrdinalIgnoreCase))?.Value ?? 0f;

                bool isAnimated = isSequenceSpray && (rawCols > 1 || rawRows > 1);
                int cols = isAnimated ? rawCols : 1;
                int rows = isAnimated ? rawRows : 1;

                itemLookup.TryGetValue(rowKey, out string? englishName);
                string displayName = !string.IsNullOrWhiteSpace(englishName)
                    ? FormatDisplayTitle(englishName)
                    : $"Spray {rowKey}";
                itemQualities.TryGetValue(rowKey, out ItemQuality quality);

                sprays.Add(new UiTextureCatalogEntry
                {
                    Id = rowKey,
                    Kind = UiTextureAssetKind.Spray,
                    DisplayName = displayName,
                    HeroId = ExtractHeroIdFromItemKey(rowKey),
                    Quality = quality,
                    IsAnimated = isAnimated,
                    Columns = cols,
                    Rows = rows,
                    AnimLengthSeconds = isAnimated ? (animLen > 0f ? animLen : 2.0f) : 0f,
                    PrimaryTexturePackage = sprayPkg,
                    SecondaryTexturePackage = $"/Game/Marvel/UI/Textures/Item/Spray/item_spray_{rowKey}"
                });
            }
        }
        catch { }
    }

    private static void ParseEmojiTable(
        FZenPackageContext context,
        Usmap usmap,
        Dictionary<string, string> itemLookup,
        Dictionary<string, ItemQuality> itemQualities,
        List<UiTextureCatalogEntry> emojis)
    {
        try
        {
            ulong id = FPackageId.FromName(EmojiTablePackage);
            if (!context.HasPackage(id)) return;

            var asset = SpineAssetReader.LoadUAssetFromZen(context, id, usmap, skipBulkData: true);
            var table = asset.Exports.OfType<DataTableExport>().FirstOrDefault();
            if (table == null) return;

            foreach (var row in table.Table.Data)
            {
                string rowKey = row.Name.ToString();
                bool isStatic = row.Value.OfType<BoolPropertyData>()
                    .FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "IsStaticResource", StringComparison.OrdinalIgnoreCase))?.Value ?? true;

                string? res1024 = null, res328 = null, res80 = null;
                string? mat1024 = null, mat328 = null, mat80 = null;
                float dynLen = 0f;

                foreach (var sp in row.Value.OfType<StructPropertyData>())
                {
                    string sName = sp.Name.Value?.Value ?? string.Empty;
                    if (sp.Value == null) continue;
                    if (sName.Equals("EmojiResource1024", StringComparison.OrdinalIgnoreCase))
                    {
                        res1024 = ReadSoftPkg(sp, "EmojiResource");
                        mat1024 = ReadSoftPkg(sp, "EmojiDynamicResource");
                        if (dynLen <= 0f) dynLen = sp.Value.OfType<FloatPropertyData>().FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "DynamicEmojiLength", StringComparison.OrdinalIgnoreCase))?.Value ?? 0f;
                    }
                    else if (sName.Equals("EmojiResource328", StringComparison.OrdinalIgnoreCase))
                    {
                        res328 = ReadSoftPkg(sp, "EmojiResource");
                        mat328 = ReadSoftPkg(sp, "EmojiDynamicResource");
                        if (dynLen <= 0f) dynLen = sp.Value.OfType<FloatPropertyData>().FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "DynamicEmojiLength", StringComparison.OrdinalIgnoreCase))?.Value ?? 0f;
                    }
                    else if (sName.Equals("EmojiResource80", StringComparison.OrdinalIgnoreCase))
                    {
                        res80 = ReadSoftPkg(sp, "EmojiResource");
                        mat80 = ReadSoftPkg(sp, "EmojiDynamicResource");
                        if (dynLen <= 0f) dynLen = sp.Value.OfType<FloatPropertyData>().FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "DynamicEmojiLength", StringComparison.OrdinalIgnoreCase))?.Value ?? 0f;
                    }
                }

                string? primaryPkg;
                string? secondaryPkg;
                string? tertiaryPkg;
                string? thumbPkg = $"/Game/Marvel/UI/Textures/Chat/Bubble/328x328/img_expression_{rowKey}";
                string? dynMat = mat1024 ?? mat328 ?? mat80;
                int cols = 1;
                int rows = 1;

                if (isStatic)
                {
                    primaryPkg = res1024 ?? res328 ?? res80;
                    secondaryPkg = res328;
                    tertiaryPkg = res80;
                }
                else
                {
                    // Resolve each tier's exact Texture2D & flipbook grid from its own MaterialInstanceConstant
                    // (filenames and directories can differ across tiers, e.g. "_anim_80", "_anim_800", or "/Mall/.../Bubble/").
                    string? tex1024 = null, tex328 = null, tex80 = null;
                    int resolvedCols = 0, resolvedRows = 0;

                    if (mat1024 != null && TryReadEmojiMaterialInfo(context, usmap, mat1024, out int c1, out int r1, out string? t1))
                    {
                        tex1024 = t1;
                        if (c1 >= 1 && c1 <= 16) resolvedCols = c1;
                        if (r1 >= 1 && r1 <= 16) resolvedRows = r1;
                    }
                    if (mat328 != null && TryReadEmojiMaterialInfo(context, usmap, mat328, out int c2, out int r2, out string? t2))
                    {
                        tex328 = t2;
                        if (resolvedCols == 0 && c2 >= 1 && c2 <= 16) resolvedCols = c2;
                        if (resolvedRows == 0 && r2 >= 1 && r2 <= 16) resolvedRows = r2;
                    }
                    if (mat80 != null && TryReadEmojiMaterialInfo(context, usmap, mat80, out int c3, out int r3, out string? t3))
                    {
                        tex80 = t3;
                        if (resolvedCols == 0 && c3 >= 1 && c3 <= 16) resolvedCols = c3;
                        if (resolvedRows == 0 && r3 >= 1 && r3 <= 16) resolvedRows = r3;
                    }

                    tex1024 ??= $"/Game/Marvel/UI/Textures/Chat/Bubble/1024x1024/VX/img_expression_{rowKey}_anim";
                    tex328 ??= $"/Game/Marvel/UI/Textures/Chat/Bubble/328x328/VX/img_expression_{rowKey}_anim";
                    tex80 ??= $"/Game/Marvel/UI/Textures/Chat/Bubble/80x80/VX/img_expression_{rowKey}_anim";

                    primaryPkg = tex1024;
                    secondaryPkg = tex328;
                    tertiaryPkg = tex80;
                    cols = resolvedCols > 0 ? resolvedCols : 3;
                    rows = resolvedRows > 0 ? resolvedRows : 2;

                    // If the sheet lives in a custom folder (e.g. /Mall/.../Bubble/328x328/VX/...), check sibling static thumb too
                    if (!context.HasPackage(FPackageId.FromName(thumbPkg)) &&
                        tex328.Contains("/328x328/VX/", StringComparison.OrdinalIgnoreCase))
                    {
                        int vxIdx = tex328.IndexOf("/328x328/VX/", StringComparison.OrdinalIgnoreCase);
                        string altThumb = tex328[..(vxIdx + "/328x328/".Length)] + $"img_expression_{rowKey}";
                        thumbPkg = context.HasPackage(FPackageId.FromName(altThumb)) ? altThumb : null;
                    }
                }

                if (string.IsNullOrWhiteSpace(primaryPkg)) continue;

                itemLookup.TryGetValue(rowKey, out string? englishName);
                if (string.IsNullOrWhiteSpace(englishName))
                    itemLookup.TryGetValue(rowKey.TrimStart('0'), out englishName);
                string displayName = !string.IsNullOrWhiteSpace(englishName)
                    ? FormatDisplayTitle(englishName)
                    : $"Emoji {rowKey}";
                if (!itemQualities.TryGetValue(rowKey, out ItemQuality quality))
                    itemQualities.TryGetValue(rowKey.TrimStart('0'), out quality);

                emojis.Add(new UiTextureCatalogEntry
                {
                    Id = rowKey,
                    Kind = UiTextureAssetKind.Emoji,
                    DisplayName = displayName,
                    HeroId = 0,
                    Quality = quality,
                    IsAnimated = !isStatic,
                    Columns = cols,
                    Rows = rows,
                    AnimLengthSeconds = !isStatic ? (dynLen > 0f ? dynLen : 1.2f) : 0f,
                    PrimaryTexturePackage = primaryPkg,
                    SecondaryTexturePackage = secondaryPkg,
                    TertiaryTexturePackage = tertiaryPkg,
                    ThumbnailTexturePackage = thumbPkg,
                    DynamicMaterialPackage = dynMat
                });
            }
        }
        catch { }
    }

    private static string? ReadSoftPkg(StructPropertyData sp, string propName)
    {
        var p = sp.Value?.OfType<SoftObjectPropertyData>()
            .FirstOrDefault(x => string.Equals(x.Name.Value?.Value, propName, StringComparison.OrdinalIgnoreCase));
        string? pkg = p?.Value.AssetPath.PackageName?.ToString();
        return string.IsNullOrWhiteSpace(pkg) || pkg.Equals("None", StringComparison.OrdinalIgnoreCase) ? null : pkg;
    }

    internal static bool TryReadEmojiMaterialInfo(
        FZenPackageContext context,
        Usmap usmap,
        string materialPkgPath,
        out int cols,
        out int rows,
        out string? texturePkg)
    {
        cols = 0;
        rows = 0;
        texturePkg = null;
        ulong pkgId = FPackageId.FromName(materialPkgPath);
        if (!context.HasPackage(pkgId)) return false;

        try
        {
            var asset = SpineAssetReader.LoadUAssetFromZen(context, pkgId, usmap, skipBulkData: true);
            foreach (var exp in asset.Exports.OfType<NormalExport>())
            {
                foreach (var arr in exp.Data.OfType<ArrayPropertyData>())
                {
                    string aName = arr.Name.Value?.Value ?? string.Empty;
                    if (arr.Value == null) continue;
                    foreach (var item in arr.Value.OfType<StructPropertyData>())
                    {
                        var info = item.Value?.OfType<StructPropertyData>()
                            .FirstOrDefault(x => string.Equals(x.Name.Value?.Value, "ParameterInfo", StringComparison.OrdinalIgnoreCase));
                        string pName = info?.Value?.OfType<NamePropertyData>()
                            .FirstOrDefault()?.Value?.Value?.Value ?? string.Empty;
                        var valProp = item.Value?.FirstOrDefault(x => string.Equals(x.Name.Value?.Value, "ParameterValue", StringComparison.OrdinalIgnoreCase));

                        if (aName.Equals("ScalarParameterValues", StringComparison.OrdinalIgnoreCase) &&
                            valProp is FloatPropertyData fp)
                        {
                            if (pName.Contains("Row", StringComparison.OrdinalIgnoreCase) && fp.Value >= 1f)
                                rows = (int)MathF.Round(fp.Value);
                            else if (pName.Contains("Colum", StringComparison.OrdinalIgnoreCase) && fp.Value >= 1f)
                                cols = (int)MathF.Round(fp.Value);
                        }
                        else if (aName.Equals("TextureParameterValues", StringComparison.OrdinalIgnoreCase) &&
                                 valProp is ObjectPropertyData op &&
                                 op.Value.IsImport())
                        {
                            var imp = op.Value.ToImport(asset);
                            if (imp.OuterIndex.IsImport())
                            {
                                string pkg = imp.OuterIndex.ToImport(asset).ObjectName?.ToString() ?? string.Empty;
                                if (pkg.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase))
                                    texturePkg = pkg;
                            }
                        }
                    }
                }
            }
            return cols > 0 || rows > 0 || texturePkg != null;
        }
        catch
        {
            return false;
        }
        finally
        {
            context.EvictPackage(pkgId);
        }
    }

    private static int ExtractHeroIdFromItemKey(string rowKey)
    {
        // Nameplate/Spray IDs: "3" or "4" + 4-digit heroId + 3-digit variant (e.g. 31033001 -> 1033, 30000001 -> 0)
        if (rowKey.Length == 8 && (rowKey[0] == '3' || rowKey[0] == '4') &&
            int.TryParse(rowKey.AsSpan(1, 4), out int heroId) && heroId >= 1000 && heroId < 4000)
        {
            return heroId;
        }
        return 0;
    }

    private sealed record MasteryFlipbookResolution(
        string TexturePackage,
        string MaterialPackage,
        int Columns,
        int Rows,
        float DurationSeconds);

    private static void ParseChampionIconTable(
        FZenPackageContext context,
        Usmap usmap,
        Dictionary<int, string> heroes,
        Dictionary<(int HeroId, int ShapeId), string> heroShapes,
        List<UiTextureCatalogEntry> championIcons)
    {
        try
        {
            ulong id = FPackageId.FromName(HeroAvatarTablePackage);
            if (!context.HasPackage(id)) return;

            var asset = SpineAssetReader.LoadUAssetFromZen(context, id, usmap, skipBulkData: true);
            var table = asset.Exports.OfType<DataTableExport>().FirstOrDefault();
            if (table == null) return;

            var rawRows = new List<(string RowKey, int HeroId, int ShapeId, MasteryFlipbookResolution Common, MasteryFlipbookResolution? Reduce, string? BattleVariantPkg)>();
            var seenPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var row in table.Table.Data)
            {
                string rowKey = row.Name.ToString();
                if (string.IsNullOrWhiteSpace(rowKey)) continue;

                var avType = FieldBeforeUnderscore(row.Value, "AvatarType");
                string avStr = avType switch
                {
                    EnumPropertyData ep => ep.Value?.Value?.Value ?? ep.Value?.ToString() ?? string.Empty,
                    BytePropertyData bp => bp.EnumValue?.Value?.Value ?? string.Empty,
                    StrPropertyData sp => sp.Value?.Value ?? string.Empty,
                    NamePropertyData np => np.Value?.Value?.Value ?? string.Empty,
                    _ => avType?.RawValue?.ToString() ?? string.Empty
                };
                if (!avStr.Contains("Dynamic", StringComparison.OrdinalIgnoreCase))
                    continue;

                int heroId = Field<IntPropertyData>(row.Value, "HeroID_")?.Value ?? 0;
                if (heroId <= 0) continue;
                int shapeId = Field<IntPropertyData>(row.Value, "ShapeID_")?.Value ?? 0;

                var dyn = FieldBeforeUnderscore(row.Value, "DynamicAvatarInfo") as StructPropertyData;
                if (dyn?.Value == null) continue;

                var headSquare = (FieldBeforeUnderscore(dyn.Value, "HeroHeadSpuare")
                    ?? FieldBeforeUnderscore(dyn.Value, "HeroHeadSquare")) as StructPropertyData;
                if (headSquare?.Value == null) continue;

                string? commonWbp = ReadSoftPkgByPrefix(headSquare, "Widget");
                string? reduceWbp = ReadSoftPkgByPrefix(headSquare, "LowWidget");

                var common = ResolveMasteryWidgetFlipbook(context, usmap, commonWbp, preferReduce: false);
                if (common == null || string.IsNullOrWhiteSpace(common.TexturePackage))
                    continue;

                var reduce = ResolveMasteryWidgetFlipbook(context, usmap, reduceWbp, preferReduce: true);

                // Some heroes (e.g. Magneto 1037) have a LowWidget referencing the Common texture even though a Reduce texture/material exists
                if (reduce == null ||
                    string.Equals(reduce.TexturePackage, common.TexturePackage, StringComparison.OrdinalIgnoreCase))
                {
                    var fallbackReduce = TryFindFallbackReduceMastery(context, usmap, heroId, rowKey);
                    if (fallbackReduce != null &&
                        !string.Equals(fallbackReduce.TexturePackage, common.TexturePackage, StringComparison.OrdinalIgnoreCase))
                    {
                        reduce = fallbackReduce;
                    }
                    else if (reduce != null &&
                             string.Equals(reduce.TexturePackage, common.TexturePackage, StringComparison.OrdinalIgnoreCase))
                    {
                        reduce = null;
                    }
                }

                // Optional battle variant when Battle WBP uses a distinct Common flipbook (e.g. Phoenix 1054)
                string? battleVariantPkg = null;
                var hpBar = FieldBeforeUnderscore(dyn.Value, "HpBar") as StructPropertyData;
                string? battleWbp = hpBar != null ? ReadSoftPkgByPrefix(hpBar, "Widget") : null;
                if (!string.IsNullOrWhiteSpace(battleWbp))
                {
                    var battle = ResolveMasteryWidgetFlipbook(context, usmap, battleWbp, preferReduce: false);
                    if (battle != null &&
                        !string.Equals(battle.TexturePackage, common.TexturePackage, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(battle.TexturePackage, reduce?.TexturePackage, StringComparison.OrdinalIgnoreCase) &&
                        battle.Columns == common.Columns && battle.Rows == common.Rows)
                    {
                        battleVariantPkg = battle.TexturePackage;
                    }
                }

                // Deduplicate rows that point to the exact same Common + Reduce sheets (e.g. Deadpool role rows, Hulk shape 2/3)
                string dedupeKey = $"{heroId}|{common.TexturePackage}|{reduce?.TexturePackage ?? string.Empty}";
                if (!seenPairs.Add(dedupeKey))
                    continue;

                rawRows.Add((rowKey, heroId, shapeId, common, reduce, battleVariantPkg));
            }

            // Build clean display names (disambiguating multi-form heroes via ShapeID names or Form index)
            var countByHero = rawRows.GroupBy(r => r.HeroId).ToDictionary(g => g.Key, g => g.Count());
            var ordinalByHero = new Dictionary<int, int>();

            foreach (var r in rawRows)
            {
                ordinalByHero.TryGetValue(r.HeroId, out int ord);
                ord++;
                ordinalByHero[r.HeroId] = ord;

                string heroName = heroes.TryGetValue(r.HeroId, out var hn) && !string.IsNullOrWhiteSpace(hn)
                    ? hn
                    : $"Hero {r.HeroId}";

                string displayName = heroName;
                if (countByHero[r.HeroId] > 1)
                {
                    if (heroShapes.TryGetValue((r.HeroId, r.ShapeId), out var shapeName) &&
                        !string.IsNullOrWhiteSpace(shapeName) &&
                        !string.Equals(shapeName, heroName, StringComparison.OrdinalIgnoreCase))
                    {
                        displayName = $"{heroName} ({shapeName})";
                    }
                    else if (ord > 1)
                    {
                        displayName = $"{heroName} (Form {ord})";
                    }
                }

                float animLen = r.Common.DurationSeconds;
                if (animLen <= 0.1f || animLen > 12f)
                    animLen = Math.Max(1.0f, (r.Common.Columns * r.Common.Rows) / 30f);

                championIcons.Add(new UiTextureCatalogEntry
                {
                    Id = r.RowKey,
                    Kind = UiTextureAssetKind.ChampionIcon,
                    DisplayName = displayName,
                    HeroId = r.HeroId,
                    Quality = ItemQuality.None,
                    IsAnimated = true,
                    Columns = r.Common.Columns,
                    Rows = r.Common.Rows,
                    SecondaryColumns = r.Reduce?.Columns ?? 0,
                    SecondaryRows = r.Reduce?.Rows ?? 0,
                    AnimLengthSeconds = animLen,
                    PrimaryTexturePackage = r.Common.TexturePackage,
                    SecondaryTexturePackage = r.Reduce?.TexturePackage,
                    TertiaryTexturePackage = r.BattleVariantPkg,
                    DynamicMaterialPackage = r.Common.MaterialPackage
                });
            }

            championIcons.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // Fall back cleanly if UIHeroAvatarTable cannot be read
        }
    }

    private static string? ReadSoftPkgByPrefix(StructPropertyData sp, string propPrefix)
    {
        var p = sp.Value?.OfType<SoftObjectPropertyData>()
            .FirstOrDefault(x =>
            {
                string? n = x.Name.Value?.Value;
                if (string.IsNullOrEmpty(n)) return false;
                int idx = n.IndexOf('_');
                string head = idx >= 0 ? n[..idx] : n;
                return head.Equals(propPrefix, StringComparison.OrdinalIgnoreCase);
            });
        string? pkg = p?.Value.AssetPath.PackageName?.ToString();
        return string.IsNullOrWhiteSpace(pkg) || pkg.Equals("None", StringComparison.OrdinalIgnoreCase) ? null : pkg;
    }

    private static MasteryFlipbookResolution? ResolveMasteryWidgetFlipbook(
        FZenPackageContext context,
        Usmap usmap,
        string? wbpPackagePath,
        bool preferReduce)
    {
        if (string.IsNullOrWhiteSpace(wbpPackagePath)) return null;
        ulong wid = FPackageId.FromName(wbpPackagePath);
        if (!context.HasPackage(wid)) return null;

        try
        {
            var wbp = SpineAssetReader.LoadUAssetFromZen(context, wid, usmap, skipBulkData: true);
            float durSec = ReadMovieSceneDurationSeconds(wbp);

            var matPkgs = wbp.Imports
                .Select(i => i.ObjectName?.ToString() ?? string.Empty)
                .Where(s => s.StartsWith("/Game/Marvel/UI/Materials/Mastery/", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            MasteryFlipbookResolution? best = null;
            int bestScore = int.MinValue;

            foreach (var matPkg in matPkgs)
            {
                if (!TryReadMasteryMaterialInfo(context, usmap, matPkg, out int cols, out int rows, out string? texPkg))
                    continue;
                if (string.IsNullOrWhiteSpace(texPkg) || (cols <= 1 && rows <= 1))
                    continue;

                int score = ScoreMasteryMaterialCandidate(matPkg, texPkg, cols, rows, preferReduce);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = new MasteryFlipbookResolution(texPkg, matPkg, cols, rows, durSec);
                }
            }

            return best;
        }
        catch
        {
            return null;
        }
        finally
        {
            context.EvictPackage(wid);
        }
    }

    private static MasteryFlipbookResolution? TryFindFallbackReduceMastery(
        FZenPackageContext context,
        Usmap usmap,
        int heroId,
        string rowKey)
    {
        string[] candidateMats =
        {
            $"/Game/Marvel/UI/Materials/Mastery/{heroId}/MI_Reduce_Common_{heroId}",
            $"/Game/Marvel/UI/Materials/Mastery/{heroId}/MI_Reduce_Common_Head_{heroId}",
            $"/Game/Marvel/UI/Materials/Mastery/{heroId}/MI_Common_Select_{heroId}"
        };

        foreach (var matPkg in candidateMats)
        {
            if (TryReadMasteryMaterialInfo(context, usmap, matPkg, out int cols, out int rows, out string? texPkg) &&
                !string.IsNullOrWhiteSpace(texPkg) &&
                texPkg.Contains("/Reduce/", StringComparison.OrdinalIgnoreCase) &&
                (cols > 1 || rows > 1))
            {
                return new MasteryFlipbookResolution(texPkg, matPkg, cols, rows, 2.0f);
            }
        }

        string directTex = $"/Game/Marvel/UI/Textures/Mastery/Reduce/{heroId}/fb_mastery{rowKey}";
        if (context.HasPackage(FPackageId.FromName(directTex)))
            return new MasteryFlipbookResolution(directTex, string.Empty, 5, 8, 2.0f);

        return null;
    }

    private static float ReadMovieSceneDurationSeconds(UAssetAPI.UAsset wbp)
    {
        foreach (var exp in wbp.Exports.OfType<NormalExport>())
        {
            string cls = exp.GetExportClassType()?.ToString() ?? string.Empty;
            if (!cls.Equals("MovieScene", StringComparison.OrdinalIgnoreCase)) continue;

            // UE5 MovieScene default TickResolution is 60000/1 ticks/sec when omitted from cooked properties
            var tickRes = exp.Data.OfType<StructPropertyData>()
                .FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "TickResolution", StringComparison.OrdinalIgnoreCase));
            int tickNum = tickRes?.Value?.OfType<IntPropertyData>()
                .FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "Numerator", StringComparison.OrdinalIgnoreCase))?.Value ?? 60000;
            int tickDen = tickRes?.Value?.OfType<IntPropertyData>()
                .FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "Denominator", StringComparison.OrdinalIgnoreCase))?.Value ?? 1;

            var rangeProp = exp.Data.OfType<StructPropertyData>()
                .FirstOrDefault(p => string.Equals(p.Name.Value?.Value, "PlaybackRange", StringComparison.OrdinalIgnoreCase));
            if (rangeProp?.Value?.FirstOrDefault() is MovieSceneFrameRangePropertyData fr)
            {
                int lo = fr.Value.LowerBound.Value.Value;
                int hi = fr.Value.UpperBound.Value.Value;
                if (hi > lo && tickNum > 0 && tickDen > 0)
                    return (float)((hi - lo) * (double)tickDen / tickNum);
            }
        }
        return 0f;
    }

    internal static int ScoreMasteryMaterialCandidate(
        string materialPkgPath,
        string texturePkgPath,
        int cols,
        int rows,
        bool preferReduce)
    {
        string matName = Path.GetFileName(materialPkgPath);
        string texName = Path.GetFileName(texturePkgPath);
        int score = 0;

        bool isReduceTex = texturePkgPath.Contains("/Reduce/", StringComparison.OrdinalIgnoreCase);
        bool isCommonTex = texturePkgPath.Contains("/Common/", StringComparison.OrdinalIgnoreCase);

        if (preferReduce)
        {
            if (isReduceTex) score += 200;
            if (matName.Contains("Reduce", StringComparison.OrdinalIgnoreCase)) score += 60;
            if (matName.Contains("Select", StringComparison.OrdinalIgnoreCase)) score += 30;
        }
        else
        {
            if (isCommonTex) score += 200;
            if (matName.Contains("Head", StringComparison.OrdinalIgnoreCase)) score += 100;
            if (texName.Contains("head", StringComparison.OrdinalIgnoreCase)) score += 50;
            // NetEase has both "Common" and typo "Comoon" in MI_Comoon_Head_1054 / 1058
            if (matName.Contains("Common", StringComparison.OrdinalIgnoreCase) ||
                matName.Contains("Comoon", StringComparison.OrdinalIgnoreCase))
                score += 40;
            if (matName.Contains("_Bg", StringComparison.OrdinalIgnoreCase)) score -= 120;
            if (matName.Contains("Head02", StringComparison.OrdinalIgnoreCase) && !matName.Contains("1025", StringComparison.OrdinalIgnoreCase))
                score -= 60;
        }

        // Deprioritize additive VFX / particle / overlay sub-layers (e.g. Psylocke butterfly/fire/lightning)
        if (matName.Contains("Lightning", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("ButterFly", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("Fire", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("Fog", StringComparison.OrdinalIgnoreCase) ||
            matName.Contains("Particle", StringComparison.OrdinalIgnoreCase) ||
            texName.Contains("bfly", StringComparison.OrdinalIgnoreCase) ||
            texName.Contains("light", StringComparison.OrdinalIgnoreCase) ||
            texName.Contains("fire", StringComparison.OrdinalIgnoreCase))
        {
            score -= 250;
        }

        // Prefer standard 6x10 / 5x8 hero portrait sheets when everything else ties
        if (!preferReduce && cols == 6 && rows == 10) score += 15;
        if (preferReduce && cols == 5 && rows == 8) score += 15;

        return score;
    }

    internal static bool TryParseMasteryGridFromPath(string packagePath, out int cols, out int rows)
    {
        cols = 0;
        rows = 0;
        if (string.IsNullOrWhiteSpace(packagePath)) return false;

        string name = Path.GetFileNameWithoutExtension(packagePath);
        string[] parts = name.Split('_');
        if (parts.Length >= 4 &&
            int.TryParse(parts[^3], NumberStyles.None, CultureInfo.InvariantCulture, out int c) &&
            int.TryParse(parts[^2], NumberStyles.None, CultureInfo.InvariantCulture, out int r) &&
            int.TryParse(parts[^1], NumberStyles.None, CultureInfo.InvariantCulture, out int total) &&
            c is >= 1 and <= 24 &&
            r is >= 1 and <= 24 &&
            total > 1 &&
            c * r >= total)
        {
            cols = c;
            rows = r;
            return true;
        }

        return false;
    }

    private static bool TryReadMasteryMaterialInfo(
        FZenPackageContext context,
        Usmap usmap,
        string materialPkgPath,
        out int cols,
        out int rows,
        out string? texturePkg)
    {
        cols = 0;
        rows = 0;
        texturePkg = null;
        ulong pkgId = FPackageId.FromName(materialPkgPath);
        if (!context.HasPackage(pkgId)) return false;

        try
        {
            var asset = SpineAssetReader.LoadUAssetFromZen(context, pkgId, usmap, skipBulkData: true);
            foreach (var exp in asset.Exports.OfType<NormalExport>())
            {
                foreach (var arr in exp.Data.OfType<ArrayPropertyData>())
                {
                    string aName = arr.Name.Value?.Value ?? string.Empty;
                    if (arr.Value == null) continue;
                    foreach (var item in arr.Value.OfType<StructPropertyData>())
                    {
                        var info = item.Value?.OfType<StructPropertyData>()
                            .FirstOrDefault(x => string.Equals(x.Name.Value?.Value, "ParameterInfo", StringComparison.OrdinalIgnoreCase));
                        string pName = info?.Value?.OfType<NamePropertyData>()
                            .FirstOrDefault()?.Value?.Value?.Value ?? string.Empty;
                        var valProp = item.Value?.FirstOrDefault(x => string.Equals(x.Name.Value?.Value, "ParameterValue", StringComparison.OrdinalIgnoreCase));

                        if (aName.Equals("ScalarParameterValues", StringComparison.OrdinalIgnoreCase) &&
                            valProp is FloatPropertyData fp)
                        {
                            if (pName.Contains("Row", StringComparison.OrdinalIgnoreCase) && fp.Value >= 1f)
                                rows = (int)MathF.Round(fp.Value);
                            else if (pName.Contains("Colum", StringComparison.OrdinalIgnoreCase) && fp.Value >= 1f)
                                cols = (int)MathF.Round(fp.Value);
                        }
                        else if (aName.Equals("TextureParameterValues", StringComparison.OrdinalIgnoreCase) &&
                                 valProp is ObjectPropertyData op &&
                                 op.Value.IsImport())
                        {
                            if (pName.Equals("Mask", StringComparison.OrdinalIgnoreCase) ||
                                pName.Equals("Noise", StringComparison.OrdinalIgnoreCase))
                                continue;

                            var imp = op.Value.ToImport(asset);
                            if (imp.OuterIndex.IsImport())
                            {
                                string pkg = imp.OuterIndex.ToImport(asset).ObjectName?.ToString() ?? string.Empty;
                                if (pkg.Contains("/Textures/Mastery/", StringComparison.OrdinalIgnoreCase))
                                    texturePkg = pkg;
                            }
                        }
                    }
                }
            }
            return texturePkg != null && (cols > 0 || rows > 0);
        }
        catch
        {
            return false;
        }
        finally
        {
            context.EvictPackage(pkgId);
        }
    }

    public static List<NameplateFrameDescriptor> ParseNameplateFrameTableStandalone(
        FZenPackageContext context,
        Usmap? usmap,
        Dictionary<string, string>? itemLookup = null)
    {
        var list = new List<NameplateFrameDescriptor>();
        if (usmap == null) return list;
        ParseNameplateFrameTable(context, usmap, itemLookup ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), null, list, null);
        return list;
    }

    private static void ParseNameplateFrameTable(
        FZenPackageContext context,
        Usmap usmap,
        Dictionary<string, string> itemLookup,
        Dictionary<string, ItemQuality>? itemQualities,
        List<NameplateFrameDescriptor> frames,
        Dictionary<string, ItemQuality>? qualityByPackage)
    {
        try
        {
            ulong id = FPackageId.FromName(NameplateFrameTablePackage);
            if (!context.HasPackage(id)) return;

            var asset = SpineAssetReader.LoadUAssetFromZen(context, id, usmap, skipBulkData: true);
            var table = asset.Exports.OfType<DataTableExport>().FirstOrDefault();
            if (table == null) return;

            foreach (var row in table.Table.Data)
            {
                string rowKey = row.Name.ToString();
                if (string.IsNullOrWhiteSpace(rowKey)) continue;

                var typeProp = FieldBeforeUnderscore(row.Value, "Type");
                bool isDynamic = IsDynamicFrameType(typeProp);

                var isDarkProp = FieldBeforeUnderscore(row.Value, "IsDarkBg") as BoolPropertyData;
                bool isDarkBg = isDarkProp?.Value ?? true;

                string staticImg = ExtractAssetPackagePath(asset, FieldBeforeUnderscore(row.Value, "Image"));

                string mainAtlas = string.Empty;
                string mainSkel = string.Empty;
                string diAtlas = string.Empty;
                string diSkel = string.Empty;
                string dynBarImg = string.Empty;

                if (FieldBeforeUnderscore(row.Value, "DynamicData") is StructPropertyData dynStruct && dynStruct.Value != null)
                {
                    mainAtlas = ExtractAssetPackagePath(asset,
                        FieldBeforeUnderscore(dynStruct.Value, "Altas") ?? FieldBeforeUnderscore(dynStruct.Value, "Atlas"));
                    mainSkel = ExtractAssetPackagePath(asset, FieldBeforeUnderscore(dynStruct.Value, "SkeletonData"));
                    diAtlas = ExtractAssetPackagePath(asset,
                        FieldBeforeUnderscore(dynStruct.Value, "DiAltas") ?? FieldBeforeUnderscore(dynStruct.Value, "DiAtlas"));
                    diSkel = ExtractAssetPackagePath(asset, FieldBeforeUnderscore(dynStruct.Value, "DiSkeletonData"));
                    dynBarImg = ExtractAssetPackagePath(asset, FieldBeforeUnderscore(dynStruct.Value, "Image"));
                }

                // Resolve localized display name if present in locres (try exact key and trimmed leading-zero key)
                string? locName = null;
                if (itemLookup.TryGetValue(rowKey, out var n1) && !string.IsNullOrWhiteSpace(n1))
                    locName = FormatDisplayTitle(n1);
                else if (rowKey.TrimStart('0') is { Length: > 0 } trimmedKey &&
                         itemLookup.TryGetValue(trimmedKey, out var n2) && !string.IsNullOrWhiteSpace(n2))
                    locName = FormatDisplayTitle(n2);

                string displayName = !string.IsNullOrWhiteSpace(locName)
                    ? $"{locName} ({rowKey})"
                    : $"Frame {rowKey}";

                frames.Add(new NameplateFrameDescriptor
                {
                    RowId = rowKey,
                    DisplayName = displayName,
                    IsDynamic = isDynamic,
                    IsDarkBg = isDarkBg,
                    StaticImagePackage = staticImg,
                    DynamicMainAtlasPackage = mainAtlas,
                    DynamicMainSkeletonPackage = mainSkel,
                    DynamicDiAtlasPackage = diAtlas,
                    DynamicDiSkeletonPackage = diSkel,
                    DynamicFallbackBarImagePackage = dynBarImg
                });

                if (itemQualities != null && qualityByPackage != null)
                {
                    ItemQuality fq = ItemQuality.None;
                    if (!itemQualities.TryGetValue(rowKey, out fq) && rowKey.TrimStart('0') is { Length: > 0 } tk)
                        itemQualities.TryGetValue(tk, out fq);
                    if (fq != ItemQuality.None)
                    {
                        if (!string.IsNullOrWhiteSpace(mainSkel)) qualityByPackage.TryAdd(mainSkel, fq);
                        if (!string.IsNullOrWhiteSpace(diSkel)) qualityByPackage.TryAdd(diSkel, fq);
                    }
                }
            }

            frames.Sort((a, b) => string.Compare(a.RowId, b.RowId, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // Fall back cleanly if MarvelNameplateFrameTable cannot be read
        }
    }

    private static PropertyData? FieldBeforeUnderscore(IEnumerable<PropertyData> properties, string baseName)
    {
        foreach (var p in properties)
        {
            string? n = p.Name.Value?.Value;
            if (string.IsNullOrEmpty(n)) continue;
            int idx = n.IndexOf('_');
            string head = idx >= 0 ? n[..idx] : n;
            if (head.Equals(baseName, StringComparison.OrdinalIgnoreCase))
                return p;
        }
        return null;
    }

    private static bool IsDynamicFrameType(PropertyData? prop)
    {
        if (prop == null) return false;
        string? raw = prop switch
        {
            EnumPropertyData ep => ep.Value?.Value?.Value,
            BytePropertyData bp => bp.EnumValue?.Value?.Value ?? bp.Value.ToString(CultureInfo.InvariantCulture),
            NamePropertyData np => np.Value?.Value?.Value,
            StrPropertyData sp => sp.Value?.Value,
            _ => prop.ToString()
        };
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return raw.Contains("Dynamic", StringComparison.OrdinalIgnoreCase) ||
               raw.EndsWith("NewEnumerator1", StringComparison.OrdinalIgnoreCase) ||
               raw == "1";
    }

    private static string ExtractAssetPackagePath(UAssetAPI.UAsset asset, PropertyData? prop)
    {
        if (prop == null) return string.Empty;
        if (prop is SoftObjectPropertyData soft)
        {
            string? pkg = soft.Value.AssetPath.PackageName?.Value?.Value;
            if (!string.IsNullOrWhiteSpace(pkg) && !pkg.Equals("None", StringComparison.OrdinalIgnoreCase))
                return pkg.Trim();
            return string.Empty;
        }
        if (prop is ObjectPropertyData obj && obj.Value != null && obj.Value.IsImport())
        {
            var imp = obj.Value.ToImport(asset);
            while (imp != null)
            {
                string? name = imp.ObjectName?.Value?.Value;
                if (!string.IsNullOrWhiteSpace(name) && name.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase))
                    return name.Trim();
                imp = imp.OuterIndex != null && imp.OuterIndex.IsImport() ? imp.OuterIndex.ToImport(asset) : null;
            }
        }
        return string.Empty;
    }

    private static Dictionary<string, string> BuildItemNameIndex(FTextLocalizationResource? locres)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (locres == null) return map;

        const string prefix = "MarvelItemTable_";
        const string suffix = "_ItemName";

        foreach (var nsEntry in locres.Entries)
        {
            foreach (var kv in nsEntry.Value)
            {
                string k = kv.Key;
                if (k.Length > prefix.Length + suffix.Length &&
                    k.StartsWith(prefix, StringComparison.Ordinal) &&
                    k.EndsWith(suffix, StringComparison.Ordinal))
                {
                    string? val = kv.Value?.LocalizedString;
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        string itemId = k.Substring(prefix.Length, k.Length - prefix.Length - suffix.Length);
                        map.TryAdd(itemId, val.Trim());
                    }
                }
            }
        }
        return map;
    }

    private static T? Field<T>(IEnumerable<PropertyData> properties, string prefix) where T : PropertyData =>
        properties.OfType<T>().FirstOrDefault(p => p.Name.Value?.Value?.StartsWith(prefix, StringComparison.Ordinal) == true);

    private static FTextLocalizationResource? TryLoadLocres(string paksFolder, string aesKey)
    {
        try
        {
            string pak = Path.Combine(paksFolder, LocresPak);
            if (!File.Exists(pak)) return null;

            using var reader = new PakReader(pak, aesKey);
            byte[] bytes = reader.Get(LocresEntry);
            return new FTextLocalizationResource(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static string? Localize(string? tableId, string? key, FTextLocalizationResource? locres)
    {
        if (locres == null || string.IsNullOrEmpty(tableId) || string.IsNullOrEmpty(key))
            return null;

        string ns = tableId[(tableId.LastIndexOf('.') + 1)..];
        return locres.TryGetString(ns, key, out string? text) && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;
    }

    private static string? UsableFallbackName(string? enName) =>
        string.IsNullOrWhiteSpace(enName) || enName.Equals("None", StringComparison.OrdinalIgnoreCase)
            ? null
            : enName.Trim();

    /// <summary>
    /// Formats ALL-CAPS game strings ("THE PUNISHER", "GODDESS OF THUNDER") into clean Title Case
    /// while preserving already mixed-case strings ("Captain America: Brave New World", "MRC Champion (S3)").
    /// </summary>
    public static string FormatDisplayTitle(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length == 0) return trimmed;

        bool hasLower = false;
        bool hasUpper = false;
        foreach (char c in trimmed)
        {
            if (char.IsLower(c)) hasLower = true;
            else if (char.IsUpper(c)) hasUpper = true;
        }

        if (hasUpper && !hasLower)
            return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(trimmed.ToLowerInvariant());

        return trimmed;
    }

    internal static GameCatalogMetadata? TryReadCache()
    {
        try
        {
            string path = CacheFilePath;
            if (!File.Exists(path)) return null;
            var loaded = JsonSerializer.Deserialize<GameCatalogMetadata>(File.ReadAllText(path));
            if (loaded != null)
            {
                // Restore case-insensitive comparers after JSON deserialization
                loaded.NameplateByPackage = new Dictionary<string, string>(loaded.NameplateByPackage, StringComparer.OrdinalIgnoreCase);
                loaded.ItemNamesById = new Dictionary<string, string>(loaded.ItemNamesById, StringComparer.OrdinalIgnoreCase);
                loaded.CompositeGroups = new Dictionary<string, CompositeNameplateGroup>(loaded.CompositeGroups ?? new(), StringComparer.OrdinalIgnoreCase);
                loaded.PackageToCompositeGroup = new Dictionary<string, string>(loaded.PackageToCompositeGroup ?? new(), StringComparer.OrdinalIgnoreCase);
                loaded.NameplateFrames ??= new List<NameplateFrameDescriptor>();
                loaded.StaticBanners ??= new List<UiTextureCatalogEntry>();
                loaded.Sprays ??= new List<UiTextureCatalogEntry>();
                loaded.Emojis ??= new List<UiTextureCatalogEntry>();
                loaded.ChampionIcons ??= new List<UiTextureCatalogEntry>();
            }
            return loaded;
        }
        catch
        {
            return null;
        }
    }

    private static void TryWriteCache(GameCatalogMetadata meta)
    {
        try
        {
            string path = CacheFilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(meta));
        }
        catch
        {
            // Cache write failure is non-fatal
        }
    }
}
