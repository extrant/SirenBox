namespace SirenBox.LeapOfFaith.Nav;

/// <summary>在客户端里逐帧录下来再拟合出的移动参数。</summary>
/// <remarks>
/// 起步是匀加速，离地那一刻的水平速度一直保持到落地，空中的输入不起作用；
/// 半空撞到墙时位置被挡住但速度还在，升过墙顶后会继续往前。
/// 所以从站定开始、按时间起跳，就能控制落点。
/// </remarks>
public static class JumpPhysics
{
    public const float Gravity = 30f;
    public const float LiftSpeed = 10.4f;

    /// <summary>起步加速度。</summary>
    public const float Acceleration = 30f;

    /// <summary>按下跳跃到真正离地的时间；这段时间里仍在地面上加速。</summary>
    public const float LiftDelay = 0.067f;

    /// <summary>不带任何加速时的跑步速度。</summary>
    public const float RunSpeed = 6f;

    /// <summary>一起步就按跳跃时的离地速度，再低就控制不了。</summary>
    public const float MinSpeed = Acceleration * LiftDelay;

    public const float PeakHeight = LiftSpeed * LiftSpeed / (2 * Gravity);

    /// <summary>离地 <paramref name="time"/> 秒后的高度差。</summary>
    public static float Rise(float time) => LiftSpeed * time - Gravity / 2 * time * time;

    /// <summary>下落到高度差 <paramref name="rise"/> 时已经在空中多久；跳不到这么高时为 null。</summary>
    public static float? AirTime(float rise)
    {
        var discriminant = LiftSpeed * LiftSpeed - 2 * Gravity * rise;
        return discriminant < 0 ? null : (LiftSpeed + MathF.Sqrt(discriminant)) / Gravity;
    }

    /// <summary>从站定加速到 <paramref name="speed"/> 要跑过的距离。</summary>
    public static float RunUp(float speed) => speed * speed / (2 * Acceleration);

    /// <summary>从起步到按下跳跃该等多久，离地时才刚好是 <paramref name="speed"/>。</summary>
    public static float PressDelay(float speed) => MathF.Max(0, speed / Acceleration - LiftDelay);
}
