using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace SirenBox.Inn;

/// <summary>神经衰弱窗口某一刻的样子。</summary>
/// <param name="Faces">按行排的 16 张牌的图案编号（0..7，每个图案正好两张）。背面朝上的牌也读得到。</param>
/// <param name="FaceUp">每张牌现在是不是正面朝上（翻开待判定的、已经配对的都算）。</param>
/// <param name="Turns">本局已经翻过几轮（窗口上的"回合"）。</param>
/// <param name="Playing">点了"开始游戏"之后、全部配完之前。</param>
/// <param name="CardMin">每张牌在屏幕上的左上角。</param>
/// <param name="CardSize">牌在屏幕上的边长。</param>
public sealed record ConcentrationBoard(int[] Faces, bool[] FaceUp, int Turns, bool Playing, Vector2[] CardMin, float CardSize);

/// <summary>
/// 读写旅馆玩具箱里的"神经衰弱"窗口（addon 名 Concentration）。和数字推盘一样整局都在客户端里跑。
/// </summary>
/// <remarks>
/// 2026.11.25 版本实测：addon+0x270 起 16 张牌，每张 0x10 字节，+0x00 是图案编号，+0x04 不为 0 表示正面朝上；
/// 洗牌在点"开始游戏"时就做完了，所以背面朝上的牌的图案一开始就读得到。
/// addon+0x374 是回合数。牌是组件节点 36（左上）到 21（右下），点牌是对组件里 11 号碰撞节点发 MouseClick，参数是牌的下标 + 1。
/// 开始前牌是按 0..7、0..7 排好的。
/// </remarks>
public static unsafe class ConcentrationAddon
{
    public const string Name = "Concentration";
    public const int Columns = 4;
    public const int Cards = 16;
    public const int Kinds = Cards / 2;

    private const int CardsOffset = 0x270;
    private const int CardStride = 0x10;
    private const int FaceUpOffset = 0x04;
    private const int TurnsOffset = 0x374;
    private const uint FirstCardNodeId = 36;
    private const uint HitNodeId = 11;
    private const int EventParamBase = 1;

    /// <summary>窗口开着而且读得懂时返回牌面。主线程调用。</summary>
    public static ConcentrationBoard? Read()
    {
        var addon = Find();
        if (addon is null)
            return null;

        var faces = new int[Cards];
        var faceUp = new bool[Cards];
        var cardMin = new Vector2[Cards];
        var counts = new int[Kinds];
        var cardSize = 0f;
        for (var i = 0; i < Cards; i++)
        {
            var card = (byte*)addon + CardsOffset + i * CardStride;
            faces[i] = *(int*)card;
            if (faces[i] is < 0 or >= Kinds)
                return null;

            counts[faces[i]]++;
            faceUp[i] = card[FaceUpOffset] != 0;

            var node = CardNode(addon, i);
            if (node is null)
                return null;

            cardMin[i] = new Vector2(node->ScreenX, node->ScreenY);
            cardSize = node->Width * addon->Scale;
        }

        // 每个图案必须正好两张，否则就是布局变了。
        if (counts.Any(static count => count != 2))
            return null;

        var turns = *(int*)((byte*)addon + TurnsOffset);
        var playing = !IsUnshuffled(faces) && !faceUp.All(static up => up);
        return new ConcentrationBoard(faces, faceUp, turns, playing, cardMin, cardSize);
    }

    /// <summary>翻一张牌，和玩家用鼠标点一样（翻牌动画中游戏会忽略）。主线程调用。</summary>
    public static bool Click(int card)
    {
        if (card is < 0 or >= Cards)
            return false;

        var addon = Find();
        if (addon is null)
            return false;

        var node = CardNode(addon, card);
        if (node is null)
            return false;

        var hit = ((AtkComponentNode*)node)->Component->UldManager.SearchNodeById(HitNodeId);
        if (hit is null)
            return false;

        var atkEvent = stackalloc AtkEvent[1];
        *atkEvent = default;
        atkEvent->Node = hit;
        atkEvent->Target = (AtkEventTarget*)hit;
        atkEvent->Listener = (AtkEventListener*)addon;

        var data = stackalloc AtkEventData[1];
        *data = default;
        addon->ReceiveEvent(AtkEventType.MouseClick, card + EventParamBase, atkEvent, data);
        return true;
    }

    private static bool IsUnshuffled(int[] faces)
    {
        for (var i = 0; i < Cards; i++)
        {
            if (faces[i] != i % Kinds)
                return false;
        }

        return true;
    }

    private static AtkResNode* CardNode(AtkUnitBase* addon, int card)
    {
        var node = addon->GetNodeById(FirstCardNodeId - (uint)card);
        if (node is null || (int)node->Type < 1000 || ((AtkComponentNode*)node)->Component is null)
            return null;

        return node;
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
