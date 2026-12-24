using System.Diagnostics;
using System.Numerics;
using SirenBox.LeapOfFaith.Nav;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace SirenBox.LeapOfFaith;

public enum LeapPhase
{
    Idle,
    Loading,
    Gate,
    Building,
    Planning,
    Running,
    Recovering,
    Chest,
    Finished,
}

/// <summary>一整局：读关卡、进入场圈、规划、跑、掉了重来、开宝箱。</summary>
public sealed class Autopilot : IDisposable
{
    private const double HopSeconds = 1.2;
    private const float HopReset = 0.8f;
    private const float StreamRadius = 600f;
    private const float RoundSeconds = 600f;

    /// <summary>留给意外和开箱的时间。</summary>
    private const float ReserveSeconds = 40f;
    private const double NoRouteTimeout = 5;
    private const double LoadSettleSeconds = 1;
    private const double LoadTimeout = 40;

    /// <summary>有现成路线图时，这么久还读不到奖牌表才去加载全场地形。</summary>
    private const double PackedPatience = 8;
    private const double GateTimeout = 15;
    private const double ChestTimeout = 12;
    private const double ChestRetrySeconds = 1.5;
    private const double StillSeconds = 0.4;
    private const float StillDistance = 0.01f;
    private const float GateReach = 25f;
    private const float PickupTolerance = 0.45f;
    private const float PickupHeight = 0.95f;

    /// <summary>碰到奖牌后，这么久游戏还没记上就算没拿到。</summary>
    private const double ConfirmSeconds = 3;

    /// <summary>离奖牌这么近时停下来等确认：跑着穿过判定圈太快，游戏不一定记上。</summary>
    private const float HoldReach = 0.4f;
    private const double HoldSeconds = 0.5;

    /// <summary>一次都没确认过，却已经这么多次没拿到，说明持有数本身没在更新。</summary>
    private const int MaxUnconfirmed = 2;

    /// <summary>跑完再回去拿，除了 <see cref="ReserveSeconds"/> 还要多出这些时间；不然重新规划会因为时间不够直接停掉，连宝箱都开不了。</summary>
    private const float ReturnSeconds = 15f;
    private const float ChestReach = 8f;
    private const float DefaultSpeed = 6f;
    private const float JogSpeed = 7.2f;
    private const uint JogStatus = 4209;
    private const int MaxFailures = 40;

    /// <summary>去拿同一个奖牌时跳失败这么多次，就看看不拿它能不能绕开这一跳。</summary>
    private const int TrophyAttempts = 3;

    /// <summary>27 关的现成路线图和手工修正，随插件一起发布。</summary>
    private static string DataDirectory => Path.Combine(Plugin.PluginInterface.AssemblyLocation.DirectoryName!, "Data", "Leap");

    private readonly Movement movement;
    private readonly Runner runner;
    private readonly Stopwatch phaseClock = new();
    private readonly Stopwatch quiet = new();
    private readonly Stopwatch roundClock = new();
    private readonly Stopwatch noRoute = new();
    private readonly Stopwatch chestClock = new();
    private readonly Stopwatch still = Stopwatch.StartNew();
    private readonly HashSet<int> collected = [];
    private readonly Stopwatch verifyClock = new();

    /// <summary>碰到了、等游戏确认的奖牌，以及碰到的时刻。</summary>
    private readonly Dictionary<int, double> pending = [];

    /// <summary>碰过但游戏没记上的。</summary>
    private readonly HashSet<int> missed = [];

    /// <summary>已经专门回去拿过一次的。</summary>
    private readonly HashSet<int> retried = [];

    /// <summary>人还在判定范围里的；没记上之后要先离开再碰到才算再试一次，不然会一直停在原地。</summary>
    private readonly HashSet<int> inside = [];
    private (int Gold, int Silver, int Bronze)? lastHeld;
    private (int Trophy, double Since)? holding;
    private bool verifying;
    private bool positionLogged;
    private int confirmedCount;
    private int missedCount;
    private bool replanDue;
    private double plannedAt;
    private int returns;
    private Task<PackedCourse?>? packing;
    private Task<RoutePlanner>? building;
    private Task<Route?>? planning;
    private RoutePlanner? planner;
    private float speed;
    private int failures;
    private readonly Dictionary<int, int> attempts = [];
    private (int Trophy, Leg.Jump Jump)? doubtful;
    private bool padFailed;
    private ushort content;
    private Vector3 lastPosition;
    private Vector3 stuckAt;
    private int stuckCount;
    private Vector2? hop;
    private bool hopped;

    public Autopilot(Movement movement)
    {
        this.movement = movement;
        runner = new Runner(movement);
    }

    public LeapPhase Phase { get; private set; }

    public string Message { get; private set; } = "未启动";

    public Course? Course { get; private set; }

    public Route? Route { get; private set; }

    public IReadOnlySet<int> Collected => collected;

    /// <summary>碰到了、正在等游戏确认的奖牌。</summary>
    public IReadOnlyCollection<int> Pending => pending.Keys;

    /// <summary>碰过但游戏没记上的奖牌。</summary>
    public IReadOnlySet<int> Missed => missed;

    public int Failures => failures;

    /// <summary>优先用游戏里的倒计时；读不到时按进场时间推算。</summary>
    public float RemainingSeconds => CourseReader.TimeLeft ?? MathF.Max(0, RoundSeconds - (float)roundClock.Elapsed.TotalSeconds);

    public int RemainingLegs => runner.Remaining;

    /// <summary>上一次跑完并开了宝箱。</summary>
    public bool Completed { get; private set; }

    public bool Active => Phase is not (LeapPhase.Idle or LeapPhase.Finished);

    /// <summary>进场时调用，开始计这一局的时间。</summary>
    public void BeginRound()
    {
        roundClock.Restart();
        if (!Active)
            Route = null;
    }

    public void Start()
    {
        if (Active || !CourseReader.IsLeapTerritory(Plugin.ClientState.TerritoryType) || CourseReader.ContentId == 0)
            return;

        Completed = false;
        collected.Clear();
        pending.Clear();
        missed.Clear();
        retried.Clear();
        inside.Clear();
        lastHeld = null;
        holding = null;
        verifying = true;
        positionLogged = false;
        confirmedCount = 0;
        missedCount = 0;
        replanDue = false;
        plannedAt = 0;
        returns = 0;
        verifyClock.Restart();
        failures = 0;
        attempts.Clear();
        doubtful = null;
        hop = null;
        stuckCount = 0;
        padFailed = false;
        Course = null;
        Route = null;
        planner = null;
        building = null;
        planning = null;
        content = CourseReader.ContentId;
        var path = Path.Combine(DataDirectory, PackedCourse.FileName(content));
        packing = Task.Run(() => PackedCourse.Load(path));
        quiet.Reset();
        noRoute.Reset();
        Enter(LeapPhase.Loading, "正在读取关卡");
        Journal.Write($"剩余时间 {RemainingSeconds:F0} 秒（{(CourseReader.TimeLeft is null ? "推算" : "游戏倒计时")}），副本对象 {CourseReader.DirectorCount}");
    }

    public void Stop(string reason = "已停止")
    {
        if (!Active)
            return;

        runner.Cancel();
        movement.Release();
        CollisionCapture.ForceStreaming(default, -1);
        Enter(LeapPhase.Finished, reason);
    }

    public void Dispose() => Stop();

    public void Update()
    {
        if (!Active)
            return;

        if (CourseReader.ContentId != content)
        {
            Stop("已离开关卡");
            return;
        }

        if (Plugin.Objects.LocalPlayer is not { } player || Plugin.Condition[ConditionFlag.BetweenAreas])
            return;

        if (RemainingSeconds <= 0)
        {
            Stop("挑战时间到了");
            return;
        }

        if (movement.UserInput)
        {
            Stop("检测到手动移动，已交还控制");
            return;
        }

        // 传送后会先悬空再落下，掉落途中也没法规划，所以要等位置不动。
        if (Vector3.Distance(player.Position, lastPosition) > StillDistance)
            still.Restart();

        lastPosition = player.Position;
        MarkCollected(player.Position);
        switch (Phase)
        {
            case LeapPhase.Loading:
                UpdateLoading(player.Position);
                break;
            case LeapPhase.Gate:
                UpdateGate(player.Position);
                break;
            case LeapPhase.Building when building is { IsCompleted: true } && still.Elapsed.TotalSeconds >= StillSeconds:
                if (building.IsFaulted)
                {
                    Plugin.Log.Error(building.Exception, "生成路线图失败");
                    Stop("生成路线图失败，详情见日志");
                    return;
                }

                planner = building.Result;
                BeginPlan(player.Position);
                break;
            case LeapPhase.Planning when planning is { IsCompleted: true }:
                BeginRun(player.Position);
                break;
            case LeapPhase.Running:
                UpdateRunning(player.Position);
                break;
            case LeapPhase.Recovering:
                UpdateRecovering(player.Position);
                break;
            case LeapPhase.Chest:
                UpdateChest(player.Position);
                break;
        }
    }

    private void UpdateLoading(Vector3 position)
    {
        if (packing is not { IsCompleted: true } ready)
            return;

        if (ready.IsFaulted)
            Plugin.Log.Error(ready.Exception, "读取现成路线图失败，改为现场计算");

        speed = CurrentSpeed();
        var packed = ready.IsCompletedSuccessfully && ready.Result is { } saved && saved.Graph.Speed == speed ? ready.Result : null;

        // 加载全场地形会卡顿，只有现场计算时才需要。
        if (packed is null || phaseClock.Elapsed.TotalSeconds > PackedPatience)
            CollisionCapture.ForceStreaming(position, StreamRadius);

        var loaded = CollisionCapture.IsLoading ? null : CourseReader.Read(position);
        if (loaded is not { } course)
        {
            quiet.Reset();
            if (phaseClock.Elapsed.TotalSeconds > LoadTimeout)
            {
                CourseReader.Dump();
                Stop($"读不到关卡数据：{CourseReader.Describe()}");
            }

            return;
        }

        quiet.Start();
        if (quiet.Elapsed.TotalSeconds < LoadSettleSeconds)
            return;

        if (packed is not null && packed.Course.Candidates.Select(static item => item.LayoutId).ToHashSet().SetEquals(course.Candidates.Select(static item => item.LayoutId)))
        {
            CollisionCapture.ForceStreaming(default, -1);
            Course = packed.Course with { Trophies = course.Trophies };
            Journal.Write($"关卡 {content}：现成路线图，{packed.Graph.Nodes.Count} 个节点，{course.Trophies.Count} 个奖牌");
            var known = Course;
            building = Task.Run(() => Corrected(new RoutePlanner(packed.Graph, known)));
            Enter(LeapPhase.Gate, "正在走进入场圈");
            return;
        }

        if (packed is not null)
        {
            // 游戏更新改了关卡：现成的图作废，回到现场计算。
            Journal.Write($"关卡 {content}：和现成路线图对不上，改为现场计算");
            packing = Task.FromResult<PackedCourse?>(null);
            quiet.Reset();
            return;
        }

        Course = course;
        var mesh = CollisionCapture.Capture();
        CollisionCapture.ForceStreaming(default, -1);
        Journal.Write($"关卡 {content}：{mesh.Triangles.Count} 个三角形，{course.Trophies.Count} 个奖牌，速度 {speed}");

        // 生成路线图要几秒，走进入场圈的同时在后台算。
        building = Task.Run(() => new RoutePlanner(new NavGraph(CourseTerrain.Build(mesh, course), speed, course.Start, CourseLaunches.Of(course)), course));
        Enter(LeapPhase.Gate, "正在走进入场圈");
    }

    private RoutePlanner Corrected(RoutePlanner planner)
    {
        foreach (var correction in Correction.Load(DataDirectory, content))
            planner.Apply(correction);

        return planner;
    }

    private void UpdateGate(Vector3 position)
    {
        var course = Course!;
        if (course.Gate is not { } gate || Vector3.Distance(position, gate.Position) > GateReach)
        {
            movement.Drive(null);
            Enter(LeapPhase.Building, "正在生成路线图");
            return;
        }

        var offset = new Vector2(gate.Position.X - position.X, gate.Position.Z - position.Z);
        movement.Drive(offset.Length() > 0.3f ? offset : null);
        if (phaseClock.Elapsed.TotalSeconds > GateTimeout)
            Stop("走进入场圈后没有被送到起点");
    }

    private void BeginPlan(Vector3 position)
    {
        var (current, budget, done) = (planner!, RemainingSeconds - ReserveSeconds, collected.ToHashSet());
        var suspect = doubtful;
        doubtful = null;

        // 没拿到的都会排进这次规划，不用再为它们重算。
        replanDue = false;
        plannedAt = verifyClock.Elapsed.TotalSeconds;
        planning = Task.Run(() =>
        {
            if (suspect is var (trophy, jump) && current.Plan(position, done.Append(trophy).ToHashSet(), budget) is { } without && !RoutePlanner.Repeats(without, jump))
            {
                Journal.Write($"奖牌 {trophy} 连续 {TrophyAttempts} 次没跳到，放弃它");
                current.GiveUp(trophy);
                return without;
            }

            return current.Plan(position, done, budget);
        });
        Enter(LeapPhase.Planning, "正在规划路线");
    }

    private void BeginRun(Vector3 position)
    {
        if (planning!.IsFaulted)
        {
            Plugin.Log.Error(planning.Exception, "规划路线失败");
            Stop("规划路线失败，详情见日志");
            return;
        }

        if (planning.Result is not { } route)
        {
            // 掉到场地外面时，要过一会儿才会被送回起点。
            noRoute.Start();
            if (noRoute.Elapsed.TotalSeconds < NoRouteTimeout)
            {
                still.Restart();
                Enter(LeapPhase.Recovering, "等待回到场地");
                return;
            }

            Stop(padFailed ? "弹射板没有反应，也没有别的路能到终点" : $"从当前位置找不到路线（{position:F1}）");
            return;
        }

        noRoute.Reset();
        Route = route;
        Journal.Write($"路线：{route.Trophies.Count} 个奖牌，终点 {route.ReachesGoal}，{route.Jumps} 跳，约 {route.Seconds:F0} 秒；剩余 {RemainingSeconds:F0} 秒（{(CourseReader.TimeLeft is null ? "推算" : "游戏倒计时")}）");
        // 回去再拿不算失误，另起一个文件名，免得盖掉前面的轨迹。
        runner.Start(route.Legs, speed, $"leap{content}-{failures:D2}{(returns > 0 ? $"-r{returns}" : string.Empty)}");
        Enter(LeapPhase.Running, RunningMessage(route));
    }

    private static string RunningMessage(Route route) => route.ReachesGoal ? "正在跑" : "正在跑（这条路线到不了终点）";

    private void UpdateRunning(Vector3 position)
    {
        if (HoldForConfirm(position))
        {
            runner.Hold();
            return;
        }

        if (replanDue && runner.Current is Leg.Walk && !Jumping)
        {
            replanDue = false;

            // 剩下的时间要够重新跑完整条路线，不然可能连终点都到不了；这种情况留到跑完再说。
            if (RemainingSeconds - ReserveSeconds > Route!.Seconds && GoBack())
                return;
        }

        runner.Update();
        switch (runner.State)
        {
            // 最后碰到的奖牌还没有结果，等它确认或超时。
            case RunState.Done when pending.Count > 0:
                break;
            case RunState.Done when RemainingSeconds > ReserveSeconds + ReturnSeconds && GoBack():
                break;
            case RunState.Done when Route!.ReachesGoal:
                Enter(LeapPhase.Chest, "到达终点，正在开宝箱");
                chestClock.Reset();
                break;
            case RunState.Done:
                Stop("能拿的奖牌都拿了，但到不了终点");
                break;
            case RunState.Failed:
                failures++;
                if (runner.Current is Leg.Jump jump)
                {
                    planner!.ReportFailure(jump);
                    // 已经碰过的不是这一跳要去拿的：等确认的，和没记上、还没专门回去拿的。
                    var next = Route!.Trophies.FirstOrDefault(index => !collected.Contains(index) && !pending.ContainsKey(index) && (!missed.Contains(index) || retried.Contains(index)), -1);
                    attempts[next] = attempts.GetValueOrDefault(next) + 1;
                    if (next >= 0 && attempts[next] >= TrophyAttempts)
                        doubtful = (next, jump);
                }
                else if (runner.Current is Leg.Ride ride)
                {
                    padFailed = true;
                    planner!.ReportFailure(ride);
                }
                else if (runner.Current is Leg.Walk)
                {
                    planner!.ReportFailure(runner.FailedAt);
                    if (runner.Stuck)
                        PrepareHop();
                }

                still.Restart();
                Enter(LeapPhase.Recovering, $"{runner.Failure}，重新规划");
                break;
        }
    }

    /// <summary>站在等确认的奖牌上时返回 true：这一帧停着，不往前跑。</summary>
    private bool HoldForConfirm(Vector3 position)
    {
        if (verifying && runner.Current is Leg.Walk && !Jumping)
        {
            foreach (var index in pending.Keys.Order().ToList())
            {
                if (!Touches(Course!.Trophies[index], position, HoldReach))
                    continue;

                var now = verifyClock.Elapsed.TotalSeconds;
                if (holding is not { } hold || hold.Trophy != index)
                {
                    holding = (index, now);
                    Message = "等游戏确认奖牌";
                    Journal.Write($"停在奖牌 {index} 上等确认");
                    return true;
                }

                if (now - hold.Since <= HoldSeconds)
                    return true;

                // 人就站在圈里，原地重算没用，留到跑完再回来。
                Miss(index);
                if (!verifying)
                    break;
            }
        }

        if (holding is not null)
        {
            holding = null;
            Message = RunningMessage(Route!);
        }

        return false;
    }

    /// <summary>有没记上、还没专门回去过的奖牌就重新规划，每个只回去一次。</summary>
    private bool GoBack()
    {
        var targets = missed.Where(index => !retried.Contains(index) && attempts.GetValueOrDefault(index) < TrophyAttempts).ToList();
        if (targets.Count == 0)
            return false;

        runner.Cancel();
        retried.UnionWith(targets);
        inside.ExceptWith(targets);
        replanDue = false;
        returns++;
        still.Restart();
        Enter(LeapPhase.Recovering, "奖牌没记上，回去再拿");
        return true;
    }

    private void UpdateRecovering(Vector3 position)
    {
        movement.Drive(null);
        if (failures > MaxFailures || RemainingSeconds < ReserveSeconds)
        {
            Stop(failures > MaxFailures ? "失败次数太多，已停止" : "时间不够了，已停止");
            return;
        }

        if (hop is { } heading)
        {
            movement.Drive(heading);
            hopped = hopped || Movement.Jump();
            if (phaseClock.Elapsed.TotalSeconds < HopSeconds)
                return;

            hop = null;
            still.Restart();
            movement.Drive(null);
            return;
        }

        if (still.Elapsed.TotalSeconds >= StillSeconds)
            BeginPlan(position);
    }

    /// <summary>挂在台沿外侧时走不上去，重算也还是同一条路：朝前跳一下，还不行就换方向，最后总能脱身或掉下去重来。</summary>
    private void PrepareHop()
    {
        stuckCount = Vector3.Distance(lastPosition, stuckAt) < HopReset ? stuckCount + 1 : 1;
        stuckAt = lastPosition;
        var ahead = new Vector2(runner.FailedAt.X - lastPosition.X, runner.FailedAt.Z - lastPosition.Z);
        var turn = stuckCount / 2 * (stuckCount % 2 == 0 ? 1 : -1) * MathF.PI / 3;
        var (sin, cos) = MathF.SinCos(turn);
        hop = new Vector2(ahead.X * cos - ahead.Y * sin, ahead.X * sin + ahead.Y * cos);
        hopped = false;
    }

    private unsafe void UpdateChest(Vector3 position)
    {
        movement.Drive(null);
        if (phaseClock.Elapsed.TotalSeconds > ChestTimeout)
        {
            Stop("终点到了，但没找到能开的宝箱");
            return;
        }

        if (Plugin.Condition[ConditionFlag.OccupiedInCutSceneEvent] || Plugin.Condition[ConditionFlag.OccupiedInEvent] || Plugin.Condition[ConditionFlag.OccupiedInQuestEvent])
        {
            if (chestClock.IsRunning)
            {
                Completed = true;
                Stop("宝箱已打开，完成");
            }

            return;
        }

        if (chestClock.IsRunning && chestClock.Elapsed.TotalSeconds < ChestRetrySeconds)
            return;

        var chest = Plugin.Objects
            .Where(item => item.BaseId == CourseReader.GoalChest && item.IsTargetable && Vector3.Distance(item.Position, position) < ChestReach)
            .MinBy(item => Vector3.Distance(item.Position, position));
        if (chest is null)
            return;

        TargetSystem.Instance()->InteractWithObject((GameObject*)chest.Address, false);
        chestClock.Restart();
    }

    private void MarkCollected(Vector3 position)
    {
        if (Course is null)
            return;

        if (verifying)
            ReadHeld(Course.Trophies, position);

        for (var i = 0; i < Course.Trophies.Count; i++)
        {
            var trophy = Course.Trophies[i];
            if (!Touches(trophy, position, trophy.Radius + PickupTolerance))
            {
                inside.Remove(i);
                continue;
            }

            var entered = inside.Add(i);
            if (collected.Contains(i) || pending.ContainsKey(i) || missed.Contains(i) && !entered)
                continue;

            if (!verifying || lastHeld is null)
            {
                if (!positionLogged && verifying)
                    Journal.Write("读不到游戏里的持有数，按位置判断");

                positionLogged = true;
                collected.Add(i);
                Journal.Write($"拿到奖牌 {i}（{trophy.Tier}）");
                continue;
            }

            missed.Remove(i);
            pending[i] = verifyClock.Elapsed.TotalSeconds;
            Journal.Write($"碰到奖牌 {i}（{trophy.Tier}），等游戏确认");
        }

        // 后台规划时会读放弃名单，等它算完再处理超时。
        if (Phase == LeapPhase.Planning)
            return;

        foreach (var (index, since) in pending.ToList())
        {
            if (index == holding?.Trophy || verifyClock.Elapsed.TotalSeconds - since <= ConfirmSeconds)
                continue;

            // 碰到之后又规划过的话，现在的路线里已经排了它。
            replanDue |= since >= plannedAt;
            Miss(index);
            if (!verifying)
                return;
        }
    }

    /// <summary>游戏里的持有数多了几个，就确认几个奖牌。</summary>
    private void ReadHeld(IReadOnlyList<Trophy> trophies, Vector3 position)
    {
        if (CourseReader.Held(trophies) is not { } held)
            return;

        if (lastHeld is not { } before)
        {
            // 中途启动时可能已经拿过几个，所以第一次读到的只当基准。
            Journal.Write($"持有数：金 {held.Gold}/{Total(TrophyTier.Gold)} 银 {held.Silver}/{Total(TrophyTier.Silver)} 铜 {held.Bronze}/{Total(TrophyTier.Bronze)}");
            lastHeld = held;
            return;
        }

        lastHeld = held;
        Confirm(TrophyTier.Gold, held.Gold - before.Gold);
        Confirm(TrophyTier.Silver, held.Silver - before.Silver);
        Confirm(TrophyTier.Bronze, held.Bronze - before.Bronze);

        int Total(TrophyTier tier) => trophies.Count(trophy => trophy.Tier == tier);

        void Confirm(TrophyTier tier, int gained)
        {
            for (; gained > 0; gained--)
            {
                confirmedCount++;
                var waiting = pending.Where(item => trophies[item.Key].Tier == tier).OrderBy(static item => item.Value).Select(static item => (int?)item.Key).FirstOrDefault();
                if (waiting is { } touched)
                {
                    Journal.Write($"确认奖牌 {touched}（{tier}），用了 {(verifyClock.Elapsed.TotalSeconds - pending[touched]) * 1000:F0} 毫秒");
                    Collect(touched);
                    continue;
                }

                // 没有在等的：可能是确认来得太晚（先算刚才没记上的），或者没进判定范围就拿到了，算最近的那个。
                var nearest = Enumerable.Range(0, trophies.Count).Where(index => trophies[index].Tier == tier && !collected.Contains(index))
                    .OrderByDescending(missed.Contains)
                    .ThenBy(index => Vector3.Distance(trophies[index].Position, position)).Select(static index => (int?)index).FirstOrDefault();
                if (nearest is not { } closest)
                    return;

                Journal.Write($"确认奖牌 {closest}（{tier}），没有在等的，取最近的一个，距离 {Vector3.Distance(trophies[closest].Position, position):F1} 米");
                Collect(closest);
            }
        }

        void Collect(int index)
        {
            pending.Remove(index);
            missed.Remove(index);
            collected.Add(index);
        }
    }

    /// <summary>碰到了但游戏没记上。</summary>
    private void Miss(int index)
    {
        pending.Remove(index);
        missed.Add(index);
        missedCount++;
        attempts[index] = attempts.GetValueOrDefault(index) + 1;
        Journal.Write($"奖牌 {index} 碰到了但游戏没记上");
        if (confirmedCount == 0 && missedCount >= MaxUnconfirmed)
        {
            verifying = false;
            collected.UnionWith(pending.Keys);
            collected.UnionWith(missed);
            pending.Clear();
            missed.Clear();
            replanDue = false;
            Journal.Write("游戏里的持有数没在更新，改回按位置判断");
            return;
        }

        if (attempts[index] >= TrophyAttempts)
        {
            planner?.GiveUp(index);
            Journal.Write($"奖牌 {index} 试了 {attempts[index]} 次都没拿到，放弃它");
        }
    }

    private static bool Touches(Trophy trophy, Vector3 position, float reach)
    {
        var offset = trophy.Position - position;
        return new Vector2(offset.X, offset.Z).Length() <= reach && MathF.Abs(offset.Y) <= PickupHeight;
    }

    private static bool Jumping => Plugin.Condition[ConditionFlag.Jumping] || Plugin.Condition[ConditionFlag.Jumping61];

    /// <summary>有「慢跑」状态时跑得更快；落点要按实际速度算。</summary>
    private static float CurrentSpeed() =>
        Plugin.Objects.LocalPlayer is { } player && player.StatusList.Any(static status => status.StatusId == JogStatus) ? JogSpeed : DefaultSpeed;

    private void Enter(LeapPhase phase, string message)
    {
        Phase = phase;
        Message = message;
        holding = null;
        phaseClock.Restart();
        Journal.Write($"[{phase}] {message}");
    }
}
