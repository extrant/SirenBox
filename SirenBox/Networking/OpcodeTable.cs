using System.Globalization;
using System.Reflection;

namespace SirenBox.Networking;

public enum DownKind : byte
{
    None = 0,
    EventStart,
    EventPlay,
    EventActionResult,
    EventFinish,
}

/// <summary>
/// 当前游戏版本的 opcode 表。opcode 每个版本都会变，所以按游戏版本号选表：
/// 先找插件配置目录下 Opcodes\&lt;版本号&gt;.txt（方便不重新编译就更新），再找内嵌资源。
/// 表的格式和 GoldSaucerTree 的 Resources\&lt;版本号&gt;.txt 相同：
///   UP_EventStart = 0x25D
///   DOWN_EventPlayN = 0xC9, 0x12E, ...
/// </summary>
public sealed class OpcodeTable
{
    private static readonly int[] Buckets = [2, 4, 8, 16, 32, 64, 128, 255];
    private static readonly string[] RequiredUp = ["EventStart", "EventAction", "EventFinish"];
    private static readonly string[] RequiredDown = ["EventStart", "EventFinish", "EventPlayN", "EventActionResultN"];

    private readonly Dictionary<string, ushort> up = new(StringComparer.Ordinal);
    private readonly Dictionary<ushort, DownKind> downKinds = [];

    private OpcodeTable(string gameVersion)
    {
        GameVersion = gameVersion;
    }

    public string GameVersion { get; }

    /// <summary>表的来源，没找到表时为 null。</summary>
    public string? Source { get; private set; }

    public IReadOnlyList<string> Missing { get; private set; } = [];

    public bool IsReady => Source is not null && Missing.Count == 0;

    public static OpcodeTable Load(string gameVersion, string overrideDirectory)
    {
        var table = new OpcodeTable(gameVersion);
        var fileName = $"{gameVersion}.txt";

        string? text = null;
        var overridePath = Path.Combine(overrideDirectory, fileName);
        if (File.Exists(overridePath))
        {
            text = File.ReadAllText(overridePath);
            table.Source = overridePath;
        }
        else
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"SirenBox.Opcodes.{fileName}");
            if (stream is not null)
            {
                using var reader = new StreamReader(stream);
                text = reader.ReadToEnd();
                table.Source = "内置";
            }
        }

        if (text is null)
        {
            table.Missing = [$"没有游戏版本 {gameVersion} 的 opcode 表"];
            return table;
        }

        table.Parse(text);
        return table;
    }

    public DownKind Classify(ushort opcode) => downKinds.GetValueOrDefault(opcode);

    public bool TryGetUp(string key, out ushort opcode) => up.TryGetValue(key, out opcode);

    /// <summary>EventAction / EventFinish 按参数个数分档，每档一个 opcode。</summary>
    public static int Bucket(int argCount)
    {
        foreach (var bucket in Buckets)
        {
            if (argCount <= bucket)
                return bucket;
        }

        throw new ArgumentOutOfRangeException(nameof(argCount), "事件参数太多。");
    }

    public static string ActionKey(int argCount) => argCount <= 2 ? "EventAction" : $"EventAction{Bucket(argCount)}";

    public static string FinishKey(int argCount) => argCount <= 2 ? "EventFinish" : $"EventFinish{Bucket(argCount)}";

    private void Parse(string text)
    {
        var down = new Dictionary<string, ushort[]>(StringComparer.Ordinal);

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            var name = line[..eq].Trim();
            var values = ParseValues(line[(eq + 1)..]);
            if (values.Length == 0)
                continue;

            if (name.StartsWith("UP_", StringComparison.Ordinal))
                up[name[3..]] = values[0];
            else if (name.StartsWith("DOWN_", StringComparison.Ordinal))
                down[name[5..]] = values;
        }

        AddDown(down, "EventStart", DownKind.EventStart);
        AddDown(down, "EventPlayN", DownKind.EventPlay);
        AddDown(down, "EventActionResultN", DownKind.EventActionResult);
        AddDown(down, "EventFinish", DownKind.EventFinish);

        var missing = new List<string>();
        missing.AddRange(RequiredUp.Where(key => !up.ContainsKey(key)).Select(key => $"UP_{key}"));
        missing.AddRange(RequiredDown.Where(key => !down.ContainsKey(key)).Select(key => $"DOWN_{key}"));
        Missing = missing;
    }

    private void AddDown(Dictionary<string, ushort[]> down, string key, DownKind kind)
    {
        if (!down.TryGetValue(key, out var opcodes))
            return;

        foreach (var opcode in opcodes)
            downKinds[opcode] = kind;
    }

    private static ushort[] ParseValues(string text)
    {
        var result = new List<ushort>();
        foreach (var token in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var hex = token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? token[2..] : token;
            if (ushort.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
                result.Add(value);
        }

        return [.. result];
    }
}
