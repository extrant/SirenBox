using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using SirenBox.Automation;
using SirenBox.Core;
using SirenBox.Games;
using SirenBox.Networking;
using SirenBox.Windows;

namespace SirenBox.Modules;

/// <summary>
/// 金碟游乐场的街机：发包跑抓球机、重击伽美什、强袭水晶塔、怪物投篮，以及孤树无援、矿脉探索的求解。
/// 关掉模块时网络 Hook 一起卸掉。
/// </summary>
public sealed class ArcadeModule : Module
{
    private static readonly string[] DifficultyNames = ["难度 0", "难度 1", "难度 2"];

    private readonly SolverView solverView = new();
    private readonly GuessDemo demo = new();
    private readonly List<Floater> floaters = [];
    private PacketService? packets;
    private EventClient? events;
    private GameRunner? runner;
    private float shownGain;
    private float roundPulseAt = float.MinValue;
    private float gameSwitchAt = float.MinValue;
    private int gameSwitchDirection;
    private long lastMgp = -1;
    private int lastRounds;
    private bool pickerOpen;
    private bool wasRunning;

    public ArcadeModule(Plugin plugin)
        : base(plugin)
    {
        Games =
        [
            new ResultMachine("moogles-paw", "莫古抓球机", 0x240002, minPlayMs: 6000, result: 2, reports: 1, "每局 -1 +25 金碟币，约 6.4 秒一局"),
            new ResultMachine("cuff-a-cur", "重击伽美什", 0x240004, minPlayMs: 4000, result: 3, reports: 1, "每局 -1 +25 金碟币，约 4.3 秒一局（街机里最快）"),
            new ResultMachine("crystal-tower-striker", "强袭水晶塔", 0x240003, minPlayMs: 6000, result: 3, reports: 1, "每局 -1 +25 金碟币，约 6.4 秒一局"),
            new ResultMachine("monster-toss", "怪物投篮", 0x240001, minPlayMs: 30_000, result: 1, reports: 5, "每局 -1 +50 金碟币，必须等满 30 秒计时"),
            new OutOnALimb(),
            new FinerMiner(),
        ];
        Opcodes = OpcodeTable.Load(GameState.Version(), OpcodeOverrideDirectory);
    }

    public override string Id => "arcade";

    public override string Name => "金碟街机";

    public override string Glyph => "街";

    public override string Category => "金碟游乐场";

    public override string Summary => "发包完成街机小游戏，不弹界面、局与局之间零等待。";

    public override IReadOnlyList<string> Pages { get; } = ["运行", "求解器", "设置"];

    public override float PanelWidth => 300f;

    public override IReadOnlyList<string> CommandHelp { get; } =
    [
        "start [局数]　开始当前游戏",
        "stop　打完这一局后停",
        "game <id>　切换游戏（moogles-paw、cuff-a-cur、crystal-tower-striker、monster-toss、out-on-a-limb、finer-miner）",
        "set silent|margin|rounddelay <值>　改设置",
        "demo　演示孤树无援 / 矿脉探索的求解过程",
    ];

    public IReadOnlyList<IMiniGame> Games { get; }

    public OpcodeTable Opcodes { get; private set; }

    public static string OpcodeOverrideDirectory => Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "Opcodes");

    public IMiniGame SelectedGame => Games.FirstOrDefault(game => game.Id == Config.SelectedGame) ?? Games[0];

    public bool IsRunning => runner?.IsRunning == true;

    private bool Ready => Opcodes.IsReady && packets?.IsEnabled == true;

    private bool SolverLive => runner is { IsRunning: true, Game: GuessGame };

    public override ModuleStatus Status
    {
        get
        {
            if (!Opcodes.IsReady)
                return ModuleStatus.Error($"没有 {Opcodes.GameVersion} 的 opcode 表");
            if (packets is { IsEnabled: false })
                return ModuleStatus.Error("网络 Hook 启用失败");
            if (runner is null)
                return ModuleStatus.Idle("未启用");

            var game = SelectedGame;
            if (runner.IsRunning)
                return ModuleStatus.Busy($"{runner.Game?.Name} · {runner.CompletedRounds} 局 · {GameState.Mgp() - runner.StartMgp:+#,0;-#,0;0}");
            if (runner.LastError is { } error)
                return ModuleStatus.Attention(error);
            if (GameState.ResolveTarget(game, out _) is not null)
                return ModuleStatus.Ready($"{game.Name} · 可以开始");
            return ModuleStatus.Idle(game.RequiresMachine ? $"{game.Name} · 需要站在机器旁" : $"{game.Name} · 不在金碟游乐场");
        }
    }

    /// <summary>开始当前选中的游戏。不能开始时返回原因。</summary>
    public string? TryStart()
    {
        if (runner is null || packets is null)
            return "模块没有启用。";
        if (runner.IsRunning)
            return "已经在运行。";
        if (!Ready)
            return "opcode 表或网络 Hook 不可用。";

        var game = SelectedGame;
        if (GameState.ResolveTarget(game, out _) is not { } targetId)
            return game.RequiresMachine ? $"需要站在{game.Name}旁边才能开始。" : "需要在金碟游乐场内才能开始。";

        demo.Stop();
        runner.Start(game, targetId);
        return null;
    }

    public void Stop() => runner?.Stop();

    public override void Update(IFramework framework)
    {
        demo.Update((float)framework.UpdateDelta.TotalSeconds);

        if (runner is null)
            return;

        // 一轮跑完（或出错停下）时弹一条通知。
        if (wasRunning && !runner.IsRunning)
        {
            var gain = GameState.Mgp() - runner.StartMgp;
            if (runner.LastError is { } error)
                Notify($"{runner.Game?.Name}停下了：{error}", NotifyKind.Warning);
            else
                Notify($"{runner.Game?.Name}跑完 {runner.CompletedRounds} 局，净收益 {gain:+#,0;-#,0;0} 金碟币", NotifyKind.Success);
        }

        wasRunning = runner.IsRunning;
    }

    public override bool OnCommand(string[] args)
    {
        switch (args.Length > 0 ? args[0].ToLowerInvariant() : string.Empty)
        {
            case "start":
                if (args.Length > 1 && int.TryParse(args[1], out var rounds) && !IsRunning)
                {
                    Config.RunCount = Math.Max(0, rounds);
                    Config.Save();
                }

                if (TryStart() is { } reason)
                    Plugin.PrintError(reason);
                return true;

            case "stop":
                Stop();
                return true;

            case "demo":
                if (SelectedGame is not GuessGame guessGame || IsRunning)
                    Plugin.PrintError("演示只对孤树无援和矿脉探索有效，而且不能在运行中开始。");
                else
                {
                    demo.Start(guessGame);
                    Plugin.Shell.Show(Id, modulePage: 1);
                }

                return true;

            case "game" when args.Length > 1:
                if (IsRunning)
                {
                    Plugin.PrintError("运行中不能换游戏。");
                }
                else if (Games.FirstOrDefault(game => game.Id == args[1]) is { } selected)
                {
                    SelectGame(selected);
                    Plugin.Print($"当前游戏：{selected.Name}");
                }
                else
                {
                    Plugin.PrintError($"没有这个游戏。可选：{string.Join("、", Games.Select(game => game.Id))}");
                }

                return true;

            case "set" when args.Length > 2 && int.TryParse(args[2], out var value) && !IsRunning:
                switch (args[1].ToLowerInvariant())
                {
                    case "silent":
                        Config.SuppressClient = value != 0;
                        break;
                    case "margin":
                        Config.FinishMarginMs = Math.Clamp(value, -5_000, 30_000);
                        break;
                    case "rounddelay":
                        Config.RoundDelayMs = Math.Clamp(value, 0, 60_000);
                        break;
                    default:
                        Plugin.PrintError("可设置的项：silent、margin、rounddelay");
                        return true;
                }

                Config.Save();
                return true;

            default:
                return false;
        }
    }

    public override bool DrawBadge(ImDrawListPtr drawList, Vector2 center, float alpha)
    {
        if (runner is not { IsRunning: true })
            return false;

        // 运行中：一个小进度环表示当前这一局。
        var scale = Ui.Scale;
        var radius = 6f * scale;
        var thickness = 2.5f * scale;
        drawList.AddCircle(center, radius, Ui.Color(Theme.Button, alpha), 20, thickness);
        const float top = -MathF.PI / 2f;
        var typical = runner.Game?.TypicalRoundMs ?? 0;
        if (runner.RoundElapsed is { } elapsed && typical > 0)
        {
            var fraction = Math.Clamp((float)elapsed.TotalMilliseconds / typical, 0f, 1f);
            Ui.Arc(drawList, center, radius, top, top + MathF.Tau * fraction, Theme.Accent, thickness, alpha);
        }
        else
        {
            var head = top + Ui.Time * 4f;
            Ui.Arc(drawList, center, radius, head, head + MathF.PI * 0.6f, Theme.Accent, thickness, alpha);
        }

        return true;
    }

    public override void DrawPage(int page)
    {
        if (!Ready)
        {
            DrawUnavailable();
            return;
        }

        switch (page)
        {
            case 0:
                DrawRun();
                break;
            case 1:
                DrawSolver();
                break;
            default:
                DrawSettings();
                break;
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        demo.Stop();
    }

    protected override void OnEnable()
    {
        packets = new PacketService { LogEvents = Config.LogEvents };
        if (Opcodes.IsReady)
            packets.TryEnable(Opcodes);

        events = new EventClient(packets, () => Opcodes);
        runner = new GameRunner(packets, events, Config);
        LogOpcodes();
    }

    protected override void OnDisable()
    {
        demo.Stop();
        runner?.Dispose();
        packets?.Dispose();
        runner = null;
        events = null;
        packets = null;
        wasRunning = false;
    }

    private void ReloadOpcodes()
    {
        if (IsRunning)
            return;

        Opcodes = OpcodeTable.Load(GameState.Version(), OpcodeOverrideDirectory);
        LogOpcodes();
        if (Opcodes.IsReady)
            packets?.TryEnable(Opcodes);
    }

    private void LogOpcodes()
    {
        if (Opcodes.IsReady)
            Plugin.Log.Information($"opcode 表：{Opcodes.GameVersion}（{Opcodes.Source}）");
        else
            Plugin.Log.Warning($"opcode 表不可用：{string.Join("、", Opcodes.Missing)}");
    }

    private void SelectGame(IMiniGame selected)
    {
        Config.SelectedGame = selected.Id;
        Config.Save();
    }

    // ---------------------------------------------------------------- 不可用

    private void DrawUnavailable()
    {
        if (!Opcodes.IsReady)
        {
            Ui.Note($"opcode 表不可用：{string.Join("、", Opcodes.Missing)}", Theme.Bad);
            Ui.Note($"把 {Opcodes.GameVersion}.txt 放到下面的目录，然后点重新加载：\n{OpcodeOverrideDirectory}");
        }
        else
        {
            Ui.Note($"网络 Hook 启用失败：{packets?.LastError}", Theme.Bad);
        }

        Ui.Space(4f);
        if (Ui.ModuleButton("重新加载", false))
            ReloadOpcodes();
    }

    // ---------------------------------------------------------------- 运行

    private void DrawRun()
    {
        var running = runner!.IsRunning;
        DrawGameSwitcher(running);
        if (pickerOpen && !running)
            DrawGamePicker();

        DrawRing();

        if (running)
        {
            if (Ui.ModuleButton("停止##run", true))
                runner.Stop();
        }
        else if (Ui.ModuleButton("开始##run", false, enabled: GameState.ResolveTarget(SelectedGame, out _) is not null))
        {
            if (TryStart() is { } reason)
                Plugin.PrintError(reason);
        }

        DrawTargetLine();
        if (runner.LastError is { } error)
            Ui.Note(error, Theme.Bad);

        DrawStats();
    }

    /// <summary>左右箭头直接换游戏；点中间的名字展开完整列表。</summary>
    private void DrawGameSwitcher(bool running)
    {
        var scale = Ui.Scale;
        var width = Ui.ContentWidth;
        var height = 26f * scale;
        var origin = ImGui.GetCursorScreenPos();
        var enabled = !running;
        var game = SelectedGame;

        if (Ui.IconButton("##previousGame", origin, Icon.ChevronLeft, enabled))
            CycleGame(-1);

        if (Ui.IconButton("##nextGame", origin + new Vector2(width - height, 0f), Icon.ChevronRight, enabled))
            CycleGame(1);

        ImGui.SetCursorScreenPos(origin + new Vector2(height + 4f * scale, 0f));
        if (ImGui.InvisibleButton("##gamePicker", new Vector2(width - height * 2f - 8f * scale, height)) && enabled)
            pickerOpen = !pickerOpen;

        var hover = Ui.Animate(ImGui.GetID("##gamePickerHover"), enabled && ImGui.IsItemHovered() ? 1f : 0f, 16f);
        Ui.HoverTip(pickerOpen ? "收起游戏列表" : "展开游戏列表");
        ImGui.SetCursorScreenPos(origin);
        ImGui.Dummy(new Vector2(width, height));

        // 换游戏时名字从箭头那一侧滑进来；名字下面的小箭头表示可以展开。
        var arrive = Ui.EaseOut((Ui.Time - gameSwitchAt) / 0.25f);
        var offset = gameSwitchDirection * (1f - arrive) * 16f * scale;
        var center = origin + new Vector2(width / 2f + offset, height / 2f - 2f * scale);
        Ui.TextCentered(center, Ui.Mix(Theme.Text, Theme.Accent, hover), game.Name, 1f, arrive);
        if (enabled)
        {
            var chevron = origin + new Vector2(width / 2f, height - 1f * scale);
            var spin = Ui.Animate(ImGui.GetID("##pickerSpin"), pickerOpen ? 1f : 0f, 14f);
            Ui.DrawIcon(ImGui.GetWindowDrawList(), chevron, spin > 0.5f ? Icon.ChevronUp : Icon.ChevronDown, Ui.Color(Ui.Mix(Theme.ButtonEdge, Theme.Accent, Math.Max(hover, spin))), 3f);
        }
    }

    private void DrawGamePicker()
    {
        var game = SelectedGame;
        foreach (var candidate in Games)
        {
            if (Ui.ModuleButton(candidate.Name + "##pick", candidate.Id == game.Id, height: 28f))
            {
                if (candidate.Id != game.Id)
                {
                    gameSwitchDirection = Games.ToList().IndexOf(candidate) > Games.ToList().IndexOf(game) ? 1 : -1;
                    gameSwitchAt = Ui.Time;
                    SelectGame(candidate);
                }

                pickerOpen = false;
            }

            Ui.HoverTip(candidate.Summary);
        }
    }

    private void CycleGame(int direction)
    {
        var index = Math.Max(0, Games.ToList().FindIndex(game => game.Id == SelectedGame.Id));
        SelectGame(Games[(index + direction + Games.Count) % Games.Count]);
        gameSwitchAt = Ui.Time;
        gameSwitchDirection = direction;
    }

    /// <summary>
    /// 进度环：一圈代表当前这一局，中间是已完成的局数。每完成一局环会闪一下，金碟币到账时飘出数字。
    /// </summary>
    private void DrawRing()
    {
        var scale = Ui.Scale;
        var width = Ui.ContentWidth;
        var origin = ImGui.GetCursorScreenPos();
        var height = 122f * scale;
        ImGui.Dummy(new Vector2(width, height));

        var center = origin + new Vector2(width / 2f, height / 2f);
        var radius = 50f * scale;
        var thickness = 7f * scale;
        var drawList = ImGui.GetWindowDrawList();
        var running = runner!.IsRunning;
        var live = Ui.Animate(ImGui.GetID("##ringLive"), running ? 1f : 0f, 8f);

        drawList.AddCircle(center, radius, Ui.Color(Theme.Button), 64, thickness);

        const float top = -MathF.PI / 2f;
        if (runner.RoundElapsed is { } roundElapsed)
        {
            var typical = runner.Game?.TypicalRoundMs ?? 0;
            if (typical > 0)
            {
                var fraction = Math.Clamp((float)roundElapsed.TotalMilliseconds / typical, 0f, 1f);
                Ui.Arc(drawList, center, radius, top, top + MathF.Tau * fraction, Theme.Accent, thickness);
            }
            else
            {
                // 说不准要多久的游戏，转一段弧表示"正在进行"。
                var head = top + Ui.Time * 4f;
                Ui.Arc(drawList, center, radius, head, head + MathF.PI * 0.6f, Theme.Accent, thickness);
            }
        }
        else if (!running && runner.Game is not null && runner.CompletedRounds > 0)
        {
            Ui.Arc(drawList, center, radius, top, top + MathF.Tau, Theme.Accent, thickness, 0.35f);
        }

        // 完成一局：一圈粉色向外散开。
        if (runner.CompletedRounds != lastRounds)
        {
            if (runner.CompletedRounds > lastRounds)
                roundPulseAt = Ui.Time;

            lastRounds = runner.CompletedRounds;
        }

        var pulse = (Ui.Time - roundPulseAt) / 0.6f;
        if (pulse is >= 0f and < 1f)
            drawList.AddCircle(center, radius + Ui.EaseOut(pulse) * 9f * scale, Ui.Color(Theme.Accent, (1f - pulse) * 0.8f), 64, thickness * (1f - pulse));

        var hasRun = runner.Game is not null && (running || runner.CompletedRounds > 0);
        var caption = !hasRun ? "未开始"
            : runner.TargetRounds == 0 ? "局 · 不限"
            : $"/ {runner.TargetRounds} 局";

        var count = hasRun ? runner.CompletedRounds.ToString() : "0";
        Ui.Number(true, center - new Vector2(0f, 8f * scale), Ui.Mix(Theme.Muted, Theme.Text, live), count, radius * 1.5f, centered: true);
        Ui.TextCentered(center + new Vector2(0f, 20f * scale), Theme.Muted, caption, 0.82f);

        DrawFloaters(drawList, center, radius);
    }

    private void DrawFloaters(ImDrawListPtr drawList, Vector2 center, float radius)
    {
        var mgp = GameState.Mgp();
        if (lastMgp >= 0 && mgp > lastMgp && IsRunning)
            floaters.Add(new Floater($"+{mgp - lastMgp:N0}", Ui.Time, floaters.Count % 2 == 0 ? 1f : -1f));

        lastMgp = mgp;

        for (var i = floaters.Count - 1; i >= 0; i--)
        {
            var floater = floaters[i];
            var t = (Ui.Time - floater.BornAt) / 1.3f;
            if (t >= 1f)
            {
                floaters.RemoveAt(i);
                continue;
            }

            // 从环的一侧冒出来往上飘，始终留在面板里面。
            var rise = Ui.EaseOut(t);
            var position = center + new Vector2(floater.Side * radius * 0.72f, radius * 0.35f - rise * radius * 1.1f);
            var alpha = t < 0.15f ? t / 0.15f : 1f - (t - 0.15f) / 0.85f;
            var size = Ui.Measure(floater.Text, 0.9f);
            var pad = new Vector2(7f, 3f) * Ui.Scale;
            drawList.AddRectFilled(position - size / 2f - pad, position + size / 2f + pad, Ui.Color(Theme.Accent, alpha), 10f * Ui.Scale);
            Ui.TextCentered(position, Theme.OnAccent, floater.Text, 0.9f, alpha);
        }
    }

    private void DrawTargetLine()
    {
        var game = SelectedGame;
        var running = runner!.IsRunning;
        var (color, text) = running
            ? (Theme.Accent, runner.Status)
            : GameState.ResolveTarget(game, out var nearMachine) is null
                ? (Theme.Bad, game.RequiresMachine ? $"需要站在{game.Name}旁边" : "需要在金碟游乐场内")
                : nearMachine
                    ? (Theme.Good, $"已找到身边的{game.Name}")
                    : (Theme.Good, "不在机器旁，以自身为目标");

        if (!running && runner.Game is not null && runner.Status != "空闲")
            text = $"{text} · 上次{runner.Status}";

        Ui.StatusLine(color, text, running);
    }

    /// <summary>净收益单独占一行大字，下面一排三个小数字，互相不会挤到。</summary>
    private void DrawStats()
    {
        var scale = Ui.Scale;
        var width = Ui.ContentWidth;
        var mgp = GameState.Mgp();
        var hasRun = runner!.Game is not null;
        var gain = hasRun ? mgp - runner.StartMgp : 0;
        var rounds = runner.CompletedRounds;
        var seconds = runner.Elapsed.TotalSeconds;

        // 数字不直接跳，滚过去。
        shownGain += (gain - shownGain) * (1f - MathF.Exp(-8f * ImGui.GetIO().DeltaTime));
        if (MathF.Abs(gain - shownGain) < 0.5f)
            shownGain = gain;

        Ui.Section("本次净收益");
        var hero = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, 36f * scale));
        Ui.Number(true, hero, gain > 0 ? Theme.Accent : Theme.Text, $"{MathF.Round(shownGain):+#,0;-#,0;0}", width);

        var perHour = hasRun && rounds > 0 && seconds > 0 ? Ui.Compact(gain / seconds * 3600d) : "—";
        var perRound = hasRun && rounds > 0 ? $"{seconds / rounds:0.00}" : "—";

        var row = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, 42f * scale));
        var column = width / 3f;
        SmallStat(row, "每小时", perHour, column);
        SmallStat(row + new Vector2(column, 0f), "秒 / 局", perRound, column);
        SmallStat(row + new Vector2(column * 2f, 0f), "金碟币", Ui.Compact(mgp), column);
    }

    private static void SmallStat(Vector2 position, string label, string value, float columnWidth)
    {
        Ui.Text(position, Theme.Muted, label, 0.8f);
        Ui.Number(false, position + new Vector2(0f, 16f * Ui.Scale), Theme.Text, value, columnWidth - 8f * Ui.Scale);
    }

    // ---------------------------------------------------------------- 求解器

    private void DrawSolver()
    {
        if (SelectedGame is not GuessGame guessGame)
        {
            Ui.Note("求解器用于孤树无援和矿脉探索：图上能看到候选位置怎么一步步缩小。");
            Ui.Space(4f);
            foreach (var candidate in Games.OfType<GuessGame>())
            {
                if (Ui.ModuleButton($"切换到{candidate.Name}##solverSwitch", false, enabled: !IsRunning, height: 30f))
                    SelectGame(candidate);
            }

            return;
        }

        var snapshot = GuessTrace.Current;
        solverView.Draw(snapshot is not null && snapshot.GameName == guessGame.Name ? snapshot : null);

        if (demo.IsRunning)
        {
            if (Ui.ModuleButton("停止演示##demo", true))
                demo.Stop();
        }
        else if (Ui.ModuleButton("演示求解过程##demo", false, enabled: !SolverLive))
        {
            demo.Start(guessGame);
        }

        Ui.Note("演示不发任何包：随机定一个目标，让同一个求解器去找。手感和耐久是按求解器的假设模拟的，和服务器的真实规则不一定相同。");
    }

    // ---------------------------------------------------------------- 设置

    private void DrawSettings()
    {
        var editable = !IsRunning;
        var dirty = false;

        Ui.Section("节奏", first: true);
        var runCount = Math.Min(Config.RunCount, 200);
        if (Ui.Slider("局数", ref runCount, 0, 200, 1, value => value == 0 ? "不限" : $"{value} 局", editable))
        {
            Config.RunCount = runCount;
            dirty = true;
        }

        var margin = Math.Clamp(Config.FinishMarginMs, 0, 1000);
        if (Ui.Slider("收尾余量", ref margin, 0, 1000, 10, value => $"{value} 毫秒", editable))
        {
            Config.FinishMarginMs = margin;
            dirty = true;
        }

        Ui.HoverTip("服务器要求每局至少持续一段时间才发奖。\n这是在最短时长之上再多等的时间，网络不稳时调大。");

        var roundDelay = Math.Clamp(Config.RoundDelayMs, 0, 2000);
        if (Ui.Slider("两局间隔", ref roundDelay, 0, 2000, 50, value => $"{value} 毫秒", editable))
        {
            Config.RoundDelayMs = roundDelay;
            dirty = true;
        }

        if (SelectedGame is GuessGame)
        {
            Ui.Section("猜位置");
            var difficulty = Math.Clamp(Config.GuessDifficulty, 0, 2);
            if (Ui.Segmented("##difficulty", DifficultyNames, ref difficulty, editable))
            {
                Config.GuessDifficulty = difficulty;
                dirty = true;
            }

            var doubleUp = Config.GuessDoubleUp;
            if (Ui.Toggle("成功后继续加倍", ref doubleUp, editable))
            {
                Config.GuessDoubleUp = doubleUp;
                dirty = true;
            }
        }

        Ui.Section("行为");
        var silent = Config.SuppressClient;
        if (Ui.Toggle("静默模式", ref silent, editable))
        {
            Config.SuppressClient = silent;
            dirty = true;
        }

        Ui.HoverTip("事件包不交给客户端处理，游戏里不会弹出小游戏界面。");

        var stopNearCap = Config.StopNearCap;
        if (Ui.Toggle("金碟币快满时停下", ref stopNearCap, editable))
        {
            Config.StopNearCap = stopNearCap;
            dirty = true;
        }

        var logEvents = Config.LogEvents;
        if (Ui.Toggle("事件包写入日志", ref logEvents))
        {
            Config.LogEvents = logEvents;
            if (packets is not null)
                packets.LogEvents = logEvents;
            dirty = true;
        }

        Ui.Section("版本");
        Ui.KeyValue("游戏版本", Opcodes.GameVersion);
        Ui.KeyValue("opcode 表", Opcodes.Source ?? "—");

        if (dirty)
            Config.Save();
    }

    private sealed record Floater(string Text, float BornAt, float Side);
}
