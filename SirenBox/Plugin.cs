using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using SirenBox.Core;
using SirenBox.Modules;
using SirenBox.Windows;

namespace SirenBox;

public sealed class Plugin : IDalamudPlugin
{
    public const string CommandName = "/sirenbox";
    public const string AliasName = "/sbox";

    private readonly WindowSystem windowSystem = new("SirenBox");
    private readonly Dictionary<string, ModuleWindow> popOuts = [];
    private readonly Dictionary<string, string> lastErrors = [];

    [PluginService] public static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] public static ICommandManager Commands { get; private set; } = null!;
    [PluginService] public static IPluginLog Log { get; private set; } = null!;
    [PluginService] public static IObjectTable Objects { get; private set; } = null!;
    [PluginService] public static IDataManager Data { get; private set; } = null!;
    [PluginService] public static IFramework Framework { get; private set; } = null!;
    [PluginService] public static IGameInteropProvider GameInterop { get; private set; } = null!;
    [PluginService] public static ISigScanner SigScanner { get; private set; } = null!;
    [PluginService] public static IChatGui Chat { get; private set; } = null!;
    [PluginService] public static ICondition Condition { get; private set; } = null!;
    [PluginService] public static IClientState ClientState { get; private set; } = null!;
    [PluginService] public static IGameConfig GameConfig { get; private set; } = null!;
    [PluginService] public static IGameGui GameGui { get; private set; } = null!;
    [PluginService] public static IAetheryteList Aetherytes { get; private set; } = null!;
    [PluginService] public static INotificationManager Notifications { get; private set; } = null!;
    [PluginService] public static ITextureProvider Textures { get; private set; } = null!;

    public Plugin()
    {
        if (PluginInterface.GetPluginConfig() is Configuration saved)
        {
            Config = saved;
        }
        else
        {
            // 第一次启动：把旧插件的设置搬过来。
            var imported = Configuration.ImportFromSaucerSprint();
            ImportedLegacyConfig = imported is not null;
            Config = imported ?? new Configuration();
            Config.Save();
        }

        Config.Migrate();
        Version = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "?";
        Fonts.Init();

        Modules =
        [
            new ArcadeModule(this),
            new LeapModule(this),
            new InnModule(this),
        ];

        Shell = new MainWindow(this);
        windowSystem.AddWindow(Shell);
        foreach (var module in Modules)
        {
            var window = new ModuleWindow(this, module);
            popOuts[module.Id] = window;
            windowSystem.AddWindow(window);
            module.SetEnabled(Config.IsEnabled(module.Id));
        }

        SyncPopOuts();
        Shell.IsOpen = Config.MainWindowOpen;

        // 窗口只在玩家自己关掉、进 GPose、或游戏隐藏 UI 时才不显示；过场动画里照常显示。
        PluginInterface.UiBuilder.DisableCutsceneUiHide = true;

        Framework.Update += OnUpdate;
        PluginInterface.UiBuilder.Draw += OnDraw;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainWindow;
        PluginInterface.UiBuilder.OpenConfigUi += OpenSettings;

        var help = $"打开 SirenBox。{CommandName} help 查看全部命令。";
        Commands.AddHandler(CommandName, new CommandInfo(OnCommand) { HelpMessage = help });
        Commands.AddHandler(AliasName, new CommandInfo(OnCommand) { HelpMessage = $"{CommandName} 的简写。" });
    }

    public Configuration Config { get; }

    public IReadOnlyList<Module> Modules { get; }

    public MainWindow Shell { get; }

    public string Version { get; }

    /// <summary>这次启动是不是从 SaucerSprint 导入的设置。</summary>
    public bool ImportedLegacyConfig { get; }

    public static void Print(string message) => Chat.Print(message, "SirenBox");

    public static void PrintError(string message) => Chat.PrintError(message, "SirenBox");

    public void SetModuleEnabled(string id, bool enabled)
    {
        if (Modules.FirstOrDefault(m => m.Id == id) is not { } module)
            return;

        if (enabled)
            Config.DisabledModules.Remove(id);
        else
            Config.DisabledModules.Add(id);

        Config.Save();
        module.SetEnabled(enabled);
        SyncPopOuts();
    }

    public void SetPoppedOut(string id, bool poppedOut)
    {
        if (poppedOut)
        {
            Config.PoppedOut.Add(id);
            if (popOuts.TryGetValue(id, out var window) && Shell.IsOpen)
                window.AnchorNextTo(Shell.WindowPosition, Shell.WindowSize);
        }
        else
        {
            Config.PoppedOut.Remove(id);
        }

        Config.Save();
        SyncPopOuts();
    }

    public void FocusPopOut(string id)
    {
        if (popOuts.TryGetValue(id, out var window))
        {
            window.IsOpen = true;
            window.BringToFront();
        }
    }

    public void Dispose()
    {
        Commands.RemoveHandler(CommandName);
        Commands.RemoveHandler(AliasName);
        Framework.Update -= OnUpdate;
        PluginInterface.UiBuilder.Draw -= OnDraw;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainWindow;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenSettings;
        windowSystem.RemoveAllWindows();

        foreach (var module in Modules)
        {
            try
            {
                module.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"卸载模块「{module.Name}」时出错");
            }
        }

        Fonts.Dispose();
    }

    /// <summary>弹出窗口的开关跟着配置走：模块开着、而且被弹出了才显示。</summary>
    private void SyncPopOuts()
    {
        foreach (var module in Modules)
            popOuts[module.Id].IsOpen = module.Enabled && Config.PoppedOut.Contains(module.Id);
    }

    private void OnUpdate(IFramework framework)
    {
        foreach (var module in Modules)
        {
            if (!module.Enabled)
                continue;

            try
            {
                module.Update(framework);
                lastErrors.Remove(module.Id);
            }
            catch (Exception ex)
            {
                // 同一个错误每帧都会抛，只记一次。
                if (!lastErrors.TryGetValue(module.Id, out var last) || last != ex.Message)
                {
                    lastErrors[module.Id] = ex.Message;
                    Log.Error(ex, $"模块「{module.Name}」更新出错");
                }
            }

            if (module.RequestedPage is { } page)
            {
                module.ClearRequestedPage();
                Config.ModulePages[module.Id] = page;
                Config.Save();
            }
        }
    }

    private void OnDraw()
    {
        // 弹出窗口被 Esc 之类的关掉时，同步回配置。
        foreach (var (id, window) in popOuts)
        {
            if (!window.IsOpen && Config.PoppedOut.Contains(id) && Modules.First(m => m.Id == id).Enabled)
            {
                Config.PoppedOut.Remove(id);
                Config.Save();
            }
        }

        windowSystem.Draw();
        foreach (var module in Modules)
        {
            if (!module.Enabled)
                continue;

            try
            {
                module.DrawOverlay();
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"模块「{module.Name}」画标注出错");
            }
        }
    }

    private void OnCommand(string command, string arguments)
    {
        var parts = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            ToggleMainWindow();
            return;
        }

        var head = parts[0].ToLowerInvariant();
        switch (head)
        {
            case "help":
                PrintHelp();
                return;
            case "mini":
                Shell.ToggleMinimized();
                return;
            case "dev" when parts.Length >= 4 && parts[1] == "ach" && uint.TryParse(parts[2], out var category):
                Print($"导出 {Core.DevDump.Achievements(category, string.Join(' ', parts[3..]))} 个成就");
                return;
            case "settings" or "config":
                OpenSettings();
                return;
            case "overview" or "home":
                Shell.Show(MainWindow.OverviewPage);
                return;
            case "open" when parts.Length > 1:
                if (FindModule(parts[1]) is { } toOpen)
                    Shell.Show(toOpen.Id, parts.Length > 2 && int.TryParse(parts[2], out var page) ? page - 1 : null);
                else
                    PrintError($"没有这个模块。可选：{string.Join("、", Modules.Select(m => m.Id))}");
                return;
            case "pop" when parts.Length > 1:
                if (FindModule(parts[1]) is { } toPop)
                    SetPoppedOut(toPop.Id, !Config.PoppedOut.Contains(toPop.Id));
                return;
            case "enable" or "disable" when parts.Length > 1:
                if (FindModule(parts[1]) is { } toToggle)
                {
                    SetModuleEnabled(toToggle.Id, head == "enable");
                    Print($"{toToggle.Name}已{(head == "enable" ? "启用" : "关闭")}");
                }

                return;
        }

        if (FindModule(head) is not { } module)
        {
            PrintError($"不认识「{parts[0]}」。{CommandName} help 查看全部命令。");
            return;
        }

        if (!module.Enabled)
        {
            PrintError($"{module.Name}已关闭。{CommandName} enable {module.Id} 打开它。");
            return;
        }

        if (parts.Length == 1)
        {
            Shell.Show(module.Id);
            return;
        }

        if (!module.OnCommand(parts[1..]))
            PrintModuleHelp(module);
    }

    private Module? FindModule(string key) =>
        Modules.FirstOrDefault(m => m.Id.Equals(key, StringComparison.OrdinalIgnoreCase) || m.Name == key);

    private void PrintHelp()
    {
        Print($"{CommandName}（或 {AliasName}）　打开 / 关闭主窗口");
        Print($"{CommandName} open <模块> [页]　打开某个模块　·　pop <模块>　弹出 / 收回小窗口");
        Print($"{CommandName} enable|disable <模块>　·　mini　最小化　·　settings　设置");
        foreach (var module in Modules)
            PrintModuleHelp(module);
    }

    private static void PrintModuleHelp(Module module)
    {
        Print($"—— {module.Name}（{module.Id}）——");
        foreach (var line in module.CommandHelp)
            Print($"{CommandName} {module.Id} {line}");
    }

    private void ToggleMainWindow() => Shell.Toggle();

    private void OpenSettings() => Shell.Show(MainWindow.SettingsPage);
}
