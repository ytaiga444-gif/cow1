using System.Text;

namespace Cow.Core.Chat;

public sealed record Attachment(string Path, string Text);

/// <summary>
/// Copilot に送るテキストを組み立てる。
/// 会話の最初は回答ルール（templates/session-start.md）を付け、以降は短い念押しだけを付ける。
/// </summary>
public sealed class PromptBuilder(string rules, string reminder)
{
    public const string DefaultReminder =
        "（回答ルール: 作成・変更するファイルは「FILE: 相対パス」の行の直後のコードブロックに全文を書く。省略・差分は禁止。削除は「DELETE: 相対パス」。）";

    public static PromptBuilder FromTemplates(string templatesDir)
    {
        string path = Path.Combine(templatesDir, "session-start.md");
        string rules = File.Exists(path) ? File.ReadAllText(path) : "";
        string rpath = Path.Combine(templatesDir, "reminder.md");
        string reminder = File.Exists(rpath) ? File.ReadAllText(rpath).Trim() : DefaultReminder;
        return new PromptBuilder(rules, reminder);
    }

    public string Rules => rules;

    public string Build(string request, IReadOnlyList<Attachment> attachments, bool includeRules)
    {
        var sb = new StringBuilder();
        if (includeRules && rules.Trim().Length > 0)
            sb.AppendLine(rules.Trim()).AppendLine();

        sb.AppendLine("## 依頼").AppendLine(request.Trim());

        if (attachments.Count > 0)
        {
            sb.AppendLine().AppendLine("## 参考ファイル（現在の内容）");
            foreach (var a in attachments)
            {
                string fence = FenceFor(a.Text);
                sb.AppendLine().Append("FILE: ").AppendLine(a.Path)
                  .Append(fence).AppendLine(LanguageOf(a.Path))
                  .Append(a.Text.EndsWith('\n') ? a.Text : a.Text + "\n")
                  .AppendLine(fence);
            }
        }

        if (!includeRules && reminder.Length > 0)
            sb.AppendLine().AppendLine(reminder);

        return sb.ToString().Replace("\r\n", "\n");
    }

    /// <summary>本文に ``` が含まれていても壊れないよう、それより長いフェンスを使う。</summary>
    public static string FenceFor(string text)
    {
        int longest = 0, run = 0;
        foreach (char c in text)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        return new string('`', Math.Max(3, longest + 1));
    }

    public static string LanguageOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".cs" => "csharp",
        ".csproj" or ".props" or ".targets" or ".xml" or ".resx" or ".config" or ".slnx" => "xml",
        ".json" => "json",
        ".md" => "markdown",
        ".js" or ".mjs" => "javascript",
        ".ts" => "typescript",
        ".html" or ".htm" => "html",
        ".css" => "css",
        ".py" => "python",
        ".ps1" or ".psm1" => "powershell",
        ".bat" or ".cmd" => "bat",
        ".sql" => "sql",
        ".yml" or ".yaml" => "yaml",
        ".vb" => "vb",
        ".cpp" or ".cc" or ".h" or ".hpp" => "cpp",
        ".c" => "c",
        ".java" => "java",
        ".sh" => "bash",
        _ => "text",
    };
}
