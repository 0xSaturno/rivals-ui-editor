using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Sources;

public enum AssetSourceKind
{
    GamePaks,
    UeJsonBundle
}

public enum ItemQuality
{
    None = 0,
    Blue = 1,
    Purple = 2,
    Orange = 3,
    Red = 4
}

public sealed class NameplateCatalogEntry
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string AssetId { get; init; } = string.Empty;
    public string HeroName { get; init; } = string.Empty;
    public string AssetType { get; init; } = "Nameplates";
    public string Subtitle { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string SubGroup { get; init; } = string.Empty;
    public string SkeletonPath { get; init; } = string.Empty;
    public string AtlasPath { get; init; } = string.Empty;
    public ulong SkeletonPackageId { get; init; }
    public ulong AtlasPackageId { get; init; }
    public AssetSourceKind SourceKind { get; init; }
    public ItemQuality Quality { get; init; } = ItemQuality.None;
    public string? CompositeGroupId { get; init; }
    public string? CompositeLayerRole { get; init; }
    public string CacheFingerprint { get; init; } = string.Empty;

    public bool Is3DComposite => !string.IsNullOrEmpty(CompositeGroupId);
    public override string ToString() => $"{DisplayName} ({Category})";
}

public interface INameplateAssetSource : IDisposable
{
    AssetSourceKind Kind { get; }
    string SourceLabel { get; }
    Task<IReadOnlyList<NameplateCatalogEntry>> DiscoverAsync(IProgress<string>? progress = null, CancellationToken ct = default);
    Task<RigDocument> LoadNameplateAsync(NameplateCatalogEntry entry, int maxTextureDimension = 0, CancellationToken ct = default);
}
