using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using SirenBox.Windows;

namespace SirenBox.Inn;

/// <summary>
/// 神经衰弱助手：牌一洗好，所有牌的图案就都在内存里，所以每一轮都能直接翻一对，
/// 8 个回合配完、一次不错。可以在游戏窗口上给每张牌标出配对字母，也可以替玩家翻完。
/// </summary>
public sealed class ConcentrationAssistant
{
    /// <summary>点下去之后这么久牌还没翻开，就当游戏没接受这次点击（翻牌动画中点击会被忽略）。</summary>
    private static readonly TimeSpan ClickTimeout = TimeSpan.FromSeconds(0.6);

    /// <summary>牌面变化之后至少等这么久再点，给翻牌动画留时间。</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    private const int MaxRetries = 6;

    /// <summary>8 种图案各一个颜色，游戏窗口上的字母和卡片里的小图共用。</summary>
    public static readonly Vector4[] PairColors =
    [
        new(0.95f, 0.38f, 0.55f, 1f),
        new(0.98f, 0.62f, 0.25f, 1f),
        new(0.93f, 0.80f, 0.22f, 1f),
        new(0.45f, 0.80f, 0.38f, 1f),
        new(0.25f, 0.76f, 0.75f, 1f),
        new(0.35f, 0.58f, 0.95f, 1f),
        new(0.62f, 0.45f, 0.92f, 1f),
        new(0.80f, 0.50f, 0.78f, 1f),
    ];

    private readonly Configuration config;
    private bool[]? lastFaceUp;
    private int awaitingCard = -1;
    private int retries;
    private DateTime lastClickAt;
    private DateTime lastChangeAt;

    public ConcentrationAssistant(Configuration config)
    {
        this.config = config;
    }

    /// <summary>最近一次读到的牌面；窗口没开时为 null。</summary>
    public ConcentrationBoard? Board { get; private set; }

    public bool AutoPlaying { get; private set; }

    public string? Error { get; private set; }

    public bool IsOpen => Board is not null;

    /// <summary>已经配好的对数。</summary>
    public int Matched { get; private set; }

    /// <summary>下一张该翻的牌。</summary>
    public int? NextCard { get; private set; }

    /// <summary>再下一张该翻的牌。</summary>
    public int? FollowingCard { get; private set; }

    public bool IsDone => Board is { } board && board.FaceUp.All(static up => up) && board.Turns > 0;

    public static char Letter(int face) => (char)('A' + face);

    public void StartAuto()
    {
        if (Board is not { Playing: true })
            return;

        Error = null;
        AutoPlaying = true;
        awaitingCard = -1;
        retries = 0;
    }

    public void StopAuto() => AutoPlaying = false;

    /// <summary>每帧调用（主线程）。</summary>
    public void Update(IFramework framework)
    {
        ConcentrationBoard? board;
        try
        {
            board = ConcentrationAddon.Read();
        }
        catch (Exception exception)
        {
            Plugin.Log.Warning(exception, "读神经衰弱失败");
            board = null;
        }

        Board = board;
        if (board is null)
        {
            Reset();
            return;
        }

        if (lastFaceUp is null || !lastFaceUp.AsSpan().SequenceEqual(board.FaceUp))
        {
            lastFaceUp = board.FaceUp;
            lastChangeAt = DateTime.UtcNow;
        }

        Plan(board);
        if (!board.Playing)
        {
            AutoPlaying = false;
            return;
        }

        if (AutoPlaying)
            AutoStep(board);
    }

    /// <summary>在游戏窗口上给没翻开的牌标出配对字母，并标出下一张。挂在 UiBuilder.Draw 上。</summary>
    public void DrawOverlay()
    {
        if (!config.InnOverlay || Board is not { Playing: true } board)
            return;

        var drawList = ImGui.GetForegroundDrawList();
        var size = board.CardSize;
        var rounding = size * 0.1f;
        var pulse = 0.5f + 0.5f * MathF.Sin((float)ImGui.GetTime() * 6f);
        var font = ImGui.GetFont();
        var fontSize = Math.Max(14f, size * 0.32f);

        for (var i = 0; i < ConcentrationAddon.Cards; i++)
        {
            if (board.FaceUp[i])
                continue;

            // 右下角一个圆形小牌子，写着这张牌属于哪一对。
            var face = board.Faces[i];
            var radius = Math.Max(10f, size * 0.17f);
            var center = board.CardMin[i] + new Vector2(size - radius - 3f, size - radius - 3f);
            drawList.AddCircleFilled(center, radius, Color(PairColors[face], 0.92f), 20);
            var label = Letter(face).ToString();
            var textSize = ImGui.CalcTextSize(label) * (fontSize / ImGui.GetFontSize());
            drawList.AddText(font, fontSize, center - textSize / 2f, Color(new Vector4(1f, 1f, 1f, 1f)), label);
        }

        if (FollowingCard is { } following)
        {
            var min = board.CardMin[following];
            drawList.AddRect(min + new Vector2(3f), min + new Vector2(size - 3f), Color(Theme.AccentLight, 0.6f), rounding, ImDrawFlags.None, 2f);
        }

        if (NextCard is { } next)
        {
            var min = board.CardMin[next];
            var max = min + new Vector2(size);
            drawList.AddRectFilled(min, max, Color(Theme.Accent, 0.14f + 0.1f * pulse), rounding);
            drawList.AddRect(min - new Vector2(1f), max + new Vector2(1f), Color(Theme.Accent, 0.75f + 0.25f * pulse), rounding, ImDrawFlags.None, 3f + 1.5f * pulse);
        }

        var text = $"已配 {Matched}/{ConcentrationAddon.Kinds} · 回合 {board.Turns}";
        var labelSize = ImGui.CalcTextSize(text) * (fontSize * 0.85f / ImGui.GetFontSize());
        var anchor = board.CardMin[0] - new Vector2(0f, labelSize.Y + 10f);
        var pad = new Vector2(8f, 3f);
        drawList.AddRectFilled(anchor - pad, anchor + labelSize + pad, Color(Theme.Accent, 0.92f), (labelSize.Y + pad.Y * 2f) / 2f);
        drawList.AddText(font, fontSize * 0.85f, anchor, Color(Theme.OnAccent), text);
    }

    private static uint Color(Vector4 color, float alpha = 1f) =>
        ImGui.ColorConvertFloat4ToU32(color with { W = color.W * alpha });

    private static int Partner(int[] faces, int card)
    {
        for (var i = 0; i < faces.Length; i++)
        {
            if (i != card && faces[i] == faces[card])
                return i;
        }

        return -1;
    }

    /// <summary>
    /// 算出下一张和再下一张：有一张翻开在等配对，就翻它的另一半；
    /// 翻开了两张不同的（玩家自己翻错了），等它们盖回去；否则翻最靠前的一张背面朝上的牌。
    /// </summary>
    private void Plan(ConcentrationBoard board)
    {
        var open = new List<int>();
        var matched = 0;
        for (var i = 0; i < ConcentrationAddon.Cards; i++)
        {
            if (!board.FaceUp[i])
                continue;

            if (board.FaceUp[Partner(board.Faces, i)])
                matched++;
            else
                open.Add(i);
        }

        Matched = matched / 2;
        NextCard = null;
        FollowingCard = null;
        if (!board.Playing || open.Count > 1)
            return;

        int FirstDown(params int[] except)
        {
            for (var i = 0; i < ConcentrationAddon.Cards; i++)
            {
                if (!board.FaceUp[i] && Array.IndexOf(except, i) < 0)
                    return i;
            }

            return -1;
        }

        if (open.Count == 1)
        {
            NextCard = Partner(board.Faces, open[0]);
            var after = FirstDown(NextCard.Value);
            FollowingCard = after >= 0 ? after : null;
        }
        else
        {
            var first = FirstDown();
            if (first < 0)
                return;

            NextCard = first;
            FollowingCard = Partner(board.Faces, first);
        }
    }

    private void AutoStep(ConcentrationBoard board)
    {
        var now = DateTime.UtcNow;
        if (awaitingCard >= 0)
        {
            if (!board.FaceUp[awaitingCard])
            {
                // 还没翻开：多半是点在了上一张的翻牌动画里，被游戏忽略了。等一会儿再点同一张。
                if (now - lastClickAt <= ClickTimeout)
                    return;

                if (retries >= MaxRetries)
                {
                    AutoPlaying = false;
                    Error = "游戏没有响应点击，已停止自动。";
                    return;
                }

                retries++;
                Click(awaitingCard, now);
                return;
            }

            awaitingCard = -1;
            retries = 0;
        }

        if (NextCard is not { } card)
            return;

        var wait = Settle + TimeSpan.FromMilliseconds(Math.Max(0, config.InnAutoDelayMs));
        if (now - lastChangeAt < wait || now - lastClickAt < wait)
            return;

        Click(card, now);
        awaitingCard = card;
    }

    private void Click(int card, DateTime now)
    {
        lastClickAt = now;
        if (!ConcentrationAddon.Click(card))
        {
            AutoPlaying = false;
            Error = "点击失败，已停止自动。";
        }
    }

    private void Reset()
    {
        lastFaceUp = null;
        NextCard = null;
        FollowingCard = null;
        Matched = 0;
        Error = null;
        AutoPlaying = false;
        awaitingCard = -1;
        retries = 0;
    }
}
