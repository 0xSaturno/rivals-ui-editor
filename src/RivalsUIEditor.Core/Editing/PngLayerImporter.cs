using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Editing;

/// <summary>
/// Imports one or more standalone PNG/image files as new Spine layers (dedicated Bone + Slot + RegionAttachment)
/// and repacks the RigDocument's atlas once for the batch with full Undo/Redo support.
/// </summary>
public static class PngLayerImporter
{
    public static AddImageLayersCommand PrepareAddImageLayers(
        RigDocument doc,
        IReadOnlyList<string> imagePaths,
        SlotBlendMode blendMode = SlotBlendMode.Normal)
    {
        if (doc == null) throw new ArgumentNullException(nameof(doc));
        if (imagePaths == null || imagePaths.Count == 0)
            throw new ArgumentException("At least one image file is required.", nameof(imagePaths));

        var validPaths = imagePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) && AtlasTextureLoader.IsSupportedImageExtension(p))
            .ToList();
        if (validPaths.Count == 0)
            throw new InvalidOperationException("No supported image files found.");

        // 1. Unpack all existing sprites so nothing in the current atlas is lost
        var spriteList = doc.Atlas != null
            ? AtlasUnpacker.UnpackAllToMemory(doc.Atlas, restoreOriginalSize: true)
            : new List<UnpackedSprite>();

        var spriteMap = new Dictionary<string, UnpackedSprite>(StringComparer.Ordinal);
        foreach (var s in spriteList)
            spriteMap[s.Name] = s;

        var packOpts = AtlasPackOptions.ForRepack(doc.Atlas);
        var usedBoneNames = new HashSet<string>(doc.Bones.Select(b => b.Name), StringComparer.Ordinal);
        var usedSlotNames = new HashSet<string>(doc.Slots.Select(s => s.Name), StringComparer.Ordinal);
        var usedRegionNames = new HashSet<string>(spriteMap.Keys, StringComparer.Ordinal);

        var entries = new List<AddImageLayerEntry>(validPaths.Count);
        int nextBoneIndex = doc.Bones.Count;
        int nextSlotIndex = doc.Slots.Count;

        foreach (string path in validPaths)
        {
            string rawStem = SanitizeIdentifier(Path.GetFileNameWithoutExtension(path));
            if (string.IsNullOrEmpty(rawStem)) rawStem = "layer";

            string regionName = MakeUniqueName(usedRegionNames, rawStem);
            string boneName = MakeUniqueName(usedBoneNames, rawStem);
            string slotName = MakeUniqueName(usedSlotNames, rawStem);

            var sprite = AtlasUnpacker.LoadSpriteFromImageFile(path, regionName, packOpts.PremultiplyAlpha);
            spriteMap[regionName] = sprite;

            // Keep 1:1 pixel dimensions when fitting inside the canonical 848x192 safe frame;
            // otherwise scale proportionally to fit inside the safe frame.
            float dispW = MathF.Max(1f, sprite.Width);
            float dispH = MathF.Max(1f, sprite.Height);
            if (dispW > NameplateTemplateFactory.SafeFrameWidth || dispH > NameplateTemplateFactory.SafeFrameHeight)
            {
                float scale = MathF.Min(
                    NameplateTemplateFactory.SafeFrameWidth / dispW,
                    NameplateTemplateFactory.SafeFrameHeight / dispH);
                dispW *= scale;
                dispH *= scale;
            }

            var bone = NameplateTemplateFactory.CreateCenteredBone(nextBoneIndex++, boneName, dispW);
            NameplateTemplateFactory.AttachToContentBone(doc, bone, doc.FindAnimation("Anim_Loop") ?? doc.Animations.FirstOrDefault());

            var slot = new SlotData
            {
                Index = nextSlotIndex++,
                Name = slotName,
                BoneIndex = bone.Index,
                AttachmentName = regionName,
                BlendMode = blendMode,
                Color = Color4.White
            };

            var attachment = new RegionAttachment
            {
                Name = regionName,
                Path = regionName,
                Width = dispW,
                Height = dispH,
                ScaleX = 1f,
                ScaleY = 1f,
                Color = Color4.White
            };

            entries.Add(new AddImageLayerEntry(bone, slot, attachment));
        }

        // 2. Repack atlas once for the whole batch
        var newAtlas = MaxRectsAtlasPacker.Pack(spriteMap.Values.ToList(), packOpts);

        doc.LinkToGameTextures(newAtlas);

        return new AddImageLayersCommand(doc, doc.Atlas, newAtlas, entries);
    }

    /// <summary>
    /// Ends effect masks that run on to the top of the stack at the picture that is on top now, so they don't cut away a layer added above it.
    /// What they cut so far stays the same. Returns the masks with their old ends.
    /// shortcut: the card's own cutout is told by starting in the lower half of the stack and stays open, let people pick a mask's end if a rig breaks that.
    /// </summary>
    internal static List<(ClippingAttachment Mask, int End)> EndMasksBelowNewLayers(RigDocument doc)
    {
        var all = doc.Skins.SelectMany(s => s.Attachments).SelectMany(slot => slot.Value.Values, (slot, attachment) => (Slot: slot.Key, Attachment: attachment)).ToList();
        int top = all.Where(a => a.Attachment is RegionAttachment or MeshAttachment).Select(a => a.Slot).DefaultIfEmpty(-1).Max();
        var open = new List<(ClippingAttachment Mask, int End)>();
        foreach (var (slot, attachment) in all)
            if (attachment is ClippingAttachment mask && mask.EndSlotIndex < slot && slot < top && slot >= doc.Slots.Count / 2)
            {
                open.Add((mask, mask.EndSlotIndex));
                mask.EndSlotIndex = top;
            }
        return open;
    }

    private static string SanitizeIdentifier(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var chars = raw.Trim().Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray();
        string cleaned = new string(chars).Trim('_');
        return cleaned.Length > 48 ? cleaned[..48] : cleaned;
    }

    private static string MakeUniqueName(HashSet<string> used, string baseName)
    {
        if (used.Add(baseName)) return baseName;
        for (int i = 2; i < 10000; i++)
        {
            string candidate = $"{baseName}_{i}";
            if (used.Add(candidate)) return candidate;
        }
        string fallback = $"{baseName}_{Guid.NewGuid():N}";
        used.Add(fallback);
        return fallback;
    }
}

public sealed record AddImageLayerEntry(BoneData Bone, SlotData Slot, RegionAttachment Attachment);

public sealed class AddImageLayersCommand : IEditorCommand
{
    private readonly RigDocument _doc;
    private readonly AtlasDocument? _oldAtlas;
    private readonly AtlasDocument _newAtlas;
    private readonly List<AddImageLayerEntry> _entries;
    private SkinData? _targetSkin;
    private bool _createdDefaultSkin;
    private List<(ClippingAttachment Mask, int End)> _endedMasks = new();

    public string Description => _entries.Count == 1
        ? $"Add Image Layer '{_entries[0].Slot.Name}'"
        : $"Add {_entries.Count} Image Layers";

    public IReadOnlyList<AddImageLayerEntry> Entries => _entries;
    public long HeldBytes => _oldAtlas?.PixelBytes ?? 0;

    public AddImageLayersCommand(
        RigDocument doc,
        AtlasDocument? oldAtlas,
        AtlasDocument newAtlas,
        List<AddImageLayerEntry> entries)
    {
        _doc = doc;
        _oldAtlas = oldAtlas;
        _newAtlas = newAtlas;
        _entries = entries;
    }

    public void Execute()
    {
        _targetSkin = _doc.DefaultSkin ?? _doc.Skins.FirstOrDefault();
        if (_targetSkin == null)
        {
            _targetSkin = new SkinData { Name = "default" };
            _doc.DefaultSkin = _targetSkin;
            _doc.Skins.Add(_targetSkin);
            _createdDefaultSkin = true;
        }

        _endedMasks = PngLayerImporter.EndMasksBelowNewLayers(_doc);
        foreach (var entry in _entries)
        {
            entry.Bone.Index = _doc.Bones.Count;
            _doc.Bones.Add(entry.Bone);

            entry.Slot.Index = _doc.Slots.Count;
            entry.Slot.BoneIndex = entry.Bone.Index;
            _doc.Slots.Add(entry.Slot);

            _targetSkin.SetAttachment(entry.Slot.Index, entry.Attachment.Name, entry.Attachment);
        }

        _doc.Atlas = _newAtlas;
        _doc.BindAtlasRegions();
    }

    public void Undo()
    {
        foreach (var (mask, end) in _endedMasks) mask.EndSlotIndex = end;
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            var entry = _entries[i];
            if (_targetSkin != null && _targetSkin.Attachments.TryGetValue(entry.Slot.Index, out var slotMap))
            {
                slotMap.Remove(entry.Attachment.Name);
                if (slotMap.Count == 0)
                    _targetSkin.Attachments.Remove(entry.Slot.Index);
            }

            if (_doc.Slots.Count > 0 && ReferenceEquals(_doc.Slots[^1], entry.Slot))
                _doc.Slots.RemoveAt(_doc.Slots.Count - 1);

            if (_doc.Bones.Count > 0 && ReferenceEquals(_doc.Bones[^1], entry.Bone))
                _doc.Bones.RemoveAt(_doc.Bones.Count - 1);
        }

        if (_createdDefaultSkin && _targetSkin != null)
        {
            _doc.Skins.Remove(_targetSkin);
            if (ReferenceEquals(_doc.DefaultSkin, _targetSkin))
                _doc.DefaultSkin = _doc.Skins.FirstOrDefault();
        }

        _doc.Atlas = _oldAtlas;
        _doc.BindAtlasRegions();
    }
}
