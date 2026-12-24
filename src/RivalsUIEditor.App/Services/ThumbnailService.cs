using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Kari.UI;
using RivalsUIEditor.Core.Runtime;
using RivalsUIEditor.Core.Sources;
using SkiaSharp;

namespace RivalsUIEditor.App.Services;

/// <summary>
/// Renders and disk-caches compact JPEG nameplate preview thumbnails asynchronously with bounded
/// concurrency, bounded in-memory LRU caching, and per-asset IoStore content-fingerprinted invalidation.
/// </summary>
public sealed class ThumbnailService : IDisposable
{
    private const int ThumbWidth = 260;
    private const int ThumbHeight = 106;
    private const int ThumbTextureMaxDim = 384;
    private const int ThumbJpegQuality = 82;
    private const int MaxInMemoryCardThumbnails = 96;

    private readonly string _cacheDir;
    private readonly SemaphoreSlim _concurrency = new(2, 2);
    private readonly SemaphoreSlim _iconConcurrency = new(2, 2);

    // Bounded LRU in-memory bitmap cache for Explorer cards (~10 MB max)
    private readonly object _cardLruLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, Bitmap Bitmap)>> _cardLruMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, Bitmap Bitmap)> _cardLruOrder = new();

    private readonly ConcurrentDictionary<string, Bitmap?> _heroIconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<ItemQuality, Bitmap?> _qualityIconCache = new();
    private int _renderedSinceTrim;

    public ThumbnailService(string? cacheDirOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(cacheDirOverride))
        {
            _cacheDir = cacheDirOverride;
        }
        else
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _cacheDir = Path.Combine(localAppData, "RivalsUIEditor", "thumbcache_v3");
        }
        Directory.CreateDirectory(_cacheDir);
    }

    private static string GetCacheFileName(NameplateCatalogEntry entry, KariTone tone)
    {
        string key = $"{entry.SourceKind}|{entry.Id}|{entry.CacheFingerprint}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        string hex = Convert.ToHexString(hash)[..24];
        return $"card_{hex}{(tone == KariTone.Blue ? "" : $"_{tone}".ToLowerInvariant())}.jpg"; // the background is part of the picture
    }

    private string GetCacheFilePath(NameplateCatalogEntry entry) =>
        Path.Combine(_cacheDir, GetCacheFileName(entry, ThemeColors.Tone));

    private string GetMemKey(NameplateCatalogEntry entry) =>
        $"{entry.Id}|{entry.CacheFingerprint}|{ThemeColors.Tone}";

    private Bitmap? TryGetFromMemoryLru(string memKey)
    {
        lock (_cardLruLock)
        {
            if (_cardLruMap.TryGetValue(memKey, out var node))
            {
                _cardLruOrder.Remove(node);
                _cardLruOrder.AddFirst(node);
                return node.Value.Bitmap;
            }
            return null;
        }
    }

    private void PutInMemoryLru(string memKey, Bitmap bmp)
    {
        lock (_cardLruLock)
        {
            if (_cardLruMap.TryGetValue(memKey, out var existing))
            {
                _cardLruOrder.Remove(existing);
                existing.Value = (memKey, bmp);
                _cardLruOrder.AddFirst(existing);
                return;
            }

            var node = _cardLruOrder.AddFirst((memKey, bmp));
            _cardLruMap[memKey] = node;

            // Evict oldest entries from cache (let GC reclaim once UI cards detach via ElementClearing)
            while (_cardLruOrder.Count > MaxInMemoryCardThumbnails && _cardLruOrder.Last != null)
            {
                var tail = _cardLruOrder.Last;
                _cardLruOrder.RemoveLast();
                _cardLruMap.Remove(tail.Value.Key);
            }
        }
    }

    /// <summary>
    /// Removes stale cached card thumbnails whose content fingerprint no longer matches any active catalog entry
    /// (for example after a Marvel Rivals patch modifies or replaces an asset).
    /// </summary>
    public void PruneStaleCardCache(IEnumerable<NameplateCatalogEntry> activeEntries)
    {
        try
        {
            if (!Directory.Exists(_cacheDir)) return;
            var activeFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in activeEntries)
            {
                foreach (var tone in Enum.GetValues<KariTone>()) activeFiles.Add(GetCacheFileName(e, tone));
            }

            if (activeFiles.Count == 0) return;

            foreach (var file in Directory.GetFiles(_cacheDir, "card_*.jpg"))
            {
                string name = Path.GetFileName(file);
                if (!activeFiles.Contains(name))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch
        {
            // Non-fatal cache pruning error
        }
    }

    public Bitmap? TryGetCached(NameplateCatalogEntry entry)
    {
        string memKey = GetMemKey(entry);
        var mem = TryGetFromMemoryLru(memKey);
        if (mem != null)
            return mem;

        string diskPath = GetCacheFilePath(entry);
        if (File.Exists(diskPath))
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(diskPath);
                using var ms = new MemoryStream(bytes);
                var loaded = new Bitmap(ms);
                PutInMemoryLru(memKey, loaded);
                return loaded;
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    public async Task<Bitmap?> GetOrRenderAsync(
        INameplateAssetSource source,
        NameplateCatalogEntry entry,
        CancellationToken ct = default,
        Func<bool>? isStillNeeded = null)
    {
        var cached = TryGetCached(entry);
        if (cached != null) return cached;

        await _concurrency.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (isStillNeeded != null && !isStillNeeded())
                return null;

            cached = TryGetCached(entry);
            if (cached != null) return cached;

            // Block-downsampled 384px textures keep transient RAM tiny (~0.5 MB per page instead of 50+ MB)
            var rig = await source.LoadNameplateAsync(entry, maxTextureDimension: ThumbTextureMaxDim, ct).ConfigureAwait(false);
            byte[]? encoded = null;
            try
            {
                var state = new RigState(rig);
                var bgColor = ThemeColors.Neutral(20, 23, 31, 255);
                using var renderer = new SkiaRigRenderer();

                var animCandidates = new List<Core.Models.AnimationData>();
                var loopAnim = rig.FindAnimation("Anim_Loop");
                if (loopAnim != null) animCandidates.Add(loopAnim);
                foreach (var a in rig.Animations)
                {
                    if (a != loopAnim && animCandidates.Count < 3)
                        animCandidates.Add(a);
                }

                float[] sampleFractions = { 0.25f, 0.50f, 0.75f, 0.0f };
                foreach (var anim in animCandidates)
                {
                    if (anim.Duration <= 0.01f) continue;
                    foreach (float frac in sampleFractions)
                    {
                        state.SetToSetupPose();
                        RigEvaluator.ApplyAnimation(state, anim, anim.Duration * frac, loop: true);
                        state.UpdateWorldTransform();
                        encoded = renderer.RenderNormalizedThumbnailPng(
                            state, ThumbWidth, ThumbHeight, bgColor, paddingPx: 6,
                            format: SKEncodedImageFormat.Jpeg, quality: ThumbJpegQuality);
                        if (encoded != null) break;
                    }
                    if (encoded != null) break;
                }

                if (encoded == null)
                {
                    state.SetToSetupPose();
                    state.UpdateWorldTransform();
                    encoded = renderer.RenderNormalizedThumbnailPng(
                                  state, ThumbWidth, ThumbHeight, bgColor, paddingPx: 6,
                                  format: SKEncodedImageFormat.Jpeg, quality: ThumbJpegQuality)
                              ?? renderer.RenderToPng(
                                  state, ThumbWidth, ThumbHeight, new RenderOptions(), bgColor,
                                  format: SKEncodedImageFormat.Jpeg, quality: ThumbJpegQuality);
                }
            }
            finally
            {
                // Release decoded atlas pixel buffers immediately so they don't linger across async continuations
                if (rig.Atlas != null)
                {
                    foreach (var p in rig.Atlas.Pages)
                        p.RgbaBytes = null;
                    rig.Atlas = null;
                }
            }

            if (encoded == null) return null;

            try
            {
                await File.WriteAllBytesAsync(GetCacheFilePath(entry), encoded, ct).ConfigureAwait(false);
            }
            catch
            {
                // Non-fatal cache write error
            }

            using var ms = new MemoryStream(encoded);
            var bmp = new Bitmap(ms);
            PutInMemoryLru(GetMemKey(entry), bmp);

            if (Interlocked.Increment(ref _renderedSinceTrim) % 12 == 0)
            {
                var gcInfo = GC.GetGCMemoryInfo();
                if (GC.GetTotalMemory(false) > 800L * 1024 * 1024 ||
                    gcInfo.FragmentedBytes > 250L * 1024 * 1024 ||
                    gcInfo.TotalCommittedBytes > 1200L * 1024 * 1024)
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                }
            }

            return bmp;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            _concurrency.Release();
        }
    }

    private string GetHeroIconCacheFilePath(string categoryKey)
    {
        string key = $"hero_icon_v3|{categoryKey}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        string hex = Convert.ToHexString(hash)[..24];
        return Path.Combine(_cacheDir, "hero_" + hex + ".png");
    }

    public Bitmap? TryGetCachedHeroIcon(string categoryKey)
    {
        if (_heroIconCache.TryGetValue(categoryKey, out var bmp))
            return bmp;

        string diskPath = GetHeroIconCacheFilePath(categoryKey);
        if (File.Exists(diskPath))
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(diskPath);
                using var ms = new MemoryStream(bytes);
                var loaded = new Bitmap(ms);
                _heroIconCache[categoryKey] = loaded;
                return loaded;
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    public async Task<Bitmap?> GetOrDecodeHeroIconAsync(
        GamePaksSource source,
        string categoryKey,
        int heroId,
        CancellationToken ct = default)
    {
        var cached = TryGetCachedHeroIcon(categoryKey);
        if (cached != null) return cached;

        await _iconConcurrency.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            cached = TryGetCachedHeroIcon(categoryKey);
            if (cached != null) return cached;

            string? pkgPath = source.TryResolveHeroIconPackagePath(heroId);
            if (string.IsNullOrEmpty(pkgPath))
                return null;

            var decoded = source.TryDecodeTextureRgba(pkgPath, maxDimension: 256, ct);
            if (!decoded.Success || decoded.RgbaBytes == null || decoded.Width <= 0 || decoded.Height <= 0)
                return null;

            return SaveAndCreateHeroBitmap(categoryKey, decoded.Width, decoded.Height, decoded.RgbaBytes);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            _iconConcurrency.Release();
        }
    }

    public async Task PreloadHeroIconsBatchAsync(
        GamePaksSource source,
        IReadOnlyList<(string Key, int HeroId)> items,
        Action<string, Bitmap> onIconReady,
        CancellationToken ct = default)
    {
        var missing = new List<(string Key, int HeroId)>();
        foreach (var (key, heroId) in items)
        {
            if (ct.IsCancellationRequested) return;
            var cached = TryGetCachedHeroIcon(key);
            if (cached != null)
                onIconReady(key, cached);
            else
                missing.Add((key, heroId));
        }

        if (missing.Count == 0) return;

        await _iconConcurrency.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            source.DecodeHeroIconsBatch(missing, maxDimension: 256, (key, width, height, rgba) =>
            {
                var bmp = SaveAndCreateHeroBitmap(key, width, height, rgba);
                if (bmp != null)
                    onIconReady(key, bmp);
            }, ct);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation
        }
        catch
        {
            // Non-fatal hero icon decode error
        }
        finally
        {
            _iconConcurrency.Release();
        }
    }

    private Bitmap? SaveAndCreateHeroBitmap(string categoryKey, int width, int height, byte[] rgbaBytes)
    {
        var imgInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var pixelData = SKData.CreateCopy(rgbaBytes);
        using var fullImage = SKImage.FromPixels(imgInfo, pixelData, width * 4);
        if (fullImage == null) return null;

        // Crop transparent padding around in-game item_nameplate_* icons so they fill the tile edge-to-edge
        SKImage imageToEncode = fullImage;
        SKImage? cropped = null;
        if (TryFindOpaqueBounds(rgbaBytes, width, height, out var cropRect))
        {
            cropped = fullImage.Subset(cropRect);
            if (cropped != null)
                imageToEncode = cropped;
        }

        using var _ = cropped;
        using var pngData = imageToEncode.Encode(SKEncodedImageFormat.Png, 90);
        if (pngData == null) return null;

        byte[] png = pngData.ToArray();
        try
        {
            File.WriteAllBytes(GetHeroIconCacheFilePath(categoryKey), png);
        }
        catch
        {
            // Non-fatal cache write error
        }

        using var ms = new MemoryStream(png);
        var bmp = new Bitmap(ms);
        _heroIconCache[categoryKey] = bmp;
        return bmp;
    }

    private static bool TryFindOpaqueBounds(byte[] rgba, int width, int height, out SKRectI rect)
    {
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                if (rgba[row + x * 4 + 3] > 8)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX >= minX && maxY >= minY && (maxX - minX + 1) >= 16 && (maxY - minY + 1) >= 16)
        {
            rect = new SKRectI(minX, minY, maxX + 1, maxY + 1);
            return true;
        }
        rect = default;
        return false;
    }

    private string GetQualityIconCacheFilePath(ItemQuality quality) =>
        Path.Combine(_cacheDir, $"quality_{quality.ToString().ToLowerInvariant()}.png");

    public Bitmap? TryGetCachedQualityIcon(ItemQuality quality)
    {
        if (quality == ItemQuality.None) return null;
        if (_qualityIconCache.TryGetValue(quality, out var cached))
            return cached;

        string diskPath = GetQualityIconCacheFilePath(quality);
        if (File.Exists(diskPath))
        {
            try
            {
                using var ms = new MemoryStream(File.ReadAllBytes(diskPath));
                var loaded = new Bitmap(ms);
                _qualityIconCache[quality] = loaded;
                return loaded;
            }
            catch
            {
                // Re-decode from Game Paks if corrupt
            }
        }
        return null;
    }

    public async Task PreloadQualityIconsAsync(
        GamePaksSource paksSource,
        Action<ItemQuality, Bitmap> onIconReady,
        CancellationToken ct = default)
    {
        var specs = new (ItemQuality Quality, string PackagePath)[]
        {
            (ItemQuality.Blue, "/Game/Marvel/UI/PermanentActivity/StoreLotteryPage/Textures/icon_common_quality_2"),
            (ItemQuality.Purple, "/Game/Marvel/UI/PermanentActivity/StoreLotteryPage/Textures/icon_common_quality_3"),
            (ItemQuality.Orange, "/Game/Marvel/UI/PermanentActivity/StoreLotteryPage/Textures/icon_common_quality_4")
        };

        var missing = new List<(ItemQuality Quality, string PackagePath)>();
        foreach (var spec in specs)
        {
            var cached = TryGetCachedQualityIcon(spec.Quality);
            if (cached != null)
                onIconReady(spec.Quality, cached);
            else
                missing.Add(spec);
        }

        if (missing.Count == 0) return;

        await _iconConcurrency.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                foreach (var (quality, pkgPath) in missing)
                {
                    ct.ThrowIfCancellationRequested();
                    var decoded = paksSource.TryDecodeTextureRgba(pkgPath, maxDimension: 0, ct);
                    if (!decoded.Success || decoded.RgbaBytes == null || decoded.Width <= 0 || decoded.Height <= 0)
                        continue;

                    var imgInfo = new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
                    using var pixelData = SKData.CreateCopy(decoded.RgbaBytes);
                    using var img = SKImage.FromPixels(imgInfo, pixelData, decoded.Width * 4);
                    using var pngData = img?.Encode(SKEncodedImageFormat.Png, 95);
                    if (pngData == null) continue;

                    byte[] png = pngData.ToArray();
                    try { File.WriteAllBytes(GetQualityIconCacheFilePath(quality), png); } catch { }

                    using var ms = new MemoryStream(png);
                    var bmp = new Bitmap(ms);
                    _qualityIconCache[quality] = bmp;
                    onIconReady(quality, bmp);
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation
        }
        finally
        {
            _iconConcurrency.Release();
        }
    }

    public void ClearCache()
    {
        lock (_cardLruLock)
        {
            _cardLruOrder.Clear();
            _cardLruMap.Clear();
        }

        _heroIconCache.Clear();
        _qualityIconCache.Clear();

        try
        {
            if (Directory.Exists(_cacheDir))
            {
                foreach (var f in Directory.GetFiles(_cacheDir, "*.png"))
                    File.Delete(f);
                foreach (var f in Directory.GetFiles(_cacheDir, "*.jpg"))
                    File.Delete(f);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    public void Dispose()
    {
        lock (_cardLruLock)
        {
            _cardLruOrder.Clear();
            _cardLruMap.Clear();
        }
        foreach (var kv in _heroIconCache)
            kv.Value?.Dispose();
        _heroIconCache.Clear();
        foreach (var kv in _qualityIconCache)
            kv.Value?.Dispose();
        _qualityIconCache.Clear();
        _concurrency.Dispose();
        _iconConcurrency.Dispose();
    }
}
