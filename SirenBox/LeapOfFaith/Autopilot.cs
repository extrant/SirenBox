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
                UpdateRunning();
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
                Stop($"读不到关卡数据：{CourseReader.Describe()}");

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
        runner.Start(route.Legs, speed, $"leap{content}-{failures:D2}");
        Enter(LeapPhase.Running, route.ReachesGoal ? "正在跑" : "正在跑（这条路线到不了终点）");
    }

    private void UpdateRunning()
    {
        runner.Update();
        switch (runner.State)
        {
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
                    var next = Route!.Trophies.FirstOrDefault(index => !collected.Contains(index), -1);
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

        for (var i = 0; i < Course.Trophies.Count; i++)
        {
            var trophy = Course.Trophies[i];
            var offset = trophy.Position - position;
            if (new Vector2(offset.X, offset.Z).Length() <= trophy.Radius + PickupTolerance && MathF.Abs(offset.Y) <= PickupHeight && collected.Add(i))
                Journal.Write($"拿到奖牌 {i}（{trophy.Tier}）");
        }
    }

    /// <summary>有「慢跑」状态时跑得更快；落点要按实际速度算。</summary>
    private static float CurrentSpeed() =>
        Plugin.Objects.LocalPlayer is { } player && player.StatusList.Any(static status => status.StatusId == JogStatus) ? JogSpeed : DefaultSpeed;

    private void Enter(LeapPhase phase, string message)
    {
        Phase = phase;
        Message = message;
        phaseClock.Restart();
        Journal.Write($"[{phase}] {message}");
    }
}
