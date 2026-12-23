using Dalamud.Plugin.Services;

namespace SirenBox.Core;

/// <summary>模块当前的状态，决定侧栏圆点的颜色和动画。</summary>
public enum ModuleState
{
    /// <summary>模块被关掉了。</summary>
    Off,

    /// <summary>开着，但现在没什么可做（比如没在对应的地方）。</summary>
    Idle,

    /// <summary>条件满足，可以开始。</summary>
    Ready,

    /// <summary>正在自动运行。</summary>
    Busy,

    /// <summary>需要玩家看一眼或动手。</summary>
    Attention,

    /// <summary>出错或不可用。</summary>
    Error,
}

/// <summary>侧栏和总览里显示的一句话状态。</summary>
public readonly record struct ModuleStatus(ModuleState State, string Text)
{
    public static ModuleStatus Idle(string text) => new(ModuleState.Idle, text);

    public static ModuleStatus Ready(string text) => new(ModuleState.Ready, text);

    public static ModuleStatus Busy(string text) => new(ModuleState.Busy, text);

    public static ModuleStatus Attention(string text) => new(ModuleState.Attention, text);

    public static ModuleStatus Error(string text) => new(ModuleState.Error, text);
}

/// <summary>
/// SirenBox 里的一个功能。每个模块自己管自己的状态、帧更新、游戏界面上的标注、面板和命令；
/// 外壳只负责排版、开关、弹出窗口和把命令转给它。
/// </summary>
public abstract class Module : IDisposable
{
    protected Module(Plugin plugin) => Plugin = plugin;

    /// <summary>英文短名，用在命令和配置里，例如 "arcade"。</summary>
    public abstract string Id { get; }

    public abstract string Name { get; }

    /// <summary>侧栏小图标里的一个字。</summary>
    public virtual string Glyph => Name[..1];

    /// <summary>模块想让外壳切到某一页（比如游戏窗口刚打开）。外壳读到后清掉。</summary>
    public int? RequestedPage { get; protected set; }

    public void ClearRequestedPage() => RequestedPage = null;

    /// <summary>侧栏分组。</summary>
    public abstract string Category { get; }

    /// <summary>一句话介绍，显示在面板标题下面。</summary>
    public abstract string Summary { get; }

    /// <summary>面板顶上的标签页。只有一页时不画标签。</summary>
    public virtual IReadOnlyList<string> Pages { get; } = ["主页"];

    /// <summary>面板内容宽度（未缩放）。</summary>
    public virtual float PanelWidth => 300f;

    /// <summary>命令说明，每行一条，不带 /sirenbox 前缀。</summary>
    public virtual IReadOnlyList<string> CommandHelp { get; } = [];

    /// <summary>还没做、只是列出来的模块：侧栏里灰着，不能打开。</summary>
    public virtual string? ComingSoon => null;

    public bool Enabled { get; private set; }

    protected Plugin Plugin { get; }

    protected Configuration Config => Plugin.Config;

    /// <summary>给外壳用：读写这个模块的页码。</summary>
    internal Configuration PluginConfig => Plugin.Config;

    public abstract ModuleStatus Status { get; }

    /// <summary>外壳根据配置调用。重复调用没有副作用。</summary>
    public void SetEnabled(bool enabled)
    {
        if (enabled == Enabled || ComingSoon is not null)
            return;

        Enabled = enabled;
        try
        {
            if (enabled)
                OnEnable();
            else
                OnDisable();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, $"模块「{Name}」{(enabled ? "启用" : "关闭")}时出错");
        }
    }

    /// <summary>每帧调用，只在模块开着时。</summary>
    public virtual void Update(IFramework framework)
    {
    }

    /// <summary>在游戏界面上画标注，只在模块开着时。</summary>
    public virtual void DrawOverlay()
    {
    }

    /// <summary>画面板内容。page 是 <see cref="Pages"/> 的下标。</summary>
    public abstract void DrawPage(int page);

    /// <summary>侧栏收起时、或总览卡片上的小徽标；默认画状态圆点。返回 false 表示用默认样式。</summary>
    public virtual bool DrawBadge(Dalamud.Bindings.ImGui.ImDrawListPtr drawList, System.Numerics.Vector2 center, float alpha) => false;

    /// <summary>处理 /sirenbox &lt;Id&gt; 后面的参数。返回 false 时外壳打印帮助。</summary>
    public virtual bool OnCommand(string[] args) => false;

    public virtual void Dispose()
    {
        if (Enabled)
            SetEnabled(false);
    }

    protected virtual void OnEnable()
    {
    }

    protected virtual void OnDisable()
    {
    }

    /// <summary>右下角通知；用户在设置里关掉通知时不弹。</summary>
    protected void Notify(string text, NotifyKind kind = NotifyKind.Info) => Notifier.Show(Config, Name, text, kind);
}
