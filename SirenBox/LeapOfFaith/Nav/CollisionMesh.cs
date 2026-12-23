using System.Numerics;

namespace SirenBox.LeapOfFaith.Nav;

/// <summary>世界坐标下的一个碰撞三角形。</summary>
public readonly record struct Triangle(Vector3 A, Vector3 B, Vector3 C, ulong Material, ulong LayoutId)
{
    public Vector3 Normal
    {
        get
        {
            var normal = Vector3.Cross(B - A, C - A);
            var length = normal.Length();
            return length < 1e-8f ? Vector3.Zero : normal / length;
        }
    }
}

/// <summary>一次碰撞场景快照；能存成文件，供离线测试使用。</summary>
public sealed class CollisionMesh(IReadOnlyList<Triangle> triangles)
{
    private const uint Magic = 0x4C504C41; // "ALPL"

    public IReadOnlyList<Triangle> Triangles { get; } = triangles;

    public void Save(string path)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(Magic);
        writer.Write(Triangles.Count);
        foreach (var triangle in Triangles)
        {
            Write(writer, triangle.A);
            Write(writer, triangle.B);
            Write(writer, triangle.C);
            writer.Write(triangle.Material);
            writer.Write(triangle.LayoutId);
        }
    }

    public static CollisionMesh Load(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        if (reader.ReadUInt32() != Magic)
            throw new InvalidDataException($"{path} 不是碰撞快照文件。");

        var count = reader.ReadInt32();
        var triangles = new Triangle[count];
        for (var i = 0; i < count; i++)
            triangles[i] = new Triangle(ReadVector(reader), ReadVector(reader), ReadVector(reader), reader.ReadUInt64(), reader.ReadUInt64());

        return new CollisionMesh(triangles);
    }

    private static void Write(BinaryWriter writer, Vector3 value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
    }

    private static Vector3 ReadVector(BinaryReader reader) => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
}
