namespace SirenBox.Games;

/// <summary>
/// 结果由客户端上报的街机：付币后让出 8 [结果]，服务器回恢复 0x16 并在收尾后按结果发奖。
/// 莫古抓球机、重击伽美什、强袭水晶塔各报一次；怪物投篮每进一球报一次。
/// </summary>
public sealed class ResultMachine(
    string id,
    string name,
    uint handlerId,
    int minPlayMs,
    uint result,
    int reports,
    string summary) : ArcadeMachine
{
    private const byte YieldResult = 0x08;
    private const byte ResumeResult = 0x16;

    public override string Id => id;

    public override string Name => name;

    public override uint HandlerId => handlerId;

    public override string Summary => summary;

    protected override int MinPlayMs => minPlayMs;

    protected override async Task<RoundResult> PlayCoreAsync(RoundContext context, CancellationToken cancellationToken)
    {
        for (var i = 0; i < reports; i++)
        {
            var reply = await context.Events.YieldAsync(HandlerId, ArcadeScene, YieldResult, [result], cancellationToken).ConfigureAwait(false);
            Expect(reply, ResumeResult, "上报结果");
        }

        return new RoundResult(reports == 1 ? $"上报结果 {result}" : $"上报 {reports} 次");
    }
}
