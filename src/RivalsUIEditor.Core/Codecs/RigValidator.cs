using System;
using System.Collections.Generic;
using System.Linq;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Codecs;

public sealed class ValidationIssue
{
    public bool IsError { get; init; }
    public string Message { get; init; } = string.Empty;
    public override string ToString() => $"{(IsError ? "[ERROR]" : "[WARN]")} {Message}";
}

public sealed class RigValidationResult
{
    public List<ValidationIssue> Issues { get; } = new();
    public byte[]? SerializedSkelBytes { get; set; }
    public bool HasErrors => Issues.Exists(i => i.IsError);
}

/// <summary>
/// Pre-export v4.0.45 binary integrity linter & automatic round-trip self-parse validator (docs/04 §9.6).
/// </summary>
public static class RigValidator
{
    public static RigValidationResult ValidateAndSerialize(RigDocument doc)
    {
        var result = new RigValidationResult();

        // 1. Version boundary check (must be v4.0.x for Marvel Rivals)
        if (string.IsNullOrWhiteSpace(doc.Header.Version) || !doc.Header.Version.StartsWith("4.0.", StringComparison.Ordinal))
        {
            result.Issues.Add(new ValidationIssue
            {
                IsError = false,
                Message = $"Rig version '{doc.Header.Version}' is not 4.0.x; Game targets v4.0.45."
            });
        }

        if (doc.Bones.Count == 0)
        {
            result.Issues.Add(new ValidationIssue { IsError = true, Message = "Rig has 0 bones." });
        }

        // 2. Finite float & index checks
        for (int i = 0; i < doc.Bones.Count; i++)
        {
            var b = doc.Bones[i];
            if (!IsFinite(b.X) || !IsFinite(b.Y) || !IsFinite(b.Rotation) || !IsFinite(b.ScaleX) || !IsFinite(b.ScaleY))
                result.Issues.Add(new ValidationIssue { IsError = true, Message = $"Bone[{i}] '{b.Name}' has non-finite transform values." });
            if (i > 0 && (b.ParentIndex < 0 || b.ParentIndex >= i))
                result.Issues.Add(new ValidationIssue { IsError = true, Message = $"Bone[{i}] '{b.Name}' has invalid parent index {b.ParentIndex}." });
        }

        for (int i = 0; i < doc.Slots.Count; i++)
        {
            var s = doc.Slots[i];
            if (s.BoneIndex < 0 || s.BoneIndex >= doc.Bones.Count)
                result.Issues.Add(new ValidationIssue { IsError = true, Message = $"Slot[{i}] '{s.Name}' references invalid bone index {s.BoneIndex}." });
        }

        foreach (var skin in doc.Skins)
        {
            foreach (var (slotIndex, attachments) in skin.Attachments)
            {
                foreach (var mesh in attachments.Values.OfType<MeshAttachment>().Where(m => m.IsLinkedMesh))
                {
                    var parentSkin = string.IsNullOrEmpty(mesh.ParentSkinName) ? doc.DefaultSkin : doc.FindSkin(mesh.ParentSkinName);
                    if (parentSkin?.GetAttachment(slotIndex, mesh.ParentMeshName ?? string.Empty) is not MeshAttachment)
                        result.Issues.Add(new ValidationIssue { IsError = true, Message = $"Linked mesh '{mesh.Name}' can't find its parent mesh '{mesh.ParentMeshName}'." });
                }
            }
        }

        // 3. Atlas region resolution check
        if (doc.Atlas != null)
        {
            int missingCount = 0;
            foreach (var skin in doc.Skins)
            {
                foreach (var slotMap in skin.Attachments.Values)
                {
                    foreach (var att in slotMap.Values)
                    {
                        string? path = att switch
                        {
                            RegionAttachment ra => ra.Path,
                            MeshAttachment ma => ma.Path,
                            _ => null
                        };
                        if (path != null &&
                            !string.Equals(path, GifClipManager.PlaceholderRegionName, StringComparison.Ordinal) &&
                            doc.Atlas.FindRegion(path) == null)
                            missingCount++;
                    }
                }
            }
            if (missingCount > 0)
            {
                result.Issues.Add(new ValidationIssue
                {
                    IsError = false,
                    Message = $"{missingCount} attachment(s) reference region paths missing from the current atlas."
                });
            }
        }

        if (result.HasErrors) return result;

        // 4. Round-trip self-parse verification (serialize -> parse -> 0 trailing bytes)
        try
        {
            byte[] bytes = SkelBinaryWriter.Write(doc);
            var reparsed = SkelBinaryCodec.Read(bytes);
            if (reparsed.TrailingBinaryByteCount != 0)
            {
                result.Issues.Add(new ValidationIssue
                {
                    IsError = true,
                    Message = $"Round-trip self-parse left {reparsed.TrailingBinaryByteCount} trailing bytes!"
                });
                return result;
            }
            if (reparsed.Bones.Count != doc.Bones.Count ||
                reparsed.Slots.Count != doc.Slots.Count ||
                reparsed.Animations.Count != doc.Animations.Count)
            {
                result.Issues.Add(new ValidationIssue
                {
                    IsError = true,
                    Message = "Round-trip self-parse structural count mismatch (bones/slots/animations)."
                });
                return result;
            }
            result.SerializedSkelBytes = bytes;
        }
        catch (Exception ex)
        {
            result.Issues.Add(new ValidationIssue
            {
                IsError = true,
                Message = $"Binary serialization/round-trip failed: {ex.Message}"
            });
        }

        return result;
    }

    private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
}
