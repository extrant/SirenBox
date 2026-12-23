using System.Globalization;

namespace SirenBox.LeapOfFaith;

/// <summary>插件自己的运行日志。Dalamud 默认不记录普通信息，而排查一次失败的跳跃需要完整过程。</summary>
public static class Journal
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private static readonly Lock Gate = new();

    /// <summary>日志和每一段路的轨迹都放这里。</summary>
    public static string Folder { get; } = Directory.CreateDirectory(Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "leap")).FullName;

    public static string FilePath => Path.Combine(Folder, "leap.log");

    public static void Write(string message)
    {
        Plugin.Log.Information($"[跳跳乐] {message}");
        try
        {
            lock (Gate)
            {
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > MaxBytes)
                    file.MoveTo(FilePath + ".old", overwrite: true);

                File.AppendAllText(FilePath, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}"));
            }
        }
        catch (IOException ex)
        {
            Plugin.Log.Warning(ex, "[跳跳乐] 日志写入失败");
        }
    }
}
