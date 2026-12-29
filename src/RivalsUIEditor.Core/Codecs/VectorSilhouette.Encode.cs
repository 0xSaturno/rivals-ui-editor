using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading.Tasks;
using RivalsUIEditor.Core.Editing;
using SkiaSharp;

namespace RivalsUIEditor.Core.Codecs;

/// <summary>Turns a picture into outlines and shaded triangles, within what the texture has room for.</summary>
public static partial class VectorSilhouette
{
    private const float Rim = 0.5009765625f; // outlines that leave the drawing close just outside it, so their edge does not show along the border
    private const float CellMargin = 0.002f; // edges this close to a cell still soften its pixels

    /// <summary>
    /// Redraws a square picture in the game's format. A picture with the shape of <paramref name="original"/> keeps its outlines, highlights and
    /// crease lines and only gets new shading. For anything else they are traced from the picture. The closer result wins.
    /// The background cutout comes from <paramref name="mask"/> when there is one: a picture of the same size, white where the game cuts.
    /// </summary>
    public static byte[] Encode(byte[] rgba, int size, byte[] original, byte[]? mask = null)
    {
        byte[] drawing = Encode(rgba, size, original);
        return mask == null ? drawing : WithMask(drawing, mask, size);
    }

    private static byte[] Encode(byte[] rgba, int size, byte[] original)
    {
        if (size < 16 || rgba.Length != size * size * 4) throw new ArgumentException("The picture has to be a square RGBA image.", nameof(rgba));
        var before = Render(original, size);
        if (rgba.AsSpan().SequenceEqual(before)) return original;

        var picture = new Vector4[size * size];
        for (int i = 0; i < picture.Length; i++)
            picture[i] = new Vector4(rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) / 255f;

        var traced = Trace(picture, size);
        Shade(traced, picture, size, new List<Patch>
        {
            new(new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1)),
            new(new Vector2(0, 0), new Vector2(1, 1), new Vector2(0, 1))
        });

        long moved = 0;
        for (int i = 3; i < rgba.Length; i += 4) moved += Math.Abs(rgba[i] - before[i]);
        if (moved > 255L * size * size / 20) return Pack(traced); // another shape

        var recolored = Unpack(original);
        var used = Enumerable.Range(0, Cells * Cells).Select(c => recolored[CellAt(c) + CellShading])
            .SelectMany(s => Enumerable.Range(0, Int(s.Y)).Select(i => TriangleId(recolored, s, i))).Distinct().Order();
        Shade(recolored, picture, size, used.Select(id =>
        {
            var (a, b, c) = Corners(recolored, id);
            return new Patch(a, b, c);
        }).ToList());
        return Pack(Difference(recolored, rgba, size) <= Difference(traced, rgba, size) ? recolored : traced);
    }

    /// <summary>Swaps the background cutout. The art keeps its edges as they are, and the mask gets as many corners as there is room left for.</summary>
    private static byte[] WithMask(byte[] drawing, byte[] mask, int size)
    {
        if (mask.Length != size * size * 4) throw new ArgumentException("The mask has to be as big as the picture.", nameof(mask));
        var field = new float[size * size];
        for (int i = 0; i < field.Length; i++)
            field[i] = (mask[i * 4] + mask[i * 4 + 1] + mask[i * 4 + 2]) / 765f * mask[i * 4 + 3] / 255f - 0.5f;

        var t = Unpack(drawing);
        var old = t.AsSpan(Edges, MostEdges).ToArray();
        var art = new List<Vector4>();
        var moved = new Dictionary<(int First, int Count), int>(); // outlines may use the same edges, which stay shared
        for (int cell = 0; cell < Cells * Cells; cell++)
        {
            Vector4 masks = t[CellAt(cell) + CellMasks], shapes = t[CellAt(cell) + CellArt];
            foreach (var (first, count) in new[] { (Int(masks.Z), Int(masks.W) >> 1), (Int(shapes.X), Int(shapes.Y) >> 1), (Int(shapes.Z), Int(shapes.W) >> 1) })
                if (moved.TryAdd((first, count), art.Count)) art.AddRange(old.AsSpan(first, count));
        }

        var rings = Contours(field, size);
        float step = 0.35f * size / 1024f;
        var edges = EdgesOf(rings, step, size);
        bool any = edges.Count > 0;
        while (Room(edges) + art.Count > MostEdges) edges = EdgesOf(rings, step *= 1.3f, size);
        if (any && edges.Count == 0) throw new InvalidOperationException("The mask or the art is too detailed. Use a simpler mask.");

        Array.Clear(t, Edges, MostEdges);
        art.CopyTo(t, Edges);
        int used = art.Count;
        var maskCells = WriteOutline(t, edges, ref used);
        for (int cell = 0; cell < Cells * Cells; cell++)
        {
            float Moved(float first, float count) => moved[(Int(first), Int(count) >> 1)];
            int at = CellAt(cell);
            Vector4 masks = t[at + CellMasks], shapes = t[at + CellArt];
            t[at + CellMasks] = new Vector4(maskCells[cell], Moved(masks.Z, masks.W), masks.W);
            t[at + CellArt] = new Vector4(Moved(shapes.X, shapes.Y), shapes.Y, Moved(shapes.Z, shapes.W), shapes.W);
        }
        return Pack(t);
    }

    /// <summary>How far a drawing is from the picture. Squared per block, so a small part that is clearly wrong weighs more than faint noise everywhere.</summary>
    private static double Difference(Vector4[] t, byte[] rgba, int size)
    {
        const int block = 32;
        var drawn = Render(t, size);
        int across = (size + block - 1) / block;
        var sums = new double[across * across];
        for (int i = 0; i < size * size; i++)
        {
            int o = i * 4, a = rgba[o + 3], b = drawn[o + 3];
            double sum = (a - b) * (a - b);
            for (int k = 0; k < 3; k++)
            {
                double d = (rgba[o + k] * a - drawn[o + k] * b) / 255.0;
                sum += d * d;
            }
            sums[i / size / block * across + i % size / block] += sum;
        }
        return sums.Sum(s => s * s);
    }

    // ---- Outlines ----

    private static Vector4[] Trace(Vector4[] picture, int size)
    {
        // The edge is where the alpha falls to half of what it is next to it. So hard edges sit right, and soft ones run out to nearly nothing.
        var alpha = Array.ConvertAll(picture, p => p.W);
        var near = Spread(alpha, size, MathF.Max);
        var art = new float[alpha.Length];
        for (int i = 0; i < art.Length; i++) art[i] = alpha[i] - MathF.Max(near[i] * 0.5f, 0.02f);

        var white = Array.ConvertAll(picture, p => p.W < 0.02f ? 0f : MathF.Min(MathF.Min(p.X, p.Y), p.Z));
        var (most, least) = (Spread(white, size, MathF.Max), Spread(white, size, MathF.Min));
        var shine = new float[alpha.Length];
        for (int i = 0; i < shine.Length; i++) shine[i] = white[i] - (most[i] < 0.85f ? 1f : Math.Clamp((most[i] + least[i]) / 2f, 0.6f, 0.85f));

        var (artRings, maskRings, shineRings) = (Contours(art, size), Contours(FillToTheRight(art, size), size), Contours(shine, size));

        // Coarser until the edges fit: the highlights when they take most of the room, the shape otherwise.
        float scale = size / 1024f, shapeStep = 0.35f * scale, shineStep = 0.35f * scale;
        List<Vector4> mask, shape, highlights;
        while (true)
        {
            (mask, shape, highlights) = (EdgesOf(maskRings, shapeStep, size), EdgesOf(artRings, shapeStep, size), EdgesOf(shineRings, shineStep, size));
            int shapeRoom = Room(mask) + Room(shape), shineRoom = Room(highlights);
            if (shapeRoom + shineRoom <= MostEdges) break;
            if (shineRoom > shapeRoom / 2) shineStep *= 1.3f;
            else shapeStep *= 1.3f;
        }

        var t = new Vector4[TextureSize * TextureSize];
        t[Header] = new Vector4(1.2f, 1.2f, 0f, 0f);
        int used = 0;
        var maskCells = WriteOutline(t, mask, ref used);
        var shapeCells = WriteOutline(t, shape, ref used);
        var shineCells = WriteOutline(t, highlights, ref used);
        for (int cell = 0; cell < Cells * Cells; cell++)
        {
            int at = CellAt(cell);
            t[at + CellMasks] = new Vector4(maskCells[cell], shapeCells[cell].X, shapeCells[cell].Y);
            t[at + CellArt] = new Vector4(shapeCells[cell], shineCells[cell].X, shineCells[cell].Y);
            t[at + CellHighlight] = new Vector4(0f, 1f, 1f, 1f);
        }
        return t;
    }

    /// <summary>The highest or lowest value within two pixels.</summary>
    private static float[] Spread(float[] values, int size, Func<float, float, float> pick)
    {
        float[] Pass(float[] from, int step, Func<int, int> along)
        {
            var to = new float[from.Length];
            Parallel.For(0, size, y =>
            {
                for (int i = y * size; i < (y + 1) * size; i++)
                {
                    int at = along(i);
                    float v = from[i];
                    for (int d = -2; d <= 2; d++)
                        if (at + d >= 0 && at + d < size) v = pick(v, from[i + d * step]);
                    to[i] = v;
                }
            });
            return to;
        }
        return Pass(Pass(values, 1, i => i % size), size, i => i / size);
    }

    /// <summary>The shape the game cuts out of the page background: everything from the hero's left edge to the right border. Rows without art follow the nearest one that has some.</summary>
    private static float[] FillToTheRight(float[] art, int size)
    {
        var lefts = Enumerable.Range(0, size).Select(y => Array.FindIndex(art, y * size, size, v => v >= 0f)).ToArray();
        var rows = Enumerable.Range(0, size).Where(y => lefts[y] >= 0).ToList();
        if (rows.Count == 0) return art;
        var filled = new float[art.Length];
        for (int y = 0; y < size; y++)
        {
            int row = lefts[y] >= 0 ? y : rows.MinBy(r => Math.Abs(r - y));
            int left = lefts[row] - row * size;
            for (int x = 0; x < size; x++)
            {
                float v = row == y ? art[y * size + x] : x < left ? -0.25f : 0.25f;
                filled[y * size + x] = x > left && v < 0f ? 0.25f : v;
            }
        }
        return filled;
    }

    /// <summary>The closed lines around everything that is zero or more (marching squares), in pixels. Shapes that reach the border close outside it.</summary>
    private static List<List<SKPoint>> Contours(float[] field, int size)
    {
        int n = size + 4; // one more sample that repeats the border, and then nothing, on every side
        float At(int x, int y) => x == 0 || y == 0 || x == n - 1 || y == n - 1 ? -1f : field[Math.Clamp(y - 2, 0, size - 1) * size + Math.Clamp(x - 2, 0, size - 1)];

        // A crossing is on the way right (even) or down (odd) from a sample. Every cell leads its way out of the shape on to the next way in.
        var next = new int[n * n * 2];
        Parallel.For(0, n - 1, y =>
        {
            Span<bool> inside = stackalloc bool[4];
            Span<int> sides = stackalloc int[4];
            for (int x = 0; x < n - 1; x++)
            {
                (inside[0], inside[1], inside[2], inside[3]) = (At(x, y) >= 0f, At(x + 1, y) >= 0f, At(x + 1, y + 1) >= 0f, At(x, y + 1) >= 0f);
                if (inside[0] == inside[1] && inside[1] == inside[2] && inside[2] == inside[3]) continue;
                int here = (y * n + x) * 2;
                (sides[0], sides[1], sides[2], sides[3]) = (here, here + 3, here + n * 2, here + 1);
                for (int s = 0; s < 4; s++)
                {
                    if (!inside[s] || inside[(s + 1) & 3]) continue;
                    int into = s + 1;
                    while (inside[into & 3] || !inside[(into + 1) & 3]) into++;
                    next[sides[s]] = sides[into & 3] + 1;
                }
            }
        });

        var rings = new List<List<SKPoint>>();
        for (int start = 0; start < next.Length; start++)
        {
            if (next[start] == 0) continue;
            var ring = new List<SKPoint>();
            for (int i = start; next[i] != 0;)
            {
                int x = i / 2 % n, y = i / 2 / n;
                float a = At(x, y), b = (i & 1) == 0 ? At(x + 1, y) : At(x, y + 1), along = a / (a - b);
                ring.Add((i & 1) == 0 ? new SKPoint(x - 1.5f + along, y - 1.5f) : new SKPoint(x - 1.5f, y - 1.5f + along));
                (i, next[i]) = (next[i] - 1, 0);
            }
            rings.Add(ring);
        }
        return rings;
    }

    /// <summary>The outline with as few corners as <paramref name="step"/> pixels of play allow, in the texture's own coordinates and precision.</summary>
    private static List<Vector4> EdgesOf(List<List<SKPoint>> rings, float step, int size)
    {
        float Place(float pixels)
        {
            float v = pixels / size - 0.5f, border = 0.5f - 0.25f / size;
            return v < -border ? -Rim : v > border ? Rim : (float)(Half)v;
        }
        var edges = new List<Vector4>();
        foreach (var ring in rings)
        {
            if (ring.Count < 3 || Math.Abs(MeshEditor.Area(ring)) < 24f * step) continue; // specks
            var corners = MeshEditor.Simplify(ring, step, _ => false).Select(p => new Vector2(Place(p.X), Place(p.Y))).ToList();
            for (int i = 0; i < corners.Count; i++)
            {
                var (a, b) = (corners[i], corners[(i + 1) % corners.Count]);
                if (a != b) edges.Add(new Vector4(a, b.X, b.Y));
            }
        }
        return edges;
    }

    private static int Room(List<Vector4> edges) => PerCell(edges).Sum(c => c.Count); // an edge is stored once for every cell it touches

    private static List<Vector4>[] PerCell(List<Vector4> edges)
    {
        var cells = Enumerable.Range(0, Cells * Cells).Select(_ => new List<Vector4>()).ToArray();
        foreach (var e in edges)
        {
            var (a, b) = Segment(e);
            foreach (int cell in CellsAt(Vector2.Min(a, b), Vector2.Max(a, b)))
                if (Touches(cell, a, b, b)) cells[cell].Add(e);
        }
        return cells;
    }

    /// <summary>Puts an outline's edges in the texture. Returns what each cell needs to find its own: the first one, and their number with a bit for whether the cell's corner is inside.</summary>
    private static Vector2[] WriteOutline(Vector4[] t, List<Vector4> edges, ref int used)
    {
        var cells = PerCell(edges);
        var found = new Vector2[cells.Length];
        for (int cell = 0; cell < cells.Length; cell++)
        {
            var corner = CornerOf(cell % Cells, cell / Cells);
            int inside = 0;
            foreach (var e in edges)
            {
                var (a, b) = Segment(e);
                if (a.Y > corner.Y != b.Y > corner.Y && corner.X < a.X + (corner.Y - a.Y) / (b.Y - a.Y) * (b.X - a.X)) inside ^= 1;
            }
            found[cell] = new Vector2(used, cells[cell].Count * 2 + inside);
            cells[cell].CopyTo(t, Edges + used);
            used += cells[cell].Count;
        }
        return found;
    }

    private static IEnumerable<int> CellsAt(Vector2 low, Vector2 high)
    {
        static int Cell(float v) => Math.Clamp((int)(v * Cells), 0, Cells - 1);
        for (int y = Cell(low.Y - CellMargin); y <= Cell(high.Y + CellMargin); y++)
            for (int x = Cell(low.X - CellMargin); x <= Cell(high.X + CellMargin); x++) yield return y * Cells + x;
    }

    /// <summary>Whether a triangle, or an edge when two corners are the same, reaches into a cell or right up to it.</summary>
    private static bool Touches(int cell, Vector2 a, Vector2 b, Vector2 c)
    {
        const float half = 0.5f / Cells + CellMargin;
        var middle = new Vector2((cell % Cells + 0.5f) / Cells, (cell / Cells + 0.5f) / Cells);
        bool Apart(Vector2 axis)
        {
            float room = half * (MathF.Abs(axis.X) + MathF.Abs(axis.Y));
            float x = Vector2.Dot(a - middle, axis), y = Vector2.Dot(b - middle, axis), z = Vector2.Dot(c - middle, axis);
            return MathF.Min(MathF.Min(x, y), z) > room || MathF.Max(MathF.Max(x, y), z) < -room;
        }
        static Vector2 Across(Vector2 v) => new(-v.Y, v.X);
        return !Apart(Vector2.UnitX) && !Apart(Vector2.UnitY) && !Apart(Across(b - a)) && !Apart(Across(c - b)) && !Apart(Across(a - c));
    }

    // ---- Shading ----

    /// <summary>A triangle of the new shading, with the best way to cut it in two: a line from one corner to a point on the opposite edge.</summary>
    private sealed class Patch(Vector2 a, Vector2 b, Vector2 c)
    {
        public readonly Vector2[] Corners = { a, b, c };
        public Vector4[] Colors = new Vector4[3];
        public int CutFrom;
        public float CutAt;
        public double Gain; // how much error the cut takes away
    }

    /// <summary>Fills in the triangles, their colors and the highlight colors. Starts from the given triangles and cuts those that miss the picture most until there are as many as fit.</summary>
    private static void Shade(Vector4[] t, Vector4[] picture, int size, List<Patch> start)
    {
        var (goal, weight) = Unlayer(t, picture, size, out var average);
        t[Header].W = average.X;
        t[Header + 1] = new Vector4(average.Y, average.Z, 0f, 0f);
        Parallel.ForEach(start, p =>
        {
            var middle = (p.Corners[0] + p.Corners[1] + p.Corners[2]) / 3f * size;
            int pixel = Math.Clamp((int)middle.Y, 0, size - 1) * size + Math.Clamp((int)middle.X, 0, size - 1);
            Array.Fill(p.Colors, weight[pixel].X > 0f ? goal[pixel] : average); // for one too small to see
            Fit(p, goal, weight, size);
        });

        for (int most = MostTriangles; ; most = most * 3 / 4)
        {
            var patches = Refine(start, most, goal, weight, size);
            var lists = Enumerable.Range(0, Cells * Cells).Select(_ => new List<int>()).ToArray();
            for (int i = 0; i < patches.Count; i++)
            {
                var c = patches[i].Corners;
                foreach (int cell in CellsAt(Vector2.Min(Vector2.Min(c[0], c[1]), c[2]), Vector2.Max(Vector2.Max(c[0], c[1]), c[2])))
                    if (Touches(cell, c[0], c[1], c[2])) lists[cell].Add(i);
            }
            if (lists.Sum(l => (l.Count + 3) / 4) > MostIdTexels) continue; // many long ones, each in a lot of cells

            Array.Clear(t, Triangles, Lines - Triangles);
            for (int i = 0; i < patches.Count; i++)
            {
                var (c, colors) = (patches[i].Corners.Select(p => p - new Vector2(0.5f)).ToArray(), patches[i].Colors);
                t[Triangles + i * 2] = new Vector4(c[0], c[1].X, c[1].Y);
                t[Triangles + i * 2 + 1] = new Vector4(c[2], 0f, 0f);
                (t[ColorsA + i], t[ColorsB + i], t[ColorsC + i]) = (colors[0], colors[1], colors[2]);
            }
            int used = 0;
            for (int cell = 0; cell < lists.Length; cell++)
            {
                ref var shading = ref t[CellAt(cell) + CellShading];
                (shading.X, shading.Y) = (used, lists[cell].Count);
                for (int i = 0; i < lists[cell].Count; i++) t[TriangleIds + used + (i >> 2)][i & 3] = lists[cell][i];
                used += (lists[cell].Count + 3) / 4;
            }
            return;
        }
    }

    /// <summary>
    /// The color and alpha the triangles need so that the drawing matches the picture once outlines, creases and highlights are on top, and how much
    /// each pixel says about them (color, alpha). Sets the highlight colors as well.
    /// </summary>
    private static (Vector4[] Goal, Vector2[] Weight) Unlayer(Vector4[] t, Vector4[] picture, int size, out Vector4 average)
    {
        var layers = new Layers[picture.Length];
        Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++) layers[y * size + x] = LayersAt(t, (x + 0.5f) / size, (y + 0.5f) / size, 1f / size);
        });

        var goal = new Vector4[picture.Length];
        var weight = new Vector2[picture.Length];
        var tints = new Vector4[Cells * Cells];
        var sum = Vector4.Zero;
        for (int i = 0; i < picture.Length; i++)
        {
            ref readonly var l = ref layers[i];
            var p = picture[i];
            if (l.Highlight > 0.95f && p.W > 0.02f)
                tints[i / size * Cells / size * Cells + i % size * Cells / size] += new Vector4(p.X, p.Y, p.Z, 1f);
            if (l.Coverage < 0.02f) continue;

            var creases = Vector3.Max(l.Creases, new Vector3(0.05f));
            var rgb = Vector3.Clamp(new Vector3(p.X, p.Y, p.Z) / creases, Vector3.Zero, Vector3.One);
            goal[i] = new Vector4(rgb, Math.Clamp((p.W - l.BaseAlpha * (1f - l.Coverage)) / l.Coverage, 0f, 1f));
            float seen = p.W * creases.Y;
            weight[i] = new Vector2(l.Highlight < 0.02f ? seen * seen : 0f, l.Coverage * l.Coverage);
            sum += new Vector4(rgb, 1f) * weight[i].X;
        }
        average = sum.W > 0f ? new Vector4(sum.X, sum.Y, sum.Z, sum.W) / sum.W : Vector4.One;

        while (tints.Any(c => c.W > 0f) && tints.Any(c => c.W == 0f)) // cells without a highlight take the color next to them
            tints = tints.Select((c, i) => c.W > 0f ? c : new[] { i % Cells > 0 ? i - 1 : i, i % Cells < Cells - 1 ? i + 1 : i, i - Cells, i + Cells }
                .Where(k => k >= 0 && k < tints.Length).Aggregate(Vector4.Zero, (s, k) => s + tints[k])).ToArray();
        for (int cell = 0; cell < tints.Length && tints[cell].W > 0f; cell++)
        {
            ref var highlight = ref t[CellAt(cell) + CellHighlight];
            var c = tints[cell] / tints[cell].W;
            highlight = new Vector4(highlight.X, c.X, c.Y, c.Z);
        }
        return (goal, weight);
    }

    private static List<Patch> Refine(List<Patch> start, int most, Vector4[] goal, Vector2[] weight, int size)
    {
        var queue = new PriorityQueue<Patch, double>(start.Select(p => (p, -p.Gain)));
        double enough = 2e-8 * size * size; // of a pixel that is all wrong
        while (queue.Count < most && queue.TryPeek(out var p, out _) && p.Gain > enough)
        {
            queue.Dequeue();
            int k = p.CutFrom, i = (k + 1) % 3, j = (k + 2) % 3;
            var middle = Vector2.Lerp(p.Corners[i], p.Corners[j], p.CutAt);
            var color = Vector4.Lerp(p.Colors[i], p.Colors[j], p.CutAt);
            var one = new Patch(p.Corners[k], p.Corners[i], middle) { Colors = new[] { p.Colors[k], p.Colors[i], color } };
            var two = new Patch(p.Corners[k], middle, p.Corners[j]) { Colors = new[] { p.Colors[k], color, p.Colors[j] } };
            Parallel.Invoke(() => Fit(one, goal, weight, size), () => Fit(two, goal, weight, size));
            queue.Enqueue(one, -one.Gain);
            queue.Enqueue(two, -two.Gain);
        }
        return queue.UnorderedItems.Select(e => e.Element).ToList();
    }

    private const int Cuts = 24, SumLength = 7; // places to cut an edge at, and the vectors of a least-squares sum

    /// <summary>Finds the corner colors that come closest to the picture inside a triangle, and its best cut.</summary>
    private static void Fit(Patch patch, Vector4[] goal, Vector2[] weight, int size)
    {
        var (a, b, c) = (patch.Corners[0] * size, patch.Corners[1] * size, patch.Corners[2] * size);
        float area = Cross(b - a, c - a);
        patch.Gain = 0;
        if (MathF.Abs(area) < 1f) return;
        int step = Math.Max(1, (int)MathF.Sqrt(MathF.Abs(area) / 8000f)); // large triangles get by with a sample of their pixels

        Span<Vector256<double>> bins = stackalloc Vector256<double>[3 * Cuts * SumLength];
        bins.Clear();
        Span<Vector256<double>> packed = stackalloc Vector256<double>[SumLength];
        packed.Clear();
        var one = MemoryMarshal.Cast<Vector256<double>, double>(packed);
        Span<float> ends = stackalloc float[2];
        int First(float at) => (int)MathF.Ceiling((at - 0.5f) / step - (step >> 1) / (float)step) * step + (step >> 1);

        int bottom = Math.Min(size, First(MathF.Max(MathF.Max(a.Y, b.Y), c.Y)));
        for (int y = Math.Max(step >> 1, First(MathF.Min(MathF.Min(a.Y, b.Y), c.Y))); y < bottom; y += step)
        {
            int crossings = 0;
            for (int e = 0; e < 3; e++)
            {
                var (from, to) = (patch.Corners[e] * size, patch.Corners[(e + 1) % 3] * size);
                if (from.Y <= y + 0.5f != to.Y <= y + 0.5f && crossings < 2) ends[crossings++] = from.X + (y + 0.5f - from.Y) / (to.Y - from.Y) * (to.X - from.X);
            }
            if (crossings < 2) continue;
            int right = Math.Min(size, First(MathF.Max(ends[0], ends[1])));
            for (int x = Math.Max(step >> 1, First(MathF.Min(ends[0], ends[1]))); x < right; x += step)
            {
                var w = weight[y * size + x];
                if (w == Vector2.Zero) continue;
                var g = goal[y * size + x];
                var p = new Vector2(x + 0.5f, y + 0.5f) - a;
                float wb = Cross(p, c - a) / area, wc = Cross(b - a, p) / area, wa = 1f - wb - wc;
                double raa = w.X * wa * wa, rab = w.X * wa * wb, rac = w.X * wa * wc, rbb = w.X * wb * wb, rbc = w.X * wb * wc, rcc = w.X * wc * wc;
                (one[0], one[1], one[2], one[3], one[4], one[5]) = (raa, rab, rac, rbb, rbc, rcc);
                double ra = w.X * wa, rb = w.X * wb, rc = w.X * wc;
                (one[6], one[7], one[8]) = (ra * g.X, rb * g.X, rc * g.X);
                (one[9], one[10], one[11]) = (ra * g.Y, rb * g.Y, rc * g.Y);
                (one[12], one[13], one[14]) = (ra * g.Z, rb * g.Z, rc * g.Z);
                one[15] = w.X * (g.X * g.X + g.Y * g.Y + g.Z * g.Z);
                (one[16], one[17], one[18], one[19], one[20], one[21]) = (w.Y * wa * wa, w.Y * wa * wb, w.Y * wa * wc, w.Y * wb * wb, w.Y * wb * wc, w.Y * wc * wc);
                (one[22], one[23], one[24], one[25]) = (w.Y * wa * g.W, w.Y * wb * g.W, w.Y * wc * g.W, w.Y * g.W * g.W);
                Add(bins, 0, wb, wc, packed);
                Add(bins, 1, wc, wa, packed);
                Add(bins, 2, wa, wb, packed);
            }
        }

        Span<Vector256<double>> total = stackalloc Vector256<double>[SumLength], low = stackalloc Vector256<double>[SumLength], high = stackalloc Vector256<double>[SumLength];
        total.Clear();
        for (int bin = 0; bin < Cuts; bin++)
            for (int i = 0; i < SumLength; i++) total[i] += bins[bin * SumLength + i];
        var before = patch.Colors;
        patch.Colors = new Vector4[3];
        double whole = Solve(total, before, patch.Colors);

        for (int k = 0; k < 3; k++)
        {
            var (from, i, j) = (patch.Corners[k] * size, patch.Corners[(k + 1) % 3] * size, patch.Corners[(k + 2) % 3] * size);
            low.Clear();
            for (int cut = 1; cut < Cuts; cut++)
            {
                for (int n = 0; n < SumLength; n++)
                {
                    low[n] += bins[(k * Cuts + cut - 1) * SumLength + n];
                    high[n] = total[n] - low[n];
                }
                float at = cut / (float)Cuts;
                var middle = Vector2.Lerp(i, j, at);
                if (Thin(from, i, middle) || Thin(from, middle, j)) continue;
                double gain = (whole - Solve(low, patch.Colors, default) - Solve(high, patch.Colors, default)) * step * step;
                if (gain > patch.Gain) (patch.Gain, patch.CutFrom, patch.CutAt) = (gain, k, at);
            }
        }

        static bool Thin(Vector2 a, Vector2 b, Vector2 c) =>
            MathF.Abs(Cross(b - a, c - a)) < 1.5f * MathF.Sqrt(MathF.Max(MathF.Max(Vector2.DistanceSquared(a, b), Vector2.DistanceSquared(b, c)), Vector2.DistanceSquared(a, c)));
    }

    private static void Add(Span<Vector256<double>> bins, int corner, float near, float far, Span<Vector256<double>> sum)
    {
        float both = near + far;
        int at = (corner * Cuts + (both > 1e-6f ? Math.Clamp((int)(far / both * Cuts), 0, Cuts - 1) : 0)) * SumLength;
        for (int i = 0; i < SumLength; i++) bins[at + i] += sum[i];
    }

    /// <summary>
    /// The corner colors with the least squared error for a sum over pixels, and that error. Few pixels say little about a slope, so it is held back
    /// a bit, and without any the colors stay at <paramref name="near"/>.
    /// </summary>
    private static double Solve(ReadOnlySpan<Vector256<double>> packed, Vector4[] near, Span<Vector4> colors)
    {
        var sum = MemoryMarshal.Cast<Vector256<double>, double>(packed);
        double error = 0;
        for (int part = 0; part < 2; part++) // color, then alpha
        {
            var n = sum.Slice(part * 16, 6);
            double flat = 0.01;
            const double keep = 1e-3;
            double aa = n[0] + 2 * flat + keep, ab = n[1] - flat, ac = n[2] - flat, bb = n[3] + 2 * flat + keep, bc = n[4] - flat, cc = n[5] + 2 * flat + keep;
            double iaa = bb * cc - bc * bc, iab = ac * bc - ab * cc, iac = ab * bc - ac * bb;
            double scale = 1 / (aa * iaa + ab * iab + ac * iac);
            double ibb = (aa * cc - ac * ac) * scale, ibc = (ab * ac - aa * bc) * scale, icc = (aa * bb - ab * ab) * scale;
            (iaa, iab, iac) = (iaa * scale, iab * scale, iac * scale);

            int channels = part == 0 ? 3 : 1;
            error += sum[part * 16 + 6 + channels * 3];
            for (int channel = 0; channel < channels; channel++)
            {
                int k = part == 0 ? channel : 3;
                var s = sum.Slice(part * 16 + 6 + channel * 3, 3);
                double x = s[0] + keep * near[0][k], y = s[1] + keep * near[1][k], z = s[2] + keep * near[2][k];
                double a = iaa * x + iab * y + iac * z, b = iab * x + ibb * y + ibc * z, c = iac * x + ibc * y + icc * z;
                error += a * (n[0] * a + 2 * (n[1] * b + n[2] * c)) + b * (n[3] * b + 2 * n[4] * c) + n[5] * c * c - 2 * (a * s[0] + b * s[1] + c * s[2]);
                if (colors.IsEmpty) continue;
                (colors[0][k], colors[1][k], colors[2][k]) = ((float)a, (float)b, (float)c);
            }
        }
        return error;
    }
}
