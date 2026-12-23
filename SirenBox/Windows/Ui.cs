using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility;

namespace SirenBox.Windows;

/// <summary>配色。浅色面板 + 粉色强调。</summary>
internal static class Theme
{
    public static readonly Vector4 Panel = Rgb(0xF2F0F4);
    public static readonly Vector4 Shadow = Rgb(0x1A1620, 0.22f);
    public static readonly Vector4 Button = Rgb(0xE3E1E6);
    public static readonly Vector4 ButtonHover = Rgb(0xD7D4DB);
    public static readonly Vector4 ButtonEdge = Rgb(0xCAC7CF);
    public static readonly Vector4 Accent = Rgb(0xFF5F8F);
    public static readonly Vector4 AccentDeep = Rgb(0xDF4478);
    public static readonly Vector4 AccentLight = Rgb(0xFFA9C4);
    public static readonly Vector4 Text = Rgb(0x4B4852);
    public static readonly Vector4 Muted = Rgb(0x8E8A96);
    public static readonly Vector4 OnAccent = Rgb(0xFFFFFF);
    public static readonly Vector4 Good = Rgb(0x1FA985);
    public static readonly Vector4 Warn = Rgb(0xF29D1D);
    public static readonly Vector4 Bad = Rgb(0xE5484D);
    public static readonly Vector4 Far = Rgb(0x8A9DBD);

    public static Vector4 Rgb(uint hex, float alpha = 1f) =>
        new(((hex >> 16) & 0xFF) / 255f, ((hex >> 8) & 0xFF) / 255f, (hex & 0xFF) / 255f, alpha);
}

internal enum Icon
{
    Close,
    ChevronLeft,
    ChevronRight,
    ChevronUp,
    ChevronDown,
    Grid,
    Gear,
    PopOut,
    DockIn,
    Menu,
}

/// <summary>大号数字用的字体。默认字体直接放大会发虚，所以单独按像素大小建。</summary>
internal static class Fonts
{
    public static IFontHandle Large { get; private set; } = null!;

    public static IFontHandle Medium { get; private set; } = null!;

    public static void Init()
    {
        var atlas = Plugin.PluginInterface.UiBuilder.FontAtlas;
        Large = atlas.NewDelegateFontHandle(e => e.OnPreBuild(toolkit => toolkit.AddDalamudDefaultFont(30f)));
        Medium = atlas.NewDelegateFontHandle(e => e.OnPreBuild(toolkit => toolkit.AddDalamudDefaultFont(20f)));
    }

    public static void Dispose()
    {
        Large?.Dispose();
        Medium?.Dispose();
    }
}

/// <summary>
/// 自绘控件和动画。所有控件都是"占位用 InvisibleButton + 自己往 DrawList 上画"，
/// 动画值按控件 ID 存着，每帧朝目标值指数逼近。
/// </summary>
internal static class Ui
{
    private static readonly Dictionary<uint, float> Animations = [];

    /// <summary>整体透明度，窗口淡入用。所有颜色都会乘上它。</summary>
    public static float Alpha { get; set; } = 1f;

    /// <summary>当前面板内容区的宽度。</summary>
    public static float ContentWidth { get; set; }

    public static float Scale => ImGuiHelpers.GlobalScale;

    public static float Padding => 12f * Scale;

    public static float Time => (float)ImGui.GetTime();

    public static uint Color(Vector4 color, float alpha = 1f) =>
        ImGui.ColorConvertFloat4ToU32(color with { W = color.W * alpha * Alpha });

    public static Vector4 Mix(Vector4 from, Vector4 to, float t) => Vector4.Lerp(from, to, Math.Clamp(t, 0f, 1f));

    public static float EaseOut(float t)
    {
        t = 1f - Math.Clamp(t, 0f, 1f);
        return 1f - t * t * t;
    }

    /// <summary>让某个值平滑地追向目标。speed 越大追得越快。</summary>
    public static float Animate(uint id, float target, float speed = 12f)
    {
        if (!Animations.TryGetValue(id, out var value))
        {
            Animations[id] = target;
            return target;
        }

        value += (target - value) * (1f - MathF.Exp(-speed * ImGui.GetIO().DeltaTime));
        if (MathF.Abs(target - value) < 0.0005f)
            value = target;

        Animations[id] = value;
        return value;
    }

    public static Vector2 Measure(string text, float scale = 1f) => ImGui.CalcTextSize(text) * scale;

    public static void Text(Vector2 position, Vector4 color, string text, float scale = 1f, float alpha = 1f) =>
        ImGui.GetWindowDrawList().AddText(ImGui.GetFont(), ImGui.GetFontSize() * scale, position, Color(color, alpha), text);

    public static void TextCentered(Vector2 center, Vector4 color, string text, float scale = 1f, float alpha = 1f) =>
        Text(center - Measure(text, scale) / 2f, color, text, scale, alpha);

    // ---------------------------------------------------------------- 卡片底板

    /// <summary>画一张卡片的底：阴影、底板、顶部粉色条。</summary>
    /// <param name="busy">为 true 时粉色条上会有一道流光。</param>
    /// <param name="lit">0~1，悬停时把底板提亮一点。</param>
    public static void CardBackground(ImDrawListPtr drawList, Vector2 min, Vector2 max, bool busy = false, float lit = 0f)
    {
        var panelWidth = max.X - min.X;
        var rounding = 5f * Scale;
        var strip = 4f * Scale;

        for (var i = 3; i >= 1; i--)
        {
            var spread = new Vector2(i * 2f * Scale);
            drawList.AddRectFilled(min - spread + new Vector2(0f, 3f * Scale), max + spread + new Vector2(0f, 3f * Scale), Color(Theme.Shadow, 0.28f / i), rounding + spread.X);
        }

        drawList.AddRectFilled(min, max, Color(Mix(Theme.Panel, Theme.OnAccent, lit * 0.7f)), rounding);
        drawList.AddRectFilled(min, new Vector2(max.X, min.Y + strip), Color(Theme.Accent), rounding, ImDrawFlags.RoundCornersTop);

        if (busy)
        {
            // 流光：一段更亮的色块从左扫到右。
            var sweep = panelWidth * 0.35f;
            var x = min.X - sweep + (panelWidth + sweep) * (Time * 0.7f % 1f);
            drawList.PushClipRect(min, new Vector2(max.X, min.Y + strip), true);
            drawList.AddRectFilledMultiColor(
                new Vector2(x, min.Y),
                new Vector2(x + sweep, min.Y + strip),
                Color(Theme.AccentLight, 0f),
                Color(Theme.OnAccent, 0.85f),
                Color(Theme.OnAccent, 0.85f),
                Color(Theme.AccentLight, 0f));
            drawList.PopClipRect();
        }
    }

    // ---------------------------------------------------------------- 控件

    /// <summary>
    /// 模块按钮。选中时粉色从中间向两侧铺开，按下时整体下沉。
    /// </summary>
    public static bool ModuleButton(string label, bool active, bool enabled = true, float height = 34f)
    {
        var size = new Vector2(ContentWidth, height * Scale);
        var position = ImGui.GetCursorScreenPos();
        var id = ImGui.GetID(label);
        var clicked = ImGui.InvisibleButton(label, size) && enabled;
        var hover = Animate(id, enabled && ImGui.IsItemHovered() ? 1f : 0f, 16f);
        var press = Animate(id ^ 0x51ED270Bu, enabled && ImGui.IsItemActive() ? 1f : 0f, 34f);
        var on = EaseOut(Animate(id ^ 0x9E3779B9u, active ? 1f : 0f, 9f));
        var fade = enabled ? 1f : 0.45f;

        var edge = 3f * Scale;
        var sink = press * (edge - Scale);
        var bodyMin = position + new Vector2(0f, sink);
        var bodyMax = position + new Vector2(size.X, size.Y - edge + sink);
        var drawList = ImGui.GetWindowDrawList();

        drawList.AddRectFilled(new Vector2(position.X, bodyMax.Y), position + size, Color(Mix(Theme.ButtonEdge, Theme.AccentDeep, on), fade));
        drawList.AddRectFilled(bodyMin, bodyMax, Color(Mix(Theme.Button, Theme.ButtonHover, hover), fade));

        if (on > 0.001f)
        {
            var half = size.X * 0.5f * on;
            var centerX = position.X + size.X * 0.5f;
            var fill = Mix(Theme.Accent, Theme.AccentLight, hover * 0.25f);
            drawList.AddRectFilled(new Vector2(centerX - half, bodyMin.Y), new Vector2(centerX + half, bodyMax.Y), Color(fill, fade));
        }

        var visibleLabel = label.Split("##")[0];
        TextCentered((bodyMin + bodyMax) / 2f, Mix(Theme.Text, Theme.OnAccent, on), visibleLabel, 1f, fade);
        return clicked;
    }

    /// <summary>
    /// 滑条：上面一行是名字和数值，下面是细轨道。可拖动，悬停时滚轮微调。
    /// </summary>
    public static bool Slider(string label, ref int value, int min, int max, int step, Func<int, string> format, bool enabled = true)
    {
        var size = new Vector2(ContentWidth, 34f * Scale);
        var position = ImGui.GetCursorScreenPos();
        var id = ImGui.GetID(label);
        ImGui.InvisibleButton(label, size);
        var hovered = enabled && ImGui.IsItemHovered();
        var active = enabled && ImGui.IsItemActive();
        var io = ImGui.GetIO();
        var changed = false;

        if (active)
        {
            var t = Math.Clamp((io.MousePos.X - position.X) / size.X, 0f, 1f);
            var snapped = min + (int)MathF.Round(t * (max - min) / step) * step;
            changed = Set(ref value, Math.Clamp(snapped, min, max));
        }
        else if (hovered && io.MouseWheel != 0f)
        {
            changed = Set(ref value, Math.Clamp(value + Math.Sign(io.MouseWheel) * step, min, max));
        }

        var fade = enabled ? 1f : 0.45f;
        var hover = Animate(id, hovered || active ? 1f : 0f, 16f);
        var fraction = Animate(id ^ 0x7F4A7C15u, (float)(value - min) / Math.Max(1, max - min), 18f);
        var small = 0.88f;

        Text(position, Theme.Text, label.Split("##")[0], small, fade);
        var valueText = format(value);
        Text(position + new Vector2(size.X - Measure(valueText, small).X, 0f), Mix(Theme.Muted, Theme.Accent, hover), valueText, small, fade);

        var trackHeight = (6f + 2f * hover) * Scale;
        var trackCenter = position.Y + size.Y - 8f * Scale;
        var trackMin = new Vector2(position.X, trackCenter - trackHeight / 2f);
        var trackMax = new Vector2(position.X + size.X, trackCenter + trackHeight / 2f);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(trackMin, trackMax, Color(Theme.Button, fade), trackHeight / 2f);
        if (fraction > 0.001f)
            drawList.AddRectFilled(trackMin, new Vector2(position.X + Math.Max(trackHeight, size.X * fraction), trackMax.Y), Color(Theme.Accent, fade), trackHeight / 2f);

        if (hover > 0.01f)
            drawList.AddCircleFilled(new Vector2(position.X + size.X * fraction, trackCenter), 6f * Scale * hover, Color(Theme.AccentDeep, fade));

        return changed;
    }

    /// <summary>圆点开关。打开时粉色圆点弹出来。</summary>
    public static bool Toggle(string label, ref bool value, bool enabled = true)
    {
        var size = new Vector2(ContentWidth, 26f * Scale);
        var position = ImGui.GetCursorScreenPos();
        var id = ImGui.GetID(label);
        var clicked = ImGui.InvisibleButton(label, size) && enabled;
        if (clicked)
            value = !value;

        var fade = enabled ? 1f : 0.45f;
        var hover = Animate(id, enabled && ImGui.IsItemHovered() ? 1f : 0f, 16f);
        var on = Animate(id ^ 0x9E3779B9u, value ? 1f : 0f, 14f);
        var radius = 8f * Scale;
        var center = position + new Vector2(radius + Scale, size.Y / 2f);
        var drawList = ImGui.GetWindowDrawList();

        drawList.AddCircleFilled(center, radius, Color(Mix(Theme.Button, Theme.ButtonHover, hover), fade), 24);
        drawList.AddCircle(center, radius, Color(Mix(Theme.ButtonEdge, Theme.Accent, on), fade), 24, 1.5f * Scale);
        if (on > 0.01f)
        {
            // 稍微冲过头再回来，看起来像弹出来的。
            var pop = on + 0.25f * MathF.Sin(on * MathF.PI);
            drawList.AddCircleFilled(center, (radius - 2.5f * Scale) * pop, Color(Theme.Accent, fade), 24);
        }

        var visibleLabel = label.Split("##")[0];
        var textSize = Measure(visibleLabel, 0.94f);
        Text(new Vector2(center.X + radius + 9f * Scale, position.Y + (size.Y - textSize.Y) / 2f), Mix(Theme.Muted, Theme.Text, 0.55f + 0.45f * on), visibleLabel, 0.94f, fade);
        return clicked;
    }

    /// <summary>分段选择。选中的底色块会滑到新位置。</summary>
    public static bool Segmented(string id, IReadOnlyList<string> options, ref int index, bool enabled = true)
    {
        var size = new Vector2(ContentWidth, 30f * Scale);
        var position = ImGui.GetCursorScreenPos();
        var key = ImGui.GetID(id);
        ImGui.InvisibleButton(id, size);
        var cell = size.X / options.Count;
        var changed = false;

        if (enabled && ImGui.IsItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            var picked = Math.Clamp((int)((ImGui.GetIO().MousePos.X - position.X) / cell), 0, options.Count - 1);
            changed = Set(ref index, picked);
        }

        var fade = enabled ? 1f : 0.45f;
        var slide = Animate(key, index, 16f);
        var edge = 3f * Scale;
        var drawList = ImGui.GetWindowDrawList();

        drawList.AddRectFilled(position, position + size, Color(Theme.Button, fade));
        drawList.AddRectFilled(new Vector2(position.X, position.Y + size.Y - edge), position + size, Color(Theme.ButtonEdge, fade));
        var thumbMin = new Vector2(position.X + slide * cell, position.Y);
        drawList.AddRectFilled(thumbMin, thumbMin + new Vector2(cell, size.Y - edge), Color(Theme.Accent, fade));
        drawList.AddRectFilled(thumbMin + new Vector2(0f, size.Y - edge), thumbMin + new Vector2(cell, size.Y), Color(Theme.AccentDeep, fade));

        for (var i = 0; i < options.Count; i++)
        {
            var near = 1f - Math.Clamp(MathF.Abs(slide - i), 0f, 1f);
            var center = position + new Vector2(cell * (i + 0.5f), (size.Y - edge) / 2f);
            TextCentered(center, Mix(Theme.Text, Theme.OnAccent, near), options[i], 0.94f, fade);
        }

        return changed;
    }

    /// <summary>一行小号灰字，自动换行。</summary>
    public static void Note(string text, Vector4? color = null)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, (color ?? Theme.Muted) with { W = Alpha });
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ContentWidth);
        ImGui.SetWindowFontScale(0.88f);
        ImGui.TextUnformatted(text);
        ImGui.SetWindowFontScale(1f);
        ImGui.PopTextWrapPos();
        ImGui.PopStyleColor();
    }

    public static void Space(float height) => ImGui.Dummy(new Vector2(ContentWidth, height * Scale));

    /// <summary>分组小标题：一行小字，右边拖一条细线。各组之间的间距都由它统一给。</summary>
    public static void Section(string label, bool first = false)
    {
        if (!first)
            ImGui.Dummy(new Vector2(ContentWidth, 4f * Scale));

        var position = ImGui.GetCursorScreenPos();
        var height = 16f * Scale;
        ImGui.Dummy(new Vector2(ContentWidth, height));
        Text(position, Theme.Muted, label, 0.8f);

        var x = position.X + Measure(label, 0.8f).X + 8f * Scale;
        var y = position.Y + height / 2f;
        ImGui.GetWindowDrawList().AddLine(new Vector2(x, y), new Vector2(position.X + ContentWidth, y), Color(Theme.ButtonEdge), Scale);
    }

    /// <summary>
    /// 圆形图标按钮，放在指定的屏幕坐标上，不占排版位置。悬停时铺一个粉色圆底。
    /// </summary>
    public static bool IconButton(string id, Vector2 position, Icon icon, bool enabled = true, float size = 26f)
    {
        var extent = new Vector2(size * Scale);
        var restore = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(position);
        var clicked = ImGui.InvisibleButton(id, extent) && enabled;
        var hover = Animate(ImGui.GetID(id), enabled && ImGui.IsItemHovered() ? 1f : 0f, 16f);
        ImGui.SetCursorScreenPos(restore);

        var center = position + extent / 2f;
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddCircleFilled(center, extent.X / 2f, Color(Theme.Accent, hover), 20);
        DrawIcon(drawList, center, icon, Color(Mix(Theme.Muted, Theme.OnAccent, hover), enabled ? 1f : 0.35f));
        return clicked;
    }

    public static void DrawIcon(ImDrawListPtr drawList, Vector2 center, Icon icon, uint color, float size = 4.5f)
    {
        var arm = size * Scale;
        var thickness = 1.8f * Scale;
        switch (icon)
        {
            case Icon.Close:
                drawList.AddLine(center - new Vector2(arm), center + new Vector2(arm), color, thickness);
                drawList.AddLine(center + new Vector2(-arm, arm), center + new Vector2(arm, -arm), color, thickness);
                return;

            case Icon.Grid:
            {
                // 2×2 小方块。
                var cell = arm * 0.8f;
                var gap = arm * 0.35f;
                for (var i = 0; i < 4; i++)
                {
                    var min = center + new Vector2(i % 2 == 0 ? -gap - cell : gap, i < 2 ? -gap - cell : gap);
                    drawList.AddRectFilled(min, min + new Vector2(cell), color, 1.5f * Scale);
                }

                return;
            }

            case Icon.Gear:
            {
                drawList.AddCircle(center, arm * 0.62f, color, 16, thickness);
                for (var i = 0; i < 6; i++)
                {
                    var angle = i * MathF.PI / 3f;
                    var spoke = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                    drawList.AddLine(center + spoke * arm * 0.85f, center + spoke * arm * 1.25f, color, thickness * 1.3f);
                }

                return;
            }

            case Icon.PopOut:
            case Icon.DockIn:
            {
                // 一个缺了右上角的方框，加一支斜箭头：弹出朝外，收回朝里。
                var box = arm * 0.95f;
                var tl = center - new Vector2(box);
                var br = center + new Vector2(box);
                drawList.AddLine(new Vector2(center.X - box * 0.1f, tl.Y), tl, color, thickness);
                drawList.AddLine(tl, new Vector2(tl.X, br.Y), color, thickness);
                drawList.AddLine(new Vector2(tl.X, br.Y), br, color, thickness);
                drawList.AddLine(br, new Vector2(br.X, center.Y + box * 0.1f), color, thickness);

                var outer = center + new Vector2(box * 1.15f, -box * 1.15f);
                var inner = center + new Vector2(box * 0.05f, -box * 0.05f);
                var (from, to) = icon == Icon.PopOut ? (inner, outer) : (outer, inner);
                drawList.AddLine(from, to, color, thickness);
                // 箭头头部：从尖端沿横、竖两个方向各收回一段。
                var back = new Vector2(MathF.Sign(from.X - to.X), MathF.Sign(from.Y - to.Y)) * arm * 0.7f;
                drawList.AddLine(to, to + new Vector2(back.X, 0f), color, thickness);
                drawList.AddLine(to, to + new Vector2(0f, back.Y), color, thickness);
                return;
            }

            case Icon.Menu:
                for (var i = -1; i <= 1; i++)
                    drawList.AddLine(center + new Vector2(-arm, i * arm * 0.75f), center + new Vector2(arm, i * arm * 0.75f), color, thickness);
                return;
        }

        // 箭头：尖端朝 direction，两条边各往回收半个身位。
        var direction = icon switch
        {
            Icon.ChevronLeft => new Vector2(-1f, 0f),
            Icon.ChevronRight => new Vector2(1f, 0f),
            Icon.ChevronUp => new Vector2(0f, -1f),
            _ => new Vector2(0f, 1f),
        };
        var across = new Vector2(-direction.Y, direction.X);
        var tip = center + direction * arm * 0.5f;
        drawList.AddLine(tip, tip - direction * arm + across * arm, color, thickness);
        drawList.AddLine(tip, tip - direction * arm - across * arm, color, thickness);
    }

    // ---------------------------------------------------------------- 各模块共用的小件

    /// <summary>提示框用 Dalamud 默认样式，先把窗口级的间距改动撤掉，免得行距被压扁。</summary>
    public static void Tooltip(string text)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 4f) * Scale);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f, 8f) * Scale);
        ImGui.SetTooltip(text);
        ImGui.PopStyleVar(2);
    }

    /// <summary>上一个控件悬停时显示提示。</summary>
    public static void HoverTip(string text)
    {
        if (ImGui.IsItemHovered())
            Tooltip(text);
    }

    /// <summary>文字太长时截断并加省略号。</summary>
    public static string Fit(string text, float width, float fontScale = 1f)
    {
        if (Measure(text, fontScale).X <= width)
            return text;

        for (var length = text.Length - 1; length > 0; length--)
        {
            var candidate = text[..length] + "…";
            if (Measure(candidate, fontScale).X <= width)
                return candidate;
        }

        return "…";
    }

    /// <summary>一行状态：左边圆点（active 时闪），右边一句话；太长就缩小字号保证只占一行。</summary>
    public static void StatusLine(Vector4 color, string text, bool active = false)
    {
        var position = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(ContentWidth, 18f * Scale));
        var dot = 4f * Scale;
        var blink = active ? 0.6f + 0.4f * MathF.Sin(Time * 6f) : 1f;
        ImGui.GetWindowDrawList().AddCircleFilled(position + new Vector2(dot, 9f * Scale), dot, Color(color, blink), 16);

        var available = ContentWidth - dot * 2f - 7f * Scale;
        var size = Math.Min(0.88f, 0.88f * available / Math.Max(1f, Measure(text, 0.88f).X));
        size = Math.Max(size, 0.7f);
        Text(position + new Vector2(dot * 2f + 7f * Scale, (0.88f - size) * ImGui.GetFontSize() / 2f), Theme.Text, Fit(text, available, size), size);
    }

    /// <summary>"名字 …… 值"的一行，值靠右。</summary>
    public static void KeyValue(string label, string value, Vector4? valueColor = null)
    {
        var position = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(ContentWidth, 18f * Scale));
        var valueWidth = Measure(value, 0.85f).X;
        Text(position + new Vector2(0f, 1f * Scale), Theme.Muted, Fit(label, ContentWidth - valueWidth - 10f * Scale, 0.85f), 0.85f);
        Text(position + new Vector2(ContentWidth - valueWidth, 1f * Scale), valueColor ?? Theme.Text, value, 0.85f);
    }

    /// <summary>依赖插件的一行：圆点 + 名字，右边写是否启用。</summary>
    public static void Dependency(string label, bool loaded, bool required)
    {
        var position = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(ContentWidth, 18f * Scale));
        var color = loaded ? Theme.Good : required ? Theme.Bad : Theme.Muted;
        var dot = 3.5f * Scale;
        ImGui.GetWindowDrawList().AddCircleFilled(position + new Vector2(dot, 9f * Scale), dot, Color(color), 12);
        Text(position + new Vector2(dot * 2f + 7f * Scale, 1f * Scale), Theme.Text, label, 0.85f);
        var state = loaded ? "已启用" : required ? "未启用（必需）" : "未启用（可选）";
        Text(position + new Vector2(ContentWidth - Measure(state, 0.8f).X, 2f * Scale), color, state, 0.8f);
    }

    /// <summary>用数字字体画一段文字，超出 maxWidth 就等比缩小。</summary>
    public static void Number(bool large, Vector2 position, Vector4 color, string text, float maxWidth, bool centered = false)
    {
        var font = large ? Fonts.Large : Fonts.Medium;
        if (font is null || !font.Available)
        {
            Render(large ? 1.4f : 1.05f);
            return;
        }

        using (font.Push())
            Render(1f);

        void Render(float baseScale)
        {
            var size = Measure(text, baseScale);
            var fit = size.X > maxWidth ? baseScale * maxWidth / size.X : baseScale;
            if (centered)
                TextCentered(position, color, text, fit);
            else
                Text(position + new Vector2(0f, size.Y * (1f - fit / baseScale) / 2f), color, text, fit);
        }
    }

    public static string Compact(double value) => Math.Abs(value) switch
    {
        // 往零的方向截断，9,999,999 显示 9.99M 而不是四舍五入成 10.00M。
        >= 1_000_000 => $"{Math.Truncate(value / 10_000d) / 100d:0.00}M",
        >= 10_000 => $"{Math.Truncate(value / 100d) / 10d:0.0}k",
        _ => $"{value:N0}",
    };

    public static void Arc(ImDrawListPtr drawList, Vector2 center, float radius, float from, float to, Vector4 color, float thickness, float alpha = 1f)
    {
        if (to - from < 0.001f)
            return;

        drawList.PathArcTo(center, radius, from, to, 64);
        drawList.PathStroke(Color(color, alpha), ImDrawFlags.None, thickness);
    }

    /// <summary>模块的小图标：圆角方块里一个字。tint 控制底色从灰到粉。</summary>
    public static void Glyph(ImDrawListPtr drawList, Vector2 center, string glyph, float tint, float size = 26f, float alpha = 1f)
    {
        var half = new Vector2(size * Scale / 2f);
        var edge = 2.5f * Scale;
        drawList.AddRectFilled(center - half + new Vector2(0f, edge), center + half + new Vector2(0f, edge), Color(Mix(Theme.ButtonEdge, Theme.AccentDeep, tint), alpha), 7f * Scale);
        drawList.AddRectFilled(center - half, center + half, Color(Mix(Theme.Button, Theme.Accent, tint), alpha), 7f * Scale);
        TextCentered(center, Mix(Theme.Text, Theme.OnAccent, tint), glyph, size / 26f * 0.98f, alpha);
    }

    /// <summary>
    /// 一排文字标签页，下面一条粉色下划线会滑到选中的那一页。返回 true 表示换页了。
    /// </summary>
    public static bool Tabs(string id, IReadOnlyList<string> pages, ref int index)
    {
        var height = 28f * Scale;
        var position = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();
        var changed = false;

        // 每页的宽度按文字宽度分配，剩余的平均摊。
        Span<float> widths = stackalloc float[pages.Count];
        var textTotal = 0f;
        for (var i = 0; i < pages.Count; i++)
        {
            widths[i] = Measure(pages[i], 0.94f).X;
            textTotal += widths[i];
        }

        var extra = Math.Max(0f, ContentWidth - textTotal) / pages.Count;
        var x = position.X;
        var selectedX = 0f;
        var selectedWidth = 0f;
        for (var i = 0; i < pages.Count; i++)
        {
            var width = widths[i] + extra;
            ImGui.SetCursorScreenPos(new Vector2(x, position.Y));
            if (ImGui.InvisibleButton($"{id}_{i}", new Vector2(width, height)) && index != i)
            {
                index = i;
                changed = true;
            }

            var hover = Animate(ImGui.GetID($"{id}_{i}"), ImGui.IsItemHovered() ? 1f : 0f, 16f);
            var on = Animate(ImGui.GetID($"{id}_{i}_on"), index == i ? 1f : 0f, 14f);
            TextCentered(new Vector2(x + width / 2f, position.Y + height / 2f - Scale), Mix(Mix(Theme.Muted, Theme.Text, hover), Theme.Accent, on), pages[i], 0.94f);
            if (index == i)
            {
                selectedX = x - position.X;
                selectedWidth = width;
            }

            x += width;
        }

        ImGui.SetCursorScreenPos(position);
        ImGui.Dummy(new Vector2(ContentWidth, height));

        var baseY = position.Y + height - 1f * Scale;
        drawList.AddLine(new Vector2(position.X, baseY), new Vector2(position.X + ContentWidth, baseY), Color(Theme.ButtonEdge), Scale);

        // 下划线：位置和宽度都追着选中页走，比文字窄一点。
        var key = ImGui.GetID(id + "_bar");
        var barX = Animate(key, selectedX, 18f);
        var barWidth = Animate(key ^ 0x2545F491u, selectedWidth, 18f);
        var inset = Math.Min(barWidth * 0.2f, 14f * Scale);
        drawList.AddRectFilled(
            new Vector2(position.X + barX + inset, baseY - 2f * Scale),
            new Vector2(position.X + barX + barWidth - inset, baseY + 1f * Scale),
            Color(Theme.Accent),
            2f * Scale);
        return changed;
    }

    private static bool Set(ref int field, int value)
    {
        if (field == value)
            return false;

        field = value;
        return true;
    }
}
