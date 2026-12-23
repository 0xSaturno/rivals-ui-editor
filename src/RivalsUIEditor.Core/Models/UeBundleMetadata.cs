using System.Collections.Generic;

namespace RivalsUIEditor.Core.Models;

public sealed class UeAtlasPageReference
{
    public string ObjectName { get; set; } = string.Empty;
    public string PackagePath { get; set; } = string.Empty;
    public string ObjectPath { get; set; } = string.Empty;
}

public sealed class UeBundleMetadata
{
    public string SourceKind { get; set; } = string.Empty; // "GamePaks", "LegacyUAsset", "UeJson"
    public string DisplayName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;

    // Rig Data Asset metadata
    public string SkeletonClass { get; set; } = "SpineSkeletonDataAsset";
    public string SkeletonName { get; set; } = string.Empty;
    public string SkeletonPackage { get; set; } = string.Empty;
    public ulong SkeletonPackageId { get; set; }
    public string SkeletonFlags { get; set; } = string.Empty;
    public string SkeletonDataFileName { get; set; } = string.Empty;
    public string SkeletonDataFormat { get; set; } = string.Empty;

    // Atlas Asset metadata
    public string AtlasClass { get; set; } = "SpineAtlasAsset";
    public string AtlasName { get; set; } = string.Empty;
    public string AtlasPackage { get; set; } = string.Empty;
    public ulong AtlasPackageId { get; set; }
    public string AtlasFlags { get; set; } = string.Empty;
    public string AtlasFileName { get; set; } = string.Empty;
    public List<UeAtlasPageReference> AtlasPages { get; } = new();
}
