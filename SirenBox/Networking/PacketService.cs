using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Application.Network;
using FFXIVClientStructs.FFXIV.Client.Network;
using Framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace SirenBox.Networking;

/// <summary>
/// Zone 通道的发包和事件包收包。
/// 发包必须在主线程调用游戏函数：已经在主线程就直接发，否则排队到下一帧。
/// 收包 Hook 只关心"当前正在跑的那个事件 ID"的事件包，其他包原样放行、不解析。
/// </summary>
public sealed class PacketService : IDisposable
{
    // 调用 ZoneClient 发包函数的一处 call，解析出调用目标。
    private const string SendZonePacketCallSig = "E8 ?? ?? ?? ?? 84 ?? 74 ?? 48 ?? ?? C7 87";

    // NetworkModule 里 ZoneClient 指针的偏移（FFXIVClientStructs 中该字段是 private）。
    private const int ZoneClientOffset = 0xA70;

    private unsafe delegate bool SendZonePacketDelegate(ZoneClient* zoneClient, byte* packet, uint a3, uint a4, bool immediate);

    private unsafe delegate void ReceivePacketDelegate(PacketDispatcher* dispatcher, uint targetId, byte* packet);

    private readonly ConcurrentQueue<QueuedSend> sendQueue = new();
    private readonly List<Waiter> waiters = [];
    private readonly Lock waiterLock = new();
    private Hook<ReceivePacketDelegate>? receiveHook;
    private SendZonePacketDelegate? sendZonePacket;
    private OpcodeTable? table;

    public PacketService()
    {
        Plugin.Framework.Update += OnFrameworkUpdate;
    }

    public bool IsEnabled { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>当前关注的事件 ID，0 表示不关注任何事件包。</summary>
    public uint ActiveHandlerId { get; set; }

    /// <summary>
    /// 静默模式：关注的事件包不交给客户端处理。客户端不会进入事件状态，也不会弹出小游戏界面。
    /// </summary>
    public bool SuppressClient { get; set; }

    /// <summary>把收到的事件包写进日志，分析新游戏时用。</summary>
    public bool LogEvents { get; set; }

    public unsafe bool TryEnable(OpcodeTable opcodeTable)
    {
        try
        {
            table = opcodeTable;

            var callSite = Plugin.SigScanner.ScanText(SendZonePacketCallSig);
            var target = ResolveCallTarget(callSite);
            sendZonePacket = Marshal.GetDelegateForFunctionPointer<SendZonePacketDelegate>(target);

            receiveHook ??= Plugin.GameInterop.HookFromAddress<ReceivePacketDelegate>(
                (nint)PacketDispatcher.StaticVirtualTablePointer->OnReceivePacket,
                ReceiveDetour);
            receiveHook.Enable();

            IsEnabled = true;
            LastError = null;
            return true;
        }
        catch (Exception ex)
        {
            IsEnabled = false;
            LastError = ex.Message;
            Plugin.Log.Error(ex, "网络 Hook 启用失败");
            return false;
        }
    }

    /// <summary>发一个包，并等待第一个满足条件的事件包。等待在发包之前登记，不会漏掉回包。</summary>
    public async Task<EventMessage> SendAndWaitAsync(
        ushort opcode,
        byte[] body,
        Func<EventMessage, bool> filter,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var waiter = new Waiter(filter);
        lock (waiterLock)
            waiters.Add(waiter);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        await using var registration = timeoutCts.Token.Register(() =>
        {
            RemoveWaiter(waiter);
            if (cancellationToken.IsCancellationRequested)
                waiter.Completion.TrySetCanceled(cancellationToken);
            else
                waiter.Completion.TrySetException(new TimeoutException($"等待服务器回包超时（{timeout.TotalSeconds:0.#} 秒）。"));
        });

        try
        {
            await SendAsync(opcode, body, cancellationToken);
            return await waiter.Completion.Task;
        }
        finally
        {
            RemoveWaiter(waiter);
        }
    }

    public Task SendAsync(ushort opcode, byte[] body, CancellationToken cancellationToken)
    {
        if (!IsEnabled)
            throw new InvalidOperationException("网络 Hook 未启用。");

        cancellationToken.ThrowIfCancellationRequested();
        var packet = BuildZonePacket(opcode, body);

        if (Plugin.Framework.IsInFrameworkUpdateThread)
        {
            SendNow(packet);
            return Task.CompletedTask;
        }

        var request = new QueuedSend(packet);
        sendQueue.Enqueue(request);
        return request.Completion.Task;
    }

    /// <summary>立刻同步发包，不排队。只能在主线程调用。</summary>
    public void SendImmediate(ushort opcode, byte[] body)
    {
        if (!IsEnabled)
            throw new InvalidOperationException("网络 Hook 未启用。");

        SendNow(BuildZonePacket(opcode, body));
    }

    public void Dispose()
    {
        IsEnabled = false;
        Plugin.Framework.Update -= OnFrameworkUpdate;
        receiveHook?.Dispose();
        receiveHook = null;

        while (sendQueue.TryDequeue(out var request))
            request.Completion.TrySetCanceled();

        Waiter[] pending;
        lock (waiterLock)
        {
            pending = [.. waiters];
            waiters.Clear();
        }

        foreach (var waiter in pending)
            waiter.Completion.TrySetCanceled();
    }

    private unsafe void ReceiveDetour(PacketDispatcher* dispatcher, uint targetId, byte* packet)
    {
        EventMessage? message = null;
        var suppress = false;

        try
        {
            var active = ActiveHandlerId;
            var opcodeTable = table;
            if (opcodeTable is not null && packet is not null && (active != 0 || LogEvents))
            {
                var opcode = *(ushort*)(packet + 0x2);
                var kind = opcodeTable.Classify(opcode);
                if (kind != DownKind.None)
                {
                    var body = packet + 0x10;
                    var handlerId = EventPacketParser.PeekHandlerId(kind, body);
                    if (LogEvents)
                        Plugin.Log.Information($"收包 {EventPacketParser.Parse(kind, opcode, body)}");

                    if (active != 0 && handlerId == active)
                    {
                        message = EventPacketParser.Parse(kind, opcode, body);
                        suppress = SuppressClient;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "收包解析失败");
        }

        if (!suppress)
            receiveHook!.Original(dispatcher, targetId, packet);

        if (message is not null)
            Dispatch(message);
    }

    private void Dispatch(EventMessage message)
    {
        Waiter? matched = null;
        lock (waiterLock)
        {
            for (var i = 0; i < waiters.Count; i++)
            {
                bool hit;
                try
                {
                    hit = waiters[i].Filter(message);
                }
                catch
                {
                    hit = false;
                }

                if (!hit)
                    continue;

                matched = waiters[i];
                waiters.RemoveAt(i);
                break;
            }
        }

        // 在锁外完成：等待方的后续逻辑会就地执行并立刻发下一个包，省掉一帧的排队延迟。
        matched?.Completion.TrySetResult(message);
    }

    private void RemoveWaiter(Waiter waiter)
    {
        lock (waiterLock)
            waiters.Remove(waiter);
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        while (sendQueue.TryDequeue(out var request))
        {
            try
            {
                SendNow(request.Packet);
                request.Completion.TrySetResult();
            }
            catch (Exception ex)
            {
                request.Completion.TrySetException(ex);
            }
        }
    }

    private unsafe void SendNow(byte[] packet)
    {
        if (sendZonePacket is null)
            throw new InvalidOperationException("发包函数未解析。");

        var framework = Framework.Instance();
        if (framework is null || framework->NetworkModuleProxy is null || framework->NetworkModuleProxy->NetworkModule is null)
            throw new InvalidOperationException("网络模块未就绪。");

        var zoneClient = *(ZoneClient**)((byte*)framework->NetworkModuleProxy->NetworkModule + ZoneClientOffset);
        if (zoneClient is null)
            throw new InvalidOperationException("Zone 连接未就绪。");

        fixed (byte* ptr = packet)
        {
            if (!sendZonePacket(zoneClient, ptr, 0, 0, false))
                throw new InvalidOperationException("游戏发包函数返回失败。");
        }
    }

    // 发包函数要的缓冲区：+0x00 opcode，+0x08 载荷长度 + 16，+0x20 起是载荷。
    private static byte[] BuildZonePacket(ushort opcode, ReadOnlySpan<byte> body)
    {
        var packet = new byte[0x20 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0x00), opcode);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(0x08), (ulong)body.Length + 16);
        body.CopyTo(packet.AsSpan(0x20));
        return packet;
    }

    private static unsafe nint ResolveCallTarget(nint callSite)
    {
        var ptr = (byte*)callSite;
        if (*ptr != 0xE8)
            return callSite;

        return (nint)(ptr + 5 + *(int*)(ptr + 1));
    }

    private sealed class Waiter(Func<EventMessage, bool> filter)
    {
        public Func<EventMessage, bool> Filter { get; } = filter;

        public TaskCompletionSource<EventMessage> Completion { get; } = new();
    }

    private sealed class QueuedSend(byte[] packet)
    {
        public byte[] Packet { get; } = packet;

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
