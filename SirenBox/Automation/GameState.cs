using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using SirenBox.Games;

namespace SirenBox.Automation;

/// <summary>从客户端读的状态。只能在主线程调用的方法已注明。</summary>
public static unsafe class GameState
{
    private const uint MgpItemId = 29;

    /// <summary>金碟币上限是 9,999,999，到这个数就该停了，再跑奖励会溢出浪费。</summary>
    public const long MgpStopLine = 9_999_000;

    /// <summary>和机器交互的最大距离（客户端自己的交互距离也大约是这个数）。</summary>
    public const float InteractRange = 4.5f;

    public static long Mgp()
    {
        var inventory = InventoryManager.Instance();
        return inventory is null ? 0 : inventory->GetInventoryItemCount(MgpItemId);
    }

    /// <summary>客户端自己是否处于事件中（和 NPC / 机器交互时）。</summary>
    public static bool InEvent() =>
        Plugin.Condition[ConditionFlag.OccupiedInEvent] || Plugin.Condition[ConditionFlag.OccupiedInQuestEvent];

    public static string Version()
    {
        var path = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? string.Empty, "ffxivgame.ver");
        return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
    }

    /// <summary>街机在当前客户端语言下的名字，用来在场景里找对应的机器。</summary>
    public static string MachineName(uint handlerId) =>
        Plugin.Data.GetExcelSheet<GoldSaucerArcadeMachine>().TryGetRow(handlerId, out var row)
            ? row.Name.ExtractText()
            : string.Empty;

    private const ushort GoldSaucerTerritory = 144;

    /// <summary>
    /// 决定 EventStart 的目标。站在机器旁就用机器；游戏允许的话，人在金碟游乐场里就可以用自己当目标。主线程调用。
    /// </summary>
    /// <param name="nearMachine">目标是不是身边的机器。</param>
    /// <returns>没有可用目标时返回 null。</returns>
    public static ulong? ResolveTarget(IMiniGame game, out bool nearMachine)
    {
        nearMachine = false;
        var machine = FindMachine(game.HandlerId, out var distance);
        if (machine is not null && distance <= InteractRange)
        {
            nearMachine = true;
            return machine.GameObjectId;
        }

        var player = Plugin.Objects.LocalPlayer;
        if (game.RequiresMachine || player is null || Plugin.ClientState.TerritoryType != GoldSaucerTerritory)
            return null;

        return player.EntityId;
    }

    /// <summary>找离玩家最近的指定机器。主线程调用。</summary>
    public static IGameObject? FindMachine(uint handlerId, out float distance)
    {
        distance = float.MaxValue;
        var player = Plugin.Objects.LocalPlayer;
        var name = MachineName(handlerId);
        if (player is null || name.Length == 0)
            return null;

        IGameObject? best = null;
        foreach (var obj in Plugin.Objects)
        {
            if (obj.ObjectKind != ObjectKind.EventObj || !obj.IsTargetable || obj.Name.TextValue != name)
                continue;

            var d = System.Numerics.Vector3.Distance(player.Position, obj.Position);
            if (d < distance)
            {
                distance = d;
                best = obj;
            }
        }

        return best;
    }
}
