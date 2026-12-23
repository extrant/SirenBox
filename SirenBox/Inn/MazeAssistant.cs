using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using SirenBox.Windows;

namespace SirenBox.Inn;

/// <summary>
/// 便宜迷宫助手：整张迷宫在开局时就在内存里，直接把墙画到小地图上，
/// 并标出从玩家到钥匙、再到楼梯的最短路线。
/// </summary>
public sealed class MazeAssistant
{
    private readonly Configuration config;

    public MazeAssistant(Configuration config)
    {
        this.config = config;
    }

    /// <summary>最近一次读到的迷宫；窗口没开或没开局时为 null。</summary>
    public MazeBoard? Board { get; private set; }

    /// <summary>窗口开着（不管开没开局）。</summary>
    public bool IsOpen { get; private set; }

    /// <summary>玩家 → 钥匙的路线（含两端）；钥匙已经拿到时为 null。</summary>
    public List<int>? ToKey { get; private set; }

    /// <summary>（钥匙或玩家）→ 楼梯的路线（含两端）。</summary>
    public List<int>? ToStairs { get; private set; }

    /// <summary>剩下要走的总格数。</summary>
    public int Remaining => Math.Max(0, (ToKey?.Count ?? 1) - 1) + Math.Max(0, (ToStairs?.Count ?? 1) - 1);

    /// <summary>下一步的方向（MazeAddon.North 之类），到了时为 0。</summary>
    public byte NextDirection { get; private set; }

    /// <summary>下一步沿同一方向能连走几格。</summary>
    public int NextRun { get; private set; }

    private int lastPlayer = -1;
    private int lastKey = -2;
    private int lastStairs = -1;
    private byte[]? lastWalls;

    public void Update(IFramework framework)
    {
        MazeBoard? board;
        try
        {
            IsOpen = !Plugin.GameGui.GetAddonByName(MazeAddon.Name).IsNull;
            board = IsOpen ? MazeAddon.Read() : null;
        }
        catch (Exception exception)
        {
            Plugin.Log.Warning(exception, "读便宜迷宫失败");
            board = null;
        }

        Board = board;
        if (board is null)
        {
            ToKey = null;
            ToStairs = null;
            NextDirection = 0;
            NextRun = 0;
            lastPlayer = -1;
            lastWalls = null;
            return;
        }

        // 只有位置、钥匙或者这一层变了才重新算。
        if (board.Player == lastPlayer && board.Key == lastKey && board.Stairs == lastStairs && lastWalls is not null && lastWalls.AsSpan().SequenceEqual(board.Walls))
            return;

        lastPlayer = board.Player;
        lastKey = board.Key;
        lastStairs = board.Stairs;
        lastWalls = board.Walls;

        if (board.Key >= 0)
        {
            ToKey = MazeAddon.ShortestPath(board.Walls, board.Player, board.Key);
            ToStairs = MazeAddon.ShortestPath(board.Walls, board.Key, board.Stairs);
        }
        else
        {
            ToKey = null;
            ToStairs = MazeAddon.ShortestPath(board.Walls, board.Player, board.Stairs);
        }

        var route = ToKey is { Count: > 1 } ? ToKey : ToStairs;
        NextDirection = 0;
        NextRun = 0;
        if (route is { Count: > 1 })
        {
            NextDirection = DirectionBetween(route[0], route[1]);
            NextRun = 1;
            while (NextRun + 1 < route.Count && DirectionBetween(route[NextRun], route[NextRun + 1]) == NextDirection)
                NextRun++;
        }
    }

    public static byte DirectionBetween(int from, int to) => (to - from) switch
    {
        -MazeAddon.Size => MazeAddon.North,
        1 => MazeAddon.East,
        MazeAddon.Size => MazeAddon.South,
        _ => MazeAddon.West,
    };

    /// <summary>小地图上的方向说法：上北下南左西右东。</summary>
    public static string DirectionName(byte direction) => direction switch
    {
        MazeAddon.North => "上",
        MazeAddon.East => "右",
        MazeAddon.South => "下",
        MazeAddon.West => "左",
        _ => "",
    };

    /// <summary>给一句"往哪走几格"的提示。</summary>
    public string Hint()
    {
        if (Board is null)
            return string.Empty;
        if (NextDirection == 0)
            return "已经到了";

        var goal = ToKey is { Count: > 1 } ? "钥匙" : "楼梯";
        var left = ToKey is { Count: > 1 } ? ToKey.Count - 1 : ToStairs!.Count - 1;
        return $"{Turn(Board.Facing, NextDirection)} · 离{goal} {left} 格";
    }

    /// <summary>按玩家现在的朝向说怎么走：前进几格，或者先左转/右转/掉头。</summary>
    private string Turn(byte facing, byte direction)
    {
        static int Index(byte d) => d switch { MazeAddon.North => 0, MazeAddon.East => 1, MazeAddon.South => 2, _ => 3 };
        if (facing == 0)
            return $"往{DirectionName(direction)}走 {NextRun} 格";

        return (((Index(direction) - Index(facing)) % 4 + 4) % 4) switch
        {
            0 => $"前进 {NextRun} 格",
            1 => "右转",
            2 => "掉头",
            _ => "左转",
        };
    }

    /// <summary>在游戏窗口的小地图上画出整张迷宫的墙和路线。</summary>
    public void DrawOverlay()
    {
        if (!config.InnOverlay || Board is not { } board)
            return;

        var drawList = ImGui.GetForegroundDrawList();
        Draw(drawList, board, board.MapMin, board.CellSize, 1f, (float)ImGui.GetTime(), overlay: true);
    }

    /// <summary>
    /// 画一张迷宫：墙、路线（先到钥匙的一段粉色、再到楼梯的一段浅粉）、钥匙和楼梯、玩家和下一步。
    /// overlay 为 true 时画在游戏的小地图上，不画底色，墙用半透明的浅色。
    /// </summary>
    public void Draw(ImDrawListPtr drawList, MazeBoard board, Vector2 origin, float cell, float alpha, float time, bool overlay)
    {
        const int size = MazeAddon.Size;
        Vector2 Min(int index) => origin + new Vector2(index % size, index / size) * cell;
        Vector2 Center(int index) => Min(index) + new Vector2(cell / 2f);

        var side = cell * size;
        if (!overlay)
            drawList.AddRectFilled(origin, origin + new Vector2(side), Color(Theme.Button, 0.7f * alpha), 3f);

        // 路线：画成一串连在一起的粗线。
        void Route(List<int>? route, Vector4 color, float width)
        {
            if (route is not { Count: > 1 })
                return;

            for (var i = 0; i + 1 < route.Count; i++)
                drawList.AddLine(Center(route[i]), Center(route[i + 1]), Color(color, alpha), width);
            for (var i = 1; i + 1 < route.Count; i++)
                drawList.AddCircleFilled(Center(route[i]), width / 2f, Color(color, alpha), 8);
        }

        Route(ToStairs, Theme.AccentLight, Math.Max(2f, cell * 0.22f));
        Route(ToKey, Theme.Accent, Math.Max(2f, cell * 0.26f));

        // 墙。
        var wallColor = overlay ? Color(new Vector4(0.86f, 0.82f, 0.74f, 1f), 0.85f * alpha) : Color(Theme.Text, 0.75f * alpha);
        var thickness = Math.Max(1f, cell * (overlay ? 0.1f : 0.12f));
        for (var index = 0; index < MazeAddon.Cells; index++)
        {
            var w = board.Walls[index];
            var min = Min(index);
            var max = min + new Vector2(cell);
            if ((w & MazeAddon.North) != 0)
                drawList.AddLine(min, new Vector2(max.X, min.Y), wallColor, thickness);
            if ((w & MazeAddon.West) != 0)
                drawList.AddLine(min, new Vector2(min.X, max.Y), wallColor, thickness);
            if ((w & MazeAddon.East) != 0 && index % size == size - 1)
                drawList.AddLine(new Vector2(max.X, min.Y), max, wallColor, thickness);
            if ((w & MazeAddon.South) != 0 && index / size == size - 1)
                drawList.AddLine(new Vector2(min.X, max.Y), max, wallColor, thickness);
        }

        // 钥匙（金色菱形）和楼梯（绿色方块）。
        var mark = cell * 0.32f;
        if (board.Key >= 0)
        {
            var c = Center(board.Key);
            drawList.AddQuadFilled(c - new Vector2(0, mark), c + new Vector2(mark, 0), c + new Vector2(0, mark), c - new Vector2(mark, 0), Color(new Vector4(0.98f, 0.78f, 0.22f, 1f), alpha));
        }

        var s = Center(board.Stairs);
        drawList.AddRectFilled(s - new Vector2(mark), s + new Vector2(mark), Color(Theme.Good, alpha), 2f);

        // 玩家：一个会呼吸的圆点；下一步的方向画一个小三角。
        var pulse = 0.5f + 0.5f * MathF.Sin(time * 6f);
        var p = Center(board.Player);
        drawList.AddCircle(p, cell * (0.38f + 0.06f * pulse), Color(Theme.AccentDeep, alpha), 20, Math.Max(1.5f, cell * 0.08f));
        if (!overlay)
            drawList.AddCircleFilled(p, cell * 0.24f, Color(Theme.AccentDeep, alpha), 16);

        if (NextDirection != 0)
        {
            var d = NextDirection switch
            {
                MazeAddon.North => new Vector2(0, -1),
                MazeAddon.East => new Vector2(1, 0),
                MazeAddon.South => new Vector2(0, 1),
                _ => new Vector2(-1, 0),
            };
            var across = new Vector2(-d.Y, d.X);
            var tip = p + d * cell * (0.85f + 0.12f * pulse);
            var arm = cell * 0.28f;
            drawList.AddTriangleFilled(tip, tip - d * arm + across * arm, tip - d * arm - across * arm, Color(Theme.AccentDeep, alpha));
        }
    }

    private static uint Color(Vector4 color, float alpha = 1f) =>
        ImGui.ColorConvertFloat4ToU32(color with { W = color.W * alpha });
}
