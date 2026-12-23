using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using SirenBox.Windows;

namespace SirenBox.Inn;

/// <summary>
/// 数字推盘助手：每帧读盘面，盘面一变就在后台求解，算出下一步该点哪块；
/// 可以在游戏窗口上标出来，也可以替玩家一块一块点完。
/// </summary>
public sealed class PuzzleAssistant : IDisposable
{
    /// <summary>点下去之后这么久盘面还没变，就当游戏没接受这次点击。</summary>
    private static readonly TimeSpan ClickTimeout = TimeSpan.FromSeconds(0.8);

    /// <summary>盘面停下来之后至少再等这么久，免得在滑动收尾时点下去被忽略。</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(80);

    /// <summary>同一步最多重点几次。</summary>
    private const int MaxRetries = 2;

    private static readonly TimeSpan ExactBudget = TimeSpan.FromSeconds(3);

    private readonly Configuration config;
    private CancellationTokenSource? solveCancel;
    private Task<PuzzleSolver.Result?>? solveTask;
    private int[]? solvingFrom;
    private int[]? solutionFrom;
    private int[]? failedFrom;
    private int[][] states = [];
    private int awaitingStep = -1;
    private int retries;
    private DateTime lastClickAt;
    private DateTime lastChangeAt;

    public PuzzleAssistant(Configuration config)
    {
        this.config = config;
    }

    /// <summary>最近一次读到的盘面；窗口没开时为 null。</summary>
    public PuzzleBoard? Board { get; private set; }

    /// <summary>最近一次读到的、没在动画中的盘面。</summary>
    public int[]? Tiles { get; private set; }

    public PuzzleSolver.Result? Solution { get; private set; }

    /// <summary>解法里已经走完的步数。</summary>
    public int Step { get; private set; }

    public bool Solving => solveTask is { IsCompleted: false };

    public bool AutoPlaying { get; private set; }

    public string? Error { get; private set; }

    /// <summary>本局一共点过多少次（玩家自己点的不算）。</summary>
    public int AutoClicks { get; private set; }

    public bool IsOpen => Board is not null;

    public bool IsSolved => Tiles is not null && PuzzleSolver.IsSolved(Tiles);

    /// <summary>下一步要点的格子。</summary>
    public int? NextCell => Solution is { } solution && Step < solution.Clicks.Length && Tiles is not null && !IsSolved ? solution.Clicks[Step] : null;

    /// <summary>再下一步要点的格子。</summary>
    public int? FollowingCell => Solution is { } solution && Step + 1 < solution.Clicks.Length && !IsSolved ? solution.Clicks[Step + 1] : null;

    public int Remaining => Solution is { } solution ? Math.Max(0, solution.Clicks.Length - Step) : 0;

    public void Dispose() => CancelSolve();

    public void StartAuto()
    {
        if (Board is not { Playing: true } || Solution is null)
            return;

        Error = null;
        AutoPlaying = true;
        awaitingStep = -1;
        retries = 0;
    }

    public void StopAuto() => AutoPlaying = false;

    /// <summary>每帧调用（主线程）。</summary>
    public void Update(IFramework framework)
    {
        PuzzleBoard? board;
        try
        {
            board = PuzzleAddon.Read();
        }
        catch (Exception exception)
        {
            Plugin.Log.Warning(exception, "读数字推盘失败");
            board = null;
        }

        Board = board;
        if (board is null)
        {
            Reset();
            return;
        }

        CollectSolve();

        // 推动的动画里，盘面会有一两帧不是完整的排列，先跳过，等它停下来。
        if (!PuzzleSolver.IsPermutation(board.Tiles))
            return;

        if (Tiles is null || !Tiles.AsSpan().SequenceEqual(board.Tiles))
        {
            Tiles = board.Tiles;
            lastChangeAt = DateTime.UtcNow;
        }

        if (board.Animating)
            lastChangeAt = DateTime.UtcNow;

        if (!board.Playing || PuzzleSolver.IsSolved(Tiles))
        {
            AutoPlaying = false;
            if (PuzzleSolver.IsSolved(Tiles) && Solution is not null)
                Step = Solution.Clicks.Length;

            return;
        }

        if (!Follow(Tiles) && (failedFrom is null || !failedFrom.AsSpan().SequenceEqual(Tiles)))
            StartSolve(Tiles);

        if (AutoPlaying)
            AutoStep();
    }

    /// <summary>在游戏窗口上标出下一步。挂在 UiBuilder.Draw 上。</summary>
    public void DrawOverlay()
    {
        if (!config.InnOverlay || Board is not { Playing: true } board || NextCell is not { } next)
            return;

        var drawList = ImGui.GetForegroundDrawList();
        var time = (float)ImGui.GetTime();
        var size = board.CellSize;
        var rounding = size * 0.12f;
        var pulse = 0.5f + 0.5f * MathF.Sin(time * 6f);

        if (FollowingCell is { } following)
        {
            var min = board.CellMin[following];
            drawList.AddRect(min + new Vector2(3f), min + new Vector2(size - 3f), Color(Theme.AccentLight, 0.55f), rounding, ImDrawFlags.None, 2f);
        }

        var cellMin = board.CellMin[next];
        var cellMax = cellMin + new Vector2(size);
        drawList.AddRectFilled(cellMin, cellMax, Color(Theme.Accent, 0.16f + 0.12f * pulse), rounding);
        drawList.AddRect(cellMin - new Vector2(1f), cellMax + new Vector2(1f), Color(Theme.Accent, 0.75f + 0.25f * pulse), rounding, ImDrawFlags.None, 3f + 1.5f * pulse);

        // 一个小箭头，指向它要被推去的空格。
        if (Tiles is { } tiles)
        {
            var blank = Array.IndexOf(tiles, 0);
            if (blank >= 0)
            {
                var from = cellMin + new Vector2(size / 2f);
                var to = board.CellMin[blank] + new Vector2(size / 2f);
                var direction = Vector2.Normalize(to - from);
                var tip = from + direction * size * (0.62f + 0.06f * pulse);
                var across = new Vector2(-direction.Y, direction.X);
                drawList.AddTriangleFilled(tip, tip - direction * size * 0.2f + across * size * 0.13f, tip - direction * size * 0.2f - across * size * 0.13f, Color(Theme.Accent, 0.95f));
            }
        }

        // 盘面上方一个小标签：还剩几步。
        var label = $"下一步 · 剩 {Remaining} 步";
        var fontSize = Math.Max(13f, size * 0.3f);
        var textSize = ImGui.CalcTextSize(label) * (fontSize / ImGui.GetFontSize());
        var anchor = board.CellMin[0] - new Vector2(0f, textSize.Y + 10f);
        var pad = new Vector2(8f, 3f);
        drawList.AddRectFilled(anchor - pad, anchor + textSize + pad, Color(Theme.Accent, 0.92f), (textSize.Y + pad.Y * 2f) / 2f);
        drawList.AddText(ImGui.GetFont(), fontSize, anchor, Color(Theme.OnAccent), label);
    }

    private static uint Color(Vector4 color, float alpha = 1f) =>
        ImGui.ColorConvertFloat4ToU32(color with { W = color.W * alpha });

    /// <summary>当前盘面是不是沿着已有解法走到的；是的话更新步数。</summary>
    private bool Follow(int[] tiles)
    {
        if (Solution is null || solutionFrom is null)
            return Solving && solvingFrom is not null && solvingFrom.AsSpan().SequenceEqual(tiles);

        if (solutionFrom.AsSpan().SequenceEqual(tiles))
        {
            Step = 0;
            return true;
        }

        // 一般只会往前走一步，但也允许玩家自己连推了几步、或者退回去一步。
        for (var k = Math.Max(0, Step - 2); k < states.Length; k++)
        {
            if (states[k].AsSpan().SequenceEqual(tiles))
            {
                Step = k + 1;
                return true;
            }
        }

        return Solving && solvingFrom is not null && solvingFrom.AsSpan().SequenceEqual(tiles);
    }

    private void StartSolve(int[] tiles)
    {
        CancelSolve();
        Solution = null;
        solutionFrom = null;
        states = [];
        Step = 0;
        awaitingStep = -1;

        var start = (int[])tiles.Clone();
        solvingFrom = start;
        solveCancel = new CancellationTokenSource();
        var token = solveCancel.Token;
        solveTask = Task.Run(() => PuzzleSolver.Solve(start, PuzzleAddon.Size, ExactBudget, token), token);
    }

    private void CollectSolve()
    {
        if (solveTask is not { IsCompleted: true } task)
            return;

        solveTask = null;
        if (task.IsCompletedSuccessfully && task.Result is { } result && solvingFrom is not null)
        {
            Solution = result;
            solutionFrom = solvingFrom;
            states = PuzzleSolver.Replay(solvingFrom, PuzzleAddon.Size, result.Clicks);
            Step = 0;
            Error = null;
        }
        else if (task.IsFaulted)
        {
            failedFrom = solvingFrom;
            Error = "求解失败：" + task.Exception?.GetBaseException().Message;
            Plugin.Log.Warning(task.Exception?.GetBaseException(), "数字推盘求解失败");
        }
        else if (task.IsCompletedSuccessfully && task.Result is null)
        {
            failedFrom = solvingFrom;
            Error = "这个盘面无解，或者读到的盘面不对。";
        }

        solvingFrom = null;
    }

    private void AutoStep()
    {
        if (NextCell is not { } cell || Tiles is not { } tiles)
            return;

        var now = DateTime.UtcNow;
        if (Board is not { Animating: false })
            return;

        if (awaitingStep >= 0)
        {
            // 上一下还没生效：等盘面变过来。盘面一直没动、也没在滑，说明点击被忽略了，
            // 这时重点一次是安全的（那块还挨着空格）；重试几次还不行才停下。
            if (Step < awaitingStep)
            {
                if (now - lastClickAt <= ClickTimeout || now - lastChangeAt <= ClickTimeout)
                    return;

                if (retries >= MaxRetries)
                {
                    AutoPlaying = false;
                    Error = "游戏没有响应点击，已停止自动。";
                    return;
                }

                retries++;
            }
            else
            {
                awaitingStep = -1;
                retries = 0;
            }
        }

        var wait = Settle + TimeSpan.FromMilliseconds(Math.Max(0, config.InnAutoDelayMs));
        if (now - lastChangeAt < wait || now - lastClickAt < wait)
            return;

        var blank = Array.IndexOf(tiles, 0);
        if (!PuzzleSolver.IsAdjacent(cell, blank, PuzzleAddon.Size))
        {
            AutoPlaying = false;
            Error = "解法和盘面对不上，已停止自动。";
            return;
        }

        if (!PuzzleAddon.Click(cell))
        {
            AutoPlaying = false;
            Error = "点击失败，已停止自动。";
            return;
        }

        AutoClicks++;
        awaitingStep = Step + 1;
        lastClickAt = now;
    }

    private void Reset()
    {
        CancelSolve();
        Tiles = null;
        Solution = null;
        solutionFrom = null;
        failedFrom = null;
        Error = null;
        states = [];
        Step = 0;
        AutoPlaying = false;
        AutoClicks = 0;
        awaitingStep = -1;
    }

    private void CancelSolve()
    {
        solveCancel?.Cancel();
        solveCancel?.Dispose();
        solveCancel = null;
        solveTask = null;
        solvingFrom = null;
    }
}
