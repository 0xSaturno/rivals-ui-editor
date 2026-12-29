using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using RivalsUIEditor.Core.Sources;

namespace RivalsUIEditor.Core.Models;

public enum UiTextureAssetKind
{
    StaticBanner,
    Spray,
    Emoji,
    ChampionIcon,
    VectorTexture
}

public enum ImageFitMode
{
    FillAndCrop,
    FitContain,
    Stretch
}

public sealed class SpriteSheetFrame
{
    public int Width { get; set; }
    public int Height { get; set; }
    public byte[] RgbaBytes { get; set; } = Array.Empty<byte>();
    public int DelayMs { get; set; } = 80;
}

public sealed class UiTextureSlotInfo
{
    public string Role { get; set; } = string.Empty;
    public string PackagePath { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public int Columns { get; set; } = 1;
    public int Rows { get; set; } = 1;
    public bool IsPrimary { get; set; }
    public bool IsThumbnail { get; set; }
    public bool IsIncludedInExport { get; set; } = true;
    public bool AutoGenerateFromPrimary { get; set; } = false;

    [JsonIgnore] public bool IsFlipbook => Columns > 1 || Rows > 1;
    [JsonIgnore] public byte[]? OriginalRgbaBytes { get; set; }
    [JsonIgnore]
    public byte[]? EditedRgbaBytes
    {
        get => _editedRgbaBytes;
        set => (_editedRgbaBytes, EditedDrawing, PictureBeforeDrawing) = (value, null, null);
    }
    private byte[]? _editedRgbaBytes;
    [JsonIgnore] public byte[]? ActiveRgbaBytes => EditedRgbaBytes ?? OriginalRgbaBytes;
    [JsonIgnore] public bool IsModified => EditedRgbaBytes != null;

    /// <summary>The texture's own data when it is a vector drawing (see <see cref="Codecs.VectorSilhouette"/>). The picture above is drawn from it.</summary>
    [JsonIgnore] public byte[]? OriginalDrawing { get; set; }
    /// <summary>How many times wider than high the game shows a pixel of this texture.</summary>
    [JsonIgnore] public float PixelAspect => OriginalDrawing != null ? Codecs.VectorSilhouette.Aspect : 1f;
    /// <summary>The edited picture as a vector drawing, null until it is converted. A new picture drops it.</summary>
    [JsonIgnore] public byte[]? EditedDrawing { get; set; }
    /// <summary>The user's own background cutout for a vector drawing, as imported and as framed for the texture. Null for the automatic one.</summary>
    [JsonIgnore] public SpriteSheetFrame? SourceMask { get; set; }
    [JsonIgnore] public byte[]? MaskRgbaBytes { get; set; }
    /// <summary>The user's own shape for the art of a vector drawing. Null to use the picture's own transparency.</summary>
    [JsonIgnore] public SpriteSheetFrame? SourceArtMask { get; set; }
    /// <summary>The edited picture as it was before the conversion, to compare with. Never exported.</summary>
    [JsonIgnore] public byte[]? PictureBeforeDrawing { get; set; }
}

public sealed class UiTextureCatalogEntry
{
    public string Id { get; set; } = string.Empty;
    public UiTextureAssetKind Kind { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public int HeroId { get; set; }
    public ItemQuality Quality { get; set; } = ItemQuality.None;
    public bool IsAnimated { get; set; }
    public int Columns { get; set; } = 1;
    public int Rows { get; set; } = 1;
    public int SecondaryColumns { get; set; }
    public int SecondaryRows { get; set; }
    public float AnimLengthSeconds { get; set; }
    public string PrimaryTexturePackage { get; set; } = string.Empty;
    public string? SecondaryTexturePackage { get; set; }
    public string? TertiaryTexturePackage { get; set; }
    public string? ThumbnailTexturePackage { get; set; }
    public string? DynamicMaterialPackage { get; set; }

    [JsonIgnore] public int FrameCount => Math.Max(1, Columns * Rows);
    /// <summary>
    /// Emojis and Sprays render each SubUV cell onto a 1:1 square quad in-game even when the sheet grid is non-square (e.g. 4x3 on 2048x2048).
    /// Champion Icons render inside rectangular widgets matching their native cell aspect ratio (e.g. 600x400 = 3:2, 500x400 = 5:4).
    /// </summary>
    [JsonIgnore] public bool UsesSquareFlipbookCells => Kind != UiTextureAssetKind.ChampionIcon;
    [JsonIgnore] public string KindBadge => Kind switch
    {
        UiTextureAssetKind.StaticBanner => "Banner",
        UiTextureAssetKind.Spray => IsAnimated ? "Animated Spray" : "Spray",
        UiTextureAssetKind.Emoji => IsAnimated ? "Animated Emoji" : "Emoji",
        UiTextureAssetKind.ChampionIcon => "Champion Icon",
        UiTextureAssetKind.VectorTexture => "Vector",
        _ => "UI"
    };
}

public sealed class UiTextureDocument
{
    public UiTextureCatalogEntry Entry { get; set; } = new();
    public List<UiTextureSlotInfo> Slots { get; set; } = new();
    public int Columns { get; set; } = 1;
    public int Rows { get; set; } = 1;
    public int SecondaryColumns { get; set; }
    public int SecondaryRows { get; set; }
    public float AnimLengthSeconds { get; set; }
    public ImageFitMode FitMode { get; set; } = ImageFitMode.FillAndCrop;
    public float Zoom { get; set; } = 1.0f;
    public float PanX { get; set; }
    public float PanY { get; set; }

    /// <summary>
    /// Source static image (for StaticBanner / static Spray / static Emoji) so fit/zoom/pan can be re-rendered non-destructively.
    /// </summary>
    public SpriteSheetFrame? SourceStaticImage { get; set; }

    /// <summary>
    /// Source animation frames (from GIF, video, PNG sequence, or sliced original sheet) for flipbook re-baking.
    /// </summary>
    public List<SpriteSheetFrame> SourceFrames { get; set; } = new();

    public int TrimStartFrame { get; set; }
    public int TrimEndFrame { get; set; } = -1;

    public bool IsFlipbook => Entry.IsAnimated || Columns > 1 || Rows > 1;
    public UiTextureSlotInfo? PrimarySlot => Slots.Count > 0 ? Slots[0] : null;
}
