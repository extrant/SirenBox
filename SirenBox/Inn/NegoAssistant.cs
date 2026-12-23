using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using SirenBox.Windows;

namespace SirenBox.Inn;

/// <summary>这一步怎么走：先用哪个能力（可能没有），再选哪张卡。</summary>
/// <param name="Ability">先按的能力（0 反转、1 加倍、2 洗牌、3 消除），不用为 -1。</param>
/// <param name="Position">要选的卡的位置；只换盘（洗牌、消除）时为 -1。</param>
/// <param name="Gain">这一步自己能拿的点数（已算上加倍）。</param>
/// <param name="Reply">选完、传送带前移之后，对手下一步最多能拿的点数（按已知的卡算）。</param>
/// <param name="Reverse">这一步要不要先反转。</param>
/// <param name="Double">这一步要不要加倍（包括已经按过加倍）。</param>
/// <param name="Chain">和上一次自己选的是同一种话题（连击，能点亮能力）。</param>
public sealed record NegoPlan(int Ability, int Position, int Gain, int Reply, bool Reverse, bool Double, bool Chain);

/// <summary>
/// 交涉术助手：轮到自己时，把每张卡（以及要不要先用反转、加倍）都模拟一遍：
/// 自己拿多少点，卡拿走后传送带怎么前移，前移后对手最多能拿多少点，再加上连击的好处，挑净赚最多的走法。
/// 盘面太差时建议先用洗牌或消除换一盘。
/// </summary>
/// <remarks>
/// 规则（2026.11.25 实测）：
/// 选一张卡，它和同一行、同一列里同种话题的卡一起被拿走，点数全算给自己；剩下的卡沿蛇形传送带往一头挤，另一头补随机新卡。
/// 一局 13 次行动，自己是第 1、3、…、13 次；最后一次行动不能用能力。
/// 连续两次选同一种话题随机点亮一个能力，之后每多连一次再点亮一个。用能力不占这一回合。
/// 反转：传送带掉头；加倍：这次选卡得分翻倍；洗牌：打乱所有卡的位置；消除：换掉场上所有的卡。
/// 补进来的新卡是随机的，所以对手那一步只按已知的卡算。
/// </remarks>
public sealed class NegoAssistant
{
    /// <summary>连击（同话题连选）点亮一个能力，大约值这么多分。</summary>
    private const int ChainBonus = 4;

    /// <summary>加倍留到以后用，平均能多拿这么多分；这一步多拿得不够就先留着。</summary>
    private const int DoubleKeep = 9;

    /// <summary>反转留着备用的价值。</summary>
    private const int ReverseKeep = 2;

    /// <summary>这一步最多只能拿这么少的分时，先洗牌或消除换一盘。</summary>
    private const int RerollBelow = 7;

    private readonly Configuration config;

    public NegoAssistant(Configuration config)
    {
        this.config = config;
    }

    public NegoBoard? Board { get; private set; }

    public bool IsOpen { get; private set; }

    /// <summary>自动对局中。</summary>
    public bool AutoPlaying { get; private set; }

    /// <summary>把每次盘面变化写进日志（摸规则用）。</summary>
    public bool Trace { get; set; }

    /// <summary>每个位置选下去能拿的点数（已算上已经按下的加倍）。</summary>
    public int[] Scores { get; } = new int[NegoAddon.Cells];

    /// <summary>这一步的推荐；不是自己的回合时为 null。</summary>
    public NegoPlan? Plan { get; private set; }

    /// <summary>推荐选的位置；没有时为 -1。</summary>
    public int Best => Plan?.Position ?? -1;

    /// <summary>这一回合已经按过加倍、还没选卡。</summary>
    public bool DoubleArmed { get; private set; }

    private string lastTrace = string.Empty;
    private bool traced;
    private DateTime lastChangeAt;
    private DateTime lastClickAt;
    private NegoBoard? previous;

    public void StartAuto() => AutoPlaying = true;

    public void StopAuto() => AutoPlaying = false;

    public void Update(IFramework framework)
    {
        try
        {
            IsOpen = !Plugin.GameGui.GetAddonByName(NegoAddon.Name).IsNull;
            Board = IsOpen ? NegoAddon.Read() : null;
        }
        catch (Exception exception)
        {
            Plugin.Log.Warning(exception, "读交涉术失败");
            Board = null;
        }

        if (!IsOpen)
            AutoPlaying = false;

        Plan = null;
        Array.Clear(Scores);
        if (Board is not { } board)
        {
            previous = null;
            DoubleArmed = false;
            return;
        }

        TrackDouble(board);
        previous = board;

        // 蓝条在动画里每帧都变，不算进"盘面变了"；盘面静止 0.4 秒后才记一笔，免得记一堆中间帧。
        var signature = Describe(board, withBar: false);
        if (signature != lastTrace)
        {
            lastTrace = signature;
            lastChangeAt = DateTime.UtcNow;
            traced = false;
        }
        else if (Trace && !traced && DateTime.UtcNow - lastChangeAt > TimeSpan.FromMilliseconds(400))
        {
            traced = true;
            Plugin.Log.Information("[交涉术] " + Describe(board, withBar: true));
        }

        if (!board.MyTurn)
            return;

        for (var p = 0; p < NegoAddon.Cells; p++)
            Scores[p] = NegoAddon.Score(board, p) * (DoubleArmed ? 2 : 1);
        Plan = Decide(board, DoubleArmed);

        // 自动：盘面静止半秒、离上次点击超过 1.5 秒，就按推荐走一步（能力和选卡分开按，按完能力重新算）。
        var now = DateTime.UtcNow;
        if (AutoPlaying && Plan is { } plan && now - lastChangeAt > TimeSpan.FromMilliseconds(500 + config.InnAutoDelayMs) && now - lastClickAt > TimeSpan.FromSeconds(1.5))
        {
            lastClickAt = now;
            Act(board, plan);
        }
    }

    /// <summary>按过加倍以后，按钮变灰、卡还没选：记下这一回合已经加倍。</summary>
    private void TrackDouble(NegoBoard board)
    {
        if (!board.MyTurn)
        {
            DoubleArmed = false;
            return;
        }

        if (previous is { MyTurn: true } before && before.Abilities[1] && !board.Abilities[1] && before.Record.Length == board.Record.Length)
            DoubleArmed = true;
    }

    private static NegoPlan? Decide(NegoBoard board, bool armed)
    {
        var action = board.Action;
        var total = board.TotalActions;
        var last = action >= total;
        // 下一次轮到自己是 action+2；最后一次行动不能用能力，所以能力留不到那时就是"最后机会"。
        var lastChance = action > 0 && action + 2 >= total;
        var chainUseful = action > 0 && action + 2 < total;
        var lastTopic = board.LastIcon is var icon and > 0 ? (int)(icon - 82001) : -1;

        var canReverse = board.Abilities[0] && !last;
        var canDouble = (board.Abilities[1] || armed) && !last;

        NegoPlan? best = null;
        var bestValue = int.MinValue;
        for (var p = 0; p < NegoAddon.Cells; p++)
        {
            if (board.Cards[p] is not { } card)
                continue;

            var taken = NegoAddon.Taken(board.Cards, p);
            var points = NegoAddon.Score(board.Cards, p);
            var chain = card.Topic == lastTopic;
            foreach (var reverse in canReverse ? [false, true] : new[] { false })
            {
                var after = NegoAddon.Advance(board.Cards, taken, board.TowardStart ^ reverse);
                var reply = last ? 0 : NegoAddon.BestScore(after);
                foreach (var doubled in armed ? [true] : canDouble ? [false, true] : new[] { false })
                {
                    var gain = points * (doubled ? 2 : 1);
                    var value = gain - reply;
                    if (chain && chainUseful)
                        value += ChainBonus;
                    if (doubled && !armed && !lastChance)
                        value -= DoubleKeep;
                    if (reverse && !lastChance)
                        value -= ReverseKeep;

                    if (value > bestValue || value == bestValue && best is not null && gain > best.Gain)
                    {
                        bestValue = value;
                        var ability = reverse ? 0 : doubled && !armed ? 1 : -1;
                        best = new NegoPlan(ability, p, gain, reply, reverse, doubled, chain);
                    }
                }
            }
        }

        if (best is null)
            return null;

        // 盘面太差：先换一盘再说（消除换掉所有卡，洗牌只打乱位置），换完重新算。
        if (!armed && !last && NegoAddon.BestScore(board.Cards) < (lastChance ? RerollBelow + 3 : RerollBelow))
        {
            if (board.Abilities[3])
                return best with { Ability = 3, Position = -1 };
            if (board.Abilities[2])
                return best with { Ability = 2, Position = -1 };
        }

        return best;
    }

    private static void Act(NegoBoard board, NegoPlan plan)
    {
        if (plan.Ability >= 0)
            NegoAddon.UseAbility(plan.Ability);
        else if (plan.Position >= 0 && board.Index[plan.Position] >= 0)
            NegoAddon.ClickCard(board.Index[plan.Position]);
    }

    private static string Describe(NegoBoard board, bool withBar)
    {
        var rows = new List<string>();
        for (var row = 0; row < NegoAddon.Rows; row++)
        {
            var cells = new List<string>();
            for (var column = 0; column < NegoAddon.Columns; column++)
                cells.Add(board.Cards[NegoAddon.At(row, column)] is { } c ? $"t{c.Topic}v{c.Value}" : "--");
            rows.Add(string.Join(" ", cells));
        }

        var abilities = string.Join(",", NegoAddon.AbilityNames.Where((_, k) => board.Abilities[k]));
        var record = string.Join(",", board.Record.Select(static icon => icon - 82001));
        var direction = board.TowardStart ? "→0" : "→11";
        return $"{board.Actions} 我方={board.MyTurn}{(withBar ? $" 条={board.Bar * 100:0}" : "")} 方向{direction} 记录=[{record}] 能力=[{abilities}] | {string.Join(" / ", rows)}";
    }

    /// <summary>调试：把盘面、记录、能力和推荐写进日志。</summary>
    public void Dump()
    {
        if (Board is not { } board)
        {
            Plugin.Print("交涉术没在进行中。");
            return;
        }

        var text = $"交涉术 {Describe(board, withBar: true)} | 推荐 {Hint()}";
        Plugin.Log.Information(text);
        Plugin.Print(text);
    }

    /// <summary>按推荐走一步（先按能力的话只按能力）。</summary>
    public bool PickBest()
    {
        if (Board is not { MyTurn: true } board || Plan is not { } plan)
            return false;

        Act(board, plan);
        return true;
    }

    public string Hint()
    {
        if (Board is not { } board)
            return string.Empty;
        if (!board.MyTurn)
            return "对手行动中";
        if (Plan is not { } plan)
            return string.Empty;

        if (plan.Position < 0)
            return $"先用「{NegoAddon.AbilityNames[plan.Ability]}」换一盘 · 现在最多只能拿 +{NegoAddon.BestScore(board.Cards)}";

        var steps = new List<string>();
        if (plan.Reverse)
            steps.Add("先用「反转」");
        if (plan.Double && !DoubleArmed)
            steps.Add(plan.Reverse ? "再用「加倍」" : "先用「加倍」");
        var row = NegoAddon.Row(plan.Position) + 1;
        var column = NegoAddon.Column(plan.Position) + 1;
        steps.Add($"{(steps.Count > 0 ? "再" : "")}选第 {row} 行第 {column} 张");
        var extra = plan.Chain ? " · 连击" : string.Empty;
        return $"{string.Join("，", steps)} · +{plan.Gain}（对手最多 +{plan.Reply}）{extra}";
    }

    /// <summary>轮到自己时，在游戏窗口上给每张卡标出能拿的点数，推荐的卡（和要先按的能力）描粉框。</summary>
    public void DrawOverlay()
    {
        if (!config.InnOverlay || Board is not { MyTurn: true } board || Plan is not { } plan)
            return;

        var drawList = ImGui.GetForegroundDrawList();
        var pulse = 0.5f + 0.5f * MathF.Sin((float)ImGui.GetTime() * 6f);
        var font = ImGui.GetFont();

        if (plan.Ability >= 0)
        {
            var (min, max) = board.AbilityRects[plan.Ability];
            drawList.AddRectFilled(min, max, Color(Theme.Accent, 0.15f + 0.1f * pulse), 8f);
            drawList.AddRect(min - new Vector2(2f), max + new Vector2(2f), Color(Theme.Accent, 0.75f + 0.25f * pulse), 8f, ImDrawFlags.None, 3f + 1.5f * pulse);
        }

        foreach (var card in board.Cards)
        {
            if (card is null)
                continue;

            var size = card.Size;
            var fontSize = Math.Max(13f, size * 0.32f);
            var label = $"+{Scores[card.Position]}";
            var textSize = ImGui.CalcTextSize(label) * (fontSize / ImGui.GetFontSize());
            var pad = new Vector2(4f, 1f);
            var max = new Vector2(card.ScreenMin.X + size + 2f, card.ScreenMin.Y + textSize.Y + pad.Y * 2f - 4f);
            var min = new Vector2(max.X - textSize.X - pad.X * 2f, card.ScreenMin.Y - 4f);
            var isBest = card.Position == plan.Position;
            var badge = isBest ? Theme.Accent : new Vector4(0.15f, 0.15f, 0.18f, 1f);
            drawList.AddRectFilled(min, max, Color(badge, 0.9f), (max.Y - min.Y) / 2f);
            drawList.AddText(font, fontSize, min + pad, Color(new Vector4(1f, 1f, 1f, 1f)), label);

            if (isBest)
            {
                var cardMax = card.ScreenMin + new Vector2(size);
                drawList.AddRectFilled(card.ScreenMin, cardMax, Color(Theme.Accent, 0.12f + 0.1f * pulse), size * 0.1f);
                drawList.AddRect(card.ScreenMin - new Vector2(1f), cardMax + new Vector2(1f), Color(Theme.Accent, 0.75f + 0.25f * pulse), size * 0.1f, ImDrawFlags.None, 3f + 1.5f * pulse);
            }
        }
    }

    private static uint Color(Vector4 color, float alpha = 1f) =>
        ImGui.ColorConvertFloat4ToU32(color with { W = color.W * alpha });
}
