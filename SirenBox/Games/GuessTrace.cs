namespace SirenBox.Games;

/// <param name="Feel">0 远，1 近，2 很近。</param>
public readonly record struct GuessStep(int Round, int Position, int Feel, int Remaining);

/// <summary>求解器某一时刻的完整状态，给界面画图用。不可变，整体替换。</summary>
/// <param name="Demo">true 表示来自本地模拟，不是服务器回包。</param>
/// <param name="Candidates">100 个位置里哪些还在候选池里。</param>
/// <param name="Target">目标位置。只有本地模拟才知道。</param>
/// <param name="NextGuess">求解器选好的下一挥。这一轮已经结束时为 null。</param>
/// <param name="Serial">每次状态变化加一，界面用它判断该不该播动画。</param>
public sealed record GuessSnapshot(
    string GameName,
    bool Demo,
    int Round,
    GuessStep[] Steps,
    bool[] Candidates,
    int? Target,
    int? NextGuess,
    uint NextReward,
    int Serial);

/// <summary>求解过程的发布点。游戏线程（或演示）写，界面线程读。</summary>
public static class GuessTrace
{
    private static int serial;
    private static volatile GuessSnapshot? current;

    public static GuessSnapshot? Current => current;

    public static void Publish(string gameName, bool demo, int round, IReadOnlyList<GuessStep> steps, GuessSolver solver, int? target, int? nextGuess, uint nextReward)
    {
        var candidates = new bool[GuessSolver.Positions];
        foreach (var position in solver.Candidates)
            candidates[position] = true;

        current = new GuessSnapshot(gameName, demo, round, [.. steps], candidates, target, nextGuess, nextReward, Interlocked.Increment(ref serial));
    }

    public static void Clear() => current = null;
}
