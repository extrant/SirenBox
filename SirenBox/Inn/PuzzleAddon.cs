using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace SirenBox.Inn;

/// <summary>数字推盘窗口某一刻的样子。</summary>
/// <param name="Tiles">按行排的 16 个数，0 是空格。</param>
/// <param name="Playing">游戏是否在进行（点了"开始游戏"之后、拼好之前）。</param>
/// <param name="CellMin">每个格子按钮在屏幕上的左上角。</param>
/// <param name="CellSize">格子按钮在屏幕上的边长。</param>
/// <param name="Animating">有格子正在滑动。滑动中点击会被游戏忽略。</param>
public sealed record PuzzleBoard(int[] Tiles, bool Playing, Vector2[] CellMin, float CellSize, bool Animating);

/// <summary>
/// 读写旅馆玩具箱里的"I＋XIV数字推盘"窗口（addon 名 Puzzle）。整个游戏都在客户端里跑，
/// 推一块不会发任何网络包。
/// </summary>
/// <remarks>
/// 布局是 2026.11.25 版本实测的：addon+0x280 起 16 个格子，每个 0x30 字节，
/// +0x00 是这一格当前的数字（0 = 空格），+0x08 是这一格的按钮节点，+0x28 在滑动中不为 0。格子按钮按行排，
/// 点击事件的参数是格子下标 + 2。
/// 版本更新后偏移可能变，读出来的数超出 0..15 时一律当作不认识。
/// </remarks>
public static unsafe class PuzzleAddon
{
    public const string Name = "Puzzle";
    public const int Size = 4;
    public const int Cells = Size * Size;

    private const int CellsOffset = 0x280;
    private const int CellStride = 0x30;
    private const int NodeOffset = 0x08;
    private const int MotionOffset = 0x28;
    private const int EventParamBase = 2;

    /// <summary>窗口开着而且读得懂时返回盘面。主线程调用。</summary>
    public static PuzzleBoard? Read()
    {
        var addon = Find();
        if (addon is null)
            return null;

        var tiles = new int[Cells];
        var cellMin = new Vector2[Cells];
        var scale = addon->Scale;
        var cellSize = 0f;
        var animating = false;
        for (var i = 0; i < Cells; i++)
        {
            var cell = (byte*)addon + CellsOffset + i * CellStride;
            tiles[i] = *(int*)cell;
            animating |= *(int*)(cell + MotionOffset) != 0;
            var node = *(AtkResNode**)(cell + NodeOffset);
            if (node is null)
                return null;

            cellMin[i] = new Vector2(node->ScreenX, node->ScreenY);
            cellSize = node->Width * scale;
        }

        // 推动的动画里会短暂出现两个格子同一个数，那不算读错；超出 0..15 才是布局变了。
        if (tiles.Any(static tile => tile is < 0 or >= Cells))
            return null;

        // 开始前和拼好后盘面都是按顺序排好的，只有游戏进行中才是乱的。
        // （AtkValue[0] 只在窗口刷新时更新，"再次挑战"后不会变，不能拿来判断。）
        var playing = !PuzzleSolver.IsSolved(tiles);
        return new PuzzleBoard(tiles, playing, cellMin, cellSize, animating);
    }

    /// <summary>点一下某个格子，和玩家用鼠标点一样（游戏自己判断能不能推）。主线程调用。</summary>
    public static bool Click(int cell)
    {
        if (cell is < 0 or >= Cells)
            return false;

        var addon = Find();
        if (addon is null)
            return false;

        var node = *(AtkResNode**)((byte*)addon + CellsOffset + cell * CellStride + NodeOffset);
        if (node is null)
            return false;

        var atkEvent = stackalloc AtkEvent[1];
        *atkEvent = default;
        atkEvent->Node = node;
        atkEvent->Target = (AtkEventTarget*)node;
        atkEvent->Listener = (AtkEventListener*)addon;

        var data = stackalloc AtkEventData[1];
        *data = default;
        addon->ReceiveEvent(AtkEventType.ButtonClick, cell + EventParamBase, atkEvent, data);
        return true;
    }

    private static AtkUnitBase* Find()
    {
        var pointer = Plugin.GameGui.GetAddonByName(Name);
        if (pointer.IsNull || !pointer.IsVisible)
            return null;

        var addon = (AtkUnitBase*)pointer.Address;
        return addon->IsReady ? addon : null;
    }
}
