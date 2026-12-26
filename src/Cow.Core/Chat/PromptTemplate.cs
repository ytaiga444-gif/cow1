using System.Text.RegularExpressions;

namespace Cow.Core.Chat;

/// <summary>
/// templates/*.md の 1 ファイル。書式:
/// <code>
/// &lt;!-- name: 画面に出す名前 --&gt;      （省略時はファイル名）
/// 会話の最初に送る回答ルール
/// &lt;!-- reminder --&gt;                （省略時は念押しなし）
/// 2 回目以降の送信に付ける念押し
/// </code>
/// </summary>
public sealed partial record PromptTemplate(string Id, string Name, string Rules, string Reminder)
{
    /// <summary>標準のテンプレート。一覧の先頭に置く。</summary>
    public const string DefaultId = "session-start";

    private const string LegacyReminderFile = "reminder.md";

    [GeneratedRegex(@"\A\s*<!--\s*name\s*[:：]\s*(.*?)\s*-->", RegexOptions.IgnoreCase)]
    private static partial Regex NameLine();

    [GeneratedRegex(@"^[ \t]*<!--\s*reminder\s*-->[ \t]*\r?$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ReminderLine();

    /// <param name="defaultReminder">念押しの欄がない場合に使う文。</param>
    public static PromptTemplate Parse(string id, string text, string defaultReminder = "")
    {
        string name = id;
        var m = NameLine().Match(text);
        if (m.Success)
        {
            if (m.Groups[1].Length > 0) name = m.Groups[1].Value;
            text = text[(m.Index + m.Length)..];
        }

        var parts = ReminderLine().Split(text);
        if (parts.Length > 2) throw new InvalidDataException("<!-- reminder --> が 2 つ以上あります。");
        string rules = parts[0].Trim();
        if (rules.Length == 0) throw new InvalidDataException("回答ルールが空です。");
        return new PromptTemplate(id, name, rules, parts.Length == 2 ? parts[1].Trim() : defaultReminder);
    }

    /// <summary>フォルダ内の *.md をすべて読む（標準が先頭、残りはファイル名順）。壊れたファイルは errors に入れて飛ばす。</summary>
    public static List<PromptTemplate> LoadAll(string dir, List<string>? errors = null)
    {
        var list = new List<PromptTemplate>();
        if (!Directory.Exists(dir)) return list;

        // 以前の書式: 念押しを reminder.md に分けて置く。標準のテンプレートにだけ使う
        string legacy = Path.Combine(dir, LegacyReminderFile);
        foreach (var f in Directory.EnumerateFiles(dir, "*.md").Order(StringComparer.OrdinalIgnoreCase))
        {
            if (string.Equals(Path.GetFileName(f), LegacyReminderFile, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                string id = Path.GetFileNameWithoutExtension(f);
                bool standard = string.Equals(id, DefaultId, StringComparison.OrdinalIgnoreCase);
                string reminder = !standard ? "" : File.Exists(legacy) ? File.ReadAllText(legacy).Trim() : PromptBuilder.DefaultReminder;
                var t = Parse(id, File.ReadAllText(f), reminder);
                if (standard) list.Insert(0, t); else list.Add(t);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                errors?.Add($"{Path.GetFileName(f)}: {ex.Message}");
            }
        }
        return list;
    }

    public override string ToString() => Name;
}
