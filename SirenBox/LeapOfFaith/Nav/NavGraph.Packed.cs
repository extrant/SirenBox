using System.IO.Compression;
using System.Numerics;
using System.Text.Json;

namespace SirenBox.LeapOfFaith.Nav;

/// <summary>提前算好的一关：固定的关卡信息和路线图。每局只有奖牌位置要现读。</summary>
public sealed record PackedCourse(Course Course, NavGraph Graph)
{
    public static string FileName(ushort content) => $"leap{content}.nav";

    public void Save(string path)
    {
        using var stream = new BrotliStream(File.Create(path), CompressionLevel.SmallestSize);
        using var writer = new BinaryWriter(stream);
        writer.Write(NavGraph.PackVersion);
        writer.Write(JsonSerializer.Serialize(Course with { Trophies = [] }, Course.Options));
        Graph.Write(writer, CourseLaunches.Of(Course));
    }

    /// <summary>读不出来（文件缺失、版本不对）时返回 null。</summary>
    public static PackedCourse? Load(string path)
    {
        if (!File.Exists(path))
            return null;

        using var stream = new BrotliStream(File.OpenRead(path), CompressionMode.Decompress);
        using var reader = new BinaryReader(stream);
        if (reader.ReadInt32() != NavGraph.PackVersion)
            return null;

        var course = JsonSerializer.Deserialize<Course>(reader.ReadString(), Course.Options)!;
        return new PackedCourse(course, new NavGraph(reader, CourseLaunches.Of(course)));
    }
}

public sealed partial class NavGraph
{
    public const int PackVersion = 4;

    /// <summary>拉直路线时，路线两侧至少要有这么宽的地面。</summary>
    private const float StrollSide = 0.1f;
    private const float StrollReach = 0.36f;
    private const float StrollStep = 0.2f;
    private const float WidestMargin = 0.6f;

    /// <summary>离墙至少这么远的格点才算空旷；拉直的路线只穿过空旷的格点，不会蹭墙。</summary>
    private const float OpenRadius = BodyRadius + 0.3f;
    private const byte OpenFlag = 0x80;

    private readonly bool[] open = [];

    /// <summary>位置、时间按毫米和毫秒存成整数，文件能小一半，误差远小于跑动误差。</summary>
    private const float Fine = 1000f;
    private const float FineAngle = 10000f;
    private const int NeighborCells = 9;

    internal NavGraph(BinaryReader reader, IReadOnlyList<Launch> launches)
    {
        packed = true;
        Speed = reader.ReadSingle();
        Start = reader.ReadInt32();
        var count = reader.ReadInt32();
        margins = new float[count];
        open = new bool[count];
        var keys = new (int X, int Z)[count];
        ReadAll(count, i => keys[i].X = reader.ReadInt16());
        ReadAll(count, i => keys[i].Z = reader.ReadInt16());
        var offsets = reader.ReadBytes(count);
        ReadAll(count, i => nodes.Add(Place(keys[i].X, keys[i].Z, offsets[i], reader.ReadSingle())));
        ReadAll(count, i =>
        {
            var value = reader.ReadByte();
            margins[i] = (value & ~OpenFlag) / 10f;
            open[i] = (value & OpenFlag) != 0;
        });

        (gridX, gridZ) = (keys.Min(static key => key.X), keys.Min(static key => key.Z));
        (gridWidth, gridDepth) = (keys.Max(static key => key.X) - gridX + 1, keys.Max(static key => key.Z) - gridZ + 1);
        grid = new int[gridWidth * gridDepth][];
        foreach (var column in Enumerable.Range(0, count).GroupBy(index => keys[index]))
            grid[(column.Key.Z - gridZ) * gridWidth + column.Key.X - gridX] = [.. column];

        edges = new List<Edge>[count];
        var walks = reader.ReadBytes(count);
        ReadAll(count, i =>
        {
            edges[i] = new List<Edge>(walks[i]);
            for (var k = 0; k < walks[i]; k++)
            {
                var code = reader.ReadByte();
                var cell = code % NeighborCells;
                var target = Column(keys[i].X + cell % 3 - 1, keys[i].Z + cell / 3 - 1)[code / NeighborCells];
                edges[i].Add(new Edge(target, MoveKind.Walk, new Vector2(nodes[target].X - nodes[i].X, nodes[target].Z - nodes[i].Z).Length() / Speed));
            }
        });

        ReadAll(reader.ReadInt32(), _ =>
        {
            var (from, target, seconds) = (reader.ReadInt32(), reader.ReadInt32(), reader.ReadUInt16() / Fine);
            edges[from].Add(new Edge(target, MoveKind.Launch, seconds, Launch: launches[reader.ReadByte()]));
        });

        var jumps = reader.ReadInt32();
        var from = 0;
        ReadAll(jumps, _ =>
        {
            from += reader.Read7BitEncodedInt();
            var target = reader.ReadInt32();
            var seconds = reader.ReadUInt16() / Fine;
            var stand = nodes[from] + ReadOffset(reader);
            var (sin, cos) = MathF.SinCos(reader.ReadInt16() / FineAngle);
            var speed = reader.ReadUInt16() / Fine;
            var landing = nodes[target] + ReadOffset(reader);
            edges[from].Add(new Edge(target, MoveKind.Jump, seconds, new Leap(stand, new Vector2(sin, cos), speed, landing, reader.ReadUInt16() / Fine, reader.ReadByte() / 100f)));
        });

        var rolls = reader.ReadBytes(jumps);
        var order = 0;
        foreach (var list in edges)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Leap is { } leap && rolls[order++] != 0)
                    list[i] = list[i] with { Leap = leap with { Rolls = true } };
            }
        }

        // 文件里只有从起点能到的节点，不用再分平台。
        component = new int[count];
        reached = [true];
    }

    internal void Write(BinaryWriter writer, IReadOnlyList<Launch> launches)
    {
        var index = new int[nodes.Count];
        var kept = Enumerable.Range(0, nodes.Count).Where(Reached).ToArray();
        Array.Fill(index, -1);
        for (var i = 0; i < kept.Length; i++)
            index[kept[i]] = i;

        var keys = kept.Select(node => Key(nodes[node])).ToArray();
        writer.Write(Speed);
        writer.Write(index[Start!.Value]);
        writer.Write(kept.Length);

        // 同类数据放在一起，压缩率高得多。
        foreach (var key in keys)
            writer.Write(checked((short)key.X));
        foreach (var key in keys)
            writer.Write(checked((short)key.Z));
        for (var i = 0; i < kept.Length; i++)
        {
            var node = nodes[kept[i]];
            var offset = Enumerable.Range(0, SampleOffsets.Length).First(k => Place(keys[i].X, keys[i].Z, k, node.Y) == node);
            writer.Write((byte)offset);
        }

        foreach (var node in kept)
            writer.Write(nodes[node].Y);
        foreach (var node in kept)
        {
            var isOpen = !terrain.Touches(nodes[node] + new Vector3(0, BodyCenter, 0), OpenRadius);
            writer.Write((byte)((int)MathF.Round(margins[node] * 10) | (isOpen ? OpenFlag : 0)));
        }

        foreach (var node in kept)
            writer.Write(checked((byte)edges[node].Count(static edge => edge.Kind == MoveKind.Walk)));
        for (var i = 0; i < kept.Length; i++)
        {
            foreach (var edge in edges[kept[i]].Where(static edge => edge.Kind == MoveKind.Walk))
            {
                var (x, z) = Key(nodes[edge.Target]);
                var rank = Column(x, z).Where(Reached).ToList().IndexOf(edge.Target);
                writer.Write(checked((byte)(rank * NeighborCells + (z - keys[i].Z + 1) * 3 + x - keys[i].X + 1)));
            }
        }

        var rides = kept.SelectMany(node => edges[node].Where(static edge => edge.Kind == MoveKind.Launch).Select(edge => (From: index[node], Edge: edge))).ToList();
        writer.Write(rides.Count);
        foreach (var (from, edge) in rides)
        {
            writer.Write(from);
            writer.Write(index[edge.Target]);
            WriteFine(writer, edge.Seconds);
            writer.Write((byte)launches.ToList().IndexOf(edge.Launch!));
        }

        var jumps = kept.SelectMany(node => edges[node].Where(static edge => edge.Kind == MoveKind.Jump).Select(edge => (From: index[node], Edge: edge))).ToList();
        writer.Write(jumps.Count);
        var last = 0;
        foreach (var (from, edge) in jumps)
        {
            var leap = edge.Leap!;
            writer.Write7BitEncodedInt(from - last);
            last = from;
            writer.Write(index[edge.Target]);
            WriteFine(writer, edge.Seconds);
            WriteOffset(writer, leap.Stand - nodes[kept[from]]);
            writer.Write((short)MathF.Round(MathF.Atan2(leap.Direction.X, leap.Direction.Y) * FineAngle));
            WriteFine(writer, leap.Speed);
            WriteOffset(writer, leap.Landing - nodes[edge.Target]);
            WriteFine(writer, leap.Seconds);
            writer.Write((byte)MathF.Round(leap.Reliability * 100));
        }

        foreach (var (_, edge) in jumps)
            writer.Write(CanRoll(edge.Leap!));
    }

    private static Vector3 Place(int x, int z, int offset, float y) =>
        new(x * Spacing + SampleOffsets[offset].X, y, z * Spacing + SampleOffsets[offset].Y);

    private static void ReadAll(int count, Action<int> read)
    {
        for (var i = 0; i < count; i++)
            read(i);
    }

    /// <summary>没有地形时，用格点判断能不能走直线：沿途每一点附近都有够宽的格点，而且前后相连。</summary>
    public bool CanStrollOnGrid(Vector3 from, Vector3 to)
    {
        var offset = new Vector2(to.X - from.X, to.Z - from.Z);
        var steps = Math.Max(1, (int)MathF.Ceiling(offset.Length() / StrollStep));
        var height = from.Y;
        var last = -1;
        for (var i = 0; i <= steps; i++)
        {
            var point = new Vector3(from.X + offset.X * i / steps, height, from.Z + offset.Y * i / steps);
            if (Nearest(point, StrollReach, 0.4f) is not { } node)
                return false;

            var away = new Vector2(nodes[node].X - point.X, nodes[node].Z - point.Z).Length();
            if (i > 0 && i < steps && (!open[node] || margins[node] < MathF.Min(WidestMargin, away + StrollSide) - 0.01f))
                return false;

            if (last >= 0 && node != last && !edges[last].Exists(edge => edge.Kind == MoveKind.Walk && edge.Target == node))
                return false;

            (last, height) = (node, nodes[node].Y);
        }

        return MathF.Abs(height - to.Y) < 0.4f;
    }

    private static Vector3 ReadOffset(BinaryReader reader) => new(reader.ReadInt16() / Fine, reader.ReadInt16() / Fine, reader.ReadInt16() / Fine);

    private static void WriteOffset(BinaryWriter writer, Vector3 offset)
    {
        writer.Write(checked((short)MathF.Round(offset.X * Fine)));
        writer.Write(checked((short)MathF.Round(offset.Y * Fine)));
        writer.Write(checked((short)MathF.Round(offset.Z * Fine)));
    }

    private static void WriteFine(BinaryWriter writer, float value) => writer.Write(checked((ushort)MathF.Round(value * Fine)));
}
