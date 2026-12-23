using System.Diagnostics;
using SirenBox.Games;
using SirenBox.Networking;

namespace SirenBox.Automation;

/// <summary>连续跑若干局同一个游戏，并统计局数、耗时和金碟币变化。</summary>
public sealed class GameRunner(PacketService packets, EventClient events, Configuration config) : IDisposable
{
    private readonly Stopwatch elapsed = new();
    private CancellationTokenSource? cts;
    private Task? task;
    private volatile bool stopRequested;
    private TimeSpan? roundStartedAt;

    public bool IsRunning => task is { IsCompleted: false };

    public string Status { get; private set; } = "空闲";

    public string? LastError { get; private set; }

    public string? LastDetail { get; private set; }

    public IMiniGame? Game { get; private set; }

    public int CompletedRounds { get; private set; }

    public int TargetRounds { get; private set; }

    public long StartMgp { get; private set; }

    public TimeSpan Elapsed => elapsed.Elapsed;

    /// <summary>当前这一局已经进行了多久。不在局中时为 null。</summary>
    public TimeSpan? RoundElapsed => roundStartedAt is { } start ? elapsed.Elapsed - start : null;

    /// <param name="targetId">机器的对象 ID。</param>
    public void Start(IMiniGame game, ulong targetId)
    {
        if (IsRunning)
            return;

        Game = game;
        LastError = null;
        LastDetail = null;
        CompletedRounds = 0;
        TargetRounds = Math.Max(0, config.RunCount);
        StartMgp = GameState.Mgp();
        stopRequested = false;
        elapsed.Restart();

        packets.SuppressClient = config.SuppressClient;
        packets.ActiveHandlerId = game.HandlerId;
        events.ReplyTimeout = TimeSpan.FromSeconds(Math.Clamp(config.ReplyTimeoutSeconds, 1f, 30f));

        cts = new CancellationTokenSource();
        var token = cts.Token;
        task = Task.Run(() => RunAsync(game, targetId, token), token);
    }

    /// <summary>打完当前这一局再停，不会把事件留在半途。</summary>
    public void Stop()
    {
        if (!IsRunning)
            return;

        stopRequested = true;
        Status = "正在停止（打完当前这局）";
    }

    public void Dispose()
    {
        stopRequested = true;
        cts?.Cancel();

        // 卸载发生在主线程，等不到后台任务自己收尾（它的发包也要排到主线程），所以在这里直接发。
        events.AbortOpenEvent();
        packets.ActiveHandlerId = 0;
        cts?.Dispose();
    }

    private static async Task WaitClientLeftEventAsync(CancellationToken cancellationToken)
    {
        for (var i = 0; i < 100 && GameState.InEvent(); i++)
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunAsync(IMiniGame game, ulong targetId, CancellationToken cancellationToken)
    {
        var context = new RoundContext(events, config, targetId, detail => LastDetail = detail);

        try
        {
            while (!stopRequested && (TargetRounds == 0 || CompletedRounds < TargetRounds))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var mgp = GameState.Mgp();
                if (mgp < game.Cost)
                {
                    Status = "金碟币不足，已停止";
                    return;
                }

                if (config.StopNearCap && mgp >= GameState.MgpStopLine)
                {
                    Status = "金碟币快到上限了，已停止";
                    return;
                }

                Status = $"第 {CompletedRounds + 1} 局";
                var roundStart = elapsed.Elapsed;
                roundStartedAt = roundStart;
                var result = await game.PlayAsync(context, cancellationToken).ConfigureAwait(false);
                roundStartedAt = null;
                CompletedRounds++;
                LastDetail = result.Detail;
                Plugin.Log.Debug($"{game.Name} 第 {CompletedRounds} 局：{result.Detail}，用时 {(elapsed.Elapsed - roundStart).TotalMilliseconds:0} 毫秒");

                if (config.RoundDelayMs > 0)
                    await Task.Delay(config.RoundDelayMs, cancellationToken).ConfigureAwait(false);

                // 非静默模式下客户端也进了事件，要等它退出来才能开下一局。
                if (!config.SuppressClient)
                    await WaitClientLeftEventAsync(cancellationToken).ConfigureAwait(false);
            }

            Status = stopRequested ? "已停止" : "已完成";
        }
        catch (OperationCanceledException)
        {
            Status = "已停止";
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Status = "出错停止";
            Plugin.Log.Error(ex, $"{game.Name} 运行失败");
        }
        finally
        {
            roundStartedAt = null;
            elapsed.Stop();
            packets.ActiveHandlerId = 0;

            // 最后一局的奖励紧跟在收尾回包之后到，稍等一下再统计。
            await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
            Plugin.Log.Information(
                $"{game.Name}：{Status}，{CompletedRounds} 局，用时 {elapsed.Elapsed.TotalSeconds:0.00} 秒，金碟币 {GameState.Mgp() - StartMgp:+#;-#;0}");
        }
    }
}
