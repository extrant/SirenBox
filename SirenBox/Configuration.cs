using Dalamud.Configuration;
using Newtonsoft.Json.Linq;

namespace SirenBox;

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 4;

    // ---------------------------------------------------------------- 外壳

    /// <summary>主窗口当前打开的页面：模块 Id，或 "overview" / "settings"。</summary>
    public string SelectedPage { get; set; } = "overview";

    /// <summary>被关掉的模块。默认全开。</summary>
    public HashSet<string> DisabledModules { get; set; } = [];

    /// <summary>弹出成独立小窗口的模块。</summary>
    public HashSet<string> PoppedOut { get; set; } = [];

    /// <summary>每个模块上次看的标签页。</summary>
    public Dictionary<string, int> ModulePages { get; set; } = [];

    /// <summary>主窗口是不是开着。只有玩家自己关掉才会变成 false，重载插件或重启游戏后照原样恢复。</summary>
    public bool MainWindowOpen { get; set; }

    /// <summary>最小化：只剩顶上一条状态栏。</summary>
    public bool Minimized { get; set; }

    /// <summary>侧栏收成图标条。</summary>
    public bool CompactSidebar { get; set; }

    /// <summary>模块跑完、需要手动处理时弹右下角通知。</summary>
    public bool Notifications { get; set; } = true;

    // ---------------------------------------------------------------- 金碟街机

    /// <summary>当前选中的游戏（IMiniGame.Id）。</summary>
    public string SelectedGame { get; set; } = "cuff-a-cur";

    /// <summary>要跑的局数，0 表示一直跑到手动停止。</summary>
    public int RunCount { get; set; } = 10;

    /// <summary>两局之间的间隔。</summary>
    public int RoundDelayMs { get; set; }

    /// <summary>在服务器要求的最短游戏时长之上再多等的时间。</summary>
    public int FinishMarginMs { get; set; } = 100;

    public float ReplyTimeoutSeconds { get; set; } = 5f;

    /// <summary>静默模式：事件包不交给客户端，游戏里不会弹出小游戏界面。</summary>
    public bool SuppressClient { get; set; } = true;

    /// <summary>金碟币接近上限时自动停，避免顶到上限后白跑。</summary>
    public bool StopNearCap { get; set; } = true;

    public bool LogEvents { get; set; }

    // 孤树无援 / 矿脉探索
    public int GuessDifficulty { get; set; } = 2;

    public bool GuessDoubleUp { get; set; } = true;

    // ---------------------------------------------------------------- 旅馆玩具箱

    /// <summary>在游戏的小游戏窗口上标出下一步。</summary>
    public bool InnOverlay { get; set; } = true;

    /// <summary>自动完成时两次点击之间至少隔多久（在上一下的动画结束之后再算）。</summary>
    public int InnAutoDelayMs { get; set; } = 60;

    // ---------------------------------------------------------------- 自动跳跳乐

    /// <summary>人在金碟游乐场时，跳跳乐机遇一开放就走去报名并进场。会自己走动，所以默认关闭。</summary>
    public bool LeapAutoJoin { get; set; }

    /// <summary>进入跳跳乐后自动开跑。</summary>
    public bool LeapAutoStart { get; set; } = true;

    /// <summary>自动跑完后直接退出成绩窗口，不等 60 秒。</summary>
    public bool LeapAutoLeave { get; set; } = true;

    /// <summary>自动任务模块已删除：清掉它留下的页面、开关和弹出状态。</summary>
    public void Migrate()
    {
        if (Version >= 4)
            return;

        static bool Removed(string id) => id is "seasonal" or "quests";
        if (Removed(SelectedPage))
            SelectedPage = "overview";
        DisabledModules.RemoveWhere(Removed);
        PoppedOut.RemoveWhere(Removed);
        ModulePages.Remove("seasonal");
        ModulePages.Remove("quests");

        Version = 4;
        Save();
    }
    public bool IsEnabled(string moduleId) => !DisabledModules.Contains(moduleId);

    public int PageOf(string moduleId) => ModulePages.TryGetValue(moduleId, out var page) ? page : 0;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);

    /// <summary>
    /// 第一次启动时，把旧插件 SaucerSprint（金碟速通）的设置搬过来。只搬两边同名的字段，旧文件不动。
    /// </summary>
    public static Configuration? ImportFromSaucerSprint()
    {
        try
        {
            var directory = Plugin.PluginInterface.ConfigFile.Directory;
            var path = directory is null ? null : Path.Combine(directory.FullName, "SaucerSprint.json");
            if (path is null || !File.Exists(path))
                return null;

            var json = JObject.Parse(File.ReadAllText(path));
            json.Remove("$type");
            json.Remove("Version");
            var config = json.ToObject<Configuration>() ?? new Configuration();
            config.Version = 4;
            config.SelectedPage = "overview";
            Plugin.Log.Information($"已从 {path} 导入旧设置");
            return config;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "导入 SaucerSprint 设置失败，使用默认设置");
            return null;
        }
    }
}
