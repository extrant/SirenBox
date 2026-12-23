using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using Dalamud.Game.ClientState.Conditions;

namespace SirenBox.LeapOfFaith;

/// <summary>逐帧记录角色位置，用来量跳跃的真实轨迹。</summary>
public sealed class MotionRecorder
{
    private readonly Stopwatch clock = new();
    private readonly StringBuilder lines = new();

    public bool IsRecording => clock.IsRunning;

    public double Elapsed => clock.Elapsed.TotalSeconds;

    public void Start()
    {
        lines.Clear().AppendLine("t,x,y,z,rotation,jumping,note");
        clock.Restart();
    }

    public void Sample(Vector3 position, float rotation, string note)
    {
        if (!IsRecording)
            return;

        var jumping = Plugin.Condition[ConditionFlag.Jumping] || Plugin.Condition[ConditionFlag.Jumping61];
        lines.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"{Elapsed:F5},{position.X:F4},{position.Y:F4},{position.Z:F4},{rotation:F4},{(jumping ? 1 : 0)},{note}"));
    }

    public string Stop(string name)
    {
        clock.Reset();
        var path = Path.Combine(Journal.Folder, $"{name}.csv");
        File.WriteAllText(path, lines.ToString());
        return path;
    }
}
