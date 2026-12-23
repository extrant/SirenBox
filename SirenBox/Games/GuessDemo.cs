namespace SirenBox.Games;

/// <summary>
/// 求解器的本地演示：随机定一个目标，让真正的求解器去找，结果发布到 <see cref="GuessTrace"/>。
/// 不发任何包。手感和耐久的规则是按求解器自己的假设写的，只用来展示求解过程，不代表服务器的真实规则。
/// </summary>
public sealed class GuessDemo
{
    private const int InitialDurability = 10;
    private const int MaxRounds = 3;
    private const int MaxSwingsPerRound = 40;
    private const float StepSeconds = 0.55f;
    private const float RoundPauseSeconds = 1.4f;

    private readonly Random random = new();
    private readonly List<GuessStep> steps = [];
    private GuessGame? game;
    private GuessSolver? solver;
    private int target;
    private int remaining;
    private int round;
    private int guess;
    private int swings;
    private float wait;

    public bool IsRunning { get; private set; }

    public void Start(GuessGame demoGame)
    {
        game = demoGame;
        round = 0;
        IsRunning = true;
        BeginRound();
    }

    public void Stop() => IsRunning = false;

    /// <summary>每帧调用，按节奏推进一步。</summary>
    public void Update(float deltaSeconds)
    {
        if (!IsRunning || game is null || solver is null)
            return;

        wait -= deltaSeconds;
        if (wait > 0)
            return;

        if (remaining <= 0 || swings >= MaxSwingsPerRound)
        {
            if (round >= MaxRounds)
                IsRunning = false;
            else
                BeginRound();

            return;
        }

        var distance = Math.Abs(guess - target);
        var feel = distance > solver.Far ? 0 : distance > solver.Near ? 1 : 2;
        var damage = feel switch
        {
            0 => 0,
            1 => 1,
            _ => distance < solver.NearInner ? 4 : 2,
        };

        remaining = Math.Max(0, remaining - damage);
        swings++;
        steps.Add(new GuessStep(round, guess, feel, remaining));

        if (remaining > 0)
            guess = solver.Next(feel, remaining);

        Publish();
        wait = remaining > 0 ? StepSeconds : RoundPauseSeconds;
    }

    private void BeginRound()
    {
        round++;
        solver = game!.NewSolver();
        target = random.Next(GuessSolver.Positions);
        remaining = InitialDurability;
        swings = 0;
        steps.Clear();
        guess = solver.First();
        wait = StepSeconds;
        Publish();
    }

    private void Publish() => GuessTrace.Publish(game!.Name, demo: true, round, steps, solver!, target, remaining > 0 ? guess : null, nextReward: 0);
}
