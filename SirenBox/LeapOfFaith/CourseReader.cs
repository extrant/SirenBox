using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using SirenBox.LeapOfFaith.Nav;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;

namespace SirenBox.LeapOfFaith;

/// <summary>读出当前这一局的奖牌、终点和机关。</summary>
/// <remarks>
/// 客户端只生成附近约 100 米内的奖牌，但开局时会收到一张完整的奖牌表（等级 + 图层编号）并存在副本数据里。
/// 图层编号减去固定偏移就是关卡图层里的候选点，坐标从那里取，所以一进场就知道全部 10 个奖牌的位置。
/// </remarks>
public static unsafe class CourseReader
{
    public const uint GoldTrophy = 2009588;
    public const uint SilverTrophy = 2009589;
    public const uint BronzeTrophy = 2009590;
    public const uint GoalChest = 2009601;

    private const uint TrophyLayoutOffset = 0x10;
    private const nint CurrentProcess = -1;
    private const int PageSize = 0x1000;
    private const int MinTableRun = 3;
    private const int DirectorScanBytes = 0x2000;
    private const int MinTodos = 3;
    private const int MaxTodos = 16;

    /// <summary>奖牌表里等级字节在编号之前 17 字节（和服务端发来的包布局相同）。</summary>
    private const int TierBytesBeforeTable = 17;
    private const int TrophyCandidateCount = 16;
    private const float GoalObjectDistance = 3f;
    private const float PadGroupDistance = 1f;
    private const float SamePlace = 1f;

    /// <summary>三张跳跳乐地图。</summary>
    public static bool IsLeapTerritory(uint territory) => territory is 792 or 899 or 1098;

    /// <summary>27 关的副本编号。</summary>
    public static bool IsLeapContent(uint content) => content is (>= 600 and <= 608) or (>= 705 and <= 713) or (>= 927 and <= 935);

    /// <summary>当前副本编号；不在副本里是 0。</summary>
    public static ushort ContentId => GameMain.Instance()->CurrentContentFinderConditionId;

    /// <summary>读取关卡图层。主线程调用；图层还没加载好时返回 null。</summary>
    public static LayoutSnapshot? ReadLayout()
    {
        var world = LayoutWorld.Instance();
        if (world == null || world->ActiveLayout == null || world->ActiveLayout->InitState != 7)
            return null;

        var ranges = new List<LayoutItem>();
        var pops = new List<LayoutItem>();
        var groups = new List<LayoutItem>();
        var objects = new List<LayoutItem>();
        foreach (var (type, instances) in world->ActiveLayout->InstancesByType)
        {
            var target = type switch
            {
                InstanceType.EventRange => ranges,
                InstanceType.PopRange => pops,
                InstanceType.SharedGroup => groups,
                InstanceType.EventObject => objects,
                _ => null,
            };
            if (target is null || instances.Value == null)
                continue;

            foreach (var (key, pointer) in *instances.Value)
            {
                var instance = pointer.Value;
                if (instance == null || (key & 0xFFFFFFFF) != 0)
                    continue;

                var transform = instance->GetTransformImpl();
                if (transform == null)
                    continue;

                var path = type == InstanceType.SharedGroup && instance->GetPrimaryPath() is { HasValue: true } primary ? primary.ToString() : string.Empty;
                target.Add(new LayoutItem((uint)(key >> 32), transform->Translation, transform->Scale, path));
            }
        }

        return new LayoutSnapshot(ranges, pops, groups, objects);
    }

    /// <summary>读取完整关卡。要在刚进场、还没走进入场圈时调用；主线程调用，数据没到齐时返回 null。</summary>
    public static Course? Read(Vector3 player)
    {
        if (ReadLayout() is not { } layout)
            return null;

        var candidates = layout.Ranges.Where(static item => item.Scale.X < 1f).ToDictionary(static item => item.Id);
        if (candidates.Count != TrophyCandidateCount)
            return null;

        var table = FindTrophyTable(candidates.Keys.ToHashSet());
        if (table.Count == 0)
            return null;

        // 终点判定圈旁边放着宝箱；入场圈旁边也有物件，但离玩家最近，所以取最远的那个。
        var goal = layout.Ranges
            .Where(range => range.Scale.X >= 1f && layout.Objects.Any(item => Vector3.Distance(item.Position, range.Position) <= GoalObjectDistance))
            .OrderByDescending(range => Vector3.Distance(range.Position, player))
            .Select(static range => (LayoutItem?)range)
            .FirstOrDefault();

        List<Pad> speed = [], launch = [], other = [];
        foreach (var range in layout.Ranges.Where(range => range.Scale.X >= 1f && range.Id != goal?.Id))
        {
            var near = layout.Groups.Where(item => Vector3.Distance(item.Position, range.Position) <= PadGroupDistance).ToList();
            var target = near.Any(static item => item.Path.Contains("_blu", StringComparison.OrdinalIgnoreCase)) ? speed
                : near.Any(static item => item.Path.Contains("_red", StringComparison.OrdinalIgnoreCase)) ? launch
                : other;
            target.Add(new Pad(range.Position, range.Scale.X));
        }

        // 进场站的平台和路线不相连：走进入场圈才会被送到真正的起点。
        Pad? gate = other.Count == 0 ? null : other.MinBy(pad => Vector3.Distance(pad.Position, player));
        if (gate is not null)
            other.Remove(gate);

        var arrivals = layout.PopRanges.Select(static item => item.Position).ToList();
        var origin = gate?.Position ?? player;
        var start = arrivals.Count == 0 ? player : arrivals.MinBy(position => Vector3.Distance(position, origin));

        return new Course(
            ContentId,
            gate,
            start,
            [.. table.Select(entry => ToTrophy(candidates[entry.Id], entry.Tier))],
            [.. candidates.Values.OrderBy(static item => item.Id).Select(static item => ToTrophy(item, TrophyTier.Bronze))],
            goal?.Position,
            goal?.Scale.X ?? 0f,
            speed,
            launch,
            other,
            [.. arrivals.Where(position => Vector3.Distance(position, start) > SamePlace)]);
    }

    public static long DirectorCount => EventFramework.Instance()->DirectorModule.DirectorList.Count;

    /// <summary>正常情况下场上最多一两个副本对象；多出来的是没被清掉的旧关卡，它们的倒计时和奖牌表都不能信。</summary>
    public static bool HasStaleDirectors => DirectorCount > 3;

    /// <summary>游戏里显示的剩余时间；读不到时为空。</summary>
    public static float? TimeLeft
    {
        get
        {
            var framework = EventFramework.Instance();
            if (framework == null || HasStaleDirectors || framework->DirectorModule.ActiveContentDirector == null)
                return null;

            var seconds = framework->DirectorModule.ActiveContentDirector->ContentTimeLeft;
            return seconds is > 0 and <= 3600 ? seconds : null;
        }
    }

    /// <summary>任务情报里金、银、铜三行的“持有数”；读不到或对不上时为空。</summary>
    /// <remarks>不写死是第几行：连续三行的总数正好等于这一局金、银、铜的个数才算找到。</remarks>
    public static (int Gold, int Silver, int Bronze)? Held(IReadOnlyList<Trophy> trophies)
    {
        var framework = EventFramework.Instance();
        if (framework == null || HasStaleDirectors || framework->DirectorModule.ActiveContentDirector == null)
            return null;

        var (gold, silver, bronze) = (Total(TrophyTier.Gold), Total(TrophyTier.Silver), Total(TrophyTier.Bronze));
        if (gold == 0 || silver == 0 || bronze == 0)
            return null;

        ref var todos = ref ((Director*)framework->DirectorModule.ActiveContentDirector)->DirectorTodos;
        var count = todos.LongCount;
        if (count is < MinTodos or > MaxTodos)
            return null;

        for (var i = 0; i + 2 < count; i++)
        {
            if (Current(ref todos[i], gold) is { } g && Current(ref todos[i + 1], silver) is { } s && Current(ref todos[i + 2], bronze) is { } b)
                return (g, s, b);
        }

        return null;

        int Total(TrophyTier tier) => trophies.Count(trophy => trophy.Tier == tier);

        static int? Current(ref DirectorTodo todo, int needed) =>
            todo.Enabled && todo.NeededCount == needed && todo.CurrentCount >= 0 && todo.CurrentCount <= needed ? (int)todo.CurrentCount : null;
    }

    /// <summary>读不出关卡时，说明缺的是哪一项。</summary>
    public static string Describe()
    {
        if (ReadLayout() is not { } layout)
            return "图层未加载";

        var candidates = layout.Ranges.Where(static item => item.Scale.X < 1f).Select(static item => item.Id).ToHashSet();
        return $"判定圈 {layout.Ranges.Count}，候选点 {candidates.Count}，奖牌表 {FindTrophyTable(candidates).Count}，副本对象 {DirectorCount}";
    }

    /// <summary>排查“读不到关卡数据”：把图层、已生成的奖牌和副本数据里像编号的值写进日志。只读，不影响跑图。</summary>
    public static void Dump()
    {
        const int MaxHits = 64;
        const uint IdSlack = 0x400;
        const uint MaxOffset = 0x40;

        Journal.Write($"[诊断] 副本 {ContentId}，区域 {GameMain.Instance()->CurrentTerritoryTypeId}，副本对象 {DirectorCount}");
        if (ReadLayout() is not { } layout)
        {
            Journal.Write("[诊断] 图层未加载");
            return;
        }

        foreach (var range in layout.Ranges.OrderBy(static item => item.Id))
            Journal.Write(string.Create(CultureInfo.InvariantCulture, $"[诊断] 判定圈 {range.Id} 大小 {range.Scale.X:F2} 位置 {range.Position.X:F2} {range.Position.Y:F2} {range.Position.Z:F2}"));

        var candidates = layout.Ranges.Where(static item => item.Scale.X < 1f).ToList();
        var ids = candidates.Select(static item => item.Id).ToHashSet();
        if (ids.Count == 0)
        {
            Journal.Write("[诊断] 没有候选点");
            return;
        }

        var (low, high) = (ids.Min(), ids.Max());
        Journal.Write($"[诊断] 候选点 {ids.Count} 个，编号 {low}–{high}（0x{low:X}–0x{high:X}）");

        var spawned = 0;
        foreach (var item in Plugin.Objects)
        {
            if (item.BaseId is not (GoldTrophy or SilverTrophy or BronzeTrophy))
                continue;

            spawned++;
            var layoutId = ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)item.Address)->LayoutId;
            var nearest = candidates.MinBy(candidate => Vector3.Distance(candidate.Position, item.Position));
            Journal.Write(string.Create(CultureInfo.InvariantCulture, $"[诊断] 奖牌物件 {item.BaseId} 图层编号 {layoutId} 位置 {item.Position.X:F2} {item.Position.Y:F2} {item.Position.Z:F2}；最近候选点 {nearest.Id} 距离 {Vector3.Distance(nearest.Position, item.Position):F2}，编号差 {(long)layoutId - nearest.Id}"));
        }

        Journal.Write($"[诊断] 已生成的奖牌物件 {spawned} 个");

        var framework = EventFramework.Instance();
        if (framework == null || framework->DirectorModule.ActiveContentDirector == null)
        {
            Journal.Write("[诊断] 当前副本数据：空");
            return;
        }

        var director = (nint)framework->DirectorModule.ActiveContentDirector;
        var bytes = ReadGuarded(director, DirectorScanBytes);
        Journal.Write($"[诊断] 当前副本数据：虚表在游戏模块 +0x{*(nint*)director - Plugin.SigScanner.Module.BaseAddress:X}，读到 0x{bytes.Length:X} / 0x{DirectorScanBytes:X} 字节");

        var hits = 0;
        for (var offset = 0; offset + sizeof(uint) <= bytes.Length && hits < MaxHits; offset++)
        {
            var value = BitConverter.ToUInt32(bytes, offset);
            if (value < low - IdSlack || value > high + IdSlack)
                continue;

            hits++;
            Journal.Write($"[诊断] +0x{offset:X4} = {value}（比最小候选点 {(long)value - low:+0;-0;0}{(offset % sizeof(uint) == 0 ? string.Empty : "，没有按 4 字节对齐")}）");
        }

        Journal.Write($"[诊断] 编号附近的值 {hits} 个{(hits == MaxHits ? "（只列前 64 个）" : string.Empty)}");

        var words = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(0, bytes.Length & ~3));
        List<(uint Offset, int Length, int Start)> runs = [];
        for (uint k = 0; k <= MaxOffset; k++)
        {
            var best = (Start: 0, Length: 0);
            for (var i = 0; i < words.Length; i++)
            {
                var length = 0;
                while (i + length < words.Length && ids.Contains(words[i + length] - k))
                    length++;

                if (length > best.Length)
                    best = (i, length);

                i += length;
            }

            runs.Add((k, best.Length, best.Start * sizeof(uint)));
        }

        foreach (var run in runs.OrderByDescending(static run => run.Length).Take(3))
            Journal.Write($"[诊断] 编号偏移 0x{run.Offset:X}：最长连续 {run.Length} 个，起点 +0x{run.Start:X4}");
    }

    private static Trophy ToTrophy(LayoutItem item, TrophyTier tier) => new(item.Id, tier, item.Position, item.Scale.X);

    /// <summary>从副本数据里找奖牌表：一段连续的、全部能对上候选点的编号。不写死偏移，版本更新后仍能用。</summary>
    private static List<(uint Id, TrophyTier Tier)> FindTrophyTable(HashSet<uint> candidates)
    {
        List<(uint, TrophyTier)> table = [];
        var framework = EventFramework.Instance();
        if (framework == null || framework->DirectorModule.ActiveContentDirector == null)
            return table;

        // 实际对象比公开的结构体大，按带保护的方式读，读到哪算哪。
        var bytes = ReadGuarded((nint)framework->DirectorModule.ActiveContentDirector, DirectorScanBytes);
        var words = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(0, bytes.Length & ~3));
        var best = (Start: 0, Length: 0);
        for (var i = 0; i < words.Length; i++)
        {
            var length = 0;
            while (i + length < words.Length && candidates.Contains(words[i + length] - TrophyLayoutOffset))
                length++;

            if (length > best.Length)
                best = (i, length);

            i += length;
        }

        if (best.Length < MinTableRun)
            return table;

        var tiers = best.Start * sizeof(uint) - TierBytesBeforeTable;
        for (var i = 0; i < best.Length; i++)
        {
            var tier = tiers >= 0 ? (TrophyTier)bytes[tiers + i] : TrophyTier.Bronze;
            table.Add((words[best.Start + i] - TrophyLayoutOffset, Enum.IsDefined(tier) ? tier : TrophyTier.Bronze));
        }

        return table;
    }

    /// <summary>逐页读，遇到没映射的页就停；一次读一大段的话，末尾缺一页会让整段都读不出来。</summary>
    private static byte[] ReadGuarded(nint address, int size)
    {
        var bytes = new byte[size];
        var done = 0;
        while (done < size)
        {
            var chunk = Math.Min(size - done, PageSize - (int)((address + done) % PageSize));
            fixed (byte* target = &bytes[done])
            {
                if (!ReadProcessMemory(CurrentProcess, address + done, target, chunk, out var read) || read != chunk)
                    break;
            }

            done += chunk;
        }

        return bytes[..done];
    }

    [DllImport("kernel32.dll")]
    private static extern bool ReadProcessMemory(nint process, nint address, byte* buffer, nint size, out nint read);

    public readonly record struct LayoutItem(uint Id, Vector3 Position, Vector3 Scale, string Path);

    public sealed record LayoutSnapshot(
        IReadOnlyList<LayoutItem> Ranges,
        IReadOnlyList<LayoutItem> PopRanges,
        IReadOnlyList<LayoutItem> Groups,
        IReadOnlyList<LayoutItem> Objects);
}
