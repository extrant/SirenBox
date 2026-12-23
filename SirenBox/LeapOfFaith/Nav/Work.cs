namespace SirenBox.LeapOfFaith.Nav;

/// <summary>后台计算用几个核。游戏里占满所有核会掉帧，所以默认只用四分之一。</summary>
public static class Work
{
    public static ParallelOptions Options { get; set; } = new() { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 4) };
}
