using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using SirenBox.Core;

namespace SirenBox.Windows;

/// <summary>
/// SirenBox 主窗口。没有标题栏和背景：顶上一条状态栏，下面左边是侧栏（总览、按分组排的模块、设置），
/// 右边是当前页的面板。侧栏可以收成图标条，整个窗口可以最小化成只剩状态栏；每个模块还能弹出成独立小窗口。
/// </summary>
public sealed class MainWindow : Window
{
    public const string OverviewPage = "overview";
    public const string SettingsPage = "settings";

    private const float SidebarWide = 158f;
    private const float SidebarNarrow = 50f;
    private const float Gap = 10f;
    private const float BarHeight = 32f;
    private const float ItemHeight = 34f;
    private const float HeaderGap = 22f;
    private const float PanelPadding = 14f;

    private readonly Plugin plugin;
    private readonly PageTransition transition = new();
    private readonly Dictionary<string, float> heights = [];
    private readonly List<SidebarEntry> entries = [];
    private string shownModule = string.Empty;
    private int shownPage;
    private float appear;
    private float bodyWidth;
    private float sidebarWidth;
    private float panelWidth;
    private bool clampOnOpen;
    private Vector2? nudgeTo;

    public MainWindow(Plugin plugin)
        : base("SirenBox##main")
    {
        this.plugin = plugin;

        // Esc 不关窗口，只能点关闭按钮或用命令关。
        RespectCloseHotkey = false;
        Flags = ImGuiWindowFlags.NoTitleBar
              | ImGuiWindowFlags.NoBackground
              | ImGuiWindowFlags.AlwaysAutoResize
              | ImGuiWindowFlags.NoScrollbar
              | ImGuiWindowFlags.NoScrollWithMouse
              | ImGuiWindowFlags.NoCollapse;
    }

    private Configuration Config => plugin.Config;

    /// <summary>打开窗口并切到某一页。模块已弹出时改为显示它的小窗口。</summary>
    public void Show(string page, int? modulePage = null)
    {
        if (plugin.Modules.FirstOrDefault(m => m.Id == page) is { } module)
        {
            if (modulePage is { } index)
                SetPage(module, index);

            if (Config.PoppedOut.Contains(module.Id) && module.Enabled)
            {
                plugin.FocusPopOut(module.Id);
                return;
            }
        }

        IsOpen = true;
        Config.Minimized = false;
        Config.SelectedPage = page;
        Config.Save();
    }

    public void ToggleMinimized()
    {
        IsOpen = true;
        Config.Minimized = !Config.Minimized;
        Config.Save();
    }

    public override void OnOpen()
    {
        appear = 0f;
        clampOnOpen = true;
        RememberOpen(true);
    }

    public override void OnClose() => RememberOpen(false);

    /// <summary>记住主窗口开着还是关着，重载插件或重启游戏后照原样恢复。</summary>
    private void RememberOpen(bool open)
    {
        if (Config.MainWindowOpen == open)
            return;

        Config.MainWindowOpen = open;
        Config.Save();
    }

    public override void PreDraw()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 10f) * Ui.Scale);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0f, 6f) * Ui.Scale);

        if (nudgeTo is { } position)
        {
            ImGui.SetNextWindowPos(position);
            nudgeTo = null;
        }
    }

    public override void PostDraw() => ImGui.PopStyleVar(2);

    public override void Draw()
    {
        appear = Math.Min(1f, appear + ImGui.GetIO().DeltaTime / 0.5f);
        var fade = Ui.EaseOut(appear);
        Ui.Alpha = fade;

        var minimized = Ui.Animate(ImGui.GetID("##minimized"), Config.Minimized ? 1f : 0f, 14f);
        UpdateWidths();
        DrawStatusBar(minimized);

        if (minimized < 0.99f)
        {
            Ui.Alpha = fade * (1f - minimized);
            DrawBody(1f - minimized);
        }

        Ui.Alpha = 1f;
        WindowPosition = ImGui.GetWindowPos();
        WindowSize = ImGui.GetWindowSize();
        if (clampOnOpen)
        {
            ClampToScreen();
            clampOnOpen = false;
        }
    }

    /// <summary>主窗口上一帧的位置和大小，弹出窗口第一次出现时贴在它旁边。</summary>
    public Vector2 WindowPosition { get; private set; }

    public Vector2 WindowSize { get; private set; }

    // ---------------------------------------------------------------- 状态栏

    /// <summary>顶上的状态栏：总的运行指示、品牌名、正在跑的模块，右边是侧栏开关、最小化、关闭。</summary>
    /// <param name="minimized">最小化动画进度：0 展开，1 最小化。</param>
    private void DrawStatusBar(float minimized)
    {
        var scale = Ui.Scale;
        var origin = ImGui.GetCursorScreenPos();
        var height = BarHeight * scale;
        var drawList = ImGui.GetWindowDrawList();

        var (state, summary) = Summary();
        var brandWidth = Ui.Measure("SirenBox").X;
        var summaryWidth = summary is null ? 0f : Ui.Measure(summary, 0.88f).X + 21f * scale;
        var needed = 30f * scale + brandWidth + summaryWidth + 14f * scale + 90f * scale;

        // 展开时状态栏和下面的主体一样宽（同一帧算出来的宽度，不单独做动画，两者始终对齐）；
        // 最小化时缩到刚好放下内容。
        var expandedWidth = bodyWidth > 0f ? bodyWidth : needed;
        var miniWidth = Math.Clamp(needed, 210f * scale, Math.Max(210f * scale, expandedWidth));
        var width = float.Lerp(expandedWidth, miniWidth, minimized);
        var max = origin + new Vector2(width, height);

        for (var i = 2; i >= 1; i--)
        {
            var spread = new Vector2(i * 2f * scale);
            var drop = new Vector2(0f, 2f * scale);
            drawList.AddRectFilled(origin - spread + drop, max + spread + drop, Ui.Color(Theme.Shadow, 0.3f / i), height / 2f + spread.X);
        }

        drawList.AddRectFilled(origin, max, Ui.Color(Theme.Panel), height / 2f);

        // 圆点：有模块在跑时粉色闪动并向外扩一圈，需要处理时橙色。
        var middle = origin.Y + height / 2f;
        var dot = new Vector2(origin.X + 16f * scale, middle);
        var color = StateColor(state);
        var active = state is ModuleState.Busy or ModuleState.Attention;
        var pulse = active ? 0.55f + 0.45f * MathF.Sin(Ui.Time * 6f) : 1f;
        drawList.AddCircleFilled(dot, 4f * scale, Ui.Color(color, pulse), 16);
        if (state == ModuleState.Busy)
        {
            var ring = Ui.Time * 1.2f % 1f;
            drawList.AddCircle(dot, (4f + 6f * ring) * scale, Ui.Color(Theme.Accent, (1f - ring) * 0.6f), 16, scale);
        }

        // 品牌名："Siren" 深色，"Box" 粉色。
        var textY = middle - ImGui.GetFontSize() / 2f;
        var brandX = origin.X + 30f * scale;
        Ui.Text(new Vector2(brandX, textY), Theme.Text, "Siren");
        Ui.Text(new Vector2(brandX + Ui.Measure("Siren").X, textY), Theme.Accent, "Box");

        if (summary is not null)
        {
            var x = brandX + brandWidth + 10f * scale;
            drawList.AddLine(new Vector2(x, origin.Y + 9f * scale), new Vector2(x, max.Y - 9f * scale), Ui.Color(Theme.ButtonEdge), scale);
            var room = max.X - 92f * scale - (x + 10f * scale);
            Ui.Text(new Vector2(x + 10f * scale, middle - ImGui.GetFontSize() * 0.44f), active ? color : Theme.Muted, Ui.Fit(summary, room, 0.88f), 0.88f);
        }

        var buttonY = origin.Y + 3f * scale;
        if (!Config.Minimized && Ui.IconButton("##sidebarMode", new Vector2(max.X - 86f * scale, buttonY), Icon.Menu))
        {
            Config.CompactSidebar = !Config.CompactSidebar;
            Config.Save();
        }

        Ui.HoverTip(Config.CompactSidebar ? "展开侧栏" : "侧栏只显示图标");

        if (Ui.IconButton("##minimize", new Vector2(max.X - 58f * scale, buttonY), Config.Minimized ? Icon.ChevronDown : Icon.ChevronUp))
            ToggleMinimized();

        Ui.HoverTip(Config.Minimized ? "展开" : "最小化");

        if (Ui.IconButton("##close", new Vector2(max.X - 30f * scale, buttonY), Icon.Close))
            IsOpen = false;

        ImGui.SetCursorScreenPos(origin);
        ImGui.Dummy(new Vector2(width, height));
    }

    /// <summary>状态栏上那一句：优先显示需要处理的，其次是正在跑的，最小化时显示当前页。</summary>
    private (ModuleState State, string? Text) Summary()
    {
        Module? attention = null;
        Module? busy = null;
        var busyCount = 0;
        foreach (var module in plugin.Modules)
        {
            if (!module.Enabled)
                continue;

            var state = module.Status.State;
            if (state == ModuleState.Attention)
                attention ??= module;
            if (state == ModuleState.Busy)
            {
                busy ??= module;
                busyCount++;
            }
        }

        if (attention is not null)
            return (ModuleState.Attention, $"{attention.Name}：{attention.Status.Text}");
        if (busy is not null)
            return (ModuleState.Busy, busyCount > 1 ? $"{busyCount} 个模块运行中 · {busy.Name}" : $"{busy.Name} · {busy.Status.Text}");
        if (Config.Minimized)
            return (ModuleState.Idle, PageTitle(Config.SelectedPage));
        return (ModuleState.Idle, null);
    }

    // ---------------------------------------------------------------- 主体

    private void DrawBody(float visibility)
    {
        var scale = Ui.Scale;
        var page = CurrentPage();
        var module = plugin.Modules.FirstOrDefault(m => m.Id == page);
        var origin = ImGui.GetCursorScreenPos() + new Vector2(0f, (4f - (1f - visibility) * 14f) * scale);

        BuildEntries();

        // 高度：取侧栏需要的高度和当前页内容高度里大的那个，内容太高时面板里滚动。
        var sidebarNeeded = SidebarHeight();
        var limit = ImGui.GetMainViewport().Size.Y * 0.82f - 60f * scale;
        var wanted = Math.Clamp(heights.GetValueOrDefault(page, 320f * scale), sidebarNeeded, Math.Max(sidebarNeeded, limit));
        var height = Ui.Animate(ImGui.GetID("##bodyHeight"), wanted, 18f);

        // 侧栏和面板都贴着同一个原点排，只做淡入，不各自滑动，拖窗口时整体一起走。
        DrawSidebar(origin, new Vector2(sidebarWidth, height), page);
        var panelMin = origin + new Vector2(sidebarWidth + Gap * scale, 0f);
        DrawPanel(panelMin, new Vector2(panelWidth, height), page, module, height < wanted - 1f || wanted >= limit);

        ImGui.SetCursorScreenPos(origin);
        ImGui.Dummy(new Vector2(bodyWidth, height * visibility));
    }

    /// <summary>每帧先算好侧栏和面板的宽度，状态栏和主体用同一组数，保证上下对齐。</summary>
    private void UpdateWidths()
    {
        var scale = Ui.Scale;
        sidebarWidth = Ui.Animate(ImGui.GetID("##sidebarWidth"), (Config.CompactSidebar ? SidebarNarrow : SidebarWide) * scale, 16f);
        panelWidth = Ui.Animate(ImGui.GetID("##panelWidth"), (ContentWidthFor(CurrentPage()) + PanelPadding * 2f) * scale, 16f);
        bodyWidth = sidebarWidth + Gap * scale + panelWidth;
    }

    private string CurrentPage()
    {
        var page = Config.SelectedPage;
        if (page is OverviewPage or SettingsPage)
            return page;

        // 模块没了（或还没做）就回总览。
        return plugin.Modules.Any(m => m.Id == page && m.ComingSoon is null) ? page : OverviewPage;
    }

    private float ContentWidthFor(string page) => page switch
    {
        OverviewPage => 316f,
        SettingsPage => 268f,
        _ => plugin.Modules.FirstOrDefault(m => m.Id == page)?.PanelWidth ?? 280f,
    };

    private string PageTitle(string page) => page switch
    {
        OverviewPage => "总览",
        SettingsPage => "设置",
        _ => plugin.Modules.FirstOrDefault(m => m.Id == page)?.Name ?? "总览",
    };

    // ---------------------------------------------------------------- 侧栏

    private void BuildEntries()
    {
        entries.Clear();
        entries.Add(new SidebarEntry(OverviewPage, "总览", null, Icon.Grid, false));
        foreach (var group in plugin.Modules.GroupBy(m => m.Category))
        {
            entries.Add(new SidebarEntry(group.Key, group.Key, null, null, true));
            foreach (var module in group)
                entries.Add(new SidebarEntry(module.Id, module.Name, module, null, false));
        }
    }

    private float SidebarHeight()
    {
        var scale = Ui.Scale;
        var height = 10f * scale;
        foreach (var entry in entries)
            height += entry.Header ? (Config.CompactSidebar ? 10f : HeaderGap) * scale : ItemHeight * scale;

        // 底部的"设置"和它上面留的空。
        return height + 14f * scale + ItemHeight * scale + 10f * scale;
    }

    private void DrawSidebar(Vector2 min, Vector2 size, string page)
    {
        var scale = Ui.Scale;
        var drawList = ImGui.GetWindowDrawList();
        Ui.CardBackground(drawList, min, min + size);

        ImGui.SetCursorScreenPos(min);
        if (!ImGui.BeginChild("##sidebar", size, false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoBackground))
        {
            ImGui.EndChild();
            return;
        }

        drawList = ImGui.GetWindowDrawList();
        var wide = Math.Clamp((size.X - SidebarNarrow * scale) / ((SidebarWide - SidebarNarrow) * scale), 0f, 1f);

        // 先排位置，再画选中底色（它要在条目下面），最后画条目。
        var y = min.Y + 10f * scale;
        var positions = new float[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            positions[i] = y;
            y += entries[i].Header ? float.Lerp(10f, HeaderGap, wide) * scale : ItemHeight * scale;
        }

        var settingsY = min.Y + size.Y - 10f * scale - ItemHeight * scale;
        var selectedY = page == SettingsPage ? settingsY : positions[Math.Max(0, entries.FindIndex(e => !e.Header && e.Key == page))];
        DrawSelection(drawList, min, size.X, selectedY);

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Header)
                DrawHeader(drawList, new Vector2(min.X, positions[i]), size.X, entry.Label, wide);
            else
                DrawItem(drawList, new Vector2(min.X, positions[i]), size.X, entry, page == entry.Key, wide);
        }

        drawList.AddLine(new Vector2(min.X + 12f * scale, settingsY - 7f * scale), new Vector2(min.X + size.X - 12f * scale, settingsY - 7f * scale), Ui.Color(Theme.ButtonEdge, 0.7f), scale);
        DrawItem(drawList, new Vector2(min.X, settingsY), size.X, new SidebarEntry(SettingsPage, "设置", null, Icon.Gear, false), page == SettingsPage, wide);

        ImGui.EndChild();
    }

    /// <summary>选中底色：一块浅粉圆角条加左边一道粉色竖线，换页时滑过去，竖线先缩短再伸长。</summary>
    private static void DrawSelection(ImDrawListPtr drawList, Vector2 min, float width, float targetY)
    {
        var scale = Ui.Scale;
        var key = ImGui.GetID("##selection");

        // 只对"相对侧栏顶部的偏移"做动画；拖动窗口时选中条跟着侧栏走，不会落在后面。
        var y = min.Y + Ui.Animate(key, targetY - min.Y, 16f);
        var travel = Math.Clamp(MathF.Abs(targetY - y) / (ItemHeight * scale), 0f, 1f);
        var itemHeight = ItemHeight * scale;

        drawList.AddRectFilled(new Vector2(min.X + 6f * scale, y + 2f * scale), new Vector2(min.X + width - 6f * scale, y + itemHeight - 2f * scale), Ui.Color(Theme.AccentLight, 0.32f), 8f * scale);
        var barHeight = itemHeight * (0.55f - 0.25f * travel);
        var barMid = y + itemHeight / 2f;
        drawList.AddRectFilled(new Vector2(min.X + 6f * scale, barMid - barHeight / 2f), new Vector2(min.X + 9f * scale, barMid + barHeight / 2f), Ui.Color(Theme.Accent), 2f * scale);
    }

    private static void DrawHeader(ImDrawListPtr drawList, Vector2 position, float width, string label, float wide)
    {
        var scale = Ui.Scale;
        if (wide > 0.01f)
            Ui.Text(position + new Vector2(16f * scale, 6f * scale), Theme.Muted, label, 0.76f, wide);

        // 收成图标条时分组标题换成一道短线。
        if (wide < 0.99f)
        {
            var y = position.Y + 5f * scale;
            drawList.AddLine(new Vector2(position.X + 16f * scale, y), new Vector2(position.X + width - 16f * scale, y), Ui.Color(Theme.ButtonEdge, 1f - wide), scale);
        }
    }

    private void DrawItem(ImDrawListPtr drawList, Vector2 position, float width, SidebarEntry entry, bool selected, float wide)
    {
        var scale = Ui.Scale;
        var size = new Vector2(width, ItemHeight * scale);
        var module = entry.Module;
        var comingSoon = module?.ComingSoon is not null;

        ImGui.SetCursorScreenPos(position);
        if (ImGui.InvisibleButton("##nav_" + entry.Key, size) && !comingSoon)
            Navigate(entry.Key);

        var hovered = ImGui.IsItemHovered();
        var hover = Ui.Animate(ImGui.GetID("##navHover_" + entry.Key), hovered && !selected ? 1f : 0f, 16f);
        var on = Ui.Animate(ImGui.GetID("##navOn_" + entry.Key), selected ? 1f : 0f, 14f);
        var status = module?.Enabled == true ? module.Status : new ModuleStatus(ModuleState.Off, comingSoon ? module!.ComingSoon! : "已关闭");
        var dim = module is not null && !module.Enabled ? 0.45f : 1f;

        if (hover > 0.01f)
            drawList.AddRectFilled(position + new Vector2(6f * scale, 2f * scale), position + size - new Vector2(6f * scale, 2f * scale), Ui.Color(Theme.Button, 0.7f * hover), 8f * scale);

        // 图标的横坐标在两种宽度下都一样，收起侧栏时只是文字淡出。
        var iconCenter = position + new Vector2(25f * scale, size.Y / 2f);
        if (module is not null)
            Ui.Glyph(drawList, iconCenter - new Vector2(0f, 1f * scale), module.Glyph, Math.Max(on, hover * 0.25f), 24f, dim);
        else
            Ui.DrawIcon(drawList, iconCenter, entry.Icon ?? Icon.Grid, Ui.Color(Ui.Mix(Ui.Mix(Theme.Muted, Theme.Text, hover), Theme.Accent, on)), 5f);

        if (wide > 0.01f)
        {
            var textColor = Ui.Mix(Ui.Mix(Theme.Text, Theme.Accent, on), Theme.Muted, 1f - dim);
            var room = width - 44f * scale - 22f * scale;
            Ui.Text(new Vector2(position.X + 44f * scale, position.Y + (size.Y - ImGui.GetFontSize() * 0.95f) / 2f), textColor, Ui.Fit(entry.Label, room, 0.95f), 0.95f, wide);
        }

        if (module is not null && module.Enabled)
        {
            // 状态标记：展开时在右边，收起时挂在图标右上角。
            var right = new Vector2(position.X + width - 15f * scale, position.Y + size.Y / 2f);
            var corner = iconCenter + new Vector2(10f * scale, -10f * scale);
            var mark = Vector2.Lerp(corner, right, wide);
            if (!module.DrawBadge(drawList, mark, 1f))
                DrawStateDot(drawList, mark, status.State, wide < 0.5f);
        }

        if (hovered)
            Ui.Tooltip(module is null ? entry.Label : $"{module.Name}\n{status.Text}");
    }

    private static void DrawStateDot(ImDrawListPtr drawList, Vector2 center, ModuleState state, bool ringed)
    {
        var scale = Ui.Scale;
        if (state is ModuleState.Off or ModuleState.Idle && ringed)
            return;

        var active = state is ModuleState.Busy or ModuleState.Attention;
        var pulse = active ? 0.55f + 0.45f * MathF.Sin(Ui.Time * 6f) : 1f;
        var radius = 3.5f * scale;
        if (ringed)
            drawList.AddCircleFilled(center, radius + 1.5f * scale, Ui.Color(Theme.Panel), 16);
        drawList.AddCircleFilled(center, radius, Ui.Color(StateColor(state), pulse), 16);
        if (state == ModuleState.Busy)
        {
            var ring = Ui.Time * 1.2f % 1f;
            drawList.AddCircle(center, radius + 5f * ring * scale, Ui.Color(Theme.Accent, (1f - ring) * 0.5f), 16, scale);
        }
    }

    internal static Vector4 StateColor(ModuleState state) => state switch
    {
        ModuleState.Ready => Theme.Good,
        ModuleState.Busy => Theme.Accent,
        ModuleState.Attention => Theme.Warn,
        ModuleState.Error => Theme.Bad,
        _ => Theme.ButtonEdge,
    };

    private void Navigate(string page)
    {
        if (Config.SelectedPage == page)
            return;

        Config.SelectedPage = page;
        Config.Save();
    }

    // ---------------------------------------------------------------- 面板

    private void DrawPanel(Vector2 min, Vector2 size, string page, Module? module, bool scrollable)
    {
        var scale = Ui.Scale;
        var drawList = ImGui.GetWindowDrawList();
        var busy = module is { Enabled: true } && module.Status.State == ModuleState.Busy;
        Ui.CardBackground(drawList, min, min + size, busy);

        ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarSize, 6f * scale);
        ImGui.PushStyleColor(ImGuiCol.ScrollbarBg, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrab, Theme.ButtonEdge);
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrabHovered, Theme.AccentLight);
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrabActive, Theme.Accent);

        ImGui.SetCursorScreenPos(min);
        var flags = ImGuiWindowFlags.NoBackground | (scrollable ? ImGuiWindowFlags.None : ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (ImGui.BeginChild("##panel", size, false, flags))
        {
            // 内容始终按目标宽度排，面板宽度动画时只是被边缘裁掉，不会来回换行。
            Ui.ContentWidth = ContentWidthFor(page) * scale;
            var padding = PanelPadding * scale;
            var top = ImGui.GetCursorScreenPos();
            ImGui.SetCursorScreenPos(top + new Vector2(padding, padding - 2f * scale));
            ImGui.BeginGroup();

            if (module is not null)
                DrawModulePanel(module);
            else
                transition.Draw(page, new Vector2(0f, 12f), page == SettingsPage ? DrawSettings : DrawOverview);

            ImGui.EndGroup();
            heights[page] = ImGui.GetItemRectMax().Y - ImGui.GetWindowPos().Y + ImGui.GetScrollY() + padding;
        }

        ImGui.EndChild();
        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar();
    }

    private void DrawModulePanel(Module module)
    {
        var scale = Ui.Scale;
        var origin = ImGui.GetCursorScreenPos();

        // 标题行：名字、分组；右上角弹出按钮。悬停名字看一句话介绍。
        ImGui.Dummy(new Vector2(Ui.ContentWidth, 26f * scale));
        Ui.Text(origin, Theme.Text, module.Name, 1.15f);
        var nameWidth = Ui.Measure(module.Name, 1.15f).X;
        Ui.Text(origin + new Vector2(nameWidth + 8f * scale, 5f * scale), Theme.Muted, module.Category, 0.78f);
        ImGui.SetCursorScreenPos(origin);
        ImGui.InvisibleButton("##summary", new Vector2(nameWidth, 24f * scale));
        Ui.HoverTip(module.Summary);

        if (module.Enabled && Ui.IconButton("##popout", origin + new Vector2(Ui.ContentWidth - 24f * scale, -3f * scale), Icon.PopOut))
            plugin.SetPoppedOut(module.Id, true);

        Ui.HoverTip("弹出成独立小窗口");
        ImGui.SetCursorScreenPos(origin + new Vector2(0f, 26f * scale));

        if (!module.Enabled)
        {
            Ui.Space(4f);
            Ui.Note(module.Summary);
            Ui.Space(4f);
            Ui.Note("这个模块已关闭，不占用任何 Hook，也不在后台运行。");
            Ui.Space(6f);
            if (Ui.ModuleButton("启用" + module.Name + "##enable", false))
                plugin.SetModuleEnabled(module.Id, true);
            return;
        }

        if (Config.PoppedOut.Contains(module.Id))
        {
            Ui.Space(4f);
            Ui.StatusLine(StateColor(module.Status.State), module.Status.Text, module.Status.State == ModuleState.Busy);
            Ui.Space(4f);
            Ui.Note("这个模块已经弹出成独立的小窗口。");
            Ui.Space(6f);
            if (Ui.ModuleButton("收回到主窗口##dock", false))
                plugin.SetPoppedOut(module.Id, false);
            return;
        }

        DrawModuleBody(module, transition, ref shownModule, ref shownPage);
    }

    /// <summary>模块的标签页和内容，主窗口和弹出窗口共用。</summary>
    internal static void DrawModuleBody(Module module, PageTransition transition, ref string lastModule, ref int lastPage)
    {
        var config = module.PluginConfig;
        var page = Math.Clamp(config.PageOf(module.Id), 0, module.Pages.Count - 1);
        if (module.Pages.Count > 1)
        {
            if (Ui.Tabs("##tabs_" + module.Id, module.Pages, ref page))
            {
                config.ModulePages[module.Id] = page;
                config.Save();
            }

            Ui.Space(4f);
        }

        // 换模块时从下面上来，同一模块换标签时从左右滑进来。
        var enter = lastModule != module.Id ? new Vector2(0f, 12f) : new Vector2(page > lastPage ? 16f : -16f, 0f);
        lastModule = module.Id;
        lastPage = page;

        var shown = page;
        transition.Draw($"{module.Id}:{page}", enter, () => module.DrawPage(shown));
    }

    private void SetPage(Module module, int page)
    {
        Config.ModulePages[module.Id] = Math.Clamp(page, 0, module.Pages.Count - 1);
        Config.Save();
    }

    // ---------------------------------------------------------------- 总览

    private void DrawOverview()
    {
        var scale = Ui.Scale;
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(Ui.ContentWidth, 26f * scale));
        Ui.Text(origin, Theme.Text, "总览", 1.15f);
        var running = plugin.Modules.Count(m => m.Enabled && m.Status.State == ModuleState.Busy);
        var note = running > 0 ? $"{running} 个模块运行中" : $"{plugin.Modules.Count(m => m.Enabled)} / {plugin.Modules.Count} 个模块已启用";
        Ui.Text(origin + new Vector2(Ui.Measure("总览", 1.15f).X + 8f * scale, 5f * scale), Theme.Muted, note, 0.78f);

        Ui.Space(2f);
        var gap = 10f * scale;
        var tileWidth = (Ui.ContentWidth - gap) / 2f;
        var tileHeight = 96f * scale;
        var start = ImGui.GetCursorScreenPos();
        var modules = plugin.Modules;
        for (var i = 0; i < modules.Count; i++)
        {
            var position = start + new Vector2(i % 2 * (tileWidth + gap), i / 2 * (tileHeight + gap));
            DrawTile(modules[i], position, new Vector2(tileWidth, tileHeight), i);
        }

        var rows = (modules.Count + 1) / 2;
        ImGui.SetCursorScreenPos(start);
        ImGui.Dummy(new Vector2(Ui.ContentWidth, rows * tileHeight + (rows - 1) * gap));

        Ui.Section("提示");
        Ui.Note("点卡片打开模块；模块面板右上角可以弹出成独立小窗口。");
        Ui.Note($"命令：{Plugin.CommandName} help 查看全部，{Plugin.CommandName} <模块> … 直接操作模块。");
    }

    /// <summary>总览里的模块卡片：图标、分组、名字、状态。悬停时底色加深、描一圈粉边，运行中底部有一道流光。</summary>
    private void DrawTile(Module module, Vector2 position, Vector2 size, int index)
    {
        var scale = Ui.Scale;
        var drawList = ImGui.GetWindowDrawList();
        ImGui.SetCursorScreenPos(position);
        if (ImGui.InvisibleButton("##tile_" + module.Id, size) && module.ComingSoon is null)
            Navigate(module.Id);

        var hovered = ImGui.IsItemHovered();
        var hover = Ui.Animate(ImGui.GetID("##tileHover_" + module.Id), hovered ? 1f : 0f, 14f);
        var status = module.Enabled ? module.Status : new ModuleStatus(ModuleState.Off, module.ComingSoon ?? "已关闭");
        var dim = module.Enabled ? 1f : 0.5f;

        // 卡片固定在格子里，只依次淡入，不位移。
        var alpha = Ui.EaseOut(Math.Clamp(appear * 2f - index * 0.12f, 0f, 1f));
        var min = position;
        var max = min + size;

        drawList.AddRectFilled(min, max, Ui.Color(Ui.Mix(Theme.Button, Theme.ButtonHover, hover * 0.6f), 0.75f * alpha), 10f * scale);
        if (hover > 0.01f)
            drawList.AddRect(min, max, Ui.Color(Theme.AccentLight, hover * alpha), 10f * scale, ImDrawFlags.None, 1.5f * scale);

        Ui.Glyph(drawList, min + new Vector2(22f * scale, 22f * scale), module.Glyph, hover * 0.7f + (status.State == ModuleState.Busy ? 0.3f : 0f), 26f, dim * alpha);
        Ui.Text(min + new Vector2(42f * scale, 14f * scale), Theme.Muted, Ui.Fit(module.Category, size.X - 60f * scale, 0.75f), 0.75f, alpha);
        if (module.Enabled)
            DrawStateDot(drawList, new Vector2(max.X - 14f * scale, min.Y + 16f * scale), status.State, false);

        Ui.Text(min + new Vector2(12f * scale, 44f * scale), Ui.Mix(Theme.Text, Theme.Muted, 1f - dim), Ui.Fit(module.Name, size.X - 24f * scale, 1.02f), 1.02f, alpha);
        var statusColor = status.State is ModuleState.Busy or ModuleState.Attention or ModuleState.Error ? StateColor(status.State) : Theme.Muted;
        Ui.Text(min + new Vector2(12f * scale, 68f * scale), statusColor, Ui.Fit(status.Text, size.X - 24f * scale, 0.8f), 0.8f, alpha);

        if (status.State == ModuleState.Busy)
        {
            var barMin = new Vector2(min.X + 12f * scale, max.Y - 7f * scale);
            var barWidth = size.X - 24f * scale;
            drawList.AddRectFilled(barMin, barMin + new Vector2(barWidth, 3f * scale), Ui.Color(Theme.AccentLight, 0.4f), 2f * scale);
            var head = Ui.Time * 0.8f % 1f;
            var x0 = barMin.X + barWidth * Math.Max(0f, head - 0.3f);
            var x1 = barMin.X + barWidth * head;
            drawList.AddRectFilled(new Vector2(x0, barMin.Y), new Vector2(x1, barMin.Y + 3f * scale), Ui.Color(Theme.Accent), 2f * scale);
        }

        if (hovered)
            Ui.Tooltip(module.Summary);
    }

    // ---------------------------------------------------------------- 设置

    private void DrawSettings()
    {
        var scale = Ui.Scale;
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(Ui.ContentWidth, 26f * scale));
        Ui.Text(origin, Theme.Text, "设置", 1.15f);

        Ui.Section("模块", first: true);
        foreach (var module in plugin.Modules.Where(m => m.ComingSoon is null))
        {
            var enabled = Config.IsEnabled(module.Id);
            if (Ui.Toggle($"{module.Name}##module_{module.Id}", ref enabled))
                plugin.SetModuleEnabled(module.Id, enabled);

            Ui.HoverTip($"{module.Summary}\n关掉后它的 Hook、后台逻辑和游戏界面标注都会卸掉。");
        }

        Ui.Section("界面");
        var notifications = Config.Notifications;
        if (Ui.Toggle("跑完或需要处理时弹通知", ref notifications))
        {
            Config.Notifications = notifications;
            Config.Save();
        }

        var compact = Config.CompactSidebar;
        if (Ui.Toggle("侧栏只显示图标", ref compact))
        {
            Config.CompactSidebar = compact;
            Config.Save();
        }

        if (Config.PoppedOut.Count > 0)
        {
            Ui.Space(2f);
            if (Ui.ModuleButton("收回所有弹出的小窗口##dockAll", false, height: 28f))
            {
                foreach (var id in Config.PoppedOut.ToList())
                    plugin.SetPoppedOut(id, false);
            }
        }

        Ui.Section("关于");
        Ui.KeyValue("版本", plugin.Version);
        Ui.KeyValue("命令", $"{Plugin.CommandName}、{Plugin.AliasName}");
        if (plugin.ImportedLegacyConfig)
            Ui.Note("已从旧插件 SaucerSprint（金碟速通）导入设置。", Theme.Good);
    }

    // ---------------------------------------------------------------- 其他

    /// <summary>
    /// 只在窗口打开时检查一次：上次关窗时停在屏幕外面的话，直接放回屏幕里。
    /// 平时窗口停在你拖到的位置，不会自己移动。
    /// </summary>
    private void ClampToScreen()
    {
        var viewport = ImGui.GetMainViewport();
        if (ImGui.GetWindowViewport().ID != viewport.ID)
            return;

        var position = ImGui.GetWindowPos();
        var limit = viewport.Pos + viewport.Size - ImGui.GetWindowSize();
        var wanted = new Vector2(
            Math.Max(viewport.Pos.X, Math.Min(position.X, limit.X)),
            Math.Max(viewport.Pos.Y, Math.Min(position.Y, limit.Y)));
        if (wanted != position)
            nudgeTo = wanted;
    }

    private sealed record SidebarEntry(string Key, string Label, Module? Module, Icon? Icon, bool Header);
}
