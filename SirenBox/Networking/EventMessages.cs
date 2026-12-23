using System.Buffers.Binary;

namespace SirenBox.Networking;

/// <summary>服务器下发的事件包。Kind 决定哪些字段有意义。</summary>
public sealed record EventMessage(
    DownKind Kind,
    ushort Opcode,
    uint HandlerId,
    ulong TargetId,
    ushort SceneId,
    byte Code,
    uint[] Args)
{
    public uint Arg(int index) => index < Args.Length ? Args[index] : 0;

    public override string ToString() =>
        $"{Kind} handler=0x{HandlerId:X} scene={SceneId} code=0x{Code:X2} args=[{string.Join(", ", Args)}]";
}

/// <summary>
/// 事件包的布局（偏移相对 IPC 头之后的载荷）：
///   EventStart        : u64 目标, u32 事件ID, u8 类型, u8 标志, u32 参数
///   EventPlayN        : u64 目标, u32 事件ID, u16 场景, u64 标志@0x10, u8 参数个数@0x18, u32[] 参数@0x1C
///   EventActionResultN: u32 事件ID, u16 场景, u8 恢复号, u8 参数个数, u32[] 参数@0x08
///   EventFinish       : u32 事件ID, u8 类型, u8 结果, u32 参数@0x08
/// </summary>
public static unsafe class EventPacketParser
{
    public const int MaxArgs = 255;

    /// <summary>不解析整包，只取事件 ID，给收包 Hook 做快速判断用。</summary>
    public static uint PeekHandlerId(DownKind kind, byte* body) => kind switch
    {
        DownKind.EventStart or DownKind.EventPlay => *(uint*)(body + 0x8),
        DownKind.EventActionResult or DownKind.EventFinish => *(uint*)body,
        _ => 0,
    };

    public static EventMessage? Parse(DownKind kind, ushort opcode, byte* body)
    {
        switch (kind)
        {
            case DownKind.EventStart:
                return new EventMessage(kind, opcode, *(uint*)(body + 0x8), *(ulong*)body, 0, body[0xC], [*(uint*)(body + 0x10)]);

            case DownKind.EventPlay:
                return new EventMessage(kind, opcode, *(uint*)(body + 0x8), *(ulong*)body, *(ushort*)(body + 0xC), 0,
                    ReadArgs(body + 0x1C, body[0x18]));

            case DownKind.EventActionResult:
                return new EventMessage(kind, opcode, *(uint*)body, 0, *(ushort*)(body + 0x4), body[0x6],
                    ReadArgs(body + 0x8, body[0x7]));

            case DownKind.EventFinish:
                return new EventMessage(kind, opcode, *(uint*)body, 0, 0, body[0x5], [*(uint*)(body + 0x8)]);

            default:
                return null;
        }
    }

    public static byte[] BuildEventStart(ulong targetId, uint handlerId)
    {
        var body = new byte[0x10];
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(0x0), targetId);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0x8), handlerId);
        return body;
    }

    /// <summary>EventAction（场景让出）和 EventFinish（场景返回）共用的布局。</summary>
    public static byte[] BuildEventArgs(uint handlerId, ushort sceneId, byte code, ReadOnlySpan<uint> args)
    {
        var bucket = OpcodeTable.Bucket(args.Length);
        var body = new byte[0x8 + bucket * 4];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0x0), handlerId);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(0x4), sceneId);
        body[0x6] = code;
        body[0x7] = (byte)args.Length;
        for (var i = 0; i < args.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0x8 + i * 4), args[i]);

        return body;
    }

    private static uint[] ReadArgs(byte* start, int count)
    {
        count = Math.Min(count, MaxArgs);
        var args = new uint[count];
        for (var i = 0; i < count; i++)
            args[i] = *(uint*)(start + i * 4);

        return args;
    }
}
