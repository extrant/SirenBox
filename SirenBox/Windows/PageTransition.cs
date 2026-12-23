using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace SirenBox.Windows;

/// <summary>
/// 换页动画：内容换了（key 变了）时，新内容从给定的方向滑进来并淡入。
/// </summary>
internal sealed class PageTransition
{
    private string key = string.Empty;
    private float startedAt = float.MinValue;
    private Vector2 from;

    /// <param name="key">内容的标识，变了就重新播动画。</param>
    /// <param name="enterFrom">新内容从哪个方向进来（未缩放的像素偏移）。</param>
    public void Draw(string key, Vector2 enterFrom, Action content)
    {
        if (key != this.key)
        {
            // 第一次画不播动画，免得窗口一打开内容又晃一下。
            startedAt = this.key.Length == 0 ? float.MinValue : Ui.Time;
            this.key = key;
            from = enterFrom;
        }

        var t = Ui.EaseOut((Ui.Time - startedAt) / 0.24f);
        var alpha = Ui.Alpha;
        Ui.Alpha = alpha * t;
        var position = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(position + from * (1f - t) * Ui.Scale);
        ImGui.BeginGroup();
        content();
        ImGui.EndGroup();
        Ui.Alpha = alpha;
    }
}
