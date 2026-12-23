using System.Diagnostics;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc.Exceptions;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.GoldSaucer;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace SirenBox.LeapOfFaith;

public enum SignupPhase
{
    Waiting,
    Walking,
    Talking,
    Queued,
}

/// <summary>跳跳乐机遇开放后，走到 NPC 那里报名并确认进场；跑完再点成绩窗口的「退出」。</summary>
/// <remarks>机遇类型、截止时间和地点都从客户端自己的机遇数据里读，不依赖语言，也不写死 NPC。</remarks>
public sealed unsafe class Signup(Configuration configuration, Autopilot autopilot, Func<bool> othersBusy)
{
    private const string WalkIpc = "vnavmesh.SimpleMove.PathfindAndMoveCloseTo";
    private const uint GoldSaucer = 144;
    private const float TalkDistance = 3.5f;
    private const float StopDistance = 2.5f;
    private const float RunSpeed = 6f;

    /// <summary>走路会绕，按直线距离的这么多倍估算。</summary>
    private const float Detour = 1.6f;
    private const double StartDelay = 2;
    private const double WalkRetrySeconds = 15;
    private const double TalkRetrySeconds = 3;
    private const double TalkTimeout = 20;
    private const double QueueTimeout = 50;
    private const double ClickInterval = 0.4;
    private const double LeaveDelay = 3;
    private const float MovedDistance = 0.5f;
    private const int MaxAttempts = 3;
    private const uint LeaveButton = 49;

    private readonly Stopwatch phaseClock = Stopwatch.StartNew();
    private readonly Stopwatch stepClock = new();
    private readonly Stopwatch clickClock = Stopwatch.StartNew();
    private readonly Stopwatch resultClock = new();
    private int gate;
    private int attempts;
    private bool walking;
    private Vector3 lastPosition;

    public SignupPhase Phase { get; private set; }

    public string Message { get; private set; } = "等待下一次跳跳乐机遇";

    /// <summary>有没有能自动走路的寻路插件；看接口在不在，所以兼容桥也算。</summary>
    public static bool CanWalk => Plugin.PluginInterface.GetIpcSubscriber<Vector3, bool, float, bool>(WalkIpc).HasFunction;

    /// <summary>这一次机遇不再自动报名，下一次照常。</summary>
    public void Stop()
    {
        if (Phase != SignupPhase.Waiting)
            GiveUp("已停止，这次机遇不再报名");
    }

    public void Update()
    {
        LeaveWhenDone();
        if (!configuration.LeapAutoJoin)
        {
            if (Phase != SignupPhase.Waiting)
                Stop();

            Message = "自动报名没有打开";
            return;
        }

        if (CourseReader.IsLeapTerritory(Plugin.ClientState.TerritoryType))
        {
            if (Phase != SignupPhase.Waiting)
                Enter(SignupPhase.Waiting, "已进场");

            return;
        }

        if (Plugin.Objects.LocalPlayer is not { } player || Plugin.Condition[ConditionFlag.BetweenAreas])
            return;

        var director = Current();
        if (director == null)
        {
            if (Phase == SignupPhase.Waiting)
                Message = Plugin.ClientState.TerritoryType == GoldSaucer ? "等待下一次跳跳乐机遇" : "要在金碟游乐场里才会自动报名";
            else
                GiveUp("机遇已经结束");

            return;
        }

        switch (Phase)
        {
            case SignupPhase.Waiting:
                UpdateWaiting(director, player.Position);
                break;
            case SignupPhase.Walking:
                UpdateWalking(director, player.Position);
                break;
            case SignupPhase.Talking:
                UpdateTalking(director);
                break;
            case SignupPhase.Queued:
                UpdateQueued();
                break;
        }
    }

    public string Describe()
    {
        var director = GoldSaucerManager.Instance()->CurrentGFateDirector;
        if (director == null)
            return $"{Phase} {Message}；没有机遇";

        var npc = Npc(director);
        return $"{Phase} {Message}；机遇 {director->GateType} 位置 {director->GatePositionType} 标记 {director->MapMarkerLevelId} 截止还有 {Left(director)} 秒 状态 {director->Flags} 事件 {director->Info.EventId.Id:X}；NPC {npc?.Name} {npc?.Position:F1} 标记点 {Marker(director):F1}";
    }

    /// <summary>正在报名中的跳跳乐机遇；没有、已参加过或已截止时返回 null。</summary>
    private static GFateDirector* Current()
    {
        if (Plugin.ClientState.TerritoryType != GoldSaucer)
            return null;

        var director = GoldSaucerManager.Instance()->CurrentGFateDirector;
        return director != null && director->GateType == GateType.LeapOfFaith && Left(director) > 0 ? director : null;
    }

    private static long Left(GFateDirector* director) => director->EndTimestamp - Framework.GetServerTime();

    private void UpdateWaiting(GFateDirector* director, Vector3 position)
    {
        if (director->Flags.HasFlag(GFateDirectorFlag.IsJoined))
        {
            Message = "这次机遇已经参加过了";
            return;
        }

        if (director->EndTimestamp != gate)
        {
            gate = director->EndTimestamp;
            attempts = 0;
            phaseClock.Restart();
        }

        if (attempts >= MaxAttempts)
            return;

        if (Destination(director) is not { } target)
        {
            Message = "跳跳乐机遇开放了，正在找报名 NPC";
            return;
        }

        if (Vector3.Distance(position, target) * Detour / RunSpeed > Left(director))
        {
            Message = "离截止太近，这次赶不上了";
            return;
        }

        if (Busy() || othersBusy())
        {
            Message = "跳跳乐机遇开放了，等你忙完手上的事再过去";
            phaseClock.Restart();
            return;
        }

        if (phaseClock.Elapsed.TotalSeconds < StartDelay)
            return;

        attempts++;
        walking = false;
        Enter(SignupPhase.Walking, $"正在去报名（第 {attempts} 次）");
    }

    private void UpdateWalking(GFateDirector* director, Vector3 position)
    {
        var npc = Npc(director);
        if (npc is not null && Vector3.Distance(position, npc.Position) <= TalkDistance)
        {
            StopWalking();
            stepClock.Reset();
            Enter(SignupPhase.Talking, "正在和 NPC 对话");
            return;
        }

        if (Vector3.Distance(position, lastPosition) > MovedDistance)
        {
            lastPosition = position;
            stepClock.Restart();
        }

        if (walking && stepClock.Elapsed.TotalSeconds < WalkRetrySeconds)
            return;

        if (walking)
        {
            StopWalking();
            Retry("走不到 NPC 那里");
            return;
        }

        if (Destination(director) is not { } target)
        {
            Retry("找不到报名 NPC");
            return;
        }

        try
        {
            // 第一次要等寻路网格准备好，可能过十几秒才动。
            walking = Plugin.PluginInterface.GetIpcSubscriber<Vector3, bool, float, bool>(WalkIpc).InvokeFunc(target, false, StopDistance);
        }
        catch (IpcError)
        {
            GiveUp("自动走到 NPC 需要寻路插件 vnavmesh（或 Navex 加它的兼容桥）");
            return;
        }

        lastPosition = position;
        stepClock.Restart();
        if (!walking)
            Retry("寻路插件还没准备好");
    }

    private void UpdateTalking(GFateDirector* director)
    {
        if (ConfirmQueue() || ContentsFinder.Instance()->QueueInfo.QueueState != 0)
        {
            Enter(SignupPhase.Queued, "已报名，等待进场");
            return;
        }

        if (phaseClock.Elapsed.TotalSeconds > TalkTimeout)
        {
            Retry("对话没有反应");
            return;
        }

        if (Plugin.Condition[ConditionFlag.OccupiedInQuestEvent])
        {
            // 只在自己发起的对话里替玩家点确认。
            stepClock.Restart();
            if (Visible<AddonTalk>("Talk") is var talk && talk != null)
                Advance(talk);
            else if (Visible<AddonSelectYesno>("SelectYesno") is var ask && ask != null)
                Click(&ask->AtkUnitBase, ask->YesButton, "确认参加");

            return;
        }

        if (stepClock.IsRunning && stepClock.Elapsed.TotalSeconds < TalkRetrySeconds)
            return;

        if (Npc(director) is not { } npc)
        {
            Retry("报名 NPC 不见了");
            return;
        }

        TargetSystem.Instance()->InteractWithObject((GameObject*)npc.Address, false);
        stepClock.Restart();
    }

    private void UpdateQueued()
    {
        ConfirmQueue();
        if (phaseClock.Elapsed.TotalSeconds > QueueTimeout)
            Retry("报名后没有进场");
    }

    /// <summary>排队弹窗：只接受跳跳乐的，别的副本不碰。</summary>
    private bool ConfirmQueue()
    {
        var addon = Visible<AddonContentsFinderConfirm>("ContentsFinderConfirm");
        if (addon == null || !CourseReader.IsLeapContent(ContentsFinder.Instance()->QueueInfo.PoppedQueueEntry.Id))
            return false;

        Click(&addon->AtkUnitBase, addon->CommenceButton, "接受进场");
        return true;
    }

    /// <summary>成绩窗口要等 60 秒才自动退出，自动跑完的局直接点「退出」。</summary>
    private void LeaveWhenDone()
    {
        var result = Visible<AtkUnitBase>("MountainClimbingResult");
        if (result == null || !configuration.LeapAutoLeave || autopilot.Phase != LeapPhase.Finished || autopilot.Route is null)
        {
            resultClock.Reset();
            return;
        }

        resultClock.Start();
        if (resultClock.Elapsed.TotalSeconds > LeaveDelay)
            Click(result, result->GetComponentButtonById(LeaveButton), "退出成绩窗口");
    }

    private static Vector3? Destination(GFateDirector* director) => Npc(director)?.Position ?? Marker(director);

    /// <summary>负责这次机遇的 NPC：它挂的事件就是机遇本身。走近之前客户端可能还没生成它。</summary>
    private static Dalamud.Game.ClientState.Objects.Types.IGameObject? Npc(GFateDirector* director)
    {
        var handler = director->Info.EventId.Id;
        return Plugin.Objects.FirstOrDefault(item =>
            item.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc && item.IsTargetable && ((GameObject*)item.Address)->EventId.Id == handler);
    }

    /// <summary>地图上机遇图标的位置。</summary>
    private static Vector3? Marker(GFateDirector* director) =>
        Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.Level>().GetRowOrDefault(director->MapMarkerLevelId) is { } level && level.Territory.RowId == GoldSaucer
            ? new Vector3(level.X, level.Y, level.Z)
            : null;

    private static bool Busy() =>
        Plugin.Condition.Any(ConditionFlag.OccupiedInEvent, ConditionFlag.OccupiedInQuestEvent, ConditionFlag.OccupiedInCutSceneEvent, ConditionFlag.Occupied33, ConditionFlag.OccupiedSummoningBell,
            ConditionFlag.PlayingMiniGame, ConditionFlag.Casting, ConditionFlag.BoundByDuty, ConditionFlag.InDutyQueue, ConditionFlag.WaitingForDuty, ConditionFlag.TradeOpen);

    private void Retry(string reason)
    {
        if (attempts >= MaxAttempts)
        {
            GiveUp($"{reason}，这次机遇不再重试");
            return;
        }

        Enter(SignupPhase.Waiting, $"{reason}，稍后重试");
    }

    private void GiveUp(string reason)
    {
        StopWalking();
        attempts = MaxAttempts;
        Enter(SignupPhase.Waiting, reason);
    }

    private void StopWalking()
    {
        if (!walking)
            return;

        walking = false;
        try
        {
            Plugin.PluginInterface.GetIpcSubscriber<object>("vnavmesh.Path.Stop").InvokeAction();
        }
        catch (IpcError)
        {
            // 寻路插件中途被关掉时，它自己已经停了。
        }
    }

    private void Enter(SignupPhase phase, string message)
    {
        Phase = phase;
        Message = message;
        phaseClock.Restart();
        Journal.Write($"[报名 {phase}] {message}");
    }

    private static T* Visible<T>(string name)
        where T : unmanaged
    {
        var addon = (AtkUnitBase*)Plugin.GameGui.GetAddonByName(name).Address;
        return addon != null && addon->IsVisible && addon->IsReady ? (T*)addon : null;
    }

    /// <summary>触发按钮自己注册的点击事件，和鼠标点它一样。</summary>
    private void Click(AtkUnitBase* addon, AtkComponentButton* button, string what)
    {
        if (button == null || !button->IsEnabled || clickClock.Elapsed.TotalSeconds < ClickInterval)
            return;

        var node = button->AtkComponentBase.OwnerNode;
        for (var item = node == null ? null : node->AtkResNode.AtkEventManager.Event; item != null; item = item->NextEvent)
        {
            if (item->State.EventType != AtkEventType.ButtonClick)
                continue;

            clickClock.Restart();
            Journal.Write($"点按钮：{what}");
            addon->ReceiveEvent(AtkEventType.ButtonClick, (int)item->Param, item);
            return;
        }
    }

    private void Advance(AddonTalk* talk)
    {
        if (clickClock.Elapsed.TotalSeconds < ClickInterval)
            return;

        clickClock.Restart();
        Journal.Write("点掉对话");
        var addon = &talk->AtkUnitBase;
        var happened = new AtkEvent { Listener = (AtkEventListener*)addon, Target = &AtkStage.Instance()->AtkEventTarget };
        happened.State.StateFlags = (AtkEventStateFlags)132;
        var data = new AtkEventData();
        addon->ReceiveEvent(AtkEventType.MouseDown, 0, &happened, &data);
        addon->ReceiveEvent(AtkEventType.MouseClick, 0, &happened, &data);
        addon->ReceiveEvent(AtkEventType.MouseUp, 0, &happened, &data);
    }
}
