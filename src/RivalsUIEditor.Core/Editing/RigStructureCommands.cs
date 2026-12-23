using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.Core.Editing;

/// <summary>
/// Appends a new child BoneData at the end of RigDocument.Bones (preserving all existing bone indices).
/// </summary>
public sealed class CreateBoneCommand : IEditorCommand
{
    private readonly RigDocument _doc;
    private readonly BoneData _newBone;
    public string Description => $"Create Bone '{_newBone.Name}'";

    public CreateBoneCommand(RigDocument doc, int parentIndex, string name, float localX, float localY, float rotation, float length)
    {
        _doc = doc;
        _newBone = new BoneData
        {
            Index = doc.Bones.Count,
            ParentIndex = Math.Clamp(parentIndex, -1, doc.Bones.Count - 1),
            Name = MakeUniqueBoneName(doc, name),
            X = localX,
            Y = localY,
            Rotation = rotation,
            Length = MathF.Max(0f, length),
            ScaleX = 1f,
            ScaleY = 1f
        };
    }

    public BoneData CreatedBone => _newBone;

    public void Execute()
    {
        _newBone.Index = _doc.Bones.Count;
        _doc.Bones.Add(_newBone);
    }

    public void Undo()
    {
        if (_doc.Bones.Count > 0 && ReferenceEquals(_doc.Bones[^1], _newBone))
            _doc.Bones.RemoveAt(_doc.Bones.Count - 1);
    }

    public static string MakeUniqueBoneName(RigDocument doc, string baseName)
    {
        var existing = new HashSet<string>(doc.Bones.Select(b => b.Name), StringComparer.Ordinal);
        if (!existing.Contains(baseName)) return baseName;
        for (int i = 2; i < 10000; i++)
        {
            string cand = $"{baseName}_{i}";
            if (!existing.Contains(cand)) return cand;
        }
        return $"{baseName}_{Guid.NewGuid():N}";
    }
}

public enum BatchRenameScope
{
    All,
    Bones,
    Slots,
    Attachments,
    Animations
}

/// <summary>
/// Atomic literal or regex Find & Replace across Bones, Slots, Attachments, and Animations (docs/04 §3.1 F4),
/// keeping all internal attachment references synchronized with full Undo/Redo.
/// </summary>
public sealed class BatchRenameCommand : IEditorCommand
{
    private readonly List<Action> _doActions = new();
    private readonly List<Action> _undoActions = new();
    public int MatchCount => _doActions.Count;
    public string Description { get; }

    public BatchRenameCommand(RigDocument doc, string find, string replace, BatchRenameScope scope, bool useRegex)
    {
        if (string.IsNullOrEmpty(find))
        {
            Description = "Batch Rename (empty)";
            return;
        }

        Regex? regex = useRegex ? new Regex(find, RegexOptions.Compiled) : null;
        string Transform(string s) => regex != null ? regex.Replace(s, replace) : s.Replace(find, replace, StringComparison.Ordinal);

        if (scope is BatchRenameScope.All or BatchRenameScope.Bones)
        {
            foreach (var b in doc.Bones)
            {
                string next = Transform(b.Name);
                if (next != b.Name && !string.IsNullOrWhiteSpace(next))
                {
                    var bone = b;
                    string prev = b.Name;
                    _doActions.Add(() => bone.Name = next);
                    _undoActions.Add(() => bone.Name = prev);
                }
            }
        }

        if (scope is BatchRenameScope.All or BatchRenameScope.Slots)
        {
            foreach (var s in doc.Slots)
            {
                string next = Transform(s.Name);
                if (next != s.Name && !string.IsNullOrWhiteSpace(next))
                {
                    var slot = s;
                    string prev = s.Name;
                    _doActions.Add(() => slot.Name = next);
                    _undoActions.Add(() => slot.Name = prev);
                }
            }
        }

        if (scope is BatchRenameScope.All or BatchRenameScope.Attachments)
        {
            // Per slot: the same name in another slot may keep its old name because the new one is taken there
            var attMap = new Dictionary<(int Slot, string Name), string>();
            var linkedMeshes = doc.Skins.SelectMany(s => s.Attachments.Values).SelectMany(m => m.Values)
                .OfType<MeshAttachment>().Where(m => m.ParentMesh != null).ToList();
            foreach (var skin in doc.Skins)
            {
                foreach (var kvSlot in skin.Attachments)
                {
                    var keys = kvSlot.Value.Keys.ToList();
                    foreach (var oldKey in keys)
                    {
                        string newKey = Transform(oldKey);
                        if (newKey != oldKey && !string.IsNullOrWhiteSpace(newKey) && !kvSlot.Value.ContainsKey(newKey))
                        {
                            attMap[(kvSlot.Key, oldKey)] = newKey;
                            var slotDict = kvSlot.Value;
                            var att = slotDict[oldKey];
                            foreach (var child in linkedMeshes.Where(m => ReferenceEquals(m.ParentMesh, att)))
                            {
                                string? prevParent = child.ParentMeshName;
                                _doActions.Add(() => child.ParentMeshName = newKey);
                                _undoActions.Add(() => child.ParentMeshName = prevParent);
                            }
                            string oldAttName = att.Name;
                            string newAttName = Transform(oldAttName);
                            _doActions.Add(() =>
                            {
                                slotDict.Remove(oldKey);
                                att.Name = newAttName;
                                slotDict[newKey] = att;
                            });
                            _undoActions.Add(() =>
                            {
                                slotDict.Remove(newKey);
                                att.Name = oldAttName;
                                slotDict[oldKey] = att;
                            });
                        }
                    }
                }
            }

            if (attMap.Count > 0)
            {
                foreach (var slot in doc.Slots)
                {
                    if (slot.AttachmentName != null && attMap.TryGetValue((slot.Index, slot.AttachmentName), out var mapped))
                    {
                        var s = slot;
                        string prev = slot.AttachmentName;
                        _doActions.Add(() => s.AttachmentName = mapped);
                        _undoActions.Add(() => s.AttachmentName = prev);
                    }
                }

                foreach (var anim in doc.Animations)
                {
                    foreach (var tl in anim.Timelines)
                    {
                        if (tl is SlotAttachmentTimeline sat)
                        {
                            for (int i = 0; i < sat.AttachmentNames.Length; i++)
                            {
                                string? cur = sat.AttachmentNames[i];
                                if (cur != null && attMap.TryGetValue((sat.SlotIndex, cur), out var mapped))
                                {
                                    int idx = i;
                                    var target = sat;
                                    _doActions.Add(() => target.AttachmentNames[idx] = mapped);
                                    _undoActions.Add(() => target.AttachmentNames[idx] = cur);
                                }
                            }
                        }
                        else if (tl is DeformTimeline dt && attMap.TryGetValue((dt.SlotIndex, dt.AttachmentName), out var mapped))
                        {
                            string prev = dt.AttachmentName;
                            var target = dt;
                            _doActions.Add(() => target.AttachmentName = mapped);
                            _undoActions.Add(() => target.AttachmentName = prev);
                        }
                    }
                }
            }
        }

        if (scope is BatchRenameScope.All or BatchRenameScope.Animations)
        {
            foreach (var a in doc.Animations)
            {
                string next = Transform(a.Name);
                if (next != a.Name && !string.IsNullOrWhiteSpace(next))
                {
                    var anim = a;
                    string prev = a.Name;
                    _doActions.Add(() => anim.Name = next);
                    _undoActions.Add(() => anim.Name = prev);
                    foreach (var clip in doc.MediaClips.Where(c => c.AnimationName == prev))
                    {
                        _doActions.Add(() => clip.AnimationName = next);
                        _undoActions.Add(() => clip.AnimationName = prev);
                    }
                }
            }
        }

        Description = $"Batch Rename '{find}' -> '{replace}' ({MatchCount} change(s))";
    }

    public void Execute()
    {
        for (int i = 0; i < _doActions.Count; i++) _doActions[i]();
    }

    public void Undo()
    {
        for (int i = _undoActions.Count - 1; i >= 0; i--) _undoActions[i]();
    }
}
