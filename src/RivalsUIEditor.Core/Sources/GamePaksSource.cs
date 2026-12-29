using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Models;
using UAssetAPI.ExportTypes.Texture;
using UAssetAPI.Unversioned;
using UAssetTool.IoStore;
using UAssetTool.Spine;
using UAssetTool.ZenPackage;

namespace RivalsUIEditor.Core.Sources;

/// <summary>
/// Reads Marvel Rivals Spine VX nameplates and their referenced Texture2D assets
/// directly from game IoStore packages (.utoc/.ucas) in Paks/ without extracting to disk.
/// </summary>
public sealed class GamePaksSource : INameplateAssetSource
{
    private readonly string _paksDirectory;
    private readonly string? _usmapPath;
    private readonly string _aesKey;

    private FZenPackageContext? _context;
    private Usmap? _cachedUsmap;
    private GameCatalogMetadata? _catalogMetadata;
    private readonly object _mountLock = new();
    private bool _disposed;
    private readonly object _zenReadLock = new();
    private readonly Dictionary<string, ulong> _pkgPathToId = new(StringComparer.OrdinalIgnoreCase);

    public GameCatalogMetadata? CatalogMetadata => _catalogMetadata;

    public GamePaksSource(string paksDirectory, string? usmapPath, string? aesKey = null)
    {
        _paksDirectory = paksDirectory;
        _usmapPath = usmapPath;
        _aesKey = string.IsNullOrWhiteSpace(aesKey) ? EditorSettings.DefaultAesKey : aesKey;
    }

    public AssetSourceKind Kind => AssetSourceKind.GamePaks;
    public string SourceLabel => $"Game Paks: {_paksDirectory}";
    public string PaksDirectory => _paksDirectory;
    public string? UsmapPath => _usmapPath;
    public FZenPackageContext? MountedContext => _context;
    public Usmap? LoadedUsmap => GetUsmap();

    public ulong? LookupPackageId(string packagePath)
    {
        EnsureMounted(null, CancellationToken.None);
        return ResolveTexturePackageId(packagePath);
    }

    public static string BuildDefaultNameplateIconPackagePath(int heroId) =>
        heroId == 0
            ? "/Game/Marvel/UI/Textures/Item/Nameplate/item_nameplate_30000001"
            : $"/Game/Marvel/UI/Textures/Item/Nameplate/item_nameplate_3{heroId:D4}001";

    private static string? FindHeroIconPackagePathInContext(
        FZenPackageContext context,
        int heroId,
        Func<string, ulong?> resolvePkgId,
        bool exactDefaultOnly = false)
    {
        string primary = BuildDefaultNameplateIconPackagePath(heroId);
        if (resolvePkgId(primary).HasValue)
            return primary;

        if (exactDefaultOnly)
            return null;

        string prefix = heroId == 0
            ? "/Game/Marvel/UI/Textures/Item/Nameplate/item_nameplate_30000"
            : $"/Game/Marvel/UI/Textures/Item/Nameplate/item_nameplate_3{heroId:D4}";

        return context.GetAllPackageEntries()
            .Select(kv => kv.Value)
            .Where(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    public string? TryResolveHeroIconPackagePath(int heroId)
    {
        EnsureMounted(null, CancellationToken.None);
        if (_context == null) return null;
        return FindHeroIconPackagePathInContext(_context, heroId, ResolveTexturePackageId);
    }

    public (bool Success, int Width, int Height, byte[]? RgbaBytes) TryDecodeTextureRgba(
        string packagePath,
        int maxDimension = 256,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureMounted(null, ct);
        if (TryReadVectorDrawing(packagePath, ct) is { } drawing)
        {
            int size = maxDimension > 0 ? maxDimension : VectorSilhouette.CanvasSize;
            return (true, size, size, VectorSilhouette.Render(drawing, size));
        }
        ulong? pkgId = ResolveTexturePackageId(packagePath);
        if (!pkgId.HasValue || _context == null)
            return (false, 0, 0, null);

        lock (_zenReadLock)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var decoded = SpineAssetReader.DecodeTextureFromZen(_context, pkgId.Value, GetUsmap(), maxDimension: maxDimension);
                return decoded.Success && decoded.RgbaBytes != null
                    ? (true, decoded.Width, decoded.Height, decoded.RgbaBytes)
                    : (false, 0, 0, null);
            }
            finally
            {
                _context.EvictPackage(pkgId.Value);
            }
        }
    }

    /// <summary>The data of a T_Vec_* texture that holds a vector drawing. Null for every other texture, also for a T_Vec_* one that is an ordinary picture.</summary>
    public byte[]? TryReadVectorDrawing(string packagePath, CancellationToken ct = default)
    {
        if (!Path.GetFileName(packagePath).StartsWith("T_Vec_", StringComparison.OrdinalIgnoreCase)) return null;
        EnsureMounted(null, ct);
        if (ResolveTexturePackageId(packagePath) is not { } pkgId || _context == null) return null;
        try
        {
            LegacyAssetBundle bundle;
            lock (_zenReadLock)
            {
                try { bundle = SpineAssetReader.ReadZenBundle(_context, pkgId, skipBulkData: false); }
                finally { _context.EvictPackage(pkgId); }
            }
            var texture = SpineAssetReader.LoadUAssetFromBundle(bundle, GetUsmap()).Exports.OfType<TextureExport>().FirstOrDefault();
            byte[]? data = texture?.PlatformData?.Mips.FirstOrDefault()?.BulkData?.Data;
            return VectorSilhouette.IsDrawing(data) ? data : null;
        }
        catch
        {
            return null; // the ordinary decoder has the last word on what it is
        }
    }

    /// <summary>
    /// Fast single-cell flipbook thumbnail decode: reads the Zen bundle once under lock, then
    /// BCn-decodes ONLY the blocks covering cell (cellCol, cellRow) outside the lock in parallel.
    /// </summary>
    public (bool Success, int Width, int Height, byte[]? RgbaBytes) TryDecodeTextureCellRgba(
        string packagePath,
        int gridCols,
        int gridRows,
        int cellCol = 0,
        int cellRow = 0,
        int maxCellDimension = 200,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureMounted(null, ct);
        ulong? pkgId = ResolveTexturePackageId(packagePath);
        if (!pkgId.HasValue || _context == null)
            return (false, 0, 0, null);

        LegacyAssetBundle bundle;
        lock (_zenReadLock)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                bundle = SpineAssetReader.ReadZenBundle(_context, pkgId.Value, skipBulkData: false);
            }
            finally
            {
                _context.EvictPackage(pkgId.Value);
            }
        }

        ct.ThrowIfCancellationRequested();
        var decoded = SpineAssetReader.DecodeTextureCellFromBundle(
            bundle, gridCols, gridRows, cellCol, cellRow, maxCellDimension, GetUsmap());
        return decoded.Success && decoded.RgbaBytes != null
            ? (true, decoded.Width, decoded.Height, decoded.RgbaBytes)
            : (false, 0, 0, null);
    }

    /// <summary>
    /// Decodes a single Texture2D from a specific IoStore container (e.g. pakchunkCommon-Windows.utoc)
    /// using a short-lived FZenPackageContext so non-UI pakchunks are never permanently kept in memory.
    /// Checks already-mounted containers first so Patch_*_P overrides always take precedence.
    /// </summary>
    public (bool Success, int Width, int Height, byte[]? RgbaBytes) TryDecodeTextureFromContainer(
        string packagePath,
        string containerFileName,
        int maxDimension = 0,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var mounted = TryDecodeTextureRgba(packagePath, maxDimension, ct);
        if (mounted.Success)
            return mounted;

        if (_context == null || string.IsNullOrWhiteSpace(containerFileName) || !Directory.Exists(_paksDirectory))
            return (false, 0, 0, null);

        string utocPath = Path.Combine(_paksDirectory, containerFileName);
        if (!File.Exists(utocPath))
            return (false, 0, 0, null);

        try
        {
            ct.ThrowIfCancellationRequested();
            using var tempCtx = new FZenPackageContext();
            tempCtx.SetAesKey(_aesKey);
            tempCtx.SetScriptObjects(_context.ScriptObjects);
            tempCtx.LoadContainer(utocPath);

            ulong pkgId = UAssetTool.ZenPackage.FPackageId.FromName(packagePath);
            if (!tempCtx.HasPackage(pkgId))
            {
                ulong? found = tempCtx.FindPackageIdByPath(packagePath);
                if (!found.HasValue)
                    return (false, 0, 0, null);
                pkgId = found.Value;
            }

            var decoded = SpineAssetReader.DecodeTextureFromZen(tempCtx, pkgId, GetUsmap(), maxDimension: maxDimension);
            return decoded.Success && decoded.RgbaBytes != null && decoded.Width > 0 && decoded.Height > 0
                ? (true, decoded.Width, decoded.Height, decoded.RgbaBytes)
                : (false, 0, 0, null);
        }
        catch
        {
            return (false, 0, 0, null);
        }
    }

    /// <summary>
    /// Returns seasonal nameplate frame definitions parsed from MarvelNameplateFrameTable.
    /// </summary>
    public IReadOnlyList<NameplateFrameDescriptor> GetNameplateFrames(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_catalogMetadata != null && _catalogMetadata.NameplateFrames.Count > 0)
            return _catalogMetadata.NameplateFrames;

        EnsureMounted(null, ct);
        if (_context == null) return Array.Empty<NameplateFrameDescriptor>();

        var frames = GameCatalogMetadataService.ParseNameplateFrameTableStandalone(
            _context, GetUsmap(), _catalogMetadata?.ItemNamesById);
        if (_catalogMetadata != null && frames.Count > 0)
            _catalogMetadata.NameplateFrames = frames;
        return frames;
    }

    /// <summary>
    /// Loads a Spine RigDocument directly by its skeleton and atlas package paths (used for dynamic nameplate frames).
    /// </summary>
    public async Task<RigDocument?> TryLoadSpineDocumentByPathsAsync(
        string skeletonPackagePath,
        string atlasPackagePath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(skeletonPackagePath) || string.IsNullOrWhiteSpace(atlasPackagePath))
            return null;

        ulong? skelId = LookupPackageId(skeletonPackagePath);
        ulong? atlasId = LookupPackageId(atlasPackagePath);
        if (!skelId.HasValue || !atlasId.HasValue)
            return null;

        var entry = new NameplateCatalogEntry
        {
            Id = skeletonPackagePath,
            DisplayName = Path.GetFileName(skeletonPackagePath),
            Category = "Frame",
            SourceKind = AssetSourceKind.GamePaks,
            SkeletonPath = skeletonPackagePath,
            AtlasPath = atlasPackagePath,
            SkeletonPackageId = skelId.Value,
            AtlasPackageId = atlasId.Value
        };

        try
        {
            return await LoadNameplateAsync(entry, maxTextureDimension: 0, ct);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Extracts raw TTF/OTF font bytes for a UE FontFace asset (e.g. /Game/Marvel/Font/Font_New/FONT_Refrigerator_Deluxe_Bold)
    /// from either game .pak archives (.ufont/.ttf/.otf) or Zen package bulk/inline data.
    /// </summary>
    public byte[]? TryExtractFontBytes(string fontPackagePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(fontPackagePath)) return null;
        ct.ThrowIfCancellationRequested();

        string fileStem = Path.GetFileName(fontPackagePath.Trim().TrimEnd('/'));
        if (string.IsNullOrWhiteSpace(fileStem)) return null;

        // 1. Check .pak archives for a cooked .ufont / .ttf / .otf file (fast, avoids full IoStore scan)
        if (Directory.Exists(_paksDirectory))
        {
            var pakCandidates = Directory.GetFiles(_paksDirectory, "*.pak", SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => Path.GetFileName(f).Contains("UI", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => Path.GetFileName(f).StartsWith("pakchunk0", StringComparison.OrdinalIgnoreCase))
                .ThenBy(f => new FileInfo(f).Length)
                .ToList();

            foreach (var pakPath in pakCandidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (new FileInfo(pakPath).Length < 1024) continue;
                    using var pak = new PakReader(pakPath, _aesKey);
                    string? match = pak.Files.FirstOrDefault(f =>
                        (f.EndsWith(".ufont", StringComparison.OrdinalIgnoreCase) ||
                         f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ||
                         f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase)) &&
                        Path.GetFileNameWithoutExtension(f).Equals(fileStem, StringComparison.OrdinalIgnoreCase));

                    // Also try matching without leading "FONT_" prefix (UE FontFace asset name vs source .ufont filename)
                    if (match == null && fileStem.StartsWith("FONT_", StringComparison.OrdinalIgnoreCase))
                    {
                        string noPrefix = fileStem["FONT_".Length..];
                        match = pak.Files.FirstOrDefault(f =>
                            (f.EndsWith(".ufont", StringComparison.OrdinalIgnoreCase) ||
                             f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ||
                             f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase)) &&
                            Path.GetFileNameWithoutExtension(f).Contains(noPrefix, StringComparison.OrdinalIgnoreCase));
                    }

                    if (match != null)
                    {
                        byte[] bytes = pak.Get(match);
                        if (LooksLikeOpenTypeFont(bytes))
                            return bytes;
                    }
                }
                catch
                {
                    // Ignore unreadable pak files
                }
            }
        }

        // 2. Fall back to Zen package bulk data / inline UFontFace payload
        try
        {
            ulong? pkgId = LookupPackageId(fontPackagePath);
            if (!pkgId.HasValue || _context == null) return null;

            try
            {
                byte[]? bulk = _context.ReadBulkData(pkgId.Value)
                    ?? _context.ReadOptionalBulkData(pkgId.Value)
                    ?? _context.ReadMemoryMappedBulkData(pkgId.Value);
                if (bulk != null && LooksLikeOpenTypeFont(bulk))
                    return bulk;

                // Some cooked UFontFace assets store font bytes inline in the export payload
                var cached = _context.GetCachedPackage(pkgId.Value);
                if (cached?.RawData != null && cached.RawData.Length > 64)
                {
                    byte[]? sliced = TryExtractEmbeddedOpenType(cached.RawData);
                    if (sliced != null)
                        return sliced;
                }
            }
            finally
            {
                _context.EvictPackage(pkgId.Value);
            }
        }
        catch
        {
            // Fall back to system typeface
        }

        return null;
    }

    private static bool LooksLikeOpenTypeFont(byte[]? data)
    {
        if (data == null || data.Length < 16) return false;
        // TrueType: 00 01 00 00 or 'true' (74 72 75 65); OpenType CFF: 'OTTO' (4F 54 54 4F); TTC: 'ttcf'
        return (data[0] == 0x00 && data[1] == 0x01 && data[2] == 0x00 && data[3] == 0x00) ||
               (data[0] == (byte)'O' && data[1] == (byte)'T' && data[2] == (byte)'T' && data[3] == (byte)'O') ||
               (data[0] == (byte)'t' && data[1] == (byte)'r' && data[2] == (byte)'u' && data[3] == (byte)'e') ||
               (data[0] == (byte)'t' && data[1] == (byte)'t' && data[2] == (byte)'c' && data[3] == (byte)'f');
    }

    private static byte[]? TryExtractEmbeddedOpenType(byte[] raw)
    {
        for (int i = 0; i <= raw.Length - 16; i++)
        {
            bool isSfnt =
                (raw[i] == 0x00 && raw[i + 1] == 0x01 && raw[i + 2] == 0x00 && raw[i + 3] == 0x00) ||
                (raw[i] == (byte)'O' && raw[i + 1] == (byte)'T' && raw[i + 2] == (byte)'T' && raw[i + 3] == (byte)'O');
            if (!isSfnt) continue;

            int numTables = (raw[i + 4] << 8) | raw[i + 5];
            if (numTables < 6 || numTables > 64) continue;
            if (i + 12 + numTables * 16 > raw.Length) continue;

            // Validate table directory tags look like ASCII sfnt tags and compute total font length
            int maxEnd = 12 + numTables * 16;
            bool valid = true;
            for (int t = 0; t < numTables; t++)
            {
                int off = i + 12 + t * 16;
                for (int c = 0; c < 4; c++)
                {
                    byte b = raw[off + c];
                    if (b < 0x20 || b > 0x7E) { valid = false; break; }
                }
                if (!valid) break;
                uint tblOffset = (uint)((raw[off + 8] << 24) | (raw[off + 9] << 16) | (raw[off + 10] << 8) | raw[off + 11]);
                uint tblLen = (uint)((raw[off + 12] << 24) | (raw[off + 13] << 16) | (raw[off + 14] << 8) | raw[off + 15]);
                long tblEnd = (long)tblOffset + tblLen;
                if (tblEnd <= 0 || i + tblEnd > raw.Length) { valid = false; break; }
                if (tblEnd > maxEnd) maxEnd = (int)tblEnd;
            }

            if (valid && maxEnd > 1024)
            {
                var result = new byte[maxEnd];
                Buffer.BlockCopy(raw, i, result, 0, maxEnd);
                return result;
            }
        }
        return null;
    }

    /// <summary>
    /// Decodes hero nameplate icons without permanently mounting all non-UI game pakchunks
    /// into the main FZenPackageContext (avoiding ~2.2 GB of permanent TOC/index bloat).
    /// </summary>
    public void DecodeHeroIconsBatch(
        IReadOnlyList<(string Key, int HeroId)> items,
        int maxDimension,
        Action<string, int, int, byte[]> onDecoded,
        CancellationToken ct = default)
    {
        if (items.Count == 0) return;
        EnsureMounted(null, ct);
        if (_context == null) return;

        var usmap = GetUsmap();

        foreach (var (key, heroId) in items)
        {
            ct.ThrowIfCancellationRequested();
            string? pkgPath = FindHeroIconPackagePathInContext(_context, heroId, ResolveTexturePackageId, exactDefaultOnly: false);
            ulong? pkgId = pkgPath != null ? ResolveTexturePackageId(pkgPath) : null;
            if (!pkgId.HasValue) continue;

            lock (_zenReadLock)
            {
                try
                {
                    var decoded = SpineAssetReader.DecodeTextureFromZen(_context, pkgId.Value, usmap, maxDimension: maxDimension);
                    if (decoded.Success && decoded.RgbaBytes != null && decoded.Width > 0 && decoded.Height > 0)
                        onDecoded(key, decoded.Width, decoded.Height, decoded.RgbaBytes);
                }
                finally
                {
                    _context.EvictPackage(pkgId.Value);
                }
            }
        }
    }

    /// <summary>
    /// Lightweight metadata-only resolution of a donor game Spine asset (no texture decoding).
    /// Used to retarget a template or edited rig onto any chosen in-game nameplate package on UAsset export.
    /// </summary>
    public (UeBundleMetadata Metadata, IReadOnlyList<string> DonorAtlasPageNames) ResolveTargetPackageMetadata(
        NameplateCatalogEntry entry,
        CancellationToken ct = default)
    {
        EnsureMounted(null, ct);
        if (_context == null)
            throw new InvalidOperationException("Game Paks context is not mounted.");
        if (entry.SkeletonPackageId == 0)
            throw new InvalidDataException($"Target asset '{entry.DisplayName}' has no valid skeleton package ID.");

        var usmap = GetUsmap();
        var skelUAsset = SpineAssetReader.LoadUAssetFromZen(_context, entry.SkeletonPackageId, usmap, skipBulkData: true);
        var skelInfo = SpineAssetReader.ExtractSkeletonData(skelUAsset, entry.SkeletonPath);

        var meta = new UeBundleMetadata
        {
            SourceKind = "GamePaks",
            DisplayName = entry.DisplayName,
            Category = entry.Category,
            SkeletonClass = skelInfo.ClassName,
            SkeletonName = skelInfo.ExportName,
            SkeletonPackage = entry.SkeletonPath,
            SkeletonFlags = skelInfo.ObjectFlags,
            SkeletonDataFileName = skelInfo.SkeletonDataFileName,
            SkeletonDataFormat = skelInfo.SkeletonDataFormat,
            SkeletonPackageId = entry.SkeletonPackageId,
            AtlasPackageId = entry.AtlasPackageId
        };

        var donorPageNames = new List<string>();
        if (entry.AtlasPackageId != 0)
        {
            var atlasUAsset = SpineAssetReader.LoadUAssetFromZen(_context, entry.AtlasPackageId, usmap, skipBulkData: true);
            var atlasInfo = SpineAssetReader.ExtractAtlasData(atlasUAsset, entry.AtlasPath);

            meta.AtlasClass = atlasInfo.ClassName;
            meta.AtlasName = atlasInfo.ExportName;
            meta.AtlasPackage = entry.AtlasPath;
            meta.AtlasFlags = atlasInfo.ObjectFlags;
            meta.AtlasFileName = atlasInfo.AtlasFileName;

            var donorAtlas = AtlasTextCodec.Parse(atlasInfo.RawData);
            foreach (var p in donorAtlas.Pages)
                donorPageNames.Add(p.Name);

            foreach (var texRef in atlasInfo.AtlasPages)
            {
                meta.AtlasPages.Add(new UeAtlasPageReference
                {
                    ObjectName = texRef.ObjectName,
                    PackagePath = texRef.PackagePath,
                    ObjectPath = texRef.ObjectPath
                });
            }
        }

        return (meta, donorPageNames);
    }

    public Task<IReadOnlyList<NameplateCatalogEntry>> DiscoverAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<NameplateCatalogEntry>>(() =>
        {
            EnsureMounted(progress, ct);
            if (_context == null) return Array.Empty<NameplateCatalogEntry>();

            var catalogMeta = GameCatalogMetadataService.LoadOrBuild(
                _context,
                GetUsmap(),
                _paksDirectory,
                _aesKey,
                progress);
            _catalogMetadata = catalogMeta;
            catalogMeta.VectorTextures = _context.GetAllPackageEntries()
                .Select(kv => GameCatalogMetadataService.VectorEntryFor(kv.Value, catalogMeta.Heroes))
                .OfType<UiTextureCatalogEntry>().ToList();

            progress?.Report("Indexing Spine assets & matching game table names...");
            var entries = new List<NameplateCatalogEntry>();

            // Collect all Spine *_Atlas packages and sibling Textures/ packages for O(1) content fingerprinting
            var atlasPackages = new List<(ulong Id, string Path)>();
            var texturesByParentDir = new Dictionary<string, List<(ulong Id, string Path)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in _context.GetAllPackageEntries())
            {
                ct.ThrowIfCancellationRequested();
                string p = kvp.Value;
                if (p.EndsWith("_Atlas", StringComparison.OrdinalIgnoreCase) &&
                    (p.Contains("/SpineAnimation/", StringComparison.OrdinalIgnoreCase) ||
                     Path.GetFileName(p).StartsWith("SP_", StringComparison.OrdinalIgnoreCase)))
                {
                    atlasPackages.Add((kvp.Key, p));
                }
                else
                {
                    int texMarker = p.IndexOf("/Textures/", StringComparison.OrdinalIgnoreCase);
                    if (texMarker > 0 && p.Contains("/SpineAnimation/", StringComparison.OrdinalIgnoreCase))
                    {
                        string parentDir = p[..texMarker];
                        if (!texturesByParentDir.TryGetValue(parentDir, out var list))
                        {
                            list = new List<(ulong, string)>(2);
                            texturesByParentDir[parentDir] = list;
                        }
                        list.Add((kvp.Key, p));
                    }
                }
            }

            foreach (var (atlasId, atlasPath) in atlasPackages)
            {
                ct.ThrowIfCancellationRequested();
                int lastSlash = atlasPath.LastIndexOf('/');
                if (lastSlash < 0) continue;
                string dirPath = atlasPath[..lastSlash];
                if (dirPath.EndsWith("/Textures", StringComparison.OrdinalIgnoreCase)) continue;

                string atlasName = atlasPath[(lastSlash + 1)..];
                string baseName = atlasName[..^"_Atlas".Length];

                if (!TryFindSkeletonPackage(dirPath, baseName, out ulong skelId, out string skelPath))
                    continue;

                var info = ClassifyAndNameAsset(dirPath, skelPath, baseName, catalogMeta);
                var quality = ResolveAssetQuality(dirPath, skelPath, baseName, catalogMeta);
                var compGroup = catalogMeta.TryGetCompositeGroupForPackage(skelPath, out string? compRole);
                string displayName = info.DisplayName;
                if (compGroup != null && !string.IsNullOrEmpty(compRole))
                {
                    if (!displayName.Contains(compRole, StringComparison.OrdinalIgnoreCase))
                        displayName = $"{displayName} ({compRole})";
                }

                // Per-asset content fingerprint from IoStore TOC (container + offset + length) for smart patch-aware caching
                var fpBuilder = new System.Text.StringBuilder(96);
                fpBuilder.Append(_context.GetPackageFingerprint(skelId));
                fpBuilder.Append('|');
                fpBuilder.Append(_context.GetPackageFingerprint(atlasId));
                if (texturesByParentDir.TryGetValue(dirPath, out var texList))
                {
                    texList.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
                    foreach (var (tid, _) in texList)
                    {
                        fpBuilder.Append('|');
                        fpBuilder.Append(_context.GetPackageFingerprint(tid));
                    }
                }

                entries.Add(new NameplateCatalogEntry
                {
                    Id = skelPath,
                    DisplayName = displayName,
                    AssetId = baseName,
                    HeroName = info.HeroName,
                    AssetType = info.AssetType,
                    Subtitle = info.Subtitle,
                    Category = info.Category,
                    SubGroup = info.SubGroup,
                    SkeletonPath = skelPath,
                    AtlasPath = atlasPath,
                    SkeletonPackageId = skelId,
                    AtlasPackageId = atlasId,
                    SourceKind = AssetSourceKind.GamePaks,
                    Quality = quality,
                    CompositeGroupId = compGroup?.GroupId,
                    CompositeLayerRole = compRole,
                    CacheFingerprint = fpBuilder.ToString()
                });
            }

            entries.Sort((a, b) =>
            {
                int cmp = CompareCategoryOrder(a.Category, b.Category);
                if (cmp != 0) return cmp;
                cmp = string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
                return cmp != 0 ? cmp : string.Compare(a.AssetId, b.AssetId, StringComparison.OrdinalIgnoreCase);
            });

            progress?.Report($"Indexed {entries.Count} Spine assets ({catalogMeta.Heroes.Count} heroes, {catalogMeta.Skins.Count} skins loaded).");
            return entries;
        }, ct);
    }

    public Task<RigDocument> LoadNameplateAsync(NameplateCatalogEntry entry, int maxTextureDimension = 0, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            EnsureMounted(null, ct);
            if (_context == null)
                throw new InvalidOperationException("Game Paks context is not mounted.");

            var usmap = GetUsmap();

            try
            {
                // 1. Load Rig Data Asset from Zen package in memory
                var skelUAsset = SpineAssetReader.LoadUAssetFromZen(_context, entry.SkeletonPackageId, usmap, skipBulkData: true);
                var skelInfo = SpineAssetReader.ExtractSkeletonData(skelUAsset, entry.SkeletonPath);
                if (skelInfo.RawData.Length == 0)
                    throw new InvalidDataException($"Package '{entry.SkeletonPath}' has empty rawData (verify Usmap mappings).");

                var rig = SkelCodecDispatcher.Read(skelInfo.RawData, skelInfo.SkeletonDataFileName, skeletonDataFormat: skelInfo.SkeletonDataFormat);
                var meta = new UeBundleMetadata
                {
                    SourceKind = "GamePaks",
                    DisplayName = entry.DisplayName,
                    Category = entry.Category,
                    SkeletonClass = skelInfo.ClassName,
                    SkeletonName = skelInfo.ExportName,
                    SkeletonPackage = entry.SkeletonPath,
                    SkeletonFlags = skelInfo.ObjectFlags,
                    SkeletonDataFileName = skelInfo.SkeletonDataFileName,
                    SkeletonDataFormat = skelInfo.SkeletonDataFormat,
                    SkeletonPackageId = entry.SkeletonPackageId,
                    AtlasPackageId = entry.AtlasPackageId
                };
                rig.UeMetadata = meta;

                // 2. Load Atlas Asset from Zen package in memory
                if (entry.AtlasPackageId != 0)
                {
                    var atlasUAsset = SpineAssetReader.LoadUAssetFromZen(_context, entry.AtlasPackageId, usmap, skipBulkData: true);
                    var atlasInfo = SpineAssetReader.ExtractAtlasData(atlasUAsset, entry.AtlasPath);

                    meta.AtlasClass = atlasInfo.ClassName;
                    meta.AtlasName = atlasInfo.ExportName;
                    meta.AtlasPackage = entry.AtlasPath;
                    meta.AtlasFlags = atlasInfo.ObjectFlags;
                    meta.AtlasFileName = atlasInfo.AtlasFileName;

                    var atlas = AtlasTextCodec.Parse(atlasInfo.RawData);

                    // 3. Resolve & decode all referenced Texture2D packages from atlasPages!
                    for (int i = 0; i < atlasInfo.AtlasPages.Count; i++)
                    {
                        var texRef = atlasInfo.AtlasPages[i];
                        meta.AtlasPages.Add(new UeAtlasPageReference
                        {
                            ObjectName = texRef.ObjectName,
                            PackagePath = texRef.PackagePath,
                            ObjectPath = texRef.ObjectPath
                        });

                        if (i < atlas.Pages.Count)
                        {
                            var page = atlas.Pages[i];
                            page.TextureObjectName = texRef.ObjectName;
                            page.TexturePackagePath = texRef.PackagePath;
                            page.TextureObjectPath = texRef.ObjectPath;

                            ulong? texPkgId = ResolveTexturePackageId(texRef.PackagePath);

                            if (texPkgId.HasValue)
                            {
                                try
                                {
                                    var decoded = SpineAssetReader.DecodeTextureFromZen(_context, texPkgId.Value, usmap, maxDimension: maxTextureDimension);
                                    if (decoded.Success && decoded.RgbaBytes != null)
                                    {
                                        page.PhysicalWidth = decoded.Width;
                                        page.PhysicalHeight = decoded.Height;
                                        page.PixelFormat = decoded.PixelFormat ?? string.Empty;
                                        page.RgbaBytes = decoded.RgbaBytes;
                                    }
                                    else
                                    {
                                        page.TextureLoadError = decoded.ErrorMessage ?? "Texture decode failed.";
                                    }
                                }
                                finally
                                {
                                    // Always evict raw Texture2D Zen package bytes after decoding to prevent multi-GB cache bloat
                                    _context.EvictPackage(texPkgId.Value);
                                }
                            }
                            else
                            {
                                page.TextureLoadError = $"Referenced texture package not found in Paks: {texRef.PackagePath}";
                            }
                        }
                    }

                    rig.Atlas = atlas;
                    rig.BindAtlasRegions();
                }

                return rig;
            }
            finally
            {
                if (maxTextureDimension > 0)
                {
                    if (entry.SkeletonPackageId != 0) _context.EvictPackage(entry.SkeletonPackageId);
                    if (entry.AtlasPackageId != 0) _context.EvictPackage(entry.AtlasPackageId);
                }
            }
        }, ct);
    }

    private void EnsureMounted(IProgress<string>? progress, CancellationToken ct)
    {
        lock (_mountLock)
        {
            if (_context != null || _disposed)
                return;

            if (!Directory.Exists(_paksDirectory))
                throw new DirectoryNotFoundException($"Game Paks directory not found: {_paksDirectory}");

            EditorSettings.EnsureOodleAvailable(_paksDirectory);
            OodleCompression.Initialize();

            _context = new FZenPackageContext();
            _context.SetAesKey(_aesKey);

            var toLoad = Directory.GetFiles(_paksDirectory, "*.utoc", SearchOption.TopDirectoryOnly)
                .Where(f => IsUiAssetContainer(Path.GetFileName(f)))
                .OrderBy(f => GetContainerLoadPriority(Path.GetFileName(f)))
                .ThenBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Preload Usmap concurrently with parallel container mounting so first asset open is instant
            Task<Usmap?>? usmapPreloadTask = null;
            if (_cachedUsmap == null && !string.IsNullOrEmpty(_usmapPath) && File.Exists(_usmapPath))
            {
                string pathCopy = _usmapPath;
                usmapPreloadTask = Task.Run<Usmap?>(() =>
                {
                    try { return new Usmap(pathCopy); }
                    catch { return null; }
                });
            }

            progress?.Report("Mounting game archives...");
            _context.LoadContainersParallel(toLoad, skipExisting: false);

            if (_context.ScriptObjects == null)
            {
                progress?.Report("Loading global ScriptObjects...");
                for (int i = 0; i < _context.ContainerCount; i++)
                {
                    _context.LoadScriptObjectsFromContainer(i);
                    if (_context.ScriptObjects != null) break;
                }
            }

            if (usmapPreloadTask != null)
            {
                _cachedUsmap ??= usmapPreloadTask.GetAwaiter().GetResult();
            }

            // Rebuild fast path->PackageId lookup table
            _pkgPathToId.Clear();
            foreach (var kvp in _context.GetAllPackageEntries())
                _pkgPathToId[kvp.Value] = kvp.Key;
        }
    }

    private Usmap? GetUsmap()
    {
        if (_cachedUsmap != null) return _cachedUsmap;
        lock (_mountLock)
        {
            if (_cachedUsmap == null && !string.IsNullOrEmpty(_usmapPath) && File.Exists(_usmapPath))
                _cachedUsmap = new Usmap(_usmapPath);
            return _cachedUsmap;
        }
    }

    private bool TryFindSkeletonPackage(string dirPath, string baseName, out ulong pkgId, out string pkgPath)
    {
        string[] candidates =
        {
            $"{dirPath}/{baseName}",
            $"{dirPath}/{baseName}_Data",
            $"{dirPath}/{baseName}_SkeletonData"
        };
        foreach (string c in candidates)
        {
            if (_pkgPathToId.TryGetValue(c, out pkgId))
            {
                pkgPath = c;
                return true;
            }
        }
        pkgId = 0;
        pkgPath = string.Empty;
        return false;
    }

    private ulong? ResolveTexturePackageId(string packagePath)
    {
        if (string.IsNullOrEmpty(packagePath)) return null;
        if (_pkgPathToId.TryGetValue(packagePath, out ulong id))
            return id;

        ulong computed = UAssetTool.ZenPackage.FPackageId.FromName(packagePath);
        if (_context != null && _context.HasPackage(computed))
            return computed;

        return _context?.FindPackageIdByPath(packagePath);
    }

    /// <summary>
    /// Containers that hold UI Spine assets, DataTables, patches, and UI textures (pakchunkUI + pakchunkHQ).
    /// Excludes non-UI game paks (Character, Map1..N, Env, Wwise, Movies, ShaderAsset, Common, VFX).
    /// </summary>
    public static bool IsUiAssetContainer(string fileName)
    {
        return fileName.Equals("global.utoc", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("pakchunk0-Windows.utoc", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("pakchunkUI", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("pakchunkHQ", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("Patch_", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith("_P.utoc", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetContainerLoadPriority(string fileName)
    {
        if (fileName.Equals("global.utoc", StringComparison.OrdinalIgnoreCase)) return 0;
        if (fileName.StartsWith("Patch_", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith("_P.utoc", StringComparison.OrdinalIgnoreCase)) return 2;
        return 1;
    }

    public static int GetCategorySortPriority(string category)
    {
        if (string.Equals(category, "Common", StringComparison.OrdinalIgnoreCase)) return 1;
        if (string.Equals(category, "Activity", StringComparison.OrdinalIgnoreCase)) return 2;
        if (string.Equals(category, "System", StringComparison.OrdinalIgnoreCase)) return 3;
        if (string.Equals(category, "Mall", StringComparison.OrdinalIgnoreCase)) return 4;
        if (string.Equals(category, "Mood", StringComparison.OrdinalIgnoreCase)) return 5;
        if (string.Equals(category, "Pendant", StringComparison.OrdinalIgnoreCase)) return 6;
        if (category.StartsWith("Hero ", StringComparison.OrdinalIgnoreCase)) return 20;
        return 10; // Named playable heroes alphabetically in between
    }

    public static int CompareCategoryOrder(string a, string b)
    {
        int pa = GetCategorySortPriority(a);
        int pb = GetCategorySortPriority(b);
        return pa != pb ? pa.CompareTo(pb) : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Regex SevenDigitIdRegex = new(@"(?<!\d)(\d{7})(?!\d)", RegexOptions.Compiled);
    private static readonly Regex TenDigitPendantRegex = new(@"(?<!\d)(38(\d{4})\d{4})(?!\d)", RegexOptions.Compiled);
    private static readonly Regex EightDigitItemRegex = new(@"(?<!\d)(3\d{7})(?!\d)", RegexOptions.Compiled);

    private readonly record struct ClassifiedAsset(string Category, string AssetType, string SubGroup, string DisplayName, string HeroName, string Subtitle);

    private static ItemQuality ResolveAssetQuality(
        string dirPath,
        string skelPath,
        string baseName,
        GameCatalogMetadata meta)
    {
        var q = meta.TryGetQualityByPackage(skelPath);
        if (q != ItemQuality.None) return q;

        // 1. 10-digit pendant/accessory ID (e.g. 3810140001 -> Slot_03810140001)
        foreach (string candidate in new[] { baseName, dirPath })
        {
            var m10 = TenDigitPendantRegex.Match(candidate);
            if (m10.Success)
            {
                q = meta.TryGetQualityByItemId(m10.Groups[1].Value);
                if (q != ItemQuality.None) return q;
            }
        }

        // 2. 8-digit item ID (e.g. 30000008, 31015210)
        foreach (string candidate in new[] { baseName, dirPath })
        {
            var m8 = EightDigitItemRegex.Match(candidate);
            if (m8.Success)
            {
                q = meta.TryGetQualityByItemId(m8.Groups[1].Value);
                if (q != ItemQuality.None) return q;
            }
        }

        // 3. 7-digit nameplate/skin/frame ID (try "3" + 7 digits first for nameplate, then exact/trimmed for frame/skin)
        foreach (string candidate in new[] { baseName, dirPath })
        {
            var m7 = SevenDigitIdRegex.Match(candidate);
            if (m7.Success)
            {
                string seven = m7.Groups[1].Value;
                q = meta.TryGetQualityByItemId("3" + seven);
                if (q != ItemQuality.None) return q;
                q = meta.TryGetQualityByItemId(seven);
                if (q != ItemQuality.None) return q;
            }
        }

        return ItemQuality.None;
    }

    /// <summary>True for assets the game shows on a nameplate, not for emotes, pendants, shop art and event scenes. A file without a game path counts as a nameplate.</summary>
    public static bool IsNameplate(UeBundleMetadata? meta)
    {
        string path = meta?.SkeletonPackage ?? string.Empty;
        int slash = path.LastIndexOf('/');
        if (slash < 0 || path.Contains("/SpineAnimation/Custom/", StringComparison.OrdinalIgnoreCase)) return true; // Custom: made here from the template
        string name = path[(slash + 1)..];
        string type = ClassifyAndNameAsset(path[..slash], path, name, new GameCatalogMetadata()).AssetType;
        return type == "Nameplates" || type == "Activity" && EightDigitItemRegex.IsMatch(name); // an event can bring its own nameplate, named by item number
    }

    private static ClassifiedAsset ClassifyAndNameAsset(
        string dirPath,
        string skelPath,
        string baseName,
        GameCatalogMetadata meta)
    {
        // 1. Dedicated Activity category: /Game/Marvel/UI/Activity/...
        if (dirPath.Contains("/Activity/", StringComparison.OrdinalIgnoreCase))
        {
            string actSub = ExtractSegmentAfter(dirPath, "/Activity/");
            string? resolved = meta.TryGetNameplateName(skelPath) ?? TryResolveItemByEmbeddedId(baseName, meta);
            string display = resolved ?? CleanReadableFileName(baseName);
            string sub = string.IsNullOrEmpty(actSub) ? $"Activity · {baseName}" : $"Activity {actSub} · {baseName}";
            return new ClassifiedAsset("Activity", "Activity", actSub, display, string.Empty, sub);
        }

        // 2. Environment / Lobby props -> System category
        if (dirPath.Contains("/Environment/", StringComparison.OrdinalIgnoreCase) ||
            dirPath.Contains("/System/", StringComparison.OrdinalIgnoreCase))
        {
            string sysSub = dirPath.Contains("/Lobby/", StringComparison.OrdinalIgnoreCase) ? "Lobby" : "Environment";
            return new ClassifiedAsset("System", "System", sysSub, CleanReadableFileName(baseName), string.Empty, $"System · {sysSub} · {baseName}");
        }

        // 3. Standard /SpineAnimation/<first>/... hierarchy
        const string marker = "/SpineAnimation/";
        int idx = dirPath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            string rest = dirPath[(idx + marker.Length)..];
            string[] parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0)
            {
                string first = parts[0];
                string second = parts.Length > 1 ? parts[1] : string.Empty;

                // 3a. Common nameplates: /SpineAnimation/0000/... or /SpineAnimation/Common/...
                if (first == "0000" || first.Equals("Common", StringComparison.OrdinalIgnoreCase))
                {
                    string? resolved = meta.TryGetNameplateName(skelPath)
                        ?? TryResolveCommonNameplate(second, baseName, meta);
                    string display = resolved ?? baseName;
                    return new ClassifiedAsset("Common", "Nameplates", second, display, string.Empty, $"Common · {baseName}");
                }

                // 3b. System UI Spines: NameplateFrame, League
                if (first.Equals("NameplateFrame", StringComparison.OrdinalIgnoreCase) ||
                    first.Equals("League", StringComparison.OrdinalIgnoreCase))
                {
                    string? resolved = meta.TryGetNameplateName(skelPath) ?? TryResolveItemByEmbeddedId(baseName, meta);
                    string display = resolved ?? CleanReadableFileName(baseName);
                    return new ClassifiedAsset("System", "System", first, display, string.Empty, $"System · {first} · {baseName}");
                }

                // 3c. Hero Nameplates: /SpineAnimation/<4-digit HeroID>/<SkinID>/...
                if (first.Length == 4 && first.All(char.IsDigit) &&
                    int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out int heroId))
                {
                    string? heroName = meta.TryGetHeroName(heroId);
                    string category = heroName ?? $"Hero {first}";
                    string? resolved = meta.TryGetNameplateName(skelPath)
                        ?? TryResolveSkinOrNameplateById(second, baseName, meta);
                    string display = resolved ?? baseName;
                    return new ClassifiedAsset(category, "Nameplates", second, display, heroName ?? string.Empty, $"{category} · {baseName}");
                }

                // 3d. Mall (Store showcase Spines): /SpineAnimation/Mall/<HeroID>/<SkinID>/...
                if (first.Equals("Mall", StringComparison.OrdinalIgnoreCase))
                {
                    string heroName = TryResolveHeroFromSegment(second, meta) ?? string.Empty;
                    string? skinName = TryResolveSkinOrNameplateById(parts.Length > 2 ? parts[2] : string.Empty, baseName, meta);
                    string display = skinName ?? baseName;
                    string sub = string.IsNullOrEmpty(heroName) ? $"Mall · {baseName}" : $"Mall · {heroName} · {baseName}";
                    return new ClassifiedAsset("Mall", "Mall", heroName, display, heroName, sub);
                }

                // 3e. Mood icons: /SpineAnimation/Mood/<HeroID>/...
                if (first.Equals("Mood", StringComparison.OrdinalIgnoreCase))
                {
                    string? heroName = TryResolveHeroFromSegment(second, meta);
                    if (string.IsNullOrEmpty(heroName) && (string.IsNullOrEmpty(second) || !second.All(char.IsDigit)))
                        return new ClassifiedAsset("Common", "Moods", "Mood", CleanReadableFileName(baseName), string.Empty, $"Common · Mood · {baseName}");

                    string sub = string.IsNullOrEmpty(heroName) ? $"Mood · {baseName}" : $"Mood · {heroName} · {baseName}";
                    return new ClassifiedAsset("Mood", "Moods", heroName ?? second, CleanReadableFileName(baseName), heroName ?? string.Empty, sub);
                }

                // 3f. Pendants: /SpineAnimation/Pendant/38<HeroID>0001/...
                if (first.Equals("Pendant", StringComparison.OrdinalIgnoreCase))
                {
                    var m = TenDigitPendantRegex.Match(baseName);
                    if (!m.Success) m = TenDigitPendantRegex.Match(second);
                    string? pendantName = m.Success ? meta.TryGetItemName(m.Groups[1].Value) : null;
                    string? heroName = null;
                    if (m.Success && int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int pHeroId))
                    {
                        if (pHeroId == 9999)
                        {
                            string disp = pendantName != null ? GameCatalogMetadataService.FormatDisplayTitle(pendantName) : CleanReadableFileName(baseName);
                            return new ClassifiedAsset("Common", "Pendants", "Pendant", disp, string.Empty, $"Common · Pendant · {baseName}");
                        }
                        heroName = meta.TryGetHeroName(pHeroId);
                    }
                    string display = pendantName != null
                        ? GameCatalogMetadataService.FormatDisplayTitle(pendantName)
                        : (heroName != null ? $"{heroName} Pendant" : CleanReadableFileName(baseName));
                    string sub = heroName != null ? $"Pendant · {heroName} · {baseName}" : $"Pendant · {baseName}";
                    return new ClassifiedAsset("Pendant", "Pendants", heroName ?? second, display, heroName ?? string.Empty, sub);
                }
            }
        }

        // Default fallback -> System
        return new ClassifiedAsset("System", "System", string.Empty, CleanReadableFileName(baseName), string.Empty, $"System · {baseName}");
    }

    private static string? TryResolveHeroFromSegment(string segment, GameCatalogMetadata meta)
    {
        if (segment.Length == 4 && segment.All(char.IsDigit) &&
            int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out int hid))
        {
            return meta.TryGetHeroName(hid);
        }
        return null;
    }

    private static string? TryResolveCommonNameplate(string subFolder, string baseName, GameCatalogMetadata meta)
    {
        var m = SevenDigitIdRegex.Match(baseName);
        if (!m.Success) m = SevenDigitIdRegex.Match(subFolder);
        if (m.Success)
        {
            string itemId = "3" + m.Groups[1].Value;
            string? itemName = meta.TryGetItemName(itemId);
            if (!string.IsNullOrWhiteSpace(itemName))
                return GameCatalogMetadataService.FormatDisplayTitle(itemName);
        }
        return TryResolveItemByEmbeddedId(baseName, meta);
    }

    private static string? TryResolveSkinOrNameplateById(string subFolder, string baseName, GameCatalogMetadata meta)
    {
        // Try 7-digit skin/nameplate ID from filename first, then subfolder
        foreach (string candidate in new[] { baseName, subFolder })
        {
            if (string.IsNullOrEmpty(candidate)) continue;
            var m = SevenDigitIdRegex.Match(candidate);
            if (!m.Success) continue;

            string sevenDigits = m.Groups[1].Value;
            if (int.TryParse(sevenDigits, NumberStyles.None, CultureInfo.InvariantCulture, out int skinId))
            {
                string? skinName = meta.TryGetSkinName(skinId);
                if (!string.IsNullOrWhiteSpace(skinName))
                    return skinName;
            }

            // Fallback: nameplate item IDs are often "3" + 7-digit ID in MarvelItemTable
            string? npItemName = meta.TryGetItemName("3" + sevenDigits);
            if (!string.IsNullOrWhiteSpace(npItemName))
                return GameCatalogMetadataService.FormatDisplayTitle(npItemName);
        }

        return TryResolveItemByEmbeddedId(baseName, meta);
    }

    private static string? TryResolveItemByEmbeddedId(string text, GameCatalogMetadata meta)
    {
        var m8 = EightDigitItemRegex.Match(text);
        if (m8.Success)
        {
            string? name = meta.TryGetItemName(m8.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(name))
                return GameCatalogMetadataService.FormatDisplayTitle(name);
        }
        return null;
    }

    private static string ExtractSegmentAfter(string path, string marker)
    {
        int idx = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return string.Empty;
        string rest = path[(idx + marker.Length)..];
        int slash = rest.IndexOf('/');
        return slash >= 0 ? rest[..slash] : rest;
    }

    private static string CleanReadableFileName(string baseName)
    {
        string s = baseName;
        if (s.StartsWith("SP_AnimSpine_", StringComparison.OrdinalIgnoreCase)) s = s["SP_AnimSpine_".Length..];
        else if (s.StartsWith("SP_NameplateFrame_", StringComparison.OrdinalIgnoreCase)) s = "Frame " + s["SP_NameplateFrame_".Length..];
        else if (s.StartsWith("SP_Mood_", StringComparison.OrdinalIgnoreCase)) s = s["SP_Mood_".Length..];
        else if (s.StartsWith("SP_Mall_", StringComparison.OrdinalIgnoreCase)) s = s["SP_Mall_".Length..];
        else if (s.StartsWith("SP_", StringComparison.OrdinalIgnoreCase)) s = s["SP_".Length..];
        if (s.EndsWith("_VX", StringComparison.OrdinalIgnoreCase)) s = s[..^3];
        return s.Replace('_', ' ').Trim();
    }

    public Task<UiTextureDocument> LoadUiTextureDocumentAsync(UiTextureCatalogEntry entry, CancellationToken ct = default)
    {
        return Task.Run(() => LoadUiTextureDocument(entry, ct), ct);
    }

    public UiTextureDocument LoadUiTextureDocument(UiTextureCatalogEntry entry, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureMounted(null, ct);

        int cols = Math.Max(1, entry.Columns);
        int rows = Math.Max(1, entry.Rows);
        string? resolvedMatTexture = null;

        // For animated emojis, read exact Number_Colums, Number_Rows, and Image from MaterialInstanceConstant
        if (entry.Kind == UiTextureAssetKind.Emoji && entry.IsAnimated && !string.IsNullOrWhiteSpace(entry.DynamicMaterialPackage))
        {
            if (TryReadEmojiMaterialInfo(entry.DynamicMaterialPackage, out int mCols, out int mRows, out string? mTex))
            {
                if (mCols >= 1 && mCols <= 16) cols = mCols;
                if (mRows >= 1 && mRows <= 16) rows = mRows;
                resolvedMatTexture = mTex;
            }
        }

        var doc = new UiTextureDocument
        {
            Entry = entry,
            Columns = cols,
            Rows = rows,
            AnimLengthSeconds = entry.AnimLengthSeconds > 0f
                ? entry.AnimLengthSeconds
                : (cols * rows > 1 ? 1.5f : 0f),
            FitMode = entry.Kind is UiTextureAssetKind.StaticBanner or UiTextureAssetKind.ChampionIcon
                ? ImageFitMode.FillAndCrop
                : ImageFitMode.FitContain
        };

        var candidateSlots = new List<(string Role, string Pkg, int C, int R, bool IsThumb)>();

        if (entry.Kind == UiTextureAssetKind.StaticBanner)
        {
            candidateSlots.Add(("Banner Card", entry.PrimaryTexturePackage, 1, 1, false));
            if (!string.IsNullOrWhiteSpace(entry.ThumbnailTexturePackage))
                candidateSlots.Add(("Inventory Icon", entry.ThumbnailTexturePackage, 1, 1, true));
        }
        else if (entry.Kind == UiTextureAssetKind.Spray)
        {
            candidateSlots.Add((entry.IsAnimated ? "Show Sheet (In-Game)" : "Show Spray", entry.PrimaryTexturePackage, cols, rows, false));
            if (!string.IsNullOrWhiteSpace(entry.SecondaryTexturePackage))
                candidateSlots.Add((entry.IsAnimated ? "Item Sheet (Inventory)" : "Item Icon", entry.SecondaryTexturePackage, cols, rows, false));
        }
        else if (entry.Kind == UiTextureAssetKind.Emoji)
        {
            if (entry.IsAnimated)
            {
                bool primaryExists = !string.IsNullOrWhiteSpace(entry.PrimaryTexturePackage) &&
                                     LookupPackageId(entry.PrimaryTexturePackage).HasValue;
                string pkg1024 = primaryExists
                    ? entry.PrimaryTexturePackage
                    : ReplaceBubbleSize(resolvedMatTexture ?? entry.PrimaryTexturePackage ?? string.Empty, "1024x1024");
                string pkg328 = primaryExists && !string.IsNullOrWhiteSpace(entry.SecondaryTexturePackage)
                    ? entry.SecondaryTexturePackage
                    : ReplaceBubbleSize(pkg1024, "328x328");
                string pkg80 = primaryExists && !string.IsNullOrWhiteSpace(entry.TertiaryTexturePackage)
                    ? entry.TertiaryTexturePackage
                    : ReplaceBubbleSize(pkg1024, "80x80");
                if (!string.IsNullOrWhiteSpace(pkg1024))
                    candidateSlots.Add(("Large Sheet", pkg1024, cols, rows, false));
                if (!string.IsNullOrWhiteSpace(pkg328) && !string.Equals(pkg328, pkg1024, StringComparison.OrdinalIgnoreCase))
                    candidateSlots.Add(("Medium Sheet", pkg328, cols, rows, false));
                if (!string.IsNullOrWhiteSpace(pkg80) &&
                    !string.Equals(pkg80, pkg328, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(pkg80, pkg1024, StringComparison.OrdinalIgnoreCase))
                    candidateSlots.Add(("Small Sheet", pkg80, cols, rows, false));
                if (!string.IsNullOrWhiteSpace(entry.ThumbnailTexturePackage))
                    candidateSlots.Add(("Static Thumbnail", entry.ThumbnailTexturePackage, 1, 1, true));
            }
            else
            {
                candidateSlots.Add(("Large Emoji", entry.PrimaryTexturePackage, 1, 1, false));
                if (!string.IsNullOrWhiteSpace(entry.SecondaryTexturePackage) &&
                    !string.Equals(entry.SecondaryTexturePackage, entry.PrimaryTexturePackage, StringComparison.OrdinalIgnoreCase))
                    candidateSlots.Add(("Medium Emoji", entry.SecondaryTexturePackage, 1, 1, false));
                if (!string.IsNullOrWhiteSpace(entry.TertiaryTexturePackage) &&
                    !string.Equals(entry.TertiaryTexturePackage, entry.SecondaryTexturePackage, StringComparison.OrdinalIgnoreCase))
                    candidateSlots.Add(("Small Emoji", entry.TertiaryTexturePackage, 1, 1, false));
            }
        }
        else if (entry.Kind == UiTextureAssetKind.ChampionIcon)
        {
            candidateSlots.Add(("Common (High FPS)", entry.PrimaryTexturePackage, cols, rows, false));
            if (!string.IsNullOrWhiteSpace(entry.SecondaryTexturePackage) &&
                !string.Equals(entry.SecondaryTexturePackage, entry.PrimaryTexturePackage, StringComparison.OrdinalIgnoreCase))
            {
                int secCols = entry.SecondaryColumns > 0 ? entry.SecondaryColumns : cols;
                int secRows = entry.SecondaryRows > 0 ? entry.SecondaryRows : rows;
                candidateSlots.Add(("Reduce (Low FPS)", entry.SecondaryTexturePackage, secCols, secRows, false));
            }
            if (!string.IsNullOrWhiteSpace(entry.TertiaryTexturePackage) &&
                !string.Equals(entry.TertiaryTexturePackage, entry.PrimaryTexturePackage, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(entry.TertiaryTexturePackage, entry.SecondaryTexturePackage, StringComparison.OrdinalIgnoreCase))
            {
                candidateSlots.Add(("Battle Variant (High FPS)", entry.TertiaryTexturePackage, cols, rows, false));
            }
        }

        else if (entry.Kind == UiTextureAssetKind.VectorTexture)
        {
            candidateSlots.Add((entry.HeroId > 0 ? "Hero Silhouette" : "Texture", entry.PrimaryTexturePackage, 1, 1, false));
        }

        foreach (var (role, pkg, c, r, isThumb) in candidateSlots)
        {
            ct.ThrowIfCancellationRequested();
            var dec = TryDecodeTextureRgba(pkg, maxDimension: 0, ct);
            if (!dec.Success || dec.RgbaBytes == null || dec.Width <= 0 || dec.Height <= 0)
                continue;

            bool isPrimary = doc.Slots.Count == 0;
            doc.Slots.Add(new UiTextureSlotInfo
            {
                Role = role,
                PackagePath = pkg,
                Width = dec.Width,
                Height = dec.Height,
                Columns = c,
                Rows = r,
                IsPrimary = isPrimary,
                IsThumbnail = isThumb,
                IsIncludedInExport = true,
                AutoGenerateFromPrimary = !isPrimary && entry.Kind is UiTextureAssetKind.Emoji or UiTextureAssetKind.ChampionIcon,
                OriginalRgbaBytes = dec.RgbaBytes,
                OriginalDrawing = TryReadVectorDrawing(pkg, ct)
            });
        }

        if (doc.Slots.Count == 0)
            throw new FileNotFoundException($"Could not decode any Texture2D packages for '{entry.DisplayName}' ({entry.PrimaryTexturePackage}).");

        var primary = doc.Slots[0];
        if (doc.IsFlipbook && primary.OriginalRgbaBytes != null)
        {
            doc.SourceFrames = RivalsUIEditor.Core.Editing.SpriteSheetCompositor.SliceSheet(
                primary.OriginalRgbaBytes, primary.Width, primary.Height, doc.Columns, doc.Rows,
                normalizeToSquare: entry.UsesSquareFlipbookCells);
            doc.TrimStartFrame = 0;
            doc.TrimEndFrame = Math.Max(0, doc.SourceFrames.Count - 1);
        }
        else if (primary.OriginalRgbaBytes != null)
        {
            doc.SourceStaticImage = new SpriteSheetFrame
            {
                Width = primary.Width,
                Height = primary.Height,
                RgbaBytes = primary.OriginalRgbaBytes
            };
        }

        return doc;
    }

    private static string ReplaceBubbleSize(string pkgPath, string targetSize)
    {
        if (pkgPath.Contains("/1024x1024/", StringComparison.OrdinalIgnoreCase))
            return pkgPath.Replace("/1024x1024/", $"/{targetSize}/", StringComparison.OrdinalIgnoreCase);
        if (pkgPath.Contains("/328x328/", StringComparison.OrdinalIgnoreCase))
            return pkgPath.Replace("/328x328/", $"/{targetSize}/", StringComparison.OrdinalIgnoreCase);
        if (pkgPath.Contains("/80x80/", StringComparison.OrdinalIgnoreCase))
            return pkgPath.Replace("/80x80/", $"/{targetSize}/", StringComparison.OrdinalIgnoreCase);
        return pkgPath;
    }

    private bool TryReadEmojiMaterialInfo(string materialPkgPath, out int cols, out int rows, out string? texturePkg)
    {
        cols = 0;
        rows = 0;
        texturePkg = null;
        try
        {
            var pkgId = LookupPackageId(materialPkgPath);
            if (!pkgId.HasValue || _context == null) return false;
            var asset = SpineAssetReader.LoadUAssetFromZen(_context, pkgId.Value, GetUsmap(), skipBulkData: true);
            foreach (var exp in asset.Exports.OfType<UAssetAPI.ExportTypes.NormalExport>())
            {
                foreach (var arr in exp.Data.OfType<UAssetAPI.PropertyTypes.Objects.ArrayPropertyData>())
                {
                    string aName = arr.Name.Value?.Value ?? string.Empty;
                    if (arr.Value == null) continue;
                    foreach (var item in arr.Value.OfType<UAssetAPI.PropertyTypes.Structs.StructPropertyData>())
                    {
                        var info = item.Value?.OfType<UAssetAPI.PropertyTypes.Structs.StructPropertyData>()
                            .FirstOrDefault(x => string.Equals(x.Name.Value?.Value, "ParameterInfo", StringComparison.OrdinalIgnoreCase));
                        string pName = info?.Value?.OfType<UAssetAPI.PropertyTypes.Objects.NamePropertyData>()
                            .FirstOrDefault()?.Value?.Value?.Value ?? string.Empty;
                        var valProp = item.Value?.FirstOrDefault(x => string.Equals(x.Name.Value?.Value, "ParameterValue", StringComparison.OrdinalIgnoreCase));

                        if (aName.Equals("ScalarParameterValues", StringComparison.OrdinalIgnoreCase) &&
                            valProp is UAssetAPI.PropertyTypes.Objects.FloatPropertyData fp)
                        {
                            if (pName.Contains("Row", StringComparison.OrdinalIgnoreCase) && fp.Value >= 1f)
                                rows = (int)MathF.Round(fp.Value);
                            else if (pName.Contains("Colum", StringComparison.OrdinalIgnoreCase) && fp.Value >= 1f)
                                cols = (int)MathF.Round(fp.Value);
                        }
                        else if (aName.Equals("TextureParameterValues", StringComparison.OrdinalIgnoreCase) &&
                                 valProp is UAssetAPI.PropertyTypes.Objects.ObjectPropertyData op &&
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
    }

    /// <summary>Closes the game files for good. Waits for a mount in progress, which would otherwise leave them open.</summary>
    public void Dispose()
    {
        lock (_mountLock)
        {
            _disposed = true;
            _context?.Dispose();
            _context = null;
        }
    }
}
