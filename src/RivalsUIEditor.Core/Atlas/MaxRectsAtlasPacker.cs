using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Atlas;

public sealed class AtlasPackOptions
{
    public string PageBaseName { get; set; } = "atlas";
    public int MinWidth { get; set; } = 16;
    public int MinHeight { get; set; } = 16;
    public int MaxWidth { get; set; } = 4096;
    public int MaxHeight { get; set; } = 4096;
    public bool MultipleOfFour { get; set; } = true;
    public int PaddingX { get; set; } = 2;
    public int PaddingY { get; set; } = 2;
    public bool EdgePadding { get; set; } = true;
    public bool AllowRotation { get; set; } = true;
    public bool StripWhitespaceX { get; set; } = true;
    public bool StripWhitespaceY { get; set; } = true;
    public byte AlphaThreshold { get; set; } = 3;
    public bool AliasDuplicates { get; set; } = true;
    public bool IgnoreBlankImages { get; set; } = false;
    public bool Bleed { get; set; } = true;
    public int BleedIterations { get; set; } = 2;
    public bool PremultiplyAlpha { get; set; } = false;
    public string Filter { get; set; } = "Linear,Linear";

    /// <summary>The defaults above, plus the page name and alpha mode of the atlas being repacked.</summary>
    public static AtlasPackOptions ForRepack(AtlasDocument? atlas, string fallbackName = "atlas")
    {
        var page = atlas?.Pages.FirstOrDefault();
        string? name = Path.GetFileNameWithoutExtension(page?.Name);
        return new AtlasPackOptions
        {
            PageBaseName = string.IsNullOrWhiteSpace(name) ? fallbackName : name,
            PremultiplyAlpha = page?.Pma ?? false
        };
    }
}

/// <summary>
/// MaxRects (Best Short Side Fit) v4.0 Texture Atlas Packer & .atlas Writer (docs/01 §4.8 & docs/04 §7.1).
/// Preserves Marvel Rivals compatibility: v4.0 compact syntax, MultipleOfFour for UE BC7,
/// whitespace trimming with exact offsets, 90° rotation, content-hash aliasing, 1x1 blank preservation, and RGB bleed.
/// </summary>
public static class MaxRectsAtlasPacker
{
    private sealed class TrimmedInput
    {
        public string Name = string.Empty;
        public int OrigW, OrigH;
        public int OffX, OffY; // offY from bottom (Y-up)
        public int PackedW, PackedH;
        public byte[] TrimmedRgba = Array.Empty<byte>();
        public string ContentHash = string.Empty;
        public bool IsBlank;
    }

    private sealed class UniqueRect
    {
        public TrimmedInput Primary = null!;
        public List<TrimmedInput> Aliases { get; } = new();
    }

    private sealed class PlacedRect
    {
        public UniqueRect Source = null!;
        public int X, Y;
        public bool Rotated90;
        public int OccupiedW => Rotated90 ? Source.Primary.PackedH : Source.Primary.PackedW;
        public int OccupiedH => Rotated90 ? Source.Primary.PackedW : Source.Primary.PackedH;
    }

    private readonly struct FreeRect
    {
        public readonly int X, Y, W, H;
        public FreeRect(int x, int y, int w, int h) { X = x; Y = y; W = w; H = h; }
    }

    /// <summary>
    /// Ultra-fast layout-only MaxRects bin-packing estimator (zero pixel allocations, zero SHA256, zero blitting/bleed).
    /// Used by GIF Export Optimizer live preview and Auto-Fit 1 Page so layout checks finish in &lt; 1 ms.
    /// </summary>
    public static List<(int Width, int Height)> EstimatePackLayout(
        IReadOnlyList<(int Width, int Height)> rectDims,
        AtlasPackOptions? options = null)
    {
        options ??= new AtlasPackOptions();
        var pages = new List<(int Width, int Height)>();
        if (rectDims.Count == 0) return pages;

        var uniqueRects = new List<UniqueRect>(rectDims.Count);
        for (int i = 0; i < rectDims.Count; i++)
        {
            int w = Math.Max(1, rectDims[i].Width);
            int h = Math.Max(1, rectDims[i].Height);
            if (w > options.MaxWidth || h > options.MaxHeight)
            {
                if (!options.AllowRotation || h > options.MaxWidth || w > options.MaxHeight)
                {
                    // Impossible to fit on a single page of MaxWidth x MaxHeight
                    pages.Add((w, h));
                    pages.Add((w, h));
                    return pages;
                }
            }
            uniqueRects.Add(new UniqueRect
            {
                Primary = new TrimmedInput { Name = $"r{i}", PackedW = w, PackedH = h, OrigW = w, OrigH = h }
            });
        }

        uniqueRects.Sort((a, b) =>
        {
            int maxA = Math.Max(a.Primary.PackedW, a.Primary.PackedH);
            int maxB = Math.Max(b.Primary.PackedW, b.Primary.PackedH);
            int cmp = maxB.CompareTo(maxA);
            if (cmp != 0) return cmp;
            return (b.Primary.PackedW * b.Primary.PackedH).CompareTo(a.Primary.PackedW * a.Primary.PackedH);
        });

        var remaining = uniqueRects;
        while (remaining.Count > 0)
        {
            var (pageW, pageH, placed, leftovers) = PackSinglePage(remaining, options);
            if (placed.Count == 0)
            {
                pages.Add((options.MaxWidth, options.MaxHeight));
                pages.Add((options.MaxWidth, options.MaxHeight));
                return pages;
            }
            pages.Add((pageW, pageH));
            remaining = leftovers;
        }
        return pages;
    }

    public static AtlasDocument Pack(IReadOnlyList<UnpackedSprite> sprites, AtlasPackOptions? options = null)
    {
        options ??= new AtlasPackOptions();

        // 1. Trim whitespace & hash pixel content in parallel for fast packing of large GIF frame sequences
        var trimmedAll = new TrimmedInput[sprites.Count];
        if (sprites.Count >= 8)
        {
            var pOpts = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) };
            Parallel.For(0, sprites.Count, pOpts, i => trimmedAll[i] = TrimSprite(sprites[i], options));
        }
        else
        {
            for (int i = 0; i < sprites.Count; i++)
                trimmedAll[i] = TrimSprite(sprites[i], options);
        }

        var uniqueByHash = new Dictionary<string, UniqueRect>(StringComparer.Ordinal);
        var uniqueRects = new List<UniqueRect>(sprites.Count);

        for (int i = 0; i < trimmedAll.Length; i++)
        {
            var trimmed = trimmedAll[i];
            if (trimmed.IsBlank && options.IgnoreBlankImages)
                continue;

            if (options.AliasDuplicates && uniqueByHash.TryGetValue(trimmed.ContentHash, out var existing))
            {
                existing.Aliases.Add(trimmed);
            }
            else
            {
                var ur = new UniqueRect { Primary = trimmed };
                ur.Aliases.Add(trimmed);
                uniqueRects.Add(ur);
                if (options.AliasDuplicates)
                    uniqueByHash[trimmed.ContentHash] = ur;
            }
        }

        // Sort largest area / longest side first for optimal MaxRects packing density
        uniqueRects.Sort((a, b) =>
        {
            int maxA = Math.Max(a.Primary.PackedW, a.Primary.PackedH);
            int maxB = Math.Max(b.Primary.PackedW, b.Primary.PackedH);
            int cmp = maxB.CompareTo(maxA);
            if (cmp != 0) return cmp;
            return (b.Primary.PackedW * b.Primary.PackedH).CompareTo(a.Primary.PackedW * a.Primary.PackedH);
        });

        // 2. Pack into 1 or more pages via MaxRects BSSF
        var remaining = new List<UniqueRect>(uniqueRects);
        var packedPages = new List<(int Width, int Height, List<PlacedRect> Placements)>();

        while (remaining.Count > 0)
        {
            var (pageW, pageH, placed, leftovers) = PackSinglePage(remaining, options);
            if (placed.Count == 0)
                throw new InvalidOperationException($"Sprite '{remaining[0].Primary.Name}' ({remaining[0].Primary.PackedW}x{remaining[0].Primary.PackedH}) exceeds MaxWidth/MaxHeight ({options.MaxWidth}x{options.MaxHeight}).");

            packedPages.Add((pageW, pageH, placed));
            remaining = leftovers;
        }

        // 3. Composite RGBA page images + emit v4.0 compact .atlas text
        var sb = new StringBuilder();
        var atlas = new AtlasDocument();

        for (int pIdx = 0; pIdx < packedPages.Count; pIdx++)
        {
            var (pageW, pageH, placements) = packedPages[pIdx];
            string pageName = pIdx == 0 ? $"{options.PageBaseName}.png" : $"{options.PageBaseName}{pIdx + 1}.png";
            byte[] pageRgba = new byte[pageW * pageH * 4];

            foreach (var pl in placements)
                BlitSpriteOntoPage(pageRgba, pageW, pageH, pl);

            if (options.Bleed && !options.PremultiplyAlpha)
                ApplyRgbBleed(pageRgba, pageW, pageH, options.BleedIterations);

            if (pIdx > 0) sb.Append('\n');
            sb.Append(pageName).Append('\n');
            sb.Append("size:").Append(pageW).Append(',').Append(pageH).Append('\n');
            sb.Append("filter:").Append(options.Filter).Append('\n');
            if (options.PremultiplyAlpha)
                sb.Append("pma:true\n");

            // Emit regions sorted alphabetically by name for deterministic diff-friendly output
            var allRegionEntries = new List<(TrimmedInput Input, PlacedRect Placement)>();
            foreach (var pl in placements)
            {
                foreach (var alias in pl.Source.Aliases)
                    allRegionEntries.Add((alias, pl));
            }
            allRegionEntries.Sort((a, b) => string.Compare(a.Input.Name, b.Input.Name, StringComparison.Ordinal));

            foreach (var (inp, pl) in allRegionEntries)
            {
                sb.Append(inp.Name).Append('\n');
                sb.Append("bounds:")
                    .Append(pl.X).Append(',')
                    .Append(pl.Y).Append(',')
                    .Append(inp.PackedW).Append(',')
                    .Append(inp.PackedH).Append('\n');

                if (inp.OffX != 0 || inp.OffY != 0 || inp.OrigW != inp.PackedW || inp.OrigH != inp.PackedH)
                {
                    sb.Append("offsets:")
                        .Append(inp.OffX).Append(',')
                        .Append(inp.OffY).Append(',')
                        .Append(inp.OrigW).Append(',')
                        .Append(inp.OrigH).Append('\n');
                }
                if (pl.Rotated90)
                {
                    sb.Append("rotate:90\n");
                }
            }

            // Build AtlasPage object with decoded RGBA attached
            var page = new AtlasPage
            {
                PageIndex = pIdx,
                Name = pageName,
                DeclaredWidth = pageW,
                DeclaredHeight = pageH,
                PhysicalWidth = pageW,
                PhysicalHeight = pageH,
                PixelFormat = "RGBA8888 (Packed)",
                Pma = options.PremultiplyAlpha,
                RgbaBytes = pageRgba
            };
            atlas.Pages.Add(page);
        }

        // Parse emitted .atlas text through AtlasTextCodec so every region UV/offset matches runtime parsing identically
        string rawText = sb.ToString();
        var parsed = AtlasTextCodec.Parse(rawText);
        for (int i = 0; i < parsed.Pages.Count && i < atlas.Pages.Count; i++)
        {
            parsed.Pages[i].PhysicalWidth = atlas.Pages[i].PhysicalWidth;
            parsed.Pages[i].PhysicalHeight = atlas.Pages[i].PhysicalHeight;
            parsed.Pages[i].PixelFormat = atlas.Pages[i].PixelFormat;
            parsed.Pages[i].RgbaBytes = atlas.Pages[i].RgbaBytes;
        }
        return parsed;
    }

    public static AtlasDocument PackFromDirectory(string spritesDirectory, AtlasPackOptions? options = null)
    {
        var files = Directory.GetFiles(spritesDirectory, "*.png", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sprites = new List<UnpackedSprite>(files.Count);
        foreach (string f in files)
        {
            string rel = Path.GetRelativePath(spritesDirectory, f).Replace('\\', '/');
            string regionName = rel.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? rel[..^4] : rel;
            sprites.Add(AtlasUnpacker.LoadSpriteFromImageFile(f, regionName, options?.PremultiplyAlpha ?? false));
        }
        return Pack(sprites, options);
    }

    private static TrimmedInput TrimSprite(UnpackedSprite sp, AtlasPackOptions opt)
    {
        int w = sp.Width, h = sp.Height;
        var src = sp.RgbaBytes;
        int minX = w, minY = h, maxX = -1, maxY = -1;

        if (opt.StripWhitespaceX || opt.StripWhitespaceY)
        {
            byte thresh = opt.AlphaThreshold;
            for (int y = 0; y < h; y++)
            {
                int row = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    if (src[row + x * 4 + 3] > thresh)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
        }
        else
        {
            minX = 0; minY = 0; maxX = w - 1; maxY = h - 1;
        }

        if (maxX < minX || maxY < minY)
        {
            // Blank/empty sprite -> 1x1 transparent placeholder
            return new TrimmedInput
            {
                Name = sp.Name,
                OrigW = w,
                OrigH = h,
                OffX = 0,
                OffY = 0,
                PackedW = 1,
                PackedH = 1,
                TrimmedRgba = new byte[4],
                ContentHash = "BLANK_1x1",
                IsBlank = true
            };
        }

        if (!opt.StripWhitespaceX) { minX = 0; maxX = w - 1; }
        if (!opt.StripWhitespaceY) { minY = 0; maxY = h - 1; }

        int pw = maxX - minX + 1;
        int ph = maxY - minY + 1;
        byte[] trimmed = new byte[pw * ph * 4];
        for (int y = 0; y < ph; y++)
        {
            int srcOff = ((minY + y) * w + minX) * 4;
            int dstOff = y * pw * 4;
            Buffer.BlockCopy(src, srcOff, trimmed, dstOff, pw * 4);
        }

        // Content hash includes dimensions + pixel payload so identical frames alias cleanly
        byte[] hashBytes = SHA256.HashData(trimmed);
        string hash = $"{pw}x{ph}:{Convert.ToHexString(hashBytes)}";

        // offY is trimmed from BOTTOM (Y-up coordinate system)
        int offX = minX;
        int offY = h - 1 - maxY;

        return new TrimmedInput
        {
            Name = sp.Name,
            OrigW = w,
            OrigH = h,
            OffX = offX,
            OffY = offY,
            PackedW = pw,
            PackedH = ph,
            TrimmedRgba = trimmed,
            ContentHash = hash,
            IsBlank = false
        };
    }

    private static (int PageW, int PageH, List<PlacedRect> Placed, List<UniqueRect> Leftovers) PackSinglePage(
        List<UniqueRect> items, AtlasPackOptions opt)
    {
        int edgeX = opt.EdgePadding ? opt.PaddingX : 0;
        int edgeY = opt.EdgePadding ? opt.PaddingY : 0;
        int maxInnerW = opt.MaxWidth - edgeX;
        int maxInnerH = opt.MaxHeight - edgeY;

        // Try tight candidate dimensions first (binary-like area estimate -> grow to MaxWidth/MaxHeight)
        long totalArea = 0;
        int minReqW = opt.MinWidth, minReqH = opt.MinHeight;
        foreach (var item in items)
        {
            int w = item.Primary.PackedW + opt.PaddingX;
            int h = item.Primary.PackedH + opt.PaddingY;
            totalArea += (long)w * h;
            int minSide = opt.AllowRotation ? Math.Min(w, h) : w;
            minReqW = Math.Max(minReqW, minSide + edgeX);
            minReqH = Math.Max(minReqH, (opt.AllowRotation ? Math.Min(w, h) : h) + edgeY);
        }

        int estSide = (int)Math.Ceiling(Math.Sqrt(totalArea * 1.12));
        int tryW = Math.Clamp(AlignDim(Math.Max(estSide, minReqW), opt), opt.MinWidth, opt.MaxWidth);
        int tryH = Math.Clamp(AlignDim(Math.Max(estSide, minReqH), opt), opt.MinHeight, opt.MaxHeight);

        List<PlacedRect> bestPlaced;
        List<UniqueRect> bestLeftovers;

        // Grow container until all items fit or we hit MaxWidth x MaxHeight
        while (true)
        {
            (bestPlaced, bestLeftovers) = RunMaxRects(items, tryW - edgeX, tryH - edgeY, edgeX, edgeY, opt);
            if (bestLeftovers.Count == 0 || (tryW >= opt.MaxWidth && tryH >= opt.MaxHeight))
                break;

            if (tryW <= tryH && tryW < opt.MaxWidth)
                tryW = Math.Min(opt.MaxWidth, AlignDim((int)(tryW * 1.25f) + 64, opt));
            else if (tryH < opt.MaxHeight)
                tryH = Math.Min(opt.MaxHeight, AlignDim((int)(tryH * 1.25f) + 64, opt));
            else
                tryW = opt.MaxWidth;
        }

        // Tighten final page bounds to actual placed extents
        int usedW = opt.MinWidth, usedH = opt.MinHeight;
        foreach (var pl in bestPlaced)
        {
            usedW = Math.Max(usedW, pl.X + pl.OccupiedW + edgeX);
            usedH = Math.Max(usedH, pl.Y + pl.OccupiedH + edgeY);
        }
        usedW = Math.Min(opt.MaxWidth, AlignDim(usedW, opt));
        usedH = Math.Min(opt.MaxHeight, AlignDim(usedH, opt));

        return (usedW, usedH, bestPlaced, bestLeftovers);
    }

    private static (List<PlacedRect> Placed, List<UniqueRect> Leftovers) RunMaxRects(
        List<UniqueRect> items, int binW, int binH, int originX, int originY, AtlasPackOptions opt)
    {
        var freeRects = new List<FreeRect> { new(originX, originY, Math.Max(0, binW), Math.Max(0, binH)) };
        var placed = new List<PlacedRect>(items.Count);
        var leftovers = new List<UniqueRect>();

        foreach (var item in items)
        {
            int rw = item.Primary.PackedW + opt.PaddingX;
            int rh = item.Primary.PackedH + opt.PaddingY;

            int bestShort = int.MaxValue;
            int bestLong = int.MaxValue;
            int bestX = 0, bestY = 0;
            bool bestRot = false;
            bool found = false;

            for (int i = 0; i < freeRects.Count; i++)
            {
                var fr = freeRects[i];
                if (fr.W >= rw && fr.H >= rh)
                {
                    int leftH = Math.Abs(fr.W - rw);
                    int leftV = Math.Abs(fr.H - rh);
                    int shortSide = Math.Min(leftH, leftV);
                    int longSide = Math.Max(leftH, leftV);
                    if (shortSide < bestShort || (shortSide == bestShort && longSide < bestLong))
                    {
                        bestShort = shortSide;
                        bestLong = longSide;
                        bestX = fr.X;
                        bestY = fr.Y;
                        bestRot = false;
                        found = true;
                    }
                }
                if (opt.AllowRotation && rw != rh && fr.W >= rh && fr.H >= rw)
                {
                    int leftH = Math.Abs(fr.W - rh);
                    int leftV = Math.Abs(fr.H - rw);
                    int shortSide = Math.Min(leftH, leftV);
                    int longSide = Math.Max(leftH, leftV);
                    if (shortSide < bestShort || (shortSide == bestShort && longSide < bestLong))
                    {
                        bestShort = shortSide;
                        bestLong = longSide;
                        bestX = fr.X;
                        bestY = fr.Y;
                        bestRot = true;
                        found = true;
                    }
                }
            }

            if (!found)
            {
                leftovers.Add(item);
                continue;
            }

            int usedW = bestRot ? rh : rw;
            int usedH = bestRot ? rw : rh;
            placed.Add(new PlacedRect { Source = item, X = bestX, Y = bestY, Rotated90 = bestRot });

            // Split intersecting free rectangles
            int n = freeRects.Count;
            for (int i = 0; i < n; i++)
            {
                var fr = freeRects[i];
                if (bestX >= fr.X + fr.W || bestX + usedW <= fr.X || bestY >= fr.Y + fr.H || bestY + usedH <= fr.Y)
                    continue;

                if (bestX < fr.X + fr.W && bestX + usedW > fr.X)
                {
                    if (bestY > fr.Y && bestY < fr.Y + fr.H)
                        freeRects.Add(new FreeRect(fr.X, fr.Y, fr.W, bestY - fr.Y));
                    if (bestY + usedH < fr.Y + fr.H)
                        freeRects.Add(new FreeRect(fr.X, bestY + usedH, fr.W, fr.Y + fr.H - (bestY + usedH)));
                }
                if (bestY < fr.Y + fr.H && bestY + usedH > fr.Y)
                {
                    if (bestX > fr.X && bestX < fr.X + fr.W)
                        freeRects.Add(new FreeRect(fr.X, fr.Y, bestX - fr.X, fr.H));
                    if (bestX + usedW < fr.X + fr.W)
                        freeRects.Add(new FreeRect(bestX + usedW, fr.Y, fr.X + fr.W - (bestX + usedW), fr.H));
                }

                freeRects.RemoveAt(i);
                i--;
                n--;
            }

            // Prune free rects completely contained in another free rect
            for (int i = 0; i < freeRects.Count; i++)
            {
                var a = freeRects[i];
                for (int j = i + 1; j < freeRects.Count; j++)
                {
                    var b = freeRects[j];
                    if (a.X >= b.X && a.Y >= b.Y && a.X + a.W <= b.X + b.W && a.Y + a.H <= b.Y + b.H)
                    {
                        freeRects.RemoveAt(i);
                        i--;
                        break;
                    }
                    if (b.X >= a.X && b.Y >= a.Y && b.X + b.W <= a.X + a.W && b.Y + b.H <= a.Y + a.H)
                    {
                        freeRects.RemoveAt(j);
                        j--;
                    }
                }
            }
        }

        return (placed, leftovers);
    }

    private static void BlitSpriteOntoPage(byte[] pageRgba, int pageW, int pageH, PlacedRect pl)
    {
        var inp = pl.Source.Primary;
        var src = inp.TrimmedRgba;
        int w = inp.PackedW;
        int h = inp.PackedH;

        if (!pl.Rotated90)
        {
            for (int sy = 0; sy < h; sy++)
            {
                int dy = pl.Y + sy;
                if (dy < 0 || dy >= pageH) continue;
                int srcOff = sy * w * 4;
                int dstOff = (dy * pageW + pl.X) * 4;
                Buffer.BlockCopy(src, srcOff, pageRgba, dstOff, w * 4);
            }
        }
        else
        {
            // Exact v4.0 rotate:90 packing (atlasX = x + sy, atlasY = y + (w - 1 - sx))
            for (int sy = 0; sy < h; sy++)
            {
                int ax = pl.X + sy;
                if (ax < 0 || ax >= pageW) continue;
                int srcRow = sy * w * 4;
                for (int sx = 0; sx < w; sx++)
                {
                    int ay = pl.Y + (w - 1 - sx);
                    if (ay < 0 || ay >= pageH) continue;
                    int sO = srcRow + sx * 4;
                    int dO = (ay * pageW + ax) * 4;
                    pageRgba[dO + 0] = src[sO + 0];
                    pageRgba[dO + 1] = src[sO + 1];
                    pageRgba[dO + 2] = src[sO + 2];
                    pageRgba[dO + 3] = src[sO + 3];
                }
            }
        }
    }

    private static void ApplyRgbBleed(byte[] rgba, int w, int h, int iterations)
    {
        if (iterations <= 0) return;
        byte[] tmp = new byte[rgba.Length];
        var pOpts = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) };

        for (int iter = 0; iter < iterations; iter++)
        {
            Buffer.BlockCopy(rgba, 0, tmp, 0, rgba.Length);
            Parallel.For(0, h, pOpts, y =>
            {
                int row = y * w;
                int yMin = y > 0 ? y - 1 : 0;
                int yMax = y < h - 1 ? y + 1 : h - 1;
                for (int x = 0; x < w; x++)
                {
                    int o = (row + x) * 4;
                    if (rgba[o + 3] != 0) continue;

                    int xMin = x > 0 ? x - 1 : 0;
                    int xMax = x < w - 1 ? x + 1 : w - 1;
                    int rSum = 0, gSum = 0, bSum = 0, count = 0;
                    for (int ny = yMin; ny <= yMax; ny++)
                    {
                        int nrow = ny * w;
                        for (int nx = xMin; nx <= xMax; nx++)
                        {
                            if (nx == x && ny == y) continue;
                            int no = (nrow + nx) * 4;
                            if (rgba[no + 3] > 0)
                            {
                                rSum += rgba[no + 0];
                                gSum += rgba[no + 1];
                                bSum += rgba[no + 2];
                                count++;
                            }
                        }
                    }

                    if (count > 0)
                    {
                        tmp[o + 0] = (byte)(rSum / count);
                        tmp[o + 1] = (byte)(gSum / count);
                        tmp[o + 2] = (byte)(bSum / count);
                    }
                }
            });
            Buffer.BlockCopy(tmp, 0, rgba, 0, rgba.Length);
        }
    }

    private static int AlignDim(int v, AtlasPackOptions opt)
    {
        if (opt.MultipleOfFour)
            return (v + 3) & ~3;
        return v;
    }
}
