using System.IO;
using System.Text;
using Lumina.Excel.Sheets;

namespace SirenBox.Core;

/// <summary>开发用：把游戏数据导出成文件，方便离线分析。</summary>
public static unsafe class DevDump
{
    /// <summary>把某个成就分类下的所有成就写成 TSV：编号、名字、说明、点数、类型、参数、称号、奖励物品、是否已完成。</summary>
    public static int Achievements(uint category, string path)
    {
        var state = FFXIVClientStructs.FFXIV.Client.Game.UI.Achievement.Instance();
        var loaded = state is not null && state->IsLoaded();
        var titles = Plugin.Data.GetExcelSheet<Title>();
        var builder = new StringBuilder();
        builder.AppendLine("id\tname\tdescription\tpoints\ttype\tkey\tdata\ttitle\titem\tdone");
        var count = 0;
        foreach (var row in Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.Achievement>())
        {
            if (row.AchievementCategory.RowId != category || row.Name.IsEmpty)
                continue;

            var title = row.Title.RowId != 0 && titles.TryGetRow(row.Title.RowId, out var t) ? t.Masculine.ExtractText() : string.Empty;
            var item = row.Item.RowId != 0 && row.Item.IsValid ? row.Item.Value.Name.ExtractText() : string.Empty;
            var done = loaded ? (state->IsComplete((int)row.RowId) ? "1" : "0") : "?";
            builder.Append(row.RowId).Append('\t')
                .Append(row.Name.ExtractText()).Append('\t')
                .Append(row.Description.ExtractText().Replace('\n', ' ')).Append('\t')
                .Append(row.Points).Append('\t')
                .Append(row.Type).Append('\t')
                .Append(row.Key).Append('\t')
                .Append(string.Join(",", row.Data)).Append('\t')
                .Append(title).Append('\t')
                .Append(item).Append('\t')
                .Append(done).AppendLine();
            count++;
        }

        File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));
        return count;
    }
}
