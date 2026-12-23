using System.Numerics;

namespace SirenBox.LeapOfFaith.Nav;

/// <summary>路线里的一段。</summary>
public abstract record Leg
{
    /// <summary>依次走过这些点，在最后一个点停住。</summary>
    public sealed record Walk(IReadOnlyList<Vector3> Points) : Leg;

    public sealed record Jump(Leap Leap, int From, int To) : Leg;

    /// <summary>站在 <paramref name="Stand"/> 等弹射板触发。</summary>
    public sealed record Ride(Launch Launch, Vector3 Stand) : Leg;
}

/// <param name="Trophies">这条路线打算拿的奖牌，按先后排列（<see cref="Course.Trophies"/> 的下标）。</param>
public sealed record Route(IReadOnlyList<Leg> Legs, IReadOnlyList<int> Trophies, bool ReachesGoal, float Seconds)
{
    public int Jumps => Legs.Count(static leg => leg is Leg.Jump);
}

/// <summary>决定先拿哪个奖牌、走哪条路。</summary>
public sealed class RoutePlanner
{
    private const int GoalMgp = 2000;

    /// <summary>判定比站位大 0.5，留一点余量。</summary>
    private const float PickupReach = 0.2f;
    private const float PickupHeight = 0.8f;
    private const float GoalHeight = 1.9f;

    /// <summary>掉下去会回到起点，按这么多秒折算风险。</summary>
    private const float FallSeconds = 25f;
    private const float FailureSeconds = 15f;
    private const float TroubleRadius = 0.8f;
    private const float SimilarJump = 1.2f;

    /// <summary>踩进弹射板就会被弹走，不能当路走；留一点余量。</summary>
    private const float PadMargin = 0.3f;
    private const float PadSeconds = 60f;
    private const float FullMargin = 0.6f;
    private const float MaxPull = 10f;
    private const float RollReach = 0.5f;
    private const float RollTurn = 0.3f;
    private const float MaxAhead = 1.5f;
    private const float DirectTurn = 0.97f;
    private const float DirectHeight = 0.12f;
    private const float DirectReach = 0.36f;
    private const float DirectSpare = 0.1f;
    private const float MinDirect = 2.5f;

    private readonly NavGraph graph;
    private readonly Course course;
    private readonly int[] trophyNodes;
    private readonly int goalNode;
    private readonly Dictionary<(int From, int To), int> failures = [];
    private readonly HashSet<Pad> deadPads = [];
    private readonly float[] trouble;
    private readonly Pad[] pads;
    private readonly bool[] onPad;

    public RoutePlanner(NavGraph graph, Course course)
    {
        this.graph = graph;
        trouble = new float[graph.Nodes.Count];
        this.course = course;
        pads = [.. course.OtherPads, .. course.LaunchPads];
        onPad = [.. graph.Nodes.Select(node => pads.Any(pad => Inside(node, pad)))];
        trophyNodes = [.. course.Trophies.Select(trophy => Station(trophy.Position, trophy.Radius + PickupReach, PickupHeight))];
        goalNode = course.Goal is { } goal ? Station(goal, course.GoalRadius, GoalHeight) : -1;
    }

    /// <summary>这一跳失败过：以后尽量换别的走法。</summary>
    /// <remarks>旁边几个站位跳同一个地方，结果多半一样，所以整片一起记。</remarks>
    public void ReportFailure(Leg.Jump jump)
    {
        var target = graph.Nodes[jump.To];
        foreach (var from in graph.Near(graph.Nodes[jump.From], SimilarJump, SimilarJump))
        {
            foreach (var to in graph.EdgesOf(from).Where(edge => edge.Kind == MoveKind.Jump && Vector3.Distance(graph.Nodes[edge.Target], target) < SimilarJump).Select(static edge => edge.Target).Distinct())
                failures[(from, to)] = failures.GetValueOrDefault((from, to)) + 1;
        }
    }

    /// <summary>不再专门去拿这个奖牌；路过时碰到照样算拿到。</summary>
    public void GiveUp(int trophy) => trophyNodes[trophy] = -1;

    /// <summary>这条路线还会不会跳到 <paramref name="failed"/> 的落点。</summary>
    public static bool Repeats(Route route, Leg.Jump failed) =>
        route.Legs.OfType<Leg.Jump>().Any(jump => Vector3.Distance(jump.Leap.Landing, failed.Leap.Landing) < SimilarJump);

    /// <summary>实测容易出错的点位：起步就按失败过算，有别的路就换。</summary>
    public void Apply(Correction correction)
    {
        if (correction.Walk is { } spot)
            ReportFailure(spot);

        if (correction.Skip is { } unreachable)
        {
            foreach (var index in Enumerable.Range(0, trophyNodes.Length).Where(index => Vector3.Distance(course.Trophies[index].Position, unreachable) < course.Trophies[index].Radius))
                GiveUp(index);
        }

        if (correction is { From: { } from, To: { } to })
        {
            foreach (var node in graph.Near(from, SimilarJump, SimilarJump))
            {
                foreach (var target in graph.EdgesOf(node).Where(edge => edge.Kind == MoveKind.Jump && Vector3.Distance(graph.Nodes[edge.Target], to) < SimilarJump).Select(static edge => edge.Target).Distinct())
                    failures[(node, target)] = failures.GetValueOrDefault((node, target)) + 1;
            }
        }
    }

    /// <summary>这块弹射板没反应：不再指望它。</summary>
    public void ReportFailure(Leg.Ride ride) => deadPads.Add(ride.Launch.Pad);

    /// <summary>走到这里卡住或掉下去过：以后尽量绕开这一小片。</summary>
    public void ReportFailure(Vector3 spot)
    {
        for (var i = 0; i < trouble.Length; i++)
        {
            if (Vector3.Distance(graph.Nodes[i], spot) < TroubleRadius)
                trouble[i] += FailureSeconds;
        }
    }

    /// <summary>从 <paramref name="position"/> 出发，在 <paramref name="budget"/> 秒内拿到最多金币的路线。</summary>
    public Route? Plan(Vector3 position, IReadOnlySet<int> collected, float budget)
    {
        if (graph.Nearest(position, 1.5f, 1.2f) is not { } origin)
            return null;

        List<int> wanted = [.. Enumerable.Range(0, trophyNodes.Length).Where(index => trophyNodes[index] >= 0 && !collected.Contains(index))];
        int[] stations = [origin, .. wanted.Select(index => trophyNodes[index])];
        var trees = new (float[] Cost, (int Node, int Edge)[] Previous)[stations.Length];
        Parallel.For(0, stations.Length, Work.Options, index => trees[index] = Dijkstra(stations[index]));

        var count = wanted.Count;
        var best = new float[1 << count, count + 1];
        var from = new int[1 << count, count + 1];
        for (var mask = 0; mask < 1 << count; mask++)
        {
            for (var last = 0; last <= count; last++)
                best[mask, last] = float.PositiveInfinity;
        }

        best[0, 0] = 0;
        var chosen = (Value: -1, Seconds: float.PositiveInfinity, Mask: 0, Last: 0, Goal: false);
        for (var mask = 0; mask < 1 << count; mask++)
        {
            var value = 0;
            for (var i = 0; i < count; i++)
                value += (mask >> i & 1) * course.Trophies[wanted[i]].Mgp;

            for (var last = 0; last <= count; last++)
            {
                var spent = best[mask, last];
                if (spent > budget)
                    continue;

                var finish = goalNode < 0 ? float.PositiveInfinity : spent + trees[last].Cost[goalNode];
                Consider(finish <= budget ? value + GoalMgp : value, finish <= budget ? finish : spent, mask, last, finish <= budget);
                for (var next = 0; next < count; next++)
                {
                    if ((mask >> next & 1) != 0)
                        continue;

                    var total = spent + trees[last].Cost[stations[next + 1]];
                    var grown = mask | 1 << next;
                    if (total < best[grown, next + 1])
                        (best[grown, next + 1], from[grown, next + 1]) = (total, last);
                }
            }
        }

        if (chosen.Value <= 0)
            return null;

        List<int> order = [];
        for (var (mask, last) = (chosen.Mask, chosen.Last); last != 0;)
        {
            order.Add(last);
            (mask, last) = (mask & ~(1 << (last - 1)), from[mask, last]);
        }

        order.Reverse();
        List<(int Node, Edge Edge)> path = [];
        var at = 0;
        foreach (var next in order)
        {
            path.AddRange(Trace(trees[at].Previous, stations[next]));
            at = next;
        }

        if (chosen.Goal)
            path.AddRange(Trace(trees[at].Previous, goalNode));

        return new Route(Legs(position, origin, path), [.. order.Select(index => wanted[index - 1])], chosen.Goal, chosen.Seconds);

        void Consider(int value, float seconds, int mask, int last, bool goal)
        {
            if (value > chosen.Value || value == chosen.Value && seconds < chosen.Seconds)
                chosen = (value, seconds, mask, last, goal);
        }
    }

    private int Station(Vector3 point, float radius, float height)
    {
        var (best, score) = (-1, float.PositiveInfinity);
        foreach (var node in graph.Near(point, radius, height))
        {
            var offset = graph.Nodes[node] - point;
            var candidate = new Vector2(offset.X, offset.Z).Length() + (FullMargin - graph.MarginOf(node)) * 2;
            if (graph.Reached(node) && candidate < score)
                (best, score) = (node, candidate);
        }

        return best;
    }

    private static bool Inside(Vector3 point, Pad pad) =>
        point.Y > pad.Position.Y - 1f && point.Y < pad.Position.Y + 2.6f
        && new Vector2(point.X - pad.Position.X, point.Z - pad.Position.Z).Length() < pad.Radius + PadMargin;

    /// <summary>从板子上走开或跳开都来不及，除非板子已经失灵。</summary>
    private float Cost(int node, Edge edge) =>
        MoveCost(node, edge) + (edge.Kind != MoveKind.Launch && onPad[node] && !onPad[edge.Target] && !pads.Any(pad => deadPads.Contains(pad) && Inside(graph.Nodes[node], pad)) ? PadSeconds : 0);

    private float MoveCost(int node, Edge edge) => edge.Kind switch
    {
        // 贴着边走容易掉，能走中间就走中间。
        MoveKind.Walk => edge.Seconds * (1 + (FullMargin - graph.MarginOf(edge.Target)) * 2) + trouble[edge.Target],
        MoveKind.Jump => edge.Seconds + (1 - edge.Leap!.Reliability) * FallSeconds + failures.GetValueOrDefault((node, edge.Target)) * FailureSeconds,
        _ => deadPads.Contains(edge.Launch!.Pad) ? float.PositiveInfinity : edge.Seconds,
    };

    private (float[] Cost, (int Node, int Edge)[] Previous) Dijkstra(int source)
    {
        var cost = new float[graph.Nodes.Count];
        var previous = new (int, int)[graph.Nodes.Count];
        Array.Fill(cost, float.PositiveInfinity);
        Array.Fill(previous, (-1, -1));
        cost[source] = 0;
        var queue = new PriorityQueue<int, float>();
        queue.Enqueue(source, 0);
        while (queue.TryDequeue(out var node, out var spent))
        {
            if (spent > cost[node])
                continue;

            var edges = graph.EdgesOf(node);
            for (var i = 0; i < edges.Count; i++)
            {
                var total = spent + Cost(node, edges[i]);
                if (total >= cost[edges[i].Target])
                    continue;

                cost[edges[i].Target] = total;
                previous[edges[i].Target] = (node, i);
                queue.Enqueue(edges[i].Target, total);
            }
        }

        return (cost, previous);
    }

    private List<(int Node, Edge Edge)> Trace((int Node, int Edge)[] previous, int target)
    {
        List<(int, Edge)> path = [];
        for (var node = target; previous[node].Node >= 0; node = previous[node].Node)
            path.Add((previous[node].Node, graph.EdgesOf(previous[node].Node)[previous[node].Edge]));

        path.Reverse();
        return path;
    }

    private List<Leg> Legs(Vector3 position, int origin, List<(int Node, Edge Edge)> path)
    {
        List<Leg> legs = [];
        List<Vector3> points = [position, graph.Nodes[origin]];
        foreach (var (node, edge) in path)
        {
            switch (edge.Kind)
            {
                case MoveKind.Walk:
                    points.Add(graph.Nodes[edge.Target]);
                    // 奖牌所在的点不能被拉直掉，所以在那里断开。
                    if (Array.IndexOf(trophyNodes, edge.Target) >= 0)
                        Flush(graph.Nodes[edge.Target]);
                    break;
                case MoveKind.Jump:
                    var leap = Rolling(edge.Leap!) ?? Direct(edge.Leap!) ?? edge.Leap!;
                    if (leap.Stand != points[^1])
                        points.Add(leap.Stand);
                    Flush(leap.Landing);
                    legs.Add(new Leg.Jump(leap, node, edge.Target));
                    points.Add(graph.Nodes[edge.Target]);
                    break;
                case MoveKind.Launch:
                    Flush(edge.Launch!.Landing);
                    legs.Add(new Leg.Ride(edge.Launch, graph.Nodes[node]));
                    points.Add(graph.Nodes[edge.Target]);
                    break;
            }
        }

        Flush(default);
        return legs;

        // 能一路跑过来不停步起跳，就换成那种跳法；要拐急弯或往回走的不换。
        Leap? Rolling(Leap leap)
        {
            if (!leap.Rolls || leap.Speed >= graph.Speed)
                return null;

            var stand = NavGraph.RollStand(leap, graph.Speed);
            if (graph.Nearest(stand, RollReach, RollReach) is not { } node)
                return null;

            stand.Y = graph.Nodes[node].Y;
            var path = Pull([.. points, stand]);
            var from = path.Count > 1 ? path[^2] : points[0];
            var approach = new Vector2(stand.X - from.X, stand.Z - from.Z);
            return approach.Length() > 0.05f && Vector2.Dot(Vector2.Normalize(approach), leap.Direction) >= RollTurn && graph.CanStroll(from, stand)
                ? leap with { Stand = stand, Speed = graph.Speed }
                : null;
        }

        // 已经站在站位前面了：不往回退，就地用小一点的速度跳到同一个地方。
        Leap? Direct(Leap leap)
        {
            var path = Pull([.. points, leap.Stand]);
            var from = path.Count > 1 ? path[^2] : points[0];
            var ahead = Vector2.Dot(new Vector2(from.X - leap.Stand.X, from.Z - leap.Stand.Z), leap.Direction);
            var offset = new Vector2(leap.Landing.X - from.X, leap.Landing.Z - from.Z);
            var direction = Vector2.Normalize(offset);
            if (ahead is < 0.1f or > MaxAhead || MathF.Abs(from.Y - leap.Stand.Y) > DirectHeight || Vector2.Dot(direction, leap.Direction) < DirectTurn)
                return null;

            // 助跑 v²/2a 加上空中 v·t 正好等于到落点的距离。
            var half = JumpPhysics.Acceleration * leap.Seconds;
            var speed = MathF.Sqrt(half * half + 2 * JumpPhysics.Acceleration * offset.Length()) - half;
            var lift = from + new Vector3(direction.X, 0, direction.Y) * (JumpPhysics.RunUp(speed) + DirectSpare);
            if (speed < MinDirect || speed > graph.Speed || graph.Nearest(lift, DirectReach, DirectHeight) is null || !graph.CanStroll(from, lift))
                return null;

            // 前面的路要一直走到 from，后面不再回站位。
            points = [points[0], .. path.Take(path.Count - 1)];
            return leap with { Stand = from, Direction = direction, Speed = speed };
        }

        void Flush(Vector3 next)
        {
            if (points.Count > 1)
                legs.Add(new Leg.Walk(Pull(points)));

            points = [next];
        }
    }

    /// <summary>把一串相邻格点拉直：每次直奔看得到的最远一点，只在两边都有余地时才抄近路。</summary>
    private List<Vector3> Pull(List<Vector3> points)
    {
        List<Vector3> result = [];
        for (var anchor = 0; anchor < points.Count - 1;)
        {
            var next = anchor + 1;
            for (var i = points.Count - 1; i > next; i--)
            {
                if (Vector3.Distance(points[anchor], points[i]) < MaxPull && graph.CanStroll(points[anchor], points[i]) && !CrossesPad(points[anchor], points[i]))
                    next = i;
            }

            result.Add(points[next]);
            anchor = next;
        }

        return result;
    }

    private bool CrossesPad(Vector3 from, Vector3 to)
    {
        // 本来就要上板子的那一段不算。
        foreach (var pad in pads)
        {
            if (Inside(from, pad) || Inside(to, pad))
                continue;

            var step = to - from;
            var along = Math.Clamp(Vector3.Dot(pad.Position - from, step) / step.LengthSquared(), 0, 1);
            if (Inside(from + step * along, pad))
                return true;
        }

        return false;
    }
}
