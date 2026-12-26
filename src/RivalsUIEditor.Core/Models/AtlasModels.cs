using System;
using System.Collections.Generic;

namespace RivalsUIEditor.Core.Models;

public sealed class AtlasPage
{
    public int PageIndex { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>Logical width declared in the .atlas header (used for UV normalization!).</summary>
    public int DeclaredWidth { get; set; }
    /// <summary>Logical height declared in the .atlas header (used for UV normalization!).</summary>
    public int DeclaredHeight { get; set; }
    public string Format { get; set; } = "RGBA8888";
    public string MinFilter { get; set; } = "Nearest";
    public string MagFilter { get; set; } = "Nearest";
    public string Repeat { get; set; } = "none";
    public bool Pma { get; set; }
    public float Scale { get; set; } = 1f;
    public List<AtlasRegion> Regions { get; } = new();

    // Runtime physical texture data (may be downscaled by UE cook vs DeclaredWidth/DeclaredHeight)
    public int PhysicalWidth { get; set; }
    public int PhysicalHeight { get; set; }
    public string PixelFormat { get; set; } = string.Empty;
    public byte[]? RgbaBytes { get; set; }
    public string TextureObjectName { get; set; } = string.Empty;
    public string TexturePackagePath { get; set; } = string.Empty;
    public string TextureObjectPath { get; set; } = string.Empty;
    public string? TextureLoadError { get; set; }

    public bool IsDownscaled =>
        PhysicalWidth > 0 && DeclaredWidth > 0 &&
        (PhysicalWidth != DeclaredWidth || PhysicalHeight != DeclaredHeight);

    public float CookScaleX => DeclaredWidth > 0 && PhysicalWidth > 0 ? (float)PhysicalWidth / DeclaredWidth : 1f;
    public float CookScaleY => DeclaredHeight > 0 && PhysicalHeight > 0 ? (float)PhysicalHeight / DeclaredHeight : 1f;
}

public sealed class AtlasRegion
{
    public int PageIndex { get; set; }
    public string Name { get; set; } = string.Empty;
    public int X { get; set; }
    public int Y { get; set; }
    /// <summary>Logical (unrotated) packed width in atlas header pixels.</summary>
    public int Width { get; set; }
    /// <summary>Logical (unrotated) packed height in atlas header pixels.</summary>
    public int Height { get; set; }
    public int OffsetX { get; set; }
    public int OffsetY { get; set; }
    public int OriginalWidth { get; set; }
    public int OriginalHeight { get; set; }
    public int Degrees { get; set; } // 0, 90, 180, 270
    public int Index { get; set; } = -1;
    public int[]? Splits { get; set; }
    public int[]? Pads { get; set; }

    // Normalized UVs strictly divided by Page.DeclaredWidth / Page.DeclaredHeight
    public float U { get; set; }
    public float V { get; set; }
    public float U2 { get; set; }
    public float V2 { get; set; }

    public int OccupiedAtlasWidth => (Degrees == 90 || Degrees == 270) ? Height : Width;
    public int OccupiedAtlasHeight => (Degrees == 90 || Degrees == 270) ? Width : Height;
}

public sealed class AtlasDocument
{
    public long PixelBytes => Pages.Sum(p => (long)(p.RgbaBytes?.Length ?? 0));
    public List<AtlasPage> Pages { get; } = new();
    public List<AtlasRegion> Regions { get; } = new();
    public Dictionary<string, AtlasRegion> RegionsByName { get; } = new(StringComparer.Ordinal);
    public string RawAtlasText { get; set; } = string.Empty;

    /// <summary>This atlas with another picture on one page. Shares everything else.</summary>
    public AtlasDocument WithPicture(AtlasPage page, byte[] rgba, int width, int height)
    {
        var copy = new AtlasDocument();
        copy.Pages.AddRange(Pages.Select(p => p != page ? p : new AtlasPage
        {
            PageIndex = p.PageIndex, Name = p.Name, DeclaredWidth = p.DeclaredWidth, DeclaredHeight = p.DeclaredHeight, Pma = p.Pma,
            RgbaBytes = rgba, PhysicalWidth = width, PhysicalHeight = height
        }));
        copy.Regions.AddRange(Regions);
        foreach (var (name, region) in RegionsByName) copy.RegionsByName[name] = region;
        return copy;
    }

    public AtlasRegion? FindRegion(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        return RegionsByName.TryGetValue(name, out var r) ? r : null;
    }
}
