using System.Numerics;
using SirenBox.LeapOfFaith.Nav;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;

namespace SirenBox.LeapOfFaith;

/// <summary>把客户端当前加载的碰撞场景读成三角形。关卡的 9 条路线各有自己的图层，所以读内存比读地图文件可靠。</summary>
public static unsafe class CollisionCapture
{
    private const int RoundSegments = 16;
    private const int MaxMeshDepth = 64;

    /// <summary>碰撞是否还在加载。主线程调用。</summary>
    public static bool IsLoading
    {
        get
        {
            var module = Module();
            return module == null || module->SceneManager == null || module->LoadInProgressCounter > 0;
        }
    }

    /// <summary>让客户端加载以 <paramref name="center"/> 为中心的整片地形；radius 小于 0 时恢复默认。主线程调用。</summary>
    public static void ForceStreaming(Vector3 center, float radius)
    {
        var module = Module();
        if (module != null)
            module->ForcedStreamingSphere = new Vector4(center, radius);
    }

    /// <summary>读取整个碰撞场景。主线程调用。</summary>
    public static CollisionMesh Capture()
    {
        var triangles = new List<Triangle>();
        var module = Module();
        if (module == null || module->SceneManager == null)
            return new CollisionMesh(triangles);

        foreach (var wrapper in module->SceneManager->Scenes)
        {
            if (wrapper->Scene == null || wrapper->Scene->FirstCollider == null)
                continue;

            foreach (var collider in wrapper->Scene->Colliders)
            {
                if ((collider->VisibilityFlags & 1) == 0 || (collider->LayerMask & 1) == 0)
                    continue;

                AddCollider(collider, triangles);
            }
        }

        return new CollisionMesh(triangles);
    }

    private static BGCollisionModule* Module()
    {
        var framework = Framework.Instance();
        return framework == null ? null : framework->BGCollisionModule;
    }

    private static void AddCollider(Collider* collider, List<Triangle> triangles)
    {
        var sink = new Sink(triangles, collider->ObjectMaterialValue, collider->ObjectMaterialMask, collider->LayoutObjectId);
        switch (collider->GetColliderType())
        {
            case ColliderType.Mesh:
                var mesh = (ColliderMesh*)collider;
                if (!mesh->Loaded || mesh->MeshIsSimple || mesh->Mesh == null)
                    return;

                AddNode(((MeshPCB*)mesh->Mesh)->RootNode, mesh->World, sink, 0);
                break;
            case ColliderType.Box:
                AddBox(((ColliderBox*)collider)->World, sink);
                break;
            case ColliderType.Cylinder:
                AddCylinder(((ColliderCylinder*)collider)->World, sink);
                break;
            case ColliderType.Sphere:
                AddSphere(((ColliderSphere*)collider)->World, sink);
                break;
            case ColliderType.Plane:
            case ColliderType.PlaneTwoSided:
                AddPlane(((ColliderPlane*)collider)->World, sink);
                break;
        }
    }

    private static void AddNode(MeshPCB.FileNode* node, Matrix4x3 world, Sink sink, int depth)
    {
        if (node == null || depth > MaxMeshDepth)
            return;

        var count = node->NumVertsRaw + node->NumVertsCompressed;
        var vertices = new Vector3[count];
        for (var i = 0; i < count; i++)
            vertices[i] = Transform(world, node->Vertex(i));

        foreach (ref var primitive in node->Primitives)
        {
            if (primitive.V1 < count && primitive.V2 < count && primitive.V3 < count)
                sink.Add(vertices[primitive.V1], vertices[primitive.V2], vertices[primitive.V3], primitive.Material);
        }

        AddNode(node->Child1, world, sink, depth + 1);
        AddNode(node->Child2, world, sink, depth + 1);
    }

    private static void AddBox(Matrix4x3 world, Sink sink)
    {
        for (var axis = 0; axis < 3; axis++)
        {
            for (var sign = -1; sign <= 1; sign += 2)
            {
                var normal = Axis(axis) * sign;
                var u = Axis((axis + 1) % 3);
                var v = Vector3.Cross(normal, u);
                sink.Quad(Transform(world, normal - u - v), Transform(world, normal + u - v), Transform(world, normal + u + v), Transform(world, normal - u + v));
            }
        }
    }

    private static void AddPlane(Matrix4x3 world, Sink sink) => sink.Quad(
        Transform(world, new Vector3(-1, -1, 0)),
        Transform(world, new Vector3(1, -1, 0)),
        Transform(world, new Vector3(1, 1, 0)),
        Transform(world, new Vector3(-1, 1, 0)));

    private static void AddCylinder(Matrix4x3 world, Sink sink)
    {
        var top = Transform(world, Vector3.UnitY);
        var bottom = Transform(world, -Vector3.UnitY);
        for (var i = 0; i < RoundSegments; i++)
        {
            var from = Circle(i);
            var to = Circle(i + 1);
            var topFrom = Transform(world, from + Vector3.UnitY);
            var topTo = Transform(world, to + Vector3.UnitY);
            var bottomFrom = Transform(world, from - Vector3.UnitY);
            var bottomTo = Transform(world, to - Vector3.UnitY);
            sink.Add(top, topTo, topFrom, 0);
            sink.Add(bottom, bottomFrom, bottomTo, 0);
            sink.Quad(bottomFrom, topFrom, topTo, bottomTo);
        }
    }

    private static void AddSphere(Matrix4x3 world, Sink sink)
    {
        const int rings = RoundSegments / 2;
        for (var ring = 0; ring < rings; ring++)
        {
            for (var i = 0; i < RoundSegments; i++)
                sink.Quad(Point(ring + 1, i), Point(ring, i), Point(ring, i + 1), Point(ring + 1, i + 1));
        }

        Vector3 Point(int ring, int segment)
        {
            var (sin, cos) = MathF.SinCos(MathF.PI * ring / rings);
            return Transform(world, Circle(segment) * sin + Vector3.UnitY * cos);
        }
    }

    private static Vector3 Circle(int segment)
    {
        var (sin, cos) = MathF.SinCos(MathF.Tau * segment / RoundSegments);
        return new Vector3(cos, 0, sin);
    }

    private static Vector3 Axis(int index) => index switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };

    private static Vector3 Transform(Matrix4x3 world, Vector3 p) => new(
        p.X * world.M11 + p.Y * world.M21 + p.Z * world.M31 + world.M41,
        p.X * world.M12 + p.Y * world.M22 + p.Z * world.M32 + world.M42,
        p.X * world.M13 + p.Y * world.M23 + p.Z * world.M33 + world.M43);

    private readonly record struct Sink(List<Triangle> Triangles, ulong Value, ulong Mask, ulong LayoutId)
    {
        public void Add(Vector3 a, Vector3 b, Vector3 c, ulong primitive) =>
            Triangles.Add(new Triangle(a, b, c, (primitive & ~Mask) | Value, LayoutId));

        public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            Add(a, b, c, 0);
            Add(a, c, d, 0);
        }
    }
}
