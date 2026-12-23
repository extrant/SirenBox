using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using SirenBox.Core;

namespace SirenBox.Windows;

/// <summary>
/// 弹出成独立小窗口的模块：一张卡片，顶上是图标、名字、状态和收回 / 关闭按钮，下面是模块的标签页和内容。
/// </summary>
public sealed class ModuleWindow : Window
{
    private const float Padding = 14f;

    private readonly Plugin plugin;
    private readonly Module module;
    private readonly PageTransition transition = new();
    private string lastModule = string.Empty;
    private int lastPage;
    private float contentHeight = 240f;
    private float appear;

    public ModuleWindow(Plugin plugin, Module module)
        : base($"SirenBox · {module.Name}##sirenbox_pop_{module.Id}")
    {
        this.plugin = plugin;
        this.module = module;

        // Esc 不关窗口，只能点关闭按钮或用命令关。
        RespectCloseHotkey = false;
        Flags = ImGuiWindowFlags.NoTitleBar
              | ImGuiWindowFlags.NoBackground
              | ImGuiWindowFlags.AlwaysAutoResize
              | ImGuiWindowFlags.NoScrollbar
              | ImGuiWindowFlags.NoScrollWithMouse
              | ImGuiWindowFlags.NoCollapse;
    }

    public string ModuleId => module.Id;

    public override void OnOpen() => appear = 0f;

    /// <summary>弹出时贴在主窗口右边（放不下就贴左边），之后停在你拖到的位置。</summary>
    public void AnchorNextTo(Vector2 mainPosition, Vector2 mainSize)
    {
        var scale = Ui.Scale;
        var width = (module.PanelWidth + Padding * 2f) * scale + 16f * scale;
        var viewport = ImGui.GetMainViewport();
        var right = mainPosition.X + mainSize.X + 4f * scale;
        var x = right + width <= viewport.Pos.X + viewport.Size.X ? right : Math.Max(viewport.Pos.X, mainPosition.X - width - 4f * scale);
        Position = new Vector2(x, mainPosition.Y + (BarHeightOffset * scale));
        PositionCondition = ImGuiCond.Always;
        anchorPending = true;
    }

    private const float BarHeightOffset = 42f;

    private bool anchorPending;

    public override void PreDraw()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f, 8f) * Ui.Scale);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0f, 6f) * Ui.Scale);
    }

    public override void PostDraw()
    {
        ImGui.PopStyleVar(2);

        // 位置只在弹出那一帧设一次，之后交给玩家拖。
        if (anchorPending)
        {
            anchorPending = false;
            Position = null;
        }
    }

    public override void Draw()
    {
        var scale = Ui.Scale;
        appear = Math.Min(1f, appear + ImGui.GetIO().DeltaTime / 0.35f);
        Ui.Alpha = Ui.EaseOut(appear);

        var width = (module.PanelWidth + Padding * 2f) * scale;
        var height = Ui.Animate(ImGui.GetID("##popHeight"), contentHeight, 18f);
        var origin = ImGui.GetCursorScreenPos();
        var status = module.Status;
        Ui.CardBackground(ImGui.GetWindowDrawList(), origin, origin + new Vector2(width, height), status.State == ModuleState.Busy);

        ImGui.SetCursorScreenPos(origin);
        if (ImGui.BeginChild("##pop", new Vector2(width, height), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoBackground))
        {
            Ui.ContentWidth = module.PanelWidth * scale;
            var padding = Padding * scale;
            var top = origin + new Vector2(padding, padding - 2f * scale);
            ImGui.SetCursorScreenPos(top);
            ImGui.BeginGroup();
            DrawHeader(top, status);
            MainWindow.DrawModuleBody(module, transition, ref lastModule, ref lastPage);
            ImGui.EndGroup();
            contentHeight = ImGui.GetItemRectMax().Y - origin.Y + padding;
        }

        ImGui.EndChild();
        ImGui.SetCursorScreenPos(origin);
        ImGui.Dummy(new Vector2(width, height));
        Ui.Alpha = 1f;
    }

    private void DrawHeader(Vector2 origin, ModuleStatus status)
    {
        var scale = Ui.Scale;
        var drawList = ImGui.GetWindowDrawList();
        ImGui.Dummy(new Vector2(Ui.ContentWidth, 28f * scale));

        Ui.Glyph(drawList, origin + new Vector2(11f * scale, 12f * scale), module.Glyph, status.State == ModuleState.Busy ? 1f : 0.35f, 22f);
        Ui.Text(origin + new Vector2(30f * scale, 3f * scale), Theme.Text, module.Name, 1.05f);

        if (Ui.IconButton("##dock", origin + new Vector2(Ui.ContentWidth - 52f * scale, -1f * scale), Icon.DockIn))
        {
            plugin.SetPoppedOut(module.Id, false);
            plugin.Shell.Show(module.Id);
        }

        Ui.HoverTip("收回到主窗口");

        if (Ui.IconButton("##closePop", origin + new Vector2(Ui.ContentWidth - 24f * scale, -1f * scale), Icon.Close))
            plugin.SetPoppedOut(module.Id, false);

        Ui.HoverTip("关闭小窗口");

        ImGui.SetCursorScreenPos(origin + new Vector2(0f, 30f * scale));
        Ui.StatusLine(MainWindow.StateColor(status.State), status.Text, status.State is ModuleState.Busy or ModuleState.Attention);
        Ui.Space(2f);
    }
}
