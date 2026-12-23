using System.Numerics;
using SirenBox.LeapOfFaith.Nav;
using Dalamud.Game.ClientState.Conditions;

namespace SirenBox.LeapOfFaith;

public enum RunState
{
    Idle,
    Running,
    Done,
    Failed,
}

/// <summary>逐帧执行一条路线。</summary>
public sealed class Runner(Movement movement)
{
    private const float PassTolerance = 0.3f;
    private const float StopTolerance = 0.12f;
    private const float MaxStepDown = 1.5f;
    private const float LandingReach = 1.3f;
    private const float LandingHeight = 0.7f;
    private const float LaunchReach = 5f;
    private const float WarpDistance = 6f;
    private const float StillSpeed = 0.2f;
    private const float LaunchRise = 2.5f;
    private const float PadRise = 0.5f;
    private const float StuckDistance = 0.15f;
    private const float StuckProbe = 0.5f;
    private const double StuckSeconds = 0.6;

    /// <summary>走路被矮石坎挡住这么久，就边走边跳过去，不用停下来重新规划。</summary>
    private const double VaultSeconds = 0.2;
    private const double WalkTimeout = 8;
    private const double LiftTimeout = 0.6;
    private const double AirTimeout = 4;
    private const double RideTimeout = 16;
    private const double MaxLag = 0.03;
    private const double FlightSampleFrom = 0.09;
    private const double FlightSampleTo = 0.2;
    private const double GroundedSeconds = 0.05;

    /// <summary>计划速度接近满速的跳跃才能跑动中直接起跳；跑动转向 75° 以内实测不掉速。</summary>
    private const float RollMargin = 0.2f;
    private const float RollSide = 0.2f;
    private const float SureLanding = 0.7f;
    private const float RollBefore = 0.3f;
    private const float RollTurn = 0.3f;

    private readonly MotionRecorder recorder = new();
    private readonly Queue<Leg> legs = [];
    private Leg? current;
    private string name = string.Empty;
    private int point;
    private float segmentStart;
    private Vector3 stuckFrom;
    private double stuckSince;
    private Vector3 lastGrounded;
    private double legStarted;
    private double pressedAt;
    private double groundedAt;
    private double pushStarted;
    private float pressDelay;
    private float plannedSpeed;
    private (Vector3 Position, double Time)? flightSample;
    private Vector2 heading;
    private bool airborne;
    private bool rolling;
    private bool vaulted;
    private Vector2 moving;
    private bool flightLogged;
    private float maxSpeed;
    private Vector3 previous;
    private double previousTime;

    public RunState State { get; private set; }

    public string Failure { get; private set; } = string.Empty;

    /// <summary>走路失败时出问题的位置：卡住时在前方，掉下去时是最后踩着的地方。</summary>
    public Vector3 FailedAt { get; private set; }

    /// <summary>失败是因为走不动，而不是掉下去。</summary>
    public bool Stuck { get; private set; }

    /// <summary>正在执行的一段；失败后保留失败的那段。</summary>
    public Leg? Current => current;

    public int Remaining => legs.Count + (State == RunState.Running ? 1 : 0);

    /// <summary>最近测到的水平速度。</summary>
    public float Speed { get; private set; }

    /// <param name="route">要走的路线。</param>
    /// <param name="speed">规划时用的跑步速度。</param>
    /// <param name="recordName">轨迹文件名。</param>
    public void Start(IEnumerable<Leg> route, float speed, string recordName)
    {
        legs.Clear();
        foreach (var leg in route)
            legs.Enqueue(leg);

        name = recordName;
        maxSpeed = speed;
        Failure = string.Empty;
        Stuck = false;
        State = RunState.Running;
        recorder.Start();
        previousTime = -1;
        previous = Plugin.Objects.LocalPlayer?.Position ?? default;
        Next();
    }

    public void Cancel()
    {
        if (State == RunState.Running)
            Finish(RunState.Idle, "取消");
    }

    public void Update()
    {
        if (State != RunState.Running)
            return;

        if (Plugin.Objects.LocalPlayer is not { } player || Plugin.Condition[ConditionFlag.BetweenAreas])
        {
            Finish(RunState.Failed, "角色不在场");
            return;
        }

        var now = recorder.Elapsed;
        var position = player.Position;
        var frame = previousTime >= 0 ? (float)(now - previousTime) : 0;
        if (frame > 0)
        {
            var moved = Vector3.Distance(position, previous);
            moving = new Vector2(position.X - previous.X, position.Z - previous.Z) / frame;
            Speed = new Vector2(position.X - previous.X, position.Z - previous.Z).Length() / frame;
            if (moved > WarpDistance && current is not Leg.Ride)
            {
                FailedAt = lastGrounded;
                Finish(RunState.Failed, "掉下去，被送回起点");
                return;
            }
        }

        previous = position;
        previousTime = now;
        if (!Jumping)
            lastGrounded = position;

        recorder.Sample(position, player.Rotation, current switch { Leg.Walk => "walk", Leg.Ride => "ride", _ when pressedAt < 0 => "run", _ => "air" });
        switch (current)
        {
            case Leg.Walk walk:
                UpdateWalk(walk, position, now);
                break;
            case Leg.Jump jump:
                UpdateJump(jump.Leap, position, now, frame);
                break;
            case Leg.Ride ride:
                UpdateRide(ride, position, now);
                break;
            case null:
                Finish(RunState.Done, "完成");
                break;
        }
    }

    /// <summary>原地停一帧，代替 <see cref="Update"/>；停留的时间不算进走路的卡住和超时。</summary>
    public void Hold()
    {
        if (State != RunState.Running || Plugin.Objects.LocalPlayer is not { } player)
            return;

        movement.Drive(null);
        var now = recorder.Elapsed;
        var position = player.Position;
        if (previousTime >= 0 && now > previousTime)
        {
            var frame = now - previousTime;
            legStarted += frame;
            stuckSince += frame;
            moving = new Vector2(position.X - previous.X, position.Z - previous.Z) / (float)frame;
            Speed = moving.Length();
        }

        previous = lastGrounded = position;
        previousTime = now;
        recorder.Sample(position, player.Rotation, "hold");
    }

    private static bool Jumping => Plugin.Condition[ConditionFlag.Jumping] || Plugin.Condition[ConditionFlag.Jumping61];

    private void UpdateWalk(Leg.Walk walk, Vector3 position, double now)
    {
        if (legs.TryPeek(out var next) && next is Leg.Ride ride)
        {
            // 板子可能一踩上边缘就弹，这时还没走到中间；飞起来以后再推就会推下平台。
            // 走下小台阶也会短暂算腾空，所以要真的升高了才算被弹起来。
            var pad = ride.Launch.Pad;
            var toPad = Flat(pad.Position, position);
            if (toPad < pad.Radius * 0.5f || Jumping && position.Y > lastGrounded.Y + PadRise && toPad < pad.Radius + WarpDistance)
            {
                Next();
                return;
            }
        }

        if (Jumping && position.Y > MathF.Max(segmentStart, walk.Points[point].Y) + LaunchRise)
        {
            FailedAt = lastGrounded;
            Finish(RunState.Failed, "路过弹射板被弹走了");
            return;
        }

        if (next is Leg.Jump jump && point == walk.Points.Count - 1 && CanRoll(jump.Leap, position))
        {
            Next();
            rolling = true;
            movement.Drive(new Vector2(jump.Leap.Landing.X - position.X, jump.Leap.Landing.Z - position.Z));
            return;
        }

        // 后面还是走路（比如路过奖牌）就不用停。
        var target = walk.Points[point];
        var last = point == walk.Points.Count - 1 && next is not Leg.Walk;
        var offset = new Vector2(target.X - position.X, target.Z - position.Z);
        if (offset.Length() <= (last ? StopTolerance : PassTolerance))
        {
            if (!last && point == walk.Points.Count - 1)
            {
                Next();
                return;
            }

            if (!last)
            {
                point++;
                legStarted = now;
                segmentStart = position.Y;
                return;
            }

            // 停稳了再进下一段：起跳的速度是从静止开始算的。
            movement.Drive(null);
            if (Speed < StillSpeed && !Jumping)
                Next();

            return;
        }

        // 上坡时目标点可以比脚下高很多，所以和这一段较低的一头比。
        if (Vector3.Distance(position, stuckFrom) > StuckDistance)
            (stuckFrom, stuckSince) = (position, now);

        FailedAt = lastGrounded;
        if (!vaulted && !Jumping && now - stuckSince > VaultSeconds && Movement.Jump())
        {
            vaulted = true;
            stuckSince = now;
            Journal.Write($"被挡住，跳过去：{position:F2}");
        }

        if (position.Y < MathF.Min(segmentStart, target.Y) - MaxStepDown)
            Finish(RunState.Failed, "走路时掉下去了");
        else if (now - stuckSince > StuckSeconds)
        {
            var ahead = Vector2.Normalize(offset) * StuckProbe;
            FailedAt = position + new Vector3(ahead.X, 0, ahead.Y);
            Stuck = true;
            Finish(RunState.Failed, "走路卡住了");
        }
        else if (now - legStarted > WalkTimeout)
            Finish(RunState.Failed, "走路超时");
        else
            movement.Drive(offset);
    }

    /// <summary>正在满速跑过站位，方向也对得上：不用停，直接跑到离地点起跳。</summary>
    private bool CanRoll(Leap leap, Vector3 position)
    {
        if (Jumping || leap.Speed < maxSpeed - RollMargin || Speed < maxSpeed - RollMargin * 2 || Vector2.Dot(moving / Speed, leap.Direction) < RollTurn)
            return false;

        var offset = new Vector2(position.X - leap.Stand.X, position.Z - leap.Stand.Z);
        var along = Vector2.Dot(offset, leap.Direction);
        var side = MathF.Abs(offset.X * leap.Direction.Y - offset.Y * leap.Direction.X);
        return side <= RollSide && along >= -RollBefore && MathF.Abs(position.Y - leap.Stand.Y) < LandingHeight
            && Flat(leap.Landing, position) >= RollDistance(leap) - RollSide / 2;
    }

    /// <summary>满速跑动时，离落点还有这么远就该按跳跃。</summary>
    private float RollDistance(Leap leap) => maxSpeed * (leap.Seconds + JumpPhysics.LiftDelay);

    private static float Flat(Vector3 a, Vector3 b) => new Vector2(a.X - b.X, a.Z - b.Z).Length();

    private void UpdateJump(Leap leap, Vector3 position, double now, float frame)
    {
        if (rolling && pressedAt < 0)
        {
            if (pushStarted < 0)
                (pushStarted, plannedSpeed) = (now, maxSpeed);

            heading = new Vector2(leap.Landing.X - position.X, leap.Landing.Z - position.Z);
            movement.Drive(heading);
            if (Flat(leap.Landing, position) <= RollDistance(leap) + maxSpeed * frame / 2 && Movement.Jump())
                pressedAt = now;
            else if (now - pushStarted > LiftTimeout)
                Finish(RunState.Failed, "跳不起来");

            return;
        }

        if (pushStarted < 0)
        {
            // 站位总会偏一点：重新瞄准落点，距离差用速度补上。
            var actual = new Vector2(leap.Landing.X - position.X, leap.Landing.Z - position.Z);
            var planned = new Vector2(leap.Landing.X - leap.Stand.X, leap.Landing.Z - leap.Stand.Z).Length();
            heading = actual.Length() > 0.3f ? Vector2.Normalize(actual) : leap.Direction;
            var speed = Math.Clamp(leap.Speed + (actual.Length() - planned) / leap.Seconds, JumpPhysics.MinSpeed, maxSpeed);
            pressDelay = JumpPhysics.PressDelay(speed);
            plannedSpeed = speed;
            pushStarted = now;
        }

        if (pressedAt < 0)
        {
            movement.Drive(heading);

            // 从按下方向到真正开始移动会差一帧，所以看实测速度，而不是只数时间。
            // Speed 是上一帧的平均值，再补半帧才是现在的速度；最后减半帧是取最接近的一帧。
            var elapsed = now - pushStarted;
            var liftSpeed = (Speed > 0.05f ? Speed + JumpPhysics.Acceleration * frame / 2 : 0) + JumpPhysics.Acceleration * JumpPhysics.LiftDelay;
            // 全速跳要等加满速，所以不减那半帧；按时间硬等会多冲 0.3 米，落点跟着偏。
            var full = plannedSpeed >= maxSpeed - 0.15f;
            var enough = MathF.Min(plannedSpeed, maxSpeed) - (full ? 0 : JumpPhysics.Acceleration * frame / 2);
            // 脚前顶着小棱时人不动，但内部速度照样在涨，只能按时间算。
            var blocked = Speed < StillSpeed && elapsed >= frame * 2.5f && elapsed >= pressDelay;
            var ready = blocked || elapsed >= pressDelay + MaxLag || elapsed >= pressDelay - frame * 1.5f && liftSpeed >= enough;
            if (ready && Movement.Jump())
                pressedAt = now;
            else if (now - pushStarted > pressDelay + LiftTimeout)
                Finish(RunState.Failed, "跳不起来");

            return;
        }

        if (!airborne)
        {
            airborne = Jumping;
            movement.Drive(heading);
            if (now - pressedAt > LiftTimeout)
                Finish(RunState.Failed, "按了跳跃但没有离地");

            return;
        }

        if (Jumping)
        {
            if (flightSample is null && now - pressedAt >= FlightSampleFrom)
                flightSample = (position, now);
            else if (flightSample is { } sample && !flightLogged && now - pressedAt >= FlightSampleTo)
            {
                flightLogged = true;
                var travelled = new Vector2(position.X - sample.Position.X, position.Z - sample.Position.Z).Length() / (now - sample.Time);
                Journal.Write($"起跳{(rolling ? "（连跳）" : string.Empty)} 计划 {plannedSpeed:F2} 实际 {travelled:F2} 蓄力 {pressedAt - pushStarted:F4} 帧 {frame:F4}");
            }

            // 半空贴着墙时要继续往前推，升过墙顶才会翻上去。
            movement.Drive(heading);
            if (now - pressedAt > AirTimeout)
                Finish(RunState.Failed, "一直没有落地");

            return;
        }

        Land(leap.Landing, LandingReach, LandingHeight, position, now);
    }

    private void UpdateRide(Leg.Ride ride, Vector3 position, double now)
    {
        // 还没被弹起来，人又不在板子上：自己走上去，不要干等。
        var pad = ride.Launch.Pad;
        var toPad = Flat(pad.Position, position);
        movement.Drive(!Jumping && toPad > pad.Radius * 0.5f && toPad < pad.Radius + WarpDistance && Flat(position, ride.Launch.Landing) >= LaunchReach
            ? new Vector2(pad.Position.X - position.X, pad.Position.Z - position.Z)
            : null);
        if (!Jumping && Vector3.Distance(position, ride.Launch.Landing) < LaunchReach)
            Land(ride.Launch.Landing, LaunchReach, LaunchReach, position, now);
        else if (now - legStarted > RideTimeout)
            Finish(RunState.Failed, "弹射板没有反应");
    }

    private void Land(Vector3 landing, float reach, float height, Vector3 position, double now)
    {
        if (groundedAt < 0)
            groundedAt = now;

        // 落在预定位置就不松手，接着跑向下一个点；落地本身不掉速。
        if (current is Leg.Jump && MathF.Abs(position.Y - landing.Y) <= LandingHeight && Flat(position, landing) <= SureLanding && legs.TryPeek(out var upcoming) && upcoming is Leg.Walk)
        {
            Next();
            UpdateWalk((Leg.Walk)current!, position, now);
            return;
        }

        movement.Drive(null);

        if (now - groundedAt < GroundedSeconds)
            return;

        if (MathF.Abs(position.Y - landing.Y) > height || new Vector2(position.X - landing.X, position.Z - landing.Z).Length() > reach)
            Finish(RunState.Failed, $"没落在预定位置：{position:F2}，应为 {landing:F2}");
        else
            Next();
    }

    private void Next()
    {
        pressedAt = groundedAt = pushStarted = -1;
        airborne = flightLogged = rolling = vaulted = false;
        flightSample = null;
        point = 0;
        segmentStart = previous.Y;
        legStarted = stuckSince = recorder.Elapsed;
        stuckFrom = previous;
        current = legs.TryDequeue(out var leg) ? leg : null;
    }

    private void Finish(RunState state, string reason)
    {
        movement.Release();
        State = state;
        Failure = state == RunState.Failed ? reason : string.Empty;
        Journal.Write($"{reason}（{current}）：{recorder.Stop(name)}");
    }
}
