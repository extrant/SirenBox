using SirenBox.Networking;

namespace SirenBox.Games;

public interface IMiniGame
{
    /// <summary>存进配置的稳定标识。</summary>
    string Id { get; }

    string Name { get; }

    /// <summary>事件 ID，同时也是 GoldSaucerArcadeMachine 表的行号。</summary>
    uint HandlerId { get; }

    /// <summary>每局花费的金碟币。</summary>
    int Cost { get; }

    /// <summary>界面上显示的一句话说明。</summary>
    string Summary { get; }

    /// <summary>一局大约要多久，界面上的进度环用。0 表示说不准。</summary>
    int TypicalRoundMs { get; }

    /// <summary>是否必须站在机器旁。为 false 时在金碟游乐场任意位置都能开始。</summary>
    bool RequiresMachine { get; }

    /// <summary>打一局。事件的开始和收尾都在里面完成。</summary>
    Task<RoundResult> PlayAsync(RoundContext context, CancellationToken cancellationToken);
}

public sealed record RoundContext(
    EventClient Events,
    Configuration Config,
    ulong TargetId,
    Action<string> Report);

/// <param name="Detail">这一局的简短描述，显示在界面上。</param>
public sealed record RoundResult(string Detail);
