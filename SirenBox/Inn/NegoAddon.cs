using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace SirenBox.Inn;

/// <summary>交涉术盘面上的一张话题卡。</summary>
/// <param name="Position">卡在传送带上的位置：0~3 是第一行从左到右，4~7 是第二行从右到左，8~11 是第三行从左到右。</param>
/// <param name="Topic">话题种类（0 起）。同一种话题的卡同一个图标。</param>
/// <param name="Icon">图标编号，画卡片小图用。</param>
/// <param name="Value">卡上的点数。</param>
/// <param name="ScreenMin">这张卡在游戏窗口里左上角的屏幕坐标。</param>
/// <param name="Size">卡在屏幕上的边长。</param>
public sealed record NegoCard(int Position, int Topic, uint Icon, int Value, Vector2 ScreenMin, float Size);

/// <summary>交涉术某一刻的盘面。</summary>
/// <param name="Cards">按位置排好的 12 张卡（空位为 null）。</param>
/// <param name="Index">每个位置的卡是第几张（对应 33+Index 号按钮），空位为 -1。</param>
/// <param name="MyTurn">轮到自己选卡（卡片按钮可以点）。</param>
/// <param name="Abilities">四个能力（反转、加倍、洗牌、消除）现在能不能用。</param>
/// <param name="Record">话题记录里的图标，按先后排。只记自己选的卡。</param>
/// <param name="Actions">"行动次数"那一栏的文字，比如 3/13。</param>
/// <param name="Bar">蓝条填了多少（0~1），过 0.5 算赢。</param>
/// <param name="TowardStart">传送带方向：true 时剩下的卡往位置 0 那头挤、新卡从位置 11 那头补；false 反过来。</param>
/// <param name="AbilityRects">四个能力按钮在屏幕上的左上角和右下角。</param>
public sealed record NegoBoard(NegoCard?[] Cards, int[] Index, bool MyTurn, bool[] Abilities, uint[] Record, string Actions, float Bar, bool TowardStart, (Vector2 Min, Vector2 Max)[] AbilityRects)
{
    /// <summary>现在是第几次行动（1 起，读不出来为 0）。</summary>
    public int Action => Actions.Split('/') is [var x, _] && int.TryParse(x, out var n) ? n : 0;

    /// <summary>一局一共几次行动（读不出来按 13）。</summary>
    public int TotalActions => Actions.Split('/') is [_, var y] && int.TryParse(y, out var n) ? n : 13;

    /// <summary>上一次自己选的话题图标；还没选过为 0。</summary>
    public uint LastIcon => Record.Length > 0 ? Record[^1] : 0;
}

/// <summary>
/// 读旅馆玩具箱里的"曼德维尔流交涉术"窗口（addon 名 Nego）。整局在客户端里跑。
/// </summary>
/// <remarks>
/// 2026.11.25 版本实测：addon+0x400 起 12 个 0x30 字节的块，第 i 块对应 33+i 号卡片按钮；
/// 块内 +0x20 是 u32 图标、+0x24 是 u32 话题、+0x28 是位置、+0x2A 是点数。
/// 位置沿着蛇形的传送带排：第一行从左到右，第二行从右到左，第三行再从左到右（卡就是沿这条路前移的）。
/// 卡片按钮会跟着卡在盘面上移动，所以屏幕坐标直接取按钮节点的。
/// </remarks>
public static unsafe class NegoAddon
{
    public const string Name = "Nego";
    public const int Columns = 4;
    public const int Rows = 3;
    public const int Cells = Columns * Rows;

    private const int CardsOffset = 0x400;
    private const int CardStride = 0x30;
    private const uint FirstCardNode = 33;
    private const uint FirstAbilityNode = 75;
    private const uint FirstRecordNode = 63;
    private const int RecordSlots = 6;
    private const uint ActionsNode = 26;
    private const uint GaugeNode = 24;
    private const uint ArrowNode = 70;

    /// <summary>四个能力的名字，和 75~78 号按钮一一对应。</summary>
    public static readonly string[] AbilityNames = ["反转", "加倍", "洗牌", "消除"];

    public static NegoBoard? Read()
    {
        var pointer = Plugin.GameGui.GetAddonByName(Name);
        if (pointer.IsNull || !pointer.IsVisible)
            return null;

        var addon = (AtkUnitBase*)pointer.Address;
        if (!addon->IsReady)
            return null;

        var cards = new NegoCard?[Cells];
        var index = new int[Cells];
        Array.Fill(index, -1);
        var myTurn = false;
        for (var i = 0; i < Cells; i++)
        {
            var data = (byte*)addon + CardsOffset + i * CardStride + 0x20;
            var icon = *(uint*)data;
            var topic = *(int*)(data + 4);
            var position = data[8];
            var value = data[10];
            if (icon == 0 || value == 0 || position >= Cells || topic is < 0 or > 31)
                continue;

            var node = addon->GetNodeById(FirstCardNode + (uint)i);
            if (node is null || !node->IsVisible())
                continue;

            if (cards[position] is not null)
                return null;

            index[position] = i;
            myTurn |= node->NodeFlags.HasFlag(NodeFlags.Enabled);

            cards[position] = new NegoCard(position, topic, icon, value, new Vector2(node->ScreenX, node->ScreenY), node->Width * addon->Scale);
        }

        if (cards.Count(static card => card is not null) < Cells / 2)
            return null;

        var abilities = new bool[AbilityNames.Length];
        var abilityRects = new (Vector2 Min, Vector2 Max)[AbilityNames.Length];
        for (var k = 0; k < abilities.Length; k++)
        {
            var node = addon->GetNodeById(FirstAbilityNode + (uint)k);
            abilities[k] = node is not null && node->IsVisible() && node->NodeFlags.HasFlag(NodeFlags.Enabled);
            if (node is not null)
            {
                var min = new Vector2(node->ScreenX, node->ScreenY);
                abilityRects[k] = (min, min + new Vector2(node->Width, node->Height) * addon->Scale);
            }
        }

        // 盘面两头的箭头（70、71 号）会跟着传送带方向左右翻过来：没翻时剩下的卡往位置 0 挤。
        var arrow = addon->GetNodeById(ArrowNode);
        var towardStart = arrow is null || arrow->ScaleX >= 0;

        var record = new List<uint>();
        for (var k = 0; k < RecordSlots; k++)
        {
            var slot = addon->GetNodeById(FirstRecordNode + (uint)k);
            if (slot is null || !slot->IsVisible() || (int)slot->Type < 1000)
                continue;

            var image = (AtkImageNode*)((AtkComponentNode*)slot)->Component->UldManager.SearchNodeById(3);
            var iconId = IconOf(image);
            if (iconId != 0)
                record.Add(iconId);
        }

        var text = addon->GetNodeById(ActionsNode);
        var actions = text is not null && text->Type == NodeType.Text ? ((AtkTextNode*)text)->NodeText.ToString() : string.Empty;
        var bar = 0f;
        var gauge = addon->GetNodeById(GaugeNode);
        if (gauge is not null && (int)gauge->Type >= 1000 && gauge->Width > 0)
        {
            var fill = ((AtkComponentNode*)gauge)->Component->UldManager.SearchNodeById(5);
            if (fill is not null)
                bar = fill->Width / (float)gauge->Width;
        }

        return new NegoBoard(cards, index, myTurn, abilities, [.. record], actions, bar, towardStart, abilityRects);
    }

    private static uint IconOf(AtkImageNode* image)
    {
        if (image is null || !image->IsVisible() || image->PartsList is null || image->PartsList->PartCount == 0)
            return 0;

        var asset = image->PartsList->Parts[image->PartId].UldAsset;
        if (asset is null || asset->AtkTexture.Resource is null)
            return 0;

        return asset->AtkTexture.Resource->IconId;
    }

    /// <summary>点第 index 张卡（33+index 号按钮），和玩家用鼠标点一样。主线程调用。</summary>
    public static bool ClickCard(int index) => Click(FirstCardNode + (uint)index);

    /// <summary>用第 k 个能力（0 反转、1 加倍、2 洗牌、3 消除）。主线程调用。</summary>
    public static bool UseAbility(int k) => Click(FirstAbilityNode + (uint)k);

    private static bool Click(uint nodeId)
    {
        var pointer = Plugin.GameGui.GetAddonByName(Name);
        if (pointer.IsNull || !pointer.IsVisible)
            return false;

        var addon = (AtkUnitBase*)pointer.Address;
        var node = addon->GetNodeById(nodeId);
        if (node is null || !node->IsVisible() || !node->NodeFlags.HasFlag(NodeFlags.Enabled))
            return false;

        // 用按钮自己登记的 ButtonClick 参数，游戏就分得清点的是哪一个。
        uint param = 0;
        var found = false;
        for (var e = node->AtkEventManager.Event; e is not null; e = e->NextEvent)
        {
            if (e->State.EventType == AtkEventType.ButtonClick)
            {
                param = e->Param;
                found = true;
                break;
            }
        }

        if (!found)
            return false;

        var atkEvent = stackalloc AtkEvent[1];
        *atkEvent = default;
        atkEvent->Node = node;
        atkEvent->Target = (AtkEventTarget*)node;
        atkEvent->Listener = (AtkEventListener*)addon;
        var data = stackalloc AtkEventData[1];
        *data = default;
        addon->ReceiveEvent(AtkEventType.ButtonClick, (int)param, atkEvent, data);
        return true;
    }

    /// <summary>位置在第几行（0 起）。</summary>
    public static int Row(int position) => position / Columns;

    /// <summary>位置在第几列（0 起，从左数）：第二行是从右往左排的。</summary>
    public static int Column(int position) => Row(position) % 2 == 1 ? Columns - 1 - position % Columns : position % Columns;

    /// <summary>第 row 行第 column 列是哪个位置。</summary>
    public static int At(int row, int column) => row * Columns + (row % 2 == 1 ? Columns - 1 - column : column);

    /// <summary>
    /// 选这张卡能拿到的点数：自己的点数，加上同一行、同一列里同种话题的卡的点数。
    /// </summary>
    public static int Score(NegoBoard board, int position) => Score(board.Cards, position);

    public static int Score(NegoCard?[] cards, int position)
    {
        var score = 0;
        foreach (var taken in Taken(cards, position))
            score += cards[taken]!.Value;
        return score;
    }

    /// <summary>选这张卡时一起被拿走的位置：它自己，加上同一行、同一列里同种话题的卡。</summary>
    public static List<int> Taken(NegoCard?[] cards, int position)
    {
        var taken = new List<int>();
        if (cards[position] is not { } card)
            return taken;

        taken.Add(position);
        for (var other = 0; other < cards.Length; other++)
        {
            if (other == position || cards[other] is not { } o || o.Topic != card.Topic)
                continue;
            if (Row(other) == Row(position) || Column(other) == Column(position))
                taken.Add(other);
        }

        return taken;
    }

    /// <summary>对方（或自己）能拿的最多点数。</summary>
    public static int BestScore(NegoCard?[] cards)
    {
        var best = 0;
        for (var p = 0; p < cards.Length; p++)
            best = Math.Max(best, Score(cards, p));
        return best;
    }

    /// <summary>
    /// 拿走 taken 之后传送带前移：剩下的卡按原来的先后挤到一头，空出来的另一头补新卡（新卡未知，记为 null）。
    /// 2026.11.25 实测：箭头没翻时挤向位置 0，翻过来时挤向位置 11。
    /// </summary>
    public static NegoCard?[] Advance(NegoCard?[] cards, ICollection<int> taken, bool towardStart)
    {
        var rest = new List<NegoCard>();
        for (var p = 0; p < cards.Length; p++)
        {
            if (!taken.Contains(p) && cards[p] is { } card)
                rest.Add(card);
        }

        var after = new NegoCard?[cards.Length];
        var start = towardStart ? 0 : cards.Length - rest.Count;
        for (var i = 0; i < rest.Count; i++)
            after[start + i] = rest[i] with { Position = start + i };
        return after;
    }
}
