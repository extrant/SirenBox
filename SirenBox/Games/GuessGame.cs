namespace SirenBox.Games;

/// <summary>
/// 孤树无援 / 矿脉探索：在 0..99 里找目标位置，每次挥斧服务器回"远 / 近 / 很近"和剩余耐久。
/// 流程移植自 GoldSaucerTree：
///   让出 9 [难度]      -> 恢复 0x17
///   让出 0xA [位置]    -> 恢复 0x18，参数 1 = 手感（0 远 1 近 2 很近），参数 2 = 剩余耐久，参数 8 = 加倍后的奖励
///   耐久归零后可让出 0xB [] 加倍再来一轮
///
/// 和其他街机不同，这两个游戏不在机器旁发 EventStart 服务器不会响应。
/// </summary>
public abstract class GuessGame : ArcadeMachine
{
    private const byte YieldDifficulty = 0x09;
    private const byte ResumeDifficulty = 0x17;
    private const byte YieldSwing = 0x0A;
    private const byte ResumeSwing = 0x18;
    private const byte YieldDoubleUp = 0x0B;

    /// <summary>单局最多挥多少次，防止服务器回包异常时死循环。</summary>
    private const int MaxSwings = 200;

    /// <summary>
    /// 最后一次挥动之后、收尾之前的等待。这是 GoldSaucerTree 一直在用的做法；
    /// 表里这两个游戏的最短时长也是 3 秒，但"从付币起算"对它们是否成立还没有实测过，所以先按保守的来。
    /// </summary>
    private const int SettleMs = 3000;

    public override bool RequiresMachine => true;

    protected override int MinPlayMs => 0;

    protected abstract GuessSolver CreateSolver();

    /// <summary>给界面上的演示用。</summary>
    public GuessSolver NewSolver() => CreateSolver();

    protected override async Task<RoundResult> PlayCoreAsync(RoundContext context, CancellationToken cancellationToken)
    {
        var difficulty = (uint)Math.Clamp(context.Config.GuessDifficulty, 0, 2);
        var difficultyReply = await context.Events.YieldAsync(HandlerId, ArcadeScene, YieldDifficulty, [difficulty], cancellationToken).ConfigureAwait(false);
        Expect(difficultyReply, ResumeDifficulty, "选择难度");

        var solver = CreateSolver();
        var guess = solver.First();
        var rounds = 1;
        var swings = 0;
        var steps = new List<GuessStep>();
        GuessTrace.Publish(Name, demo: false, rounds, steps, solver, target: null, guess, nextReward: 0);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++swings > MaxSwings)
                throw new InvalidOperationException("挥动次数异常，已中止。");

            var reply = await context.Events.YieldAsync(HandlerId, ArcadeScene, YieldSwing, [(uint)guess], cancellationToken).ConfigureAwait(false);
            Plugin.Log.Debug($"{Name} 位置 {guess} -> {reply}");
            Expect(reply, ResumeSwing, "挥动");

            var feel = (int)reply.Arg(1);
            var remaining = (int)reply.Arg(2);
            context.Report($"第 {rounds} 轮：位置 {guess}，手感 {feel}，剩余 {remaining}");

            steps.Add(new GuessStep(rounds, guess, feel, remaining));
            if (remaining > 0)
            {
                guess = solver.Next(feel, remaining);
                GuessTrace.Publish(Name, demo: false, rounds, steps, solver, target: null, guess, nextReward: 0);
                continue;
            }

            var nextReward = reply.Arg(8);
            GuessTrace.Publish(Name, demo: false, rounds, steps, solver, target: null, nextGuess: null, nextReward);
            if (nextReward == 0 || !context.Config.GuessDoubleUp)
                break;

            await context.Events.YieldAsync(HandlerId, ArcadeScene, YieldDoubleUp, [], cancellationToken).ConfigureAwait(false);
            solver = CreateSolver();
            guess = solver.First();
            rounds++;
            steps.Clear();
            GuessTrace.Publish(Name, demo: false, rounds, steps, solver, target: null, guess, nextReward: 0);
        }

        await Task.Delay(SettleMs + context.Config.FinishMarginMs, cancellationToken).ConfigureAwait(false);
        return new RoundResult($"{rounds} 轮，共挥 {swings} 次");
    }
}

public sealed class OutOnALimb : GuessGame
{
    public override string Id => "out-on-a-limb";

    public override string Name => "孤树无援";

    public override uint HandlerId => 0x240006;

    public override string Summary => "猜位置砍树，可连续加倍。需站在机器旁；流程移植自 GoldSaucerTree，尚未在本插件内实测";

    protected override GuessSolver CreateSolver() => new(start: 20, far: 20, near: 10, nearInner: 3, nearStep: 5, closeStep: 3);
}

public sealed class FinerMiner : GuessGame
{
    public override string Id => "finer-miner";

    public override string Name => "矿脉探索";

    public override uint HandlerId => 0x240005;

    public override string Summary => "猜位置挖矿，可连续加倍。需站在机器旁；流程移植自 GoldSaucerTree，尚未在本插件内实测";

    protected override GuessSolver CreateSolver() => new(start: 14, far: 14, near: 7, nearInner: 2, nearStep: 4, closeStep: 2);
}

/// <summary>
/// 候选池排除法。按手感缩小候选范围：
///   远   ：目标离上次位置超过 far
///   近   ：距离在 (near, far] 之间
///   很近 ：距离在 [nearInner, near] 之间；耐久不足 5 时说明已经打中，原地继续挥
/// 两个游戏只是阈值不同。
/// </summary>
public sealed class GuessSolver(int start, int far, int near, int nearInner, int nearStep, int closeStep)
{
    public const int Positions = 100;

    private readonly List<int> pool = Enumerable.Range(0, Positions).ToList();
    private int previous = start;
    private int step = start;

    public int Far => far;

    public int Near => near;

    public int NearInner => nearInner;

    /// <summary>还没被排除的位置。</summary>
    public IReadOnlyList<int> Candidates => pool;

    public int First() => previous;

    public int Next(int feel, int remaining)
    {
        switch (feel)
        {
            case 0:
                pool.RemoveAll(candidate => Math.Abs(candidate - previous) <= far);
                break;

            case 1:
                pool.RemoveAll(candidate =>
                {
                    var distance = Math.Abs(candidate - previous);
                    return distance > far || distance <= near;
                });
                step = Math.Min(step, nearStep);
                break;

            case 2:
                if (remaining < 5)
                    return previous;

                pool.RemoveAll(candidate =>
                {
                    var distance = Math.Abs(candidate - previous);
                    return distance > near || distance < nearInner;
                });
                step = Math.Min(step, closeStep);
                break;

            default:
                return previous;
        }

        if (pool.Count == 0)
            return previous;

        previous = pool[Math.Min(pool.Count - 1, step)];
        return previous;
    }
}
