using System.Diagnostics;
using SirenBox.Networking;

namespace SirenBox.Games;

/// <summary>
/// 金碟街机（事件 ID 0x0024xxxx）共用的流程：
///   EventStart -> 服务器播放场景 14
///   让出 7 [0]（确认付币）-> 恢复 0x15，参数 0 非零表示成功，参数 1 是截止时间
///   ……各游戏自己的部分……
///   EventFinish -> 服务器在这之后才发奖
///
/// 服务器要求从付币到收尾至少隔 <see cref="MinPlayMs"/>，否则照常结束但不发奖。
/// 这个时长就是 GoldSaucerArcadeMachine 表里以 0.1 秒为单位的那一列
/// （莫古抓球机 60、重击伽美什 40、孤树无援 30……）。
/// </summary>
public abstract class ArcadeMachine : IMiniGame
{
    protected const ushort ArcadeScene = 14;
    protected const byte YieldPay = 0x07;
    protected const byte ResumePaid = 0x15;

    public abstract string Id { get; }

    public abstract string Name { get; }

    public abstract uint HandlerId { get; }

    public virtual int Cost => 1;

    public abstract string Summary { get; }

    public virtual bool RequiresMachine => false;

    // 最短时长之外还有开始、付币、收尾三次往返，实测合计约 350 毫秒。
    public virtual int TypicalRoundMs => MinPlayMs > 0 ? MinPlayMs + 350 : 0;

    /// <summary>付币到收尾的最短间隔。</summary>
    protected abstract int MinPlayMs { get; }

    public async Task<RoundResult> PlayAsync(RoundContext context, CancellationToken cancellationToken)
    {
        var play = await context.Events.StartAsync(HandlerId, context.TargetId, cancellationToken).ConfigureAwait(false);
        if (play.Kind != DownKind.EventPlay)
            throw new InvalidOperationException("服务器没有开始事件（可能离机器太远，或正处于其他事件中）。");

        try
        {
            if (play.SceneId != ArcadeScene)
                throw new InvalidOperationException($"服务器播放了场景 {play.SceneId}，不是预期的 {ArcadeScene}。");

            var paid = await context.Events.YieldAsync(HandlerId, ArcadeScene, YieldPay, [0], cancellationToken).ConfigureAwait(false);
            Expect(paid, ResumePaid, "付币");

            // 从收到付币回包起算。服务器是从它处理付币包的时刻起算的，比这更早，所以这样算只会多等不会少等。
            var sincePaid = Stopwatch.StartNew();
            var result = await PlayCoreAsync(context, cancellationToken).ConfigureAwait(false);

            var remaining = MinPlayMs + context.Config.FinishMarginMs - (int)sincePaid.ElapsedMilliseconds;
            if (remaining > 0)
                await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);

            return result;
        }
        finally
        {
            // 无论成功失败都要收尾，否则服务器会一直认为角色在事件里。
            try
            {
                await context.Events.FinishAsync(HandlerId, ArcadeScene, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, $"{Name}：收尾包失败");
            }
        }
    }

    protected abstract Task<RoundResult> PlayCoreAsync(RoundContext context, CancellationToken cancellationToken);

    protected static void Expect(EventMessage reply, byte resumeId, string step)
    {
        if (reply.Kind != DownKind.EventActionResult)
            throw new InvalidOperationException($"{step}：服务器直接结束了事件。");

        if (reply.Code != resumeId)
            throw new InvalidOperationException($"{step}：恢复号是 0x{reply.Code:X2}，预期 0x{resumeId:X2}。");

        if (reply.Arg(0) == 0)
            throw new InvalidOperationException($"{step}：被服务器拒绝。");
    }
}
