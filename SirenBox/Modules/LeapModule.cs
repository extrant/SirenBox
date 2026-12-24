using System.Diagnostics;
using System.Numerics;
using Dalamud.Plugin.Services;
using SirenBox.Core;
using SirenBox.LeapOfFaith;
using SirenBox.LeapOfFaith.Nav;
using SirenBox.Windows;

namespace SirenBox.Modules;

/// <summary>
/// 金碟机遇「跳跳乐」：自动报名、读出全部奖牌、规划路线、跳完全程并开宝箱。
/// 只接管行走方向和跳跃键，不发包也不改坐标。
/// </summary>
public sealed class LeapModule : Module
{
    /// <summary>并入 SirenBox 之前的独立版。两个同时开会抢着控制角色。</summary>
    private const string StandalonePlugin = "AutoLeap";
    private const double PluginCheckSeconds = 2;

    private readonly Stopwatch pluginCheck = new();
    private Movement? movement;
    private Autopilot? autopilot;
    private Signup? signup;
    private ushort lastContent;
    private bool standaloneLoaded;
    private bool canWalk;
    private bool wasActive;
    private bool stoppedByPlayer;

    public LeapModule(Plugin plugin)
        : base(plugin)
    {
    }

    public override string Id => "leap";

    public override string Name => "自动跳跳乐";

    public override string Glyph => "跳";

    public override string Category => "金碟游乐场";

    public override string Summary => "机遇「跳跳乐」：读出全部奖牌的位置，规划路线并自动跳到终点开宝箱；可以在机遇开放时自动报名。";

    public override float PanelWidth => 280f;

    public override IReadOnlyList<string> CommandHelp { get; } =
    [
        "start|stop　开始 / 停止（报名途中停止会放弃这一次机遇）",
        "auto　开关自动报名",
    ];

    public override ModuleStatus Status
    {
        get
        {
            if (autopilot is null || signup is null)
                return Enabled ? ModuleStatus.Error("接管移动失败，可能要等插件更新") : ModuleStatus.Idle("未启用");
            if (standaloneLoaded)
                return ModuleStatus.Attention("独立版 AutoLeap 也开着，请先关掉它");
            if (autopilot.Active)
                return ModuleStatus.Busy(autopilot.Message);
            if (signup.Phase != SignupPhase.Waiting)
                return ModuleStatus.Busy(signup.Message);
            if (InCourse)
                return ModuleStatus.Ready(autopilot.Phase == LeapPhase.Finished ? autopilot.Message : "可以开始");
            return ModuleStatus.Idle(Config.LeapAutoJoin ? signup.Message : "进入跳跳乐后可用");
        }
    }

    private static bool InCourse => CourseReader.IsLeapTerritory(Plugin.ClientState.TerritoryType);

    public override void Update(IFramework framework)
    {
        if (autopilot is null || signup is null)
            return;

        CheckPlugins();
        var content = CourseReader.ContentId;
        var entered = content != lastContent;
        lastContent = content;
        if (standaloneLoaded)
        {
            Stop();
            wasActive = false;
            return;
        }

        if (entered)
        {
            autopilot.BeginRound();
            if (Config.LeapAutoStart)
                autopilot.Start();
        }

        autopilot.Update();
        signup.Update();
        NotifyWhenOver(autopilot);
    }

    public override bool OnCommand(string[] args)
    {
        if (autopilot is null)
            return false;

        switch (args[0].ToLowerInvariant())
        {
            case "start":
                if (!InCourse)
                    Plugin.PrintError("要先进入跳跳乐。");
                else if (standaloneLoaded)
                    Plugin.PrintError(Status.Text);
                else
                    autopilot.Start();
                return true;
            case "stop":
                Stop();
                return true;
            case "auto":
                Config.LeapAutoJoin = !Config.LeapAutoJoin;
                Config.Save();
                Plugin.Print($"跳跳乐自动报名已{(Config.LeapAutoJoin ? "打开" : "关闭")}");
                return true;
            case "status":
                // 调试：把当前状态写进日志文件。
                Journal.Write($"副本 {CourseReader.ContentId}；{CourseReader.Describe()}；{autopilot.Phase} {autopilot.Message}；报名 {signup?.Describe()}");
                CourseReader.Dump();
                return true;
            default:
                return false;
        }
    }

    public override void DrawPage(int page)
    {
        if (autopilot is null || signup is null)
        {
            Ui.Note(Status.Text, Theme.Bad);
            return;
        }

        var status = Status;
        Ui.StatusLine(MainWindow.StateColor(status.State), status.Text, status.State is ModuleState.Busy);
        if (autopilot.Active)
        {
            if (Ui.ModuleButton("停止##leap", true))
                Stop();
        }
        else if (signup.Phase != SignupPhase.Waiting)
        {
            if (Ui.ModuleButton("这次不参加##leap", true))
                Stop();
        }
        else if (Ui.ModuleButton("开始##leap", false, enabled: InCourse && !standaloneLoaded))
        {
            autopilot.Start();
        }

        Ui.HoverTip("运行中自己按方向键，会马上把控制权还给你。");
        DrawCourse(autopilot);
        DrawOptions();
    }

    protected override void OnEnable()
    {
        movement = new Movement();
        autopilot = new Autopilot(movement);
        signup = new Signup(Config, autopilot, () => Plugin.Modules.Any(module => module != this && module is { Enabled: true, Status.State: ModuleState.Busy }));

        // 在关卡中途启用时不自动开跑，等下次进场。
        lastContent = CourseReader.ContentId;
        wasActive = false;
        pluginCheck.Reset();
    }

    protected override void OnDisable()
    {
        Stop();
        movement?.Dispose();
        movement = null;
        autopilot = null;
        signup = null;
    }

    private void Stop()
    {
        stoppedByPlayer = autopilot?.Active == true;
        signup?.Stop();
        autopilot?.Stop();
    }

    private void CheckPlugins()
    {
        if (pluginCheck.IsRunning && pluginCheck.Elapsed.TotalSeconds < PluginCheckSeconds)
            return;

        pluginCheck.Restart();
        standaloneLoaded = Plugin.PluginInterface.InstalledPlugins.Any(static item => item is { InternalName: StandalonePlugin, IsLoaded: true });
        canWalk = Signup.CanWalk;
    }

    private void NotifyWhenOver(Autopilot autopilot)
    {
        if (wasActive && !autopilot.Active)
        {
            if (autopilot.Completed)
                Notify($"跳完了，拿到 {autopilot.Collected.Count} 个奖牌，失误 {autopilot.Failures} 次", NotifyKind.Success);
            else if (!stoppedByPlayer)
                Notify(autopilot.Message, NotifyKind.Warning);
        }

        wasActive = autopilot.Active;
        stoppedByPlayer = false;
    }

    /// <summary>这一局的进度，以及每个奖牌打算第几个去拿。</summary>
    private static void DrawCourse(Autopilot autopilot)
    {
        if (autopilot.Course is not { } course || !InCourse)
            return;

        Ui.Section("这一局");
        Ui.KeyValue("剩余时间", $"{autopilot.RemainingSeconds:F0} 秒");
        Ui.KeyValue("失误", $"{autopilot.Failures} 次");
        if (autopilot.Route is { } route)
            Ui.KeyValue("路线", $"{route.Jumps} 跳 · 约 {route.Seconds:F0} 秒{(route.ReachesGoal ? string.Empty : " · 到不了终点")}", route.ReachesGoal ? null : Theme.Warn);

        // 规划只排还没拿到的，所以已经拿到的放最前面。
        var order = autopilot.Route?.Trophies.ToList() ?? [];
        Ui.Section($"奖牌 {autopilot.Collected.Count}/{course.Trophies.Count}");
        foreach (var (index, trophy) in course.Trophies.Index()
                     .OrderByDescending(item => autopilot.Collected.Contains(item.Index))
                     .ThenBy(item => order.IndexOf(item.Index) is var place && place < 0 ? int.MaxValue : place))
        {
            var tier = trophy.Tier switch { TrophyTier.Gold => "金奖牌", TrophyTier.Silver => "银奖牌", _ => "铜奖牌" };
            var place = order.IndexOf(index);
            var (text, color) = autopilot.Collected.Contains(index) ? ("已拿到", Theme.Good)
                : autopilot.Pending.Contains(index) ? ("等待确认", Theme.Text)
                : place >= 0 ? ($"第 {place + 1} 个去拿", Theme.Text)
                : autopilot.Missed.Contains(index) ? ("没记上", Theme.Warn)
                : (autopilot.Route is null ? "还没规划" : "这次不拿", Theme.Muted);
            Ui.KeyValue(tier, text, color);
        }
    }

    private void DrawOptions()
    {
        Ui.Section("选项");
        var (join, start, leave) = (Config.LeapAutoJoin, Config.LeapAutoStart, Config.LeapAutoLeave);
        var dirty = Ui.Toggle("机遇开放后自动报名", ref join);
        Ui.HoverTip("人在金碟游乐场时才有用：走到 NPC 那里报名并进场。街机正在跑、对话或排队时会先等着，别的机遇不参加。");
        dirty |= Ui.Toggle("进场后自动开跑", ref start);
        dirty |= Ui.Toggle("跑完自动退出成绩窗口", ref leave);
        if (dirty)
        {
            (Config.LeapAutoJoin, Config.LeapAutoStart, Config.LeapAutoLeave) = (join, start, leave);
            Config.Save();
        }

        if (join)
            Ui.Dependency("寻路插件 vnavmesh", canWalk, required: true);
    }
}
