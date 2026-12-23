using System.Numerics;

namespace SirenBox.LeapOfFaith.Nav;

/// <summary>碰撞网格的查询：脚下的地面、身体能不能站在这里、一段移动会不会撞墙。</summary>
public sealed class Terrain
{
    /// <summary>材质里带这一位的三角形才会挡住角色；其余只影响镜头。</summary>
    private const ulong SolidMaterial = 0x2000;

    /// <summary>法线竖直分量小于它的面站不住（约 53 度，实测 0.63 能正常走上去）。</summary>
    public const float WalkableNormal = 0.6f;

    /// <summary>铺满整张地图的大平面是掉落判定面，掉上去会被送回起点，不能当路走。</summary>
    private const float VoidArea = 5000f;

    private const float CellSize = 1f;

    private readonly Triangle[] triangles;
    private readonly Vector3[] normals;
    private readonly float[] lows;
    private readonly float[] highs;
    private readonly int[] cellStart;
    private readonly int[] cellItems;
    private readonly Vector2 origin;
    private readonly int width;
    private readonly int depth;

    /// <summary>只收录与 [min, max] 相交的三角形。</summary>
    public Terrain(CollisionMesh mesh, Vector3 min, Vector3 max)
    {
        Min = min;
        Max = max;
        triangles = [.. mesh.Triangles.Where(triangle => (triangle.Material & SolidMaterial) != 0 && !IsVoid(triangle) && Overlaps(triangle, min, max))];
        normals = [.. triangles.Select(static triangle => triangle.Normal)];
        lows = [.. triangles.Select(static triangle => Min3(triangle.A.Y, triangle.B.Y, triangle.C.Y))];
        highs = [.. triangles.Select(static triangle => Max3(triangle.A.Y, triangle.B.Y, triangle.C.Y))];
        origin = new Vector2(min.X, min.Z);
        width = (int)MathF.Ceiling((max.X - min.X) / CellSize) + 1;
        depth = (int)MathF.Ceiling((max.Z - min.Z) / CellSize) + 1;

        var counts = new int[width * depth + 1];
        ForEachCell((cell, _) => counts[cell + 1]++);
        for (var i = 0; i < width * depth; i++)
            counts[i + 1] += counts[i];

        cellStart = counts;
        cellItems = new int[counts[^1]];
        var cursor = (int[])counts.Clone();
        ForEachCell((cell, triangle) => cellItems[cursor[cell]++] = triangle);
    }

    public Vector3 Min { get; }

    public Vector3 Max { get; }

    private static bool IsVoid(Triangle triangle) =>
        MathF.Abs(triangle.Normal.Y) > 0.99f && Vector3.Cross(triangle.B - triangle.A, triangle.C - triangle.A).Length() / 2 > VoidArea;

    /// <summary>某一点上下所有能站的高度，从高到低。</summary>
    public void Heights(float x, float z, List<float> result)
    {
        result.Clear();
        foreach (var index in Cell(x, z))
        {
            if (normals[index].Y is < WalkableNormal and > -WalkableNormal || HeightAt(index, x, z) is not { } y)
                continue;

            result.Add(y);
        }

        result.Sort(static (a, b) => b.CompareTo(a));
        for (var i = result.Count - 1; i > 0; i--)
        {
            if (result[i - 1] - result[i] < 0.02f)
                result.RemoveAt(i);
        }
    }

    /// <summary>从 <paramref name="top"/> 往下到 <paramref name="bottom"/> 遇到的第一个能站的面。</summary>
    public float? GroundBelow(float x, float z, float top, float bottom, float steepest = WalkableNormal)
    {
        float? best = null;
        foreach (var index in Cell(x, z))
        {
            if (MathF.Abs(normals[index].Y) < steepest || HeightAt(index, x, z) is not { } y)
                continue;

            if (y <= top && y >= bottom && (best is null || y > best))
                best = y;
        }

        return best;
    }

    /// <summary>以 <paramref name="center"/> 为心、半径 <paramref name="radius"/> 的球会不会碰到任何面。</summary>
    public bool Touches(Vector3 center, float radius) => Closest(center, radius) is not null;

    /// <summary>球的上半部分碰到了东西。</summary>
    public bool Overhang(Vector3 center, float radius) => Closest(center, radius) is { } contact && contact.Y > center.Y + 0.1f;

    /// <summary>把陷进墙里的球水平推出来。头顶撞到东西，或者推不出来时返回 null。</summary>
    /// <param name="support">接触面朝上的程度超过它时算踩在上面，不往外推。</param>
    public Vector3? PushOut(Vector3 center, float radius, float support = 1)
    {
        for (var i = 0; i < 4; i++)
        {
            if (Closest(center, radius) is not { } contact)
                return center;

            var delta = center - contact;
            if (delta.Y > support * delta.Length())
                return center;

            var horizontal = new Vector2(delta.X, delta.Z);
            var length = horizontal.Length();
            var needed = MathF.Sqrt(MathF.Max(0, radius * radius - delta.Y * delta.Y));
            if (length < 0.05f)
                return delta.Y > 0 ? center : null;

            horizontal *= (needed - length + 1e-3f) / length;
            center += new Vector3(horizontal.X, 0, horizontal.Y);
        }

        return null;
    }

    /// <summary>球内离球心最近的碰撞点。</summary>
    private Vector3? Closest(Vector3 center, float radius)
    {
        Vector3? best = null;
        var distance = radius * radius;
        var (x0, z0) = CellOf(center.X - radius, center.Z - radius);
        var (x1, z1) = CellOf(center.X + radius, center.Z + radius);
        for (var z = Math.Max(z0, 0); z <= Math.Min(z1, depth - 1); z++)
        {
            for (var x = Math.Max(x0, 0); x <= Math.Min(x1, width - 1); x++)
            {
                var cell = z * width + x;
                for (var i = cellStart[cell]; i < cellStart[cell + 1]; i++)
                {
                    var index = cellItems[i];
                    if (lows[index] > center.Y + radius || highs[index] < center.Y - radius)
                        continue;

                    ref readonly var triangle = ref triangles[index];
                    var point = ClosestPoint(center, triangle.A, triangle.B, triangle.C);
                    var squared = Vector3.DistanceSquared(point, center);
                    if (squared < distance)
                        (best, distance) = (point, squared);
                }
            }
        }

        return best;
    }

    private static bool Overlaps(in Triangle triangle, Vector3 min, Vector3 max)
    {
        var low = Vector3.Min(triangle.A, Vector3.Min(triangle.B, triangle.C));
        var high = Vector3.Max(triangle.A, Vector3.Max(triangle.B, triangle.C));
        return float.IsFinite(low.X + low.Y + low.Z + high.X + high.Y + high.Z)
            && high.X >= min.X && high.Y >= min.Y && high.Z >= min.Z && low.X <= max.X && low.Y <= max.Y && low.Z <= max.Z;
    }

    private float? HeightAt(int index, float x, float z)
    {
        ref readonly var triangle = ref triangles[index];
        var (a, b, c) = (triangle.A, triangle.B, triangle.C);
        var determinant = (b.Z - c.Z) * (a.X - c.X) + (c.X - b.X) * (a.Z - c.Z);
        if (MathF.Abs(determinant) < 1e-7f)
            return null;

        var u = ((b.Z - c.Z) * (x - c.X) + (c.X - b.X) * (z - c.Z)) / determinant;
        var v = ((c.Z - a.Z) * (x - c.X) + (a.X - c.X) * (z - c.Z)) / determinant;
        var w = 1 - u - v;
        const float edge = -1e-3f;
        return u < edge || v < edge || w < edge ? null : u * a.Y + v * b.Y + w * c.Y;
    }

    private ReadOnlySpan<int> Cell(float x, float z)
    {
        var (cx, cz) = CellOf(x, z);
        if (cx < 0 || cz < 0 || cx >= width || cz >= depth)
            return [];

        var cell = cz * width + cx;
        return cellItems.AsSpan(cellStart[cell], cellStart[cell + 1] - cellStart[cell]);
    }

    private (int X, int Z) CellOf(float x, float z) => ((int)MathF.Floor((x - origin.X) / CellSize), (int)MathF.Floor((z - origin.Y) / CellSize));

    private void ForEachCell(Action<int, int> visit)
    {
        for (var i = 0; i < triangles.Length; i++)
        {
            ref readonly var triangle = ref triangles[i];
            var (x0, z0) = CellOf(Min3(triangle.A.X, triangle.B.X, triangle.C.X), Min3(triangle.A.Z, triangle.B.Z, triangle.C.Z));
            var (x1, z1) = CellOf(Max3(triangle.A.X, triangle.B.X, triangle.C.X), Max3(triangle.A.Z, triangle.B.Z, triangle.C.Z));
            for (var z = Math.Max(z0, 0); z <= Math.Min(z1, depth - 1); z++)
            {
                for (var x = Math.Max(x0, 0); x <= Math.Min(x1, width - 1); x++)
                    visit(z * width + x, i);
            }
        }
    }

    private static float Min3(float a, float b, float c) => MathF.Min(a, MathF.Min(b, c));

    private static float Max3(float a, float b, float c) => MathF.Max(a, MathF.Max(b, c));

    /// <summary>三角形上离 <paramref name="p"/> 最近的点（Ericson, Real-Time Collision Detection 5.1.5）。</summary>
    private static Vector3 ClosestPoint(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 ab = b - a, ac = c - a, ap = p - a;
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0)
            return a;

        var bp = p - b;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3)
            return b;

        var vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
            return a + ab * (d1 / (d1 - d3));

        var cp = p - c;
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6)
            return c;

        var vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
            return a + ac * (d2 / (d2 - d6));

        var va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0)
            return b + (c - b) * ((d4 - d3) / (d4 - d3 + (d5 - d6)));

        var denominator = va + vb + vc;
        return MathF.Abs(denominator) < 1e-12f ? a : a + ab * (vb / denominator) + ac * (vc / denominator);
    }
}
