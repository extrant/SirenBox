using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using SirenBox.Core;
using SirenBox.Inn;
using SirenBox.Windows;

namespace SirenBox.Modules;

/// <summary>
/// 旅馆玩具箱（I＋XIV）里的小游戏：数字推盘求最短解，神经衰弱直接读出整副牌。
/// 都只在客户端里点界面，不发包。
/// </summary>
public sealed class InnModule : Module
{
    /// <summary>还没接入的玩具箱小游戏：名字、短标签、悬停说明。</summary>
    private static readonly (string Name, string Tag, string Detail)[] OtherGames =
    [
        ("益智拼图", "无隐藏信息", "拼图（JigsawToyBox），每块的正确位置都画在原图上，提示意义不大；得分和连击、摆放位置有关。"),
        ("库啵库啵大冒险", "不适合", "回合制小 RPG（TurnBreak），靠操作和随机数，不是求解问题。"),
        ("彩蛋猎手里吉", "不适合", "即时动作游戏（RoadStone），用方向键躲避和收集，不是求解问题。"),
    ];

    private PuzzleAssistant? puzzle;
    private ConcentrationAssistant? memory;
    private MazeAssistant? maze;
    private NegoAssistant? nego;
    private bool negoWasOpen;
    private bool puzzleWasOpen;
    private bool memoryWasOpen;
    private bool mazeWasOpen;
    private bool puzzleWasAuto;
    private bool memoryWasAuto;

    public InnModule(Plugin plugin)
        : base(plugin)
    {
    }

    public override string Id => "inn";

    public override string Name => "旅馆玩具箱";

    public override string Glyph => "玩";

    public override string Category => "小游戏";

    public override string Summary => "I＋XIV 数字推盘、神经衰弱的求解提示和自动完成，便宜迷宫全图和最短路线，交涉术选卡提示。";

    public override IReadOnlyList<string> Pages { get; } = ["数字推盘", "神经衰弱", "便宜迷宫", "交涉术", "其他"];

    public override float PanelWidth => 260f;

    public override IReadOnlyList<string> CommandHelp { get; } =
    [
        "puzzle auto|stop　数字推盘自动完成 / 停止",
        "memory auto|stop　神经衰弱自动完成 / 停止",
    ];

    public override ModuleStatus Status
    {
        get
        {
            if (puzzle is null || memory is null)
                return ModuleStatus.Idle("未启用");
            if (puzzle.AutoPlaying)
                return ModuleStatus.Busy($"数字推盘自动中 · 剩 {puzzle.Remaining} 步");
            if (memory.AutoPlaying)
                return ModuleStatus.Busy($"神经衰弱自动中 · 已配 {memory.Matched}/{ConcentrationAddon.Kinds}");
            if ((puzzle.Error ?? memory.Error) is { } error)
                return ModuleStatus.Attention(error);
            if (puzzle.Board is { Playing: true } && !puzzle.IsSolved)
                return ModuleStatus.Ready(puzzle.Solving ? "数字推盘 · 求解中" : $"数字推盘 · 剩 {puzzle.Remaining} 步");
            if (memory.Board is { Playing: true } && !memory.IsDone)
                return ModuleStatus.Ready($"神经衰弱 · 已配 {memory.Matched}/{ConcentrationAddon.Kinds}");
            if (nego?.AutoPlaying == true)
                return ModuleStatus.Busy($"交涉术自动中 · {nego.Board?.Actions}");
            if (nego?.Board is not null && nego.Plan is not null)
                return ModuleStatus.Ready($"交涉术 · {nego.Hint()}");
            if (maze?.Board is not null)
                return ModuleStatus.Ready($"便宜迷宫 · {maze.Hint()}");
            return ModuleStatus.Idle("在玩具箱里打开小游戏");
        }
    }

    public override void Update(IFramework framework)
    {
        if (puzzle is null || memory is null)
            return;

        puzzle.Update(framework);
        memory.Update(framework);
        maze?.Update(framework);
        nego?.Update(framework);

        // 哪个游戏窗口刚打开，面板就切到哪一页。
        var puzzleOpen = puzzle.Board is not null;
        var memoryOpen = memory.Board is not null;
        if (puzzleOpen && !puzzleWasOpen)
            RequestedPage = 0;
        if (memoryOpen && !memoryWasOpen)
            RequestedPage = 1;
        var mazeOpen = maze?.IsOpen == true;
        if (mazeOpen && !mazeWasOpen)
            RequestedPage = 2;
        puzzleWasOpen = puzzleOpen;
        memoryWasOpen = memoryOpen;
        mazeWasOpen = mazeOpen;
        var negoOpen = nego?.IsOpen == true;
        if (negoOpen && !negoWasOpen)
            RequestedPage = 3;
        negoWasOpen = negoOpen;

        if (puzzleWasAuto && !puzzle.AutoPlaying && puzzle.IsSolved)
            Notify($"数字推盘拼好了，自动走了 {puzzle.AutoClicks} 步", NotifyKind.Success);
        if (memoryWasAuto && !memory.AutoPlaying && memory.IsDone)
            Notify($"神经衰弱全部配完，{memory.Board?.Turns} 回合", NotifyKind.Success);
        puzzleWasAuto = puzzle.AutoPlaying;
        memoryWasAuto = memory.AutoPlaying;
    }

    public override void DrawOverlay()
    {
        puzzle?.DrawOverlay();
        memory?.DrawOverlay();
        maze?.DrawOverlay();
        nego?.DrawOverlay();
    }

    public override bool OnCommand(string[] args)
    {
        if (puzzle is null || memory is null || args.Length < 2)
            return false;

        // 调试：/sbox inn addr <addon> 把窗口地址写进日志，方便看内存。
        if (args[0].Equals("addr", StringComparison.OrdinalIgnoreCase))
        {
            var pointer = Plugin.GameGui.GetAddonByName(args[1]);
            Plugin.Log.Information($"{args[1]} addon = 0x{pointer.Address:X}");
            Plugin.Print($"{args[1]} = 0x{pointer.Address:X}");
            return true;
        }

        if (args[0].Equals("nego", StringComparison.OrdinalIgnoreCase) && nego is not null)
        {
            switch (args[1].ToLowerInvariant())
            {
                case "dump":
                    nego.Dump();
                    return true;
                case "trace":
                    nego.Trace = !nego.Trace;
                    Plugin.Print($"交涉术记录{(nego.Trace ? "开" : "关")}");
                    return true;
                case "auto":
                    nego.StartAuto();
                    return true;
                case "stop":
                    nego.StopAuto();
                    return true;
                case "pick":
                    if (!nego.PickBest())
                        Plugin.PrintError("现在不能选卡（不是自己的回合，或者没在进行中）。");
                    return true;
                case "pickat" when args.Length >= 4 && int.TryParse(args[2], out var row) && int.TryParse(args[3], out var column):
                    if (nego.Board is not { MyTurn: true } at || row is < 1 or > NegoAddon.Rows || column is < 1 or > NegoAddon.Columns
                        || at.Index[NegoAddon.At(row - 1, column - 1)] < 0 || !NegoAddon.ClickCard(at.Index[NegoAddon.At(row - 1, column - 1)]))
                        Plugin.PrintError("这张卡现在选不了。");
                    return true;
                case "ability" when args.Length >= 3:
                    var k = Array.IndexOf(NegoAddon.AbilityNames, args[2]);
                    if (k < 0 && int.TryParse(args[2], out var n))
                        k = n;
                    if (k is < 0 or > 3 || !NegoAddon.UseAbility(k))
                        Plugin.PrintError("这个能力现在用不了。");
                    return true;
                default:
                    return false;
            }
        }

        var auto = args[1].Equals("auto", StringComparison.OrdinalIgnoreCase);
        var stop = args[1].Equals("stop", StringComparison.OrdinalIgnoreCase);
        switch (args[0].ToLowerInvariant())
        {
            case "puzzle" when auto:
                if (puzzle.Board is not { Playing: true } || puzzle.Solution is null)
                    Plugin.PrintError("数字推盘没在进行中，或者还没算出解法。");
                else
                    puzzle.StartAuto();
                return true;
            case "puzzle" when stop:
                puzzle.StopAuto();
                return true;
            case "memory" when auto:
                if (memory.Board is not { Playing: true })
                    Plugin.PrintError("神经衰弱没在进行中。");
                else
                    memory.StartAuto();
                return true;
            case "memory" when stop:
                memory.StopAuto();
                return true;
            default:
                return false;
        }
    }

    public override void DrawPage(int page)
    {
        if (puzzle is null || memory is null)
            return;

        switch (page)
        {
            case 0:
                DrawPuzzle(puzzle);
                break;
            case 1:
                DrawMemory(memory);
                break;
            case 2 when maze is not null:
                DrawMaze(maze);
                break;
            case 3 when nego is not null:
                DrawNego(nego);
                break;
            default:
                DrawOthers();
                break;
        }
    }

    protected override void OnEnable()
    {
        puzzle = new PuzzleAssistant(Config);
        memory = new ConcentrationAssistant(Config);
        maze = new MazeAssistant(Config);
        nego = new NegoAssistant(Config);
    }

    protected override void OnDisable()
    {
        puzzle?.StopAuto();
        memory?.StopAuto();
        puzzle?.Dispose();
        puzzle = null;
        memory = null;
        maze = null;
        nego = null;
    }

    // ---------------------------------------------------------------- 数字推盘

    private void DrawPuzzle(PuzzleAssistant puzzle)
    {
        var (color, text) = puzzle.Board switch
        {
            null => (Theme.Muted, "在旅馆玩具箱里打开数字推盘"),
            { Playing: false } when puzzle.IsSolved && puzzle.Solution is not null => (Theme.Good, "拼好了"),
            { Playing: false } => (Theme.Muted, "点\"开始游戏\"后自动求解"),
            _ when puzzle.IsSolved => (Theme.Good, "拼好了"),
            _ when puzzle.Solving => (Theme.Accent, "求解中…"),
            _ when puzzle.Solution is { } solution => (
                puzzle.AutoPlaying ? Theme.Accent : Theme.Good,
                $"{(puzzle.AutoPlaying ? "自动中" : "下一步")} · 剩 {puzzle.Remaining} 步 · {(solution.Optimal ? "最短解" : "近似解")}"),
            _ => (Theme.Bad, "没有解法"),
        };
        Ui.StatusLine(color, text, puzzle.Solving || puzzle.AutoPlaying);
        DrawPuzzleBoard(puzzle);

        var canAuto = puzzle.Board is { Playing: true } && puzzle.Solution is not null && !puzzle.IsSolved;
        if (puzzle.AutoPlaying)
        {
            if (Ui.ModuleButton("停止自动##puzzle", true))
                puzzle.StopAuto();
        }
        else if (Ui.ModuleButton("自动完成##puzzle", false, enabled: canAuto))
        {
            puzzle.StartAuto();
        }

        if (puzzle.Error is { } error)
            Ui.Note(error, Theme.Bad);

        DrawOptions();
    }

    /// <summary>
    /// 盘面小图：数字块滑到新位置，下一步要点的那块是粉色并带一个指向空格的小箭头，再下一步描一圈浅粉。
    /// 窗口没开时画一张淡淡的已拼好的盘面。
    /// </summary>
    private static void DrawPuzzleBoard(PuzzleAssistant puzzle)
    {
        const int size = PuzzleAddon.Size;
        var scale = Ui.Scale;
        var side = Math.Min(Ui.ContentWidth, 176f * scale);
        var origin = ImGui.GetCursorScreenPos() + new Vector2((Ui.ContentWidth - side) / 2f, 4f * scale);
        ImGui.Dummy(new Vector2(Ui.ContentWidth, side + 10f * scale));

        var gap = 4f * scale;
        var cell = (side - gap * (size - 1)) / size;
        var edge = 3f * scale;
        var drawList = ImGui.GetWindowDrawList();
        var tiles = puzzle.Tiles ?? [.. Enumerable.Range(1, size * size - 1), 0];
        var faded = puzzle.Tiles is null ? 0.35f : 1f;
        var next = puzzle.NextCell;
        var following = puzzle.FollowingCell;
        var blank = Array.IndexOf(tiles, 0);

        Vector2 CellMin(int index) => origin + new Vector2(index % size, index / size) * (cell + gap);

        drawList.AddRectFilled(origin - new Vector2(gap), origin + new Vector2(side + gap), Ui.Color(Theme.Button, 0.6f * faded), 4f * scale);
        if (blank >= 0)
        {
            var min = CellMin(blank);
            drawList.AddRectFilled(min, min + new Vector2(cell), Ui.Color(Theme.ButtonEdge, 0.45f * faded), 3f * scale);
        }

        var pulse = 0.5f + 0.5f * MathF.Sin(Ui.Time * 6f);
        for (var index = 0; index < tiles.Length; index++)
        {
            var tile = tiles[index];
            if (tile == 0)
                continue;

            // 每个数字块记着自己在盘面里的位置（相对盘面左上角），盘面变了就滑过去；拖窗口时整块盘面一起走。
            var target = CellMin(index) - origin;
            var x = Ui.Animate(ImGui.GetID($"##puzzleX{tile}"), target.X, 22f);
            var y = Ui.Animate(ImGui.GetID($"##puzzleY{tile}"), target.Y, 22f);
            var min = origin + new Vector2(x, y);
            var max = min + new Vector2(cell);
            var isNext = index == next;
            var highlight = Ui.Animate(ImGui.GetID($"##puzzleHi{tile}"), isNext ? 1f : 0f, 14f);

            var face = Ui.Mix(Theme.Panel, Theme.Accent, highlight);
            var bottom = Ui.Mix(Theme.ButtonEdge, Theme.AccentDeep, highlight);
            drawList.AddRectFilled(new Vector2(min.X, max.Y - edge), max, Ui.Color(bottom, faded), 3f * scale);
            drawList.AddRectFilled(min, max - new Vector2(0f, edge), Ui.Color(face, faded), 3f * scale);
            if (index == following)
                drawList.AddRect(min, max, Ui.Color(Theme.AccentLight, faded), 3f * scale, ImDrawFlags.None, 2f * scale);

            var center = (min + max - new Vector2(0f, edge)) / 2f;
            Ui.TextCentered(center, Ui.Mix(Theme.Text, Theme.OnAccent, highlight), tile.ToString(), 1.15f, faded);

            if (isNext && blank >= 0)
            {
                // 小箭头贴在块的边上，指向空格，轻轻地往前探。
                var direction = Vector2.Normalize(CellMin(blank) - CellMin(index));
                var across = new Vector2(-direction.Y, direction.X);
                var tip = center + direction * (cell * 0.5f + gap * 0.5f + 2f * scale * pulse);
                var arm = cell * 0.14f;
                drawList.AddTriangleFilled(tip, tip - direction * arm + across * arm, tip - direction * arm - across * arm, Ui.Color(Theme.AccentDeep, faded));
            }
        }
    }

    // ---------------------------------------------------------------- 神经衰弱

    private void DrawMemory(ConcentrationAssistant memory)
    {
        var board = memory.Board;
        var (color, text) = board switch
        {
            null => (Theme.Muted, "在旅馆玩具箱里打开神经衰弱"),
            _ when memory.IsDone => (Theme.Good, $"全部配完 · {board.Turns} 回合（最少 {ConcentrationAddon.Kinds}）"),
            { Playing: false } => (Theme.Muted, "点\"开始游戏\"后直接看到所有配对"),
            _ when memory.NextCard is null => (Theme.Warn, $"等翻错的两张盖回去 · 已配 {memory.Matched}/{ConcentrationAddon.Kinds}"),
            _ => (memory.AutoPlaying ? Theme.Accent : Theme.Good,
                $"{(memory.AutoPlaying ? "自动中" : "下一张")} · 已配 {memory.Matched}/{ConcentrationAddon.Kinds} · 回合 {board.Turns}"),
        };
        Ui.StatusLine(color, text, memory.AutoPlaying);
        DrawMemoryBoard(memory);

        if (memory.AutoPlaying)
        {
            if (Ui.ModuleButton("停止自动##memory", true))
                memory.StopAuto();
        }
        else if (Ui.ModuleButton("自动完成##memory", false, enabled: memory.Board is { Playing: true } && !memory.IsDone))
        {
            memory.StartAuto();
        }

        if (memory.Error is { } error)
            Ui.Note(error, Theme.Bad);

        DrawOptions();
    }

    /// <summary>
    /// 牌面小图：每张牌写着它属于哪一对（同一对同一个颜色），已经翻开的变淡，
    /// 下一张要翻的描粉色并轻轻跳动，再下一张描一圈浅粉。窗口没开时画一张淡淡的空牌面。
    /// </summary>
    private static void DrawMemoryBoard(ConcentrationAssistant memory)
    {
        const int columns = ConcentrationAddon.Columns;
        var scale = Ui.Scale;
        var side = Math.Min(Ui.ContentWidth, 176f * scale);
        var origin = ImGui.GetCursorScreenPos() + new Vector2((Ui.ContentWidth - side) / 2f, 4f * scale);
        ImGui.Dummy(new Vector2(Ui.ContentWidth, side + 10f * scale));

        var gap = 4f * scale;
        var cell = (side - gap * (columns - 1)) / columns;
        var edge = 3f * scale;
        var drawList = ImGui.GetWindowDrawList();
        var board = memory.Board is { Playing: true } or { Turns: > 0 } ? memory.Board : null;
        var pulse = 0.5f + 0.5f * MathF.Sin(Ui.Time * 6f);

        drawList.AddRectFilled(origin - new Vector2(gap), origin + new Vector2(side + gap), Ui.Color(Theme.Button, board is null ? 0.35f : 0.6f), 4f * scale);
        for (var index = 0; index < ConcentrationAddon.Cards; index++)
        {
            var min = origin + new Vector2(index % columns, index / columns) * (cell + gap);
            var max = min + new Vector2(cell);
            if (board is null)
            {
                drawList.AddRectFilled(min, max, Ui.Color(Theme.Panel, 0.35f), 3f * scale);
                continue;
            }

            var face = board.Faces[index];
            var pairColor = ConcentrationAssistant.PairColors[face];
            var open = Ui.Animate(ImGui.GetID($"##memoryOpen{index}"), board.FaceUp[index] ? 1f : 0f, 10f);
            var isNext = index == memory.NextCard;
            var lift = Ui.Animate(ImGui.GetID($"##memoryLift{index}"), isNext ? 1f : 0f, 14f) * 2f * scale * pulse;
            var alpha = 1f - 0.6f * open;

            var top = min - new Vector2(0f, lift);
            drawList.AddRectFilled(new Vector2(min.X, max.Y - edge), max, Ui.Color(Ui.Mix(pairColor, Theme.ButtonEdge, 0.45f), alpha), 3f * scale);
            drawList.AddRectFilled(top, max - new Vector2(0f, edge + lift), Ui.Color(Ui.Mix(Theme.Panel, pairColor, 0.82f), alpha), 3f * scale);
            if (isNext)
                drawList.AddRect(top - new Vector2(1f), max - new Vector2(0f, lift) + new Vector2(1f), Ui.Color(Theme.Accent), 3f * scale, ImDrawFlags.None, 2.5f * scale);
            else if (index == memory.FollowingCard)
                drawList.AddRect(top, max - new Vector2(0f, lift), Ui.Color(Theme.AccentLight), 3f * scale, ImDrawFlags.None, 2f * scale);

            var center = (top + max - new Vector2(0f, edge + lift)) / 2f;
            Ui.TextCentered(center, Theme.OnAccent, ConcentrationAssistant.Letter(face).ToString(), 1.15f, alpha);
        }
    }

    // ---------------------------------------------------------------- 便宜迷宫

    private void DrawMaze(MazeAssistant maze)
    {
        var board = maze.Board;
        var (color, text) = board switch
        {
            null when !maze.IsOpen => (Theme.Muted, "在旅馆玩具箱里打开便宜迷宫"),
            null => (Theme.Muted, "点\"开始游戏\"后显示整张地图"),
            _ when maze.NextDirection == 0 => (Theme.Good, "已经到楼梯了"),
            _ => (Theme.Good, maze.Hint()),
        };
        Ui.StatusLine(color, text);

        var scale = Ui.Scale;
        var side = Math.Min(Ui.ContentWidth, 224f * scale);
        var origin = ImGui.GetCursorScreenPos() + new Vector2((Ui.ContentWidth - side) / 2f, 4f * scale);
        ImGui.Dummy(new Vector2(Ui.ContentWidth, side + 10f * scale));
        var drawList = ImGui.GetWindowDrawList();
        if (board is null)
            drawList.AddRectFilled(origin, origin + new Vector2(side), Ui.Color(Theme.Button, 0.35f), 3f * scale);
        else
            maze.Draw(drawList, board, origin, side / MazeAddon.Size, Ui.Alpha, Ui.Time, overlay: false);

        if (board is not null)
        {
            var toKey = maze.ToKey is { Count: > 1 } k ? k.Count - 1 : 0;
            var toStairs = maze.ToStairs is { Count: > 1 } s ? s.Count - 1 : 0;
            Ui.Note(board.Key >= 0 ? $"先拿钥匙 {toKey} 格，再到楼梯 {toStairs} 格，共 {maze.Remaining} 格。" : $"钥匙已拿到，离楼梯 {toStairs} 格。");
            Ui.Note("方向按小地图说：上北下南左西右东。粉色是到钥匙的路，浅粉是到楼梯的路。", Theme.Muted);
        }

        DrawOptions();
    }

    // ---------------------------------------------------------------- 交涉术

    private void DrawNego(NegoAssistant nego)
    {
        var board = nego.Board;
        var (color, text) = board switch
        {
            null when !nego.IsOpen => (Theme.Muted, "在旅馆玩具箱里打开曼德维尔流交涉术"),
            null => (Theme.Muted, "点\"开始游戏\"后提示每张卡的点数"),
            { MyTurn: false } => (Theme.Muted, $"对手行动中 · {board.Actions}"),
            _ => (nego.AutoPlaying ? Theme.Accent : Theme.Good, nego.Hint()),
        };
        Ui.StatusLine(color, text, nego.AutoPlaying);

        const int columns = NegoAddon.Columns;
        var scale = Ui.Scale;
        var width = Math.Min(Ui.ContentWidth, 224f * scale);
        var gap = 5f * scale;
        var cell = (width - gap * (columns - 1)) / columns;
        var height = cell * NegoAddon.Rows + gap * (NegoAddon.Rows - 1);
        var origin = ImGui.GetCursorScreenPos() + new Vector2((Ui.ContentWidth - width) / 2f, 6f * scale);
        ImGui.Dummy(new Vector2(Ui.ContentWidth, height + 12f * scale));
        var drawList = ImGui.GetWindowDrawList();
        var pulse = 0.5f + 0.5f * MathF.Sin(Ui.Time * 6f);

        for (var position = 0; position < NegoAddon.Cells; position++)
        {
            var min = origin + new Vector2(NegoAddon.Column(position), NegoAddon.Row(position)) * (cell + gap);
            var max = min + new Vector2(cell);
            var card = board?.Cards[position];
            drawList.AddRectFilled(min, max, Ui.Color(Theme.Button, card is null ? 0.35f : 0.7f), 4f * scale);
            if (card is null)
                continue;

            var icon = Plugin.Textures.GetFromGameIcon(new Dalamud.Interface.Textures.GameIconLookup(card.Icon)).GetWrapOrDefault();
            if (icon is not null)
                drawList.AddImageRounded(icon.Handle, min + new Vector2(3f * scale), max - new Vector2(3f * scale), Vector2.Zero, Vector2.One, Ui.Color(new Vector4(1f), Ui.Alpha), 3f * scale);

            // 左下角是卡上的点数，右上角是选它能拿的点数。
            Ui.Text(new Vector2(min.X + 4f * scale, max.Y - ImGui.GetFontSize() * 0.85f - 2f * scale), Theme.OnAccent, card.Value.ToString(), 0.85f);
            if (board is not { MyTurn: true })
                continue;

            var isBest = position == nego.Best;
            var label = $"+{nego.Scores[position]}";
            var size = Ui.Measure(label, 0.78f);
            var pad = new Vector2(4f, 1f) * scale;
            var badgeMax = new Vector2(max.X + 2f * scale, min.Y + size.Y + pad.Y * 2f - 2f * scale);
            var badgeMin = new Vector2(badgeMax.X - size.X - pad.X * 2f, min.Y - 2f * scale);
            drawList.AddRectFilled(badgeMin, badgeMax, Ui.Color(isBest ? Theme.Accent : Theme.Text, isBest ? 1f : 0.7f), 8f * scale);
            Ui.Text(badgeMin + pad, Theme.OnAccent, label, 0.78f);
            if (isBest)
                drawList.AddRect(min - new Vector2(1f), max + new Vector2(1f), Ui.Color(Theme.Accent, 0.75f + 0.25f * pulse), 4f * scale, ImDrawFlags.None, 2.5f * scale);
        }

        if (board is not null)
        {
            var abilities = string.Join("、", NegoAddon.AbilityNames.Where((_, k) => board.Abilities[k]));
            Ui.Note($"能力：{(abilities.Length > 0 ? abilities : "无")}{(nego.DoubleArmed ? "（这一步已加倍）" : "")} · 蓝条 {board.Bar * 100:0}% · {board.Actions}", Theme.Text);
        }

        if (nego.AutoPlaying)
        {
            if (Ui.ModuleButton("停止自动##nego", true))
                nego.StopAuto();
        }
        else if (Ui.ModuleButton("自动对局##nego", false, enabled: board is not null))
        {
            nego.StartAuto();
        }

        Ui.Note("选一张卡，它和同一行、同一列里同种话题的卡一起被拿走，点数全算给你；剩下的卡沿传送带挤过去，空位补新卡。", Theme.Muted);
        Ui.Note("推荐会模拟传送带前移后对手最多能拿多少，挑净赚最多的；同话题连选能点亮能力，会优先考虑。反转、加倍只在划算时用，盘面太差时先洗牌或消除。", Theme.Muted);
        DrawOptions();
    }

    // ---------------------------------------------------------------- 共用

    /// <summary>两个游戏共用的选项。</summary>
    private void DrawOptions()
    {
        Ui.Section("选项");
        var dirty = false;
        var overlay = Config.InnOverlay;
        if (Ui.Toggle("在游戏界面上标出下一步", ref overlay))
        {
            Config.InnOverlay = overlay;
            dirty = true;
        }

        var delay = Math.Clamp(Config.InnAutoDelayMs, 0, 500);
        if (Ui.Slider("自动间隔", ref delay, 0, 500, 10, value => $"{value} 毫秒"))
        {
            Config.InnAutoDelayMs = delay;
            dirty = true;
        }

        Ui.HoverTip("上一步的动画停下之后，再等这么久才点下一步。");
        if (dirty)
            Config.Save();
    }

    private static void DrawOthers()
    {
        Ui.Note("玩具箱里其余的小游戏。悬停看详情。", Theme.Muted);
        Ui.Space(2f);
        foreach (var (name, tag, detail) in OtherGames)
        {
            var position = ImGui.GetCursorScreenPos();
            var height = 26f * Ui.Scale;
            ImGui.Dummy(new Vector2(Ui.ContentWidth, height));
            var hovered = ImGui.IsItemHovered();
            if (hovered)
                Ui.Tooltip(detail);

            var hover = Ui.Animate(ImGui.GetID("##other_" + name), hovered ? 1f : 0f, 16f);
            var drawList = ImGui.GetWindowDrawList();
            if (hover > 0.01f)
                drawList.AddRectFilled(position, position + new Vector2(Ui.ContentWidth, height), Ui.Color(Theme.AccentLight, 0.25f * hover), 6f * Ui.Scale);

            var textY = position.Y + (height - ImGui.GetFontSize() * 0.9f) / 2f;
            Ui.Text(new Vector2(position.X + 8f * Ui.Scale, textY), Theme.Text, name, 0.9f);

            // 标签做成小胶囊，"待做"用粉色。
            var tagSize = Ui.Measure(tag, 0.78f);
            var pad = new Vector2(7f, 2f) * Ui.Scale;
            var tagMax = new Vector2(position.X + Ui.ContentWidth - 6f * Ui.Scale, position.Y + height / 2f + tagSize.Y / 2f + pad.Y);
            var tagMin = tagMax - tagSize - pad * 2f;
            var tagColor = tag == "待做" ? Theme.Accent : Theme.ButtonEdge;
            drawList.AddRectFilled(tagMin, tagMax, Ui.Color(tagColor, tag == "待做" ? 0.18f : 0.6f), 9f * Ui.Scale);
            Ui.Text(tagMin + pad, tag == "待做" ? Theme.AccentDeep : Theme.Muted, tag, 0.78f);
        }
    }
}
