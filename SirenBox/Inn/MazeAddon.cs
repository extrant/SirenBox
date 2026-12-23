using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace SirenBox.Inn;

/// <summary>便宜迷宫某一刻的样子。</summary>
/// <param name="Walls">按行排的 256 格（16×16，左上角是第 0 格），每格四面墙：北 1、东 2、南 4、西 8。</param>
/// <param name="Player">玩家所在的格子。</param>
/// <param name="Key">钥匙所在的格子；已经拿到（地图上没有钥匙）时为 -1。</param>
/// <param name="Stairs">下楼的楼梯所在的格子。</param>
/// <param name="MapMin">游戏窗口右边那张小地图左上角的屏幕坐标。</param>
/// <param name="CellSize">小地图上一格在屏幕上的边长。</param>
/// <param name="Facing">玩家面朝的方向（North/East/South/West 之一），读不到时为 0。</param>
public sealed record MazeBoard(byte[] Walls, int Player, int Key, int Stairs, Vector2 MapMin, float CellSize, byte Facing);

/// <summary>
/// 读旅馆玩具箱里的"便宜迷宫"窗口（addon 名 DDungeon）。整局都在客户端里跑，
/// 每一层的整张迷宫在点"开始游戏"（或进下一层）时就生成好了，小地图只是没画出来。
/// </summary>
/// <remarks>
/// 2026.11.25 版本实测：addon+0x2A8 起 256 格，每格 8 字节：+3 是四面墙（北 1、东 2、南 4、西 8），
/// +4 不为 0 是钥匙，+6 不为 0 是楼梯；按行排，左上角第 0 格。没开局时全是 0。
/// 右边的小地图是 274 号图片节点（320×320，每格 20），玩家标记是 9 号组件节点，位置就是它在小地图里的坐标。
/// </remarks>
public static unsafe class MazeAddon
{
    public const string Name = "DDungeon";
    public const int Size = 16;
    public const int Cells = Size * Size;

    public const byte North = 1;
    public const byte East = 2;
    public const byte South = 4;
    public const byte West = 8;

    private const int CellsOffset = 0x2A8;
    private const int CellStride = 8;
    private const int WallsByte = 3;
    private const int KeyByte = 4;
    private const int StairsByte = 6;
    private const uint MapNodeId = 274;
    private const uint PlayerNodeId = 9;

    /// <summary>窗口开着、正在一层迷宫里时返回盘面。主线程调用。</summary>
    public static MazeBoard? Read()
    {
        var pointer = Plugin.GameGui.GetAddonByName(Name);
        if (pointer.IsNull || !pointer.IsVisible)
            return null;

        var addon = (AtkUnitBase*)pointer.Address;
        if (!addon->IsReady)
            return null;

        var walls = new byte[Cells];
        var key = -1;
        var stairs = -1;
        for (var i = 0; i < Cells; i++)
        {
            var cell = (byte*)addon + CellsOffset + i * CellStride;
            walls[i] = cell[WallsByte];
            if (walls[i] > 0x0F)
                return null;
            if (cell[KeyByte] != 0)
                key = i;
            if (cell[StairsByte] != 0)
                stairs = i;
        }

        if (stairs < 0 || !Consistent(walls))
            return null;

        var map = addon->GetNodeById(MapNodeId);
        var marker = addon->GetNodeById(PlayerNodeId);
        if (map is null || marker is null || map->Width == 0)
            return null;

        var local = map->Width / (float)Size;
        var column = (int)MathF.Round(marker->X / local);
        var row = (int)MathF.Round(marker->Y / local);
        if (column is < 0 or >= Size || row is < 0 or >= Size)
            return null;

        // 玩家标记里的 2 号图片是那个小箭头，旋转角就是朝向：0 朝上（北），顺时针每 90° 一档。
        byte facing = 0;
        var component = ((AtkComponentNode*)marker)->Component;
        var arrow = component is null ? null : component->UldManager.SearchNodeById(2);
        if (arrow is not null)
        {
            var quarter = ((int)MathF.Round(arrow->Rotation / (MathF.PI / 2f)) % 4 + 4) % 4;
            facing = quarter switch { 0 => North, 1 => East, 2 => South, _ => West };
        }

        return new MazeBoard(walls, row * Size + column, key, stairs, new Vector2(map->ScreenX, map->ScreenY), local * addon->Scale, facing);
    }

    /// <summary>
    /// 外圈四面都是墙，而且相邻两格对同一面墙的说法一致；不满足就是没开局（全 0）或者内存布局变了。
    /// </summary>
    private static bool Consistent(byte[] walls)
    {
        for (var row = 0; row < Size; row++)
        {
            for (var column = 0; column < Size; column++)
            {
                var w = walls[row * Size + column];
                if (row == 0 && (w & North) == 0 || row == Size - 1 && (w & South) == 0)
                    return false;
                if (column == 0 && (w & West) == 0 || column == Size - 1 && (w & East) == 0)
                    return false;
                if (column < Size - 1 && ((w & East) != 0) != ((walls[row * Size + column + 1] & West) != 0))
                    return false;
                if (row < Size - 1 && ((w & South) != 0) != ((walls[(row + 1) * Size + column] & North) != 0))
                    return false;
            }
        }

        return true;
    }

    /// <summary>从 from 往 direction（North/East/South/West 之一）走一格到的格子；有墙返回 -1。</summary>
    public static int Step(byte[] walls, int from, byte direction)
    {
        if ((walls[from] & direction) != 0)
            return -1;

        return direction switch
        {
            North => from - Size,
            East => from + 1,
            South => from + Size,
            _ => from - 1,
        };
    }

    /// <summary>广度优先求最短路，返回包含起点和终点的格子序列；走不到时返回 null。</summary>
    public static List<int>? ShortestPath(byte[] walls, int from, int to)
    {
        var previous = new int[Cells];
        Array.Fill(previous, -1);
        previous[from] = from;
        var queue = new Queue<int>();
        queue.Enqueue(from);
        while (queue.Count > 0)
        {
            var cell = queue.Dequeue();
            if (cell == to)
                break;

            foreach (var direction in new[] { North, East, South, West })
            {
                var next = Step(walls, cell, direction);
                if (next < 0 || previous[next] >= 0)
                    continue;

                previous[next] = cell;
                queue.Enqueue(next);
            }
        }

        if (previous[to] < 0)
            return null;

        var path = new List<int> { to };
        while (path[^1] != from)
            path.Add(previous[path[^1]]);
        path.Reverse();
        return path;
    }
}
