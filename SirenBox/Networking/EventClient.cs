namespace SirenBox.Networking;

/// <summary>
/// 一次事件交互的三种上行包。每个方法都是"发包 + 等对应回包"：
///   Start  -> 等 EventPlayN（场景开始）
///   Yield  -> 等 EventActionResultN（场景恢复）
///   Finish -> 等 EventFinish
/// 服务器提前结束事件时会直接下发 EventFinish，所以前两种也接受它，由调用方判断。
/// </summary>
public sealed class EventClient(PacketService packets, Func<OpcodeTable> tableProvider)
{
    private readonly Lock openLock = new();
    private (uint HandlerId, ushort SceneId)? open;

    public TimeSpan ReplyTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public async Task<EventMessage> StartAsync(uint handlerId, ulong targetId, CancellationToken cancellationToken)
    {
        var opcode = RequireUp("EventStart");
        var reply = await packets.SendAndWaitAsync(
            opcode,
            EventPacketParser.BuildEventStart(targetId, handlerId),
            message => message.HandlerId == handlerId && message.Kind is DownKind.EventPlay or DownKind.EventFinish,
            ReplyTimeout,
            cancellationToken).ConfigureAwait(false);

        if (reply.Kind == DownKind.EventPlay)
        {
            lock (openLock)
                open = (handlerId, reply.SceneId);
        }

        return reply;
    }

    public Task<EventMessage> YieldAsync(uint handlerId, ushort sceneId, byte yieldId, uint[] args, CancellationToken cancellationToken)
    {
        var opcode = RequireUp(OpcodeTable.ActionKey(args.Length));
        return packets.SendAndWaitAsync(
            opcode,
            EventPacketParser.BuildEventArgs(handlerId, sceneId, yieldId, args),
            message => message.HandlerId == handlerId && message.Kind is DownKind.EventActionResult or DownKind.EventFinish,
            ReplyTimeout,
            cancellationToken);
    }

    /// <summary>收尾。事件已经被 <see cref="AbortOpenEvent"/> 关掉时什么也不做。</summary>
    public async Task FinishAsync(uint handlerId, ushort sceneId, CancellationToken cancellationToken)
    {
        if (!TakeOpen(handlerId))
            return;

        var opcode = RequireUp(OpcodeTable.FinishKey(0));
        await packets.SendAndWaitAsync(
            opcode,
            EventPacketParser.BuildEventArgs(handlerId, sceneId, 0, []),
            message => message.HandlerId == handlerId && message.Kind == DownKind.EventFinish,
            ReplyTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 插件卸载时用：如果还有事件没收尾，立刻同步发出收尾包，不等回包。只能在主线程调用。
    /// </summary>
    public void AbortOpenEvent()
    {
        (uint HandlerId, ushort SceneId)? pending;
        lock (openLock)
        {
            pending = open;
            open = null;
        }

        if (pending is not { } current || !tableProvider().TryGetUp(OpcodeTable.FinishKey(0), out var opcode))
            return;

        try
        {
            packets.SendImmediate(opcode, EventPacketParser.BuildEventArgs(current.HandlerId, current.SceneId, 0, []));
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "卸载时收尾失败");
        }
    }

    private bool TakeOpen(uint handlerId)
    {
        lock (openLock)
        {
            if (open?.HandlerId != handlerId)
                return false;

            open = null;
            return true;
        }
    }

    private ushort RequireUp(string key)
    {
        if (!tableProvider().TryGetUp(key, out var opcode))
            throw new InvalidOperationException($"opcode 表缺少 UP_{key}。");

        return opcode;
    }
}
