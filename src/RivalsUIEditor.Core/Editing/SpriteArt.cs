using System;
using System.Collections.Generic;
using System.Linq;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Editing;

/// <summary>Where the old picture of a sprite is on its new, larger canvas (from the top left, in px).</summary>
public sealed record CanvasGrowth(string Sprite, int OldWidth, int OldHeight, int NewWidth, int NewHeight, int X, int Y)
{
    /// <summary>
    /// Finds the unchanged old picture in a larger new one. Null unless most of it is there pixel for pixel, in one place only:
    /// a wrong guess would move the layer.
    /// </summary>
    public static CanvasGrowth? Find(AtlasDocument? before, AtlasDocument now, string sprite)
    {
        if (before?.FindRegion(sprite) is not { } was || now.FindRegion(sprite) is not { } region) return null;
        int roomX = region.OriginalWidth - was.OriginalWidth, roomY = region.OriginalHeight - was.OriginalHeight;
        if (roomX < 0 || roomY < 0 || roomX + roomY == 0) return null;
        var old = AtlasUnpacker.ExtractRegion(before, was);
        var picture = AtlasUnpacker.ExtractRegion(now, region);

        var visible = Enumerable.Range(0, old.Width * old.Height).Where(i => old.RgbaBytes[i * 4 + 3] >= SpriteArt.Visible).ToArray();
        if (visible.Length < 16) return null;
        var random = new Random(1);
        var samples = Enumerable.Range(0, 300).Select(_ => visible[random.Next(visible.Length)]).ToArray();
        var found = new List<(int X, int Y, int Off)>();
        for (int y = 0; y <= roomY; y++)
            for (int x = 0; x <= roomX; x++)
            {
                int off = 0, misses = 0;
                foreach (int s in samples)
                {
                    int a = s * 4, b = ((s / old.Width + y) * picture.Width + s % old.Width + x) * 4, d = 0;
                    for (int c = 0; c < 4; c++) d = Math.Max(d, Math.Abs(old.RgbaBytes[a + c] - picture.RgbaBytes[b + c]) * (c < 3 ? old.RgbaBytes[a + 3] : 255) / 255);
                    off += Math.Min(d, 64);
                    if (d > 5 && ++misses > samples.Length / 4) break; // up to a quarter may be painted over
                }
                if (misses <= samples.Length / 4) found.Add((x, y, off));
            }
        if (found.Count == 0) return null;
        var best = found.MinBy(f => f.Off);
        if (found.Any(f => f.Off <= best.Off + samples.Length && Math.Max(Math.Abs(f.X - best.X), Math.Abs(f.Y - best.Y)) > 2)) return null;
        return new(sprite, old.Width, old.Height, picture.Width, picture.Height, best.X, best.Y);
    }
}

/// <summary>What a new picture of a sprite adds to the old one, in square cells of <paramref name="Step"/> px.</summary>
public sealed record SpriteArt(string Sprite, AtlasRegion Region, int Width, int Height, int Step, int VisibleCells, List<(int X, int Y)> Added)
{
    internal const int Visible = 24; // least alpha that counts as art, same as Auto-Trace

    /// <summary>Without an old picture everything counts as added. Null when the sprite isn't in the atlas.</summary>
    public static SpriteArt? Compare(AtlasDocument? before, AtlasDocument now, string sprite, CanvasGrowth? grown = null)
    {
        if (now.FindRegion(sprite) is not { } region) return null;
        var picture = AtlasUnpacker.ExtractRegion(now, region);
        var old = before?.FindRegion(sprite) is { } was ? AtlasUnpacker.ExtractRegion(before, was) : null;
        int OldAlpha(int x, int y)
        {
            if (old == null) return 0;
            (x, y) = grown != null ? (x - grown.X, y - grown.Y) : (x * old.Width / picture.Width, y * old.Height / picture.Height);
            return x < 0 || y < 0 || x >= old.Width || y >= old.Height ? 0 : old.RgbaBytes[(y * old.Width + x) * 4 + 3];
        }

        int step = Math.Max(1, Math.Max(picture.Width, picture.Height) / 256), visible = 0;
        var added = new List<(int, int)>();
        for (int y = step / 2; y < picture.Height; y += step)
            for (int x = step / 2; x < picture.Width; x += step)
            {
                int alpha = picture.RgbaBytes[(y * picture.Width + x) * 4 + 3];
                if (alpha < Visible) continue;
                visible++;
                if (alpha >= OldAlpha(x, y) + Visible) added.Add((x / step, y / step)); // the game's own meshes cut faint edges, those can stay cut
            }
        return new(sprite, region, picture.Width, picture.Height, step, visible, added);
    }
}

/// <summary>Grows layers together with the canvas of their sprite, so the old picture stays exactly where it was.</summary>
public sealed class GrowCanvasCommand : IEditorCommand
{
    private readonly RigDocument _doc;
    private readonly List<Action> _do = new(), _undo = new();
    public string Description => "Grow Canvas";

    public GrowCanvasCommand(RigDocument doc, IEnumerable<CanvasGrowth> growths)
    {
        _doc = doc;
        var attachments = doc.Skins.SelectMany(s => s.Attachments.Values).SelectMany(byName => byName.Values).Distinct().ToList();
        foreach (var g in growths)
        {
            float growX = g.NewWidth / (float)g.OldWidth, growY = g.NewHeight / (float)g.OldHeight;
            foreach (var r in attachments.OfType<RegionAttachment>().Where(r => r.Path == g.Sprite))
            {
                // The new middle, seen from the old one
                float x = (g.NewWidth / 2f - g.X - g.OldWidth / 2f) * r.Width / g.OldWidth * r.ScaleX, y = -(g.NewHeight / 2f - g.Y - g.OldHeight / 2f) * r.Height / g.OldHeight * r.ScaleY;
                var (sin, cos) = MathF.SinCos(r.Rotation * (MathF.PI / 180f));
                var was = (r.X, r.Y, r.Width, r.Height);
                var now = (r.X + x * cos - y * sin, r.Y + x * sin + y * cos, r.Width * growX, r.Height * growY);
                _do.Add(() => (r.X, r.Y, r.Width, r.Height) = now);
                _undo.Add(() => (r.X, r.Y, r.Width, r.Height) = was);
            }
            foreach (var m in attachments.OfType<MeshAttachment>().Where(m => m.Path == g.Sprite))
            {
                var was = (m.RegionUVs, m.Width, m.Height);
                var now = (m.RegionUVs.Select((c, i) => i % 2 == 0 ? (c * g.OldWidth + g.X) / g.NewWidth : (c * g.OldHeight + g.Y) / g.NewHeight).ToArray(), m.Width * growX, m.Height * growY);
                _do.Add(() => (m.RegionUVs, m.Width, m.Height) = now);
                _undo.Add(() => (m.RegionUVs, m.Width, m.Height) = was);
            }
        }
    }

    /// <summary>Sprites that share a mesh with another sprite. They can't grow: linked meshes share their UVs, so the other one would move.</summary>
    public static HashSet<string> CannotGrow(RigDocument doc) =>
        doc.Skins.SelectMany(s => s.Attachments.Values).SelectMany(byName => byName.Values).OfType<MeshAttachment>()
            .GroupBy(m => m.VertexData, m => m.Path).Where(g => g.Distinct().Skip(1).Any()).SelectMany(g => g).ToHashSet();

    public void Execute() => Run(_do);
    public void Undo() => Run(_undo);

    private void Run(List<Action> steps)
    {
        foreach (var step in steps) step();
        _doc.BindAtlasRegions();
    }
}
