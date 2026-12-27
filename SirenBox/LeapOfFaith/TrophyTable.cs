namespace SirenBox.LeapOfFaith;

/// <summary>在副本数据里认出奖牌表：一段连续的、全部能对上候选点的编号。</summary>
/// <remarks>
/// 表里的编号和候选点编号差 0x10，但方向每关不同：多数关是候选点 + 0x10，也有关（如 607）是候选点 − 0x10。
/// 两个方向各找一遍，取连续更长的那段。
/// </remarks>
internal static class TrophyTable
{
    public const int LayoutOffset = 0x10;

    /// <summary>找奖牌表。<c>Delta</c> 是“表里的值 − 候选点编号”；没找到时 <c>Length</c> 为 0。</summary>
    public static (int Start, int Length, int Delta) Find(ReadOnlySpan<uint> words, IReadOnlySet<uint> candidates, int minRun)
    {
        var plus = LongestRun(words, candidates, LayoutOffset);
        var minus = LongestRun(words, candidates, -LayoutOffset);

        // 一样长时用 + 0x10，和以前的行为一致。
        var (best, delta) = minus.Length > plus.Length ? (minus, -LayoutOffset) : (plus, LayoutOffset);
        return best.Length >= minRun ? (best.Start, best.Length, delta) : (0, 0, LayoutOffset);
    }

    /// <summary>按给定差值，最长的一段连续候选点编号。</summary>
    public static (int Start, int Length) LongestRun(ReadOnlySpan<uint> words, IReadOnlySet<uint> candidates, int delta)
    {
        var best = (Start: 0, Length: 0);
        for (var i = 0; i < words.Length; i++)
        {
            var length = 0;
            while (i + length < words.Length && ToCandidate(words[i + length], delta, candidates) is not null)
                length++;

            if (length > best.Length)
                best = (i, length);

            i += length;
        }

        return best;
    }

    /// <summary>把表里的值换算成候选点编号；对不上候选点时为空。</summary>
    public static uint? ToCandidate(uint value, int delta, IReadOnlySet<uint> candidates)
    {
        // 用 long 算，免得 uint 减过头绕回去碰巧对上。
        var id = (long)value - delta;
        return id is >= uint.MinValue and <= uint.MaxValue && candidates.Contains((uint)id) ? (uint)id : null;
    }
}
