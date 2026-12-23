using System.Numerics;
using Dalamud.Bindings.ImGui;
using SirenBox.Games;

namespace SirenBox.Windows;

/// <summary>
/// 求解过程的图形化展示。一条 0~99 的刻度带：
///   粉色格子 = 还在候选池里的位置，被排除的会从上一挥的位置向两边依次熄灭；
///   上方的图钉 = 每一挥，颜色表示手感；
///   下方的三角 = 求解器选好的下一挥，会滑到新位置。
/// </summary>
internal sealed class SolverView
{
    private const int Cells = GuessSolver.Positions;
    private static readonly string[] FeelNames = ["远", "近", "很近"];

    private readonly float[] cellLevel = new float[Cells];
    private readonly bool[] cellTarget = new bool[Cells];
    private readonly float[] cellStartAt = new float[Cells];
    private readonly Dictionary<(int Round, int Index), float> pinBorn = [];
    private int seenSerial = -1;
    private int seenRound = -1;
    private int maxRemaining = 1;

    public SolverView()
    {
        Array.Fill(cellLevel, 1f);
        Array.Fill(cellTarget, true);
    }

    public void Draw(GuessSnapshot? snapshot)
    {
        var scale = Ui.Scale;
        var width = Ui.ContentWidth;
        var steps = snapshot?.Steps ?? [];
        Track(snapshot, steps);

        DrawBadge(snapshot);

        var pinArea = 74f * scale;
        var trackHeight = 22f * scale;
        var axisHeight = 22f * scale;
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, pinArea + trackHeight + axisHeight));

        var trackMin = origin + new Vector2(0f, pinArea);
        var trackMax = trackMin + new Vector2(width, trackHeight);
        var cell = width / Cells;
        var drawList = ImGui.GetWindowDrawList();

        DrawCells(drawList, snapshot, trackMin, trackMax, cell);

        if (snapshot is null)
        {
            Ui.TextCentered(origin + new Vector2(width / 2f, pinArea / 2f), Theme.Muted, "还没有求解数据，点下面的按钮看演示", 0.92f);
        }
        else
        {
            DrawTarget(drawList, snapshot, trackMin, trackMax, cell);
            DrawPins(drawList, snapshot, steps, trackMin, cell, width);
            DrawNextGuess(drawList, snapshot, trackMin, trackMax, cell);
        }

        var axisY = trackMax.Y + 5f * scale;
        Ui.Text(new Vector2(trackMin.X, axisY), Theme.Muted, "0", 0.8f);
        Ui.Text(new Vector2(trackMax.X - Ui.Measure("99", 0.8f).X, axisY), Theme.Muted, "99", 0.8f);

        DrawDurability(snapshot, steps);
        DrawLegend(snapshot);
        DrawSummary(snapshot, steps);
    }

    /// <summary>发现状态变了就记下时间，后面的动画都从这个时刻起算。</summary>
    private void Track(GuessSnapshot? snapshot, GuessStep[] steps)
    {
        if (snapshot is null)
        {
            seenSerial = -1;
            return;
        }

        if (snapshot.Serial == seenSerial)
            return;

        seenSerial = snapshot.Serial;

        // 状态变了的格子，按离上一挥的远近排好各自的起始时间，形成一圈扩散开的动画。
        // 没变的格子不动它，否则走得慢的那些会被下一步打断。
        var origin = steps.Length > 0 ? steps[^1].Position : snapshot.NextGuess ?? Cells / 2;
        for (var i = 0; i < Cells; i++)
        {
            if (snapshot.Candidates[i] == cellTarget[i])
                continue;

            cellTarget[i] = snapshot.Candidates[i];
            cellStartAt[i] = Ui.Time + Math.Abs(i - origin) * 0.004f;
        }

        if (snapshot.Round != seenRound || steps.Length == 0)
        {
            seenRound = snapshot.Round;
            pinBorn.Clear();
            maxRemaining = 1;
        }

        for (var i = 0; i < steps.Length; i++)
        {
            pinBorn.TryAdd((snapshot.Round, i), Ui.Time);
            maxRemaining = Math.Max(maxRemaining, steps[i].Remaining);
        }
    }

    private static void DrawBadge(GuessSnapshot? snapshot)
    {
        var (text, color) = snapshot switch
        {
            null => ("等待数据", Theme.Muted),
            { Demo: true } => ("演示 · 本地模拟", Theme.Warn),
            _ => ("实时 · 服务器回包", Theme.Good),
        };

        var position = ImGui.GetCursorScreenPos();
        var dot = 4f * Ui.Scale;
        var pulse = snapshot is null ? 1f : 0.65f + 0.35f * MathF.Sin(Ui.Time * 5f);
        ImGui.GetWindowDrawList().AddCircleFilled(position + new Vector2(dot, 9f * Ui.Scale), dot, Ui.Color(color, pulse), 16);
        Ui.Text(position + new Vector2(dot * 2f + 7f * Ui.Scale, 0f), color, snapshot is null ? text : $"{snapshot.GameName} · {text}", 0.88f);
        ImGui.Dummy(new Vector2(Ui.ContentWidth, 20f * Ui.Scale));
    }

    private void DrawCells(ImDrawListPtr drawList, GuessSnapshot? snapshot, Vector2 trackMin, Vector2 trackMax, float cell)
    {
        drawList.AddRectFilled(trackMin, trackMax, Ui.Color(Theme.Button));

        var delta = ImGui.GetIO().DeltaTime;
        for (var i = 0; i < Cells; i++)
        {
            float level;
            if (snapshot is null)
            {
                // 空闲时一道波浪来回走，表示"在待命"。
                level = 0.28f + 0.2f * MathF.Sin(Ui.Time * 2.2f - i * 0.16f);
                cellLevel[i] = level;
                cellTarget[i] = level > 0.5f;
            }
            else
            {
                if (Ui.Time >= cellStartAt[i])
                    cellLevel[i] += ((cellTarget[i] ? 1f : 0f) - cellLevel[i]) * (1f - MathF.Exp(-13f * delta));

                level = cellLevel[i];
            }

            if (level < 0.01f)
                continue;

            var min = new Vector2(trackMin.X + i * cell, trackMin.Y + (1f - level) * 5f * Ui.Scale);
            var max = new Vector2(trackMin.X + (i + 1) * cell + 0.5f, trackMax.Y);
            drawList.AddRectFilled(min, max, Ui.Color(Theme.Accent, 0.15f + 0.8f * level));
        }

        drawList.AddRectFilled(new Vector2(trackMin.X, trackMax.Y), trackMax + new Vector2(0f, 3f * Ui.Scale), Ui.Color(Theme.ButtonEdge));
    }

    private static void DrawTarget(ImDrawListPtr drawList, GuessSnapshot snapshot, Vector2 trackMin, Vector2 trackMax, float cell)
    {
        if (snapshot.Target is not { } target)
            return;

        var center = new Vector2(trackMin.X + (target + 0.5f) * cell, (trackMin.Y + trackMax.Y) / 2f);
        var radius = 6f * Ui.Scale;
        drawList.AddQuadFilled(
            center + new Vector2(0f, -radius),
            center + new Vector2(radius, 0f),
            center + new Vector2(0f, radius),
            center + new Vector2(-radius, 0f),
            Ui.Color(Theme.OnAccent));
        drawList.AddQuad(
            center + new Vector2(0f, -radius),
            center + new Vector2(radius, 0f),
            center + new Vector2(0f, radius),
            center + new Vector2(-radius, 0f),
            Ui.Color(Theme.Good),
            2f * Ui.Scale);
    }

    private void DrawPins(ImDrawListPtr drawList, GuessSnapshot snapshot, GuessStep[] steps, Vector2 trackMin, float cell, float width)
    {
        var scale = Ui.Scale;
        for (var i = 0; i < steps.Length; i++)
        {
            var step = steps[i];
            var latest = i == steps.Length - 1;
            var born = pinBorn.GetValueOrDefault((snapshot.Round, i), Ui.Time);
            var appear = Ui.EaseOut((Ui.Time - born) / 0.3f);
            var color = FeelColor(step);
            var alpha = appear * (latest ? 1f : 0.5f);

            var x = trackMin.X + (step.Position + 0.5f) * cell;
            var height = (16f + i % 3 * 9f) * scale;
            var head = new Vector2(x, trackMin.Y - height - (1f - appear) * 18f * scale);

            drawList.AddLine(new Vector2(x, trackMin.Y), head, Ui.Color(color, alpha), 1.6f * scale);
            drawList.AddCircleFilled(head, (latest ? 5.5f : 4f) * scale, Ui.Color(color, alpha), 16);

            if (!latest)
                continue;

            // 最新一挥：一圈向外散开的波纹 + 写着位置和手感的小标签。
            var ring = (Ui.Time - born) * 1.4f % 1f;
            drawList.AddCircle(head, (6f + 12f * ring) * scale, Ui.Color(color, (1f - ring) * 0.7f), 24, 1.5f * scale);

            var label = $"{step.Position} · {FeelName(step)}";
            var labelSize = Ui.Measure(label, 0.85f);
            var pad = new Vector2(7f, 3f) * scale;
            var boxWidth = labelSize.X + pad.X * 2f;
            var boxX = Math.Clamp(x - boxWidth / 2f, trackMin.X, trackMin.X + width - boxWidth);
            var boxMin = new Vector2(boxX, head.Y - labelSize.Y - pad.Y * 2f - 9f * scale);
            var boxMax = boxMin + new Vector2(boxWidth, labelSize.Y + pad.Y * 2f);
            drawList.AddRectFilled(boxMin, boxMax, Ui.Color(color, appear), 4f * scale);
            Ui.Text(boxMin + pad, Theme.OnAccent, label, 0.85f, appear);
        }
    }

    private static void DrawNextGuess(ImDrawListPtr drawList, GuessSnapshot snapshot, Vector2 trackMin, Vector2 trackMax, float cell)
    {
        if (snapshot.NextGuess is not { } next)
            return;

        var scale = Ui.Scale;
        var slide = Ui.Animate(ImGui.GetID("##nextGuess"), next, 11f);
        var x = trackMin.X + (slide + 0.5f) * cell;
        var breathe = 0.5f + 0.5f * MathF.Sin(Ui.Time * 6f);

        drawList.AddRectFilled(new Vector2(x - scale, trackMin.Y), new Vector2(x + scale, trackMax.Y), Ui.Color(Theme.AccentDeep));
        drawList.AddCircleFilled(new Vector2(x, (trackMin.Y + trackMax.Y) / 2f), (3.5f + 2f * breathe) * scale, Ui.Color(Theme.OnAccent, 0.9f), 16);

        var tip = new Vector2(x, trackMax.Y + 4f * scale);
        drawList.AddTriangleFilled(tip, tip + new Vector2(-6f, 9f) * scale, tip + new Vector2(6f, 9f) * scale, Ui.Color(Theme.AccentDeep));
        var label = $"下一挥 {next}";
        var labelWidth = Ui.Measure(label, 0.8f).X;
        var labelX = Math.Clamp(x - labelWidth / 2f, trackMin.X + 16f * scale, trackMax.X - labelWidth - 20f * scale);
        Ui.Text(new Vector2(labelX, tip.Y + 10f * scale), Theme.AccentDeep, label, 0.8f);
    }

    private void DrawDurability(GuessSnapshot? snapshot, GuessStep[] steps)
    {
        var scale = Ui.Scale;
        var width = Ui.ContentWidth;
        ImGui.Dummy(new Vector2(width, 4f * scale));
        var position = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, 20f * scale));

        var hasData = steps.Length > 0;
        var remaining = hasData ? steps[^1].Remaining : maxRemaining;
        var fraction = Ui.Animate(ImGui.GetID("##durability"), snapshot is null ? 0f : (float)remaining / maxRemaining, 9f);
        var done = hasData && remaining == 0;

        Ui.Text(position, Theme.Text, "耐久", 0.88f);
        var valueText = snapshot is null ? "—" : done ? "已完成" : hasData ? remaining.ToString() : "满";
        var valueWidth = Ui.Measure(valueText, 0.88f).X;
        Ui.Text(position + new Vector2(width - valueWidth, 0f), done ? Theme.Good : Theme.Muted, valueText, 0.88f);

        var barMin = position + new Vector2(40f * scale, 5f * scale);
        var barMax = position + new Vector2(width - valueWidth - 10f * scale, 13f * scale);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(barMin, barMax, Ui.Color(Theme.Button), 4f * scale);
        if (fraction > 0.005f)
            drawList.AddRectFilled(barMin, new Vector2(barMin.X + (barMax.X - barMin.X) * fraction, barMax.Y), Ui.Color(Theme.Accent), 4f * scale);
    }

    private static void DrawLegend(GuessSnapshot? snapshot)
    {
        var scale = Ui.Scale;
        var position = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(Ui.ContentWidth, 20f * scale));
        var drawList = ImGui.GetWindowDrawList();
        var x = position.X;

        void Item(Vector4 color, string text)
        {
            drawList.AddCircleFilled(new Vector2(x + 4f * scale, position.Y + 9f * scale), 4f * scale, Ui.Color(color), 12);
            Ui.Text(new Vector2(x + 12f * scale, position.Y), Theme.Muted, text, 0.84f);
            x += Ui.Measure(text, 0.84f).X + 26f * scale;
        }

        Item(Theme.Far, "远");
        Item(Theme.Warn, "近");
        Item(Theme.Accent, "很近");
        if (snapshot?.Target is not null)
            Item(Theme.Good, "目标（仅演示可见）");
    }

    private static void DrawSummary(GuessSnapshot? snapshot, GuessStep[] steps)
    {
        if (snapshot is null)
            return;

        var candidates = snapshot.Candidates.Count(candidate => candidate);
        var text = $"第 {snapshot.Round} 轮 · 已挥 {steps.Length} 次 · 候选剩 {candidates} 个";
        if (snapshot.NextReward > 0)
            text += $" · 加倍后奖励 {snapshot.NextReward:N0}";

        Ui.Note(text);
    }

    private static Vector4 FeelColor(GuessStep step) => step.Remaining == 0
        ? Theme.Good
        : step.Feel switch
        {
            0 => Theme.Far,
            1 => Theme.Warn,
            _ => Theme.Accent,
        };

    private static string FeelName(GuessStep step) => step.Remaining == 0
        ? "完成"
        : step.Feel >= 0 && step.Feel < FeelNames.Length ? FeelNames[step.Feel] : "?";
}
