using System.Text.RegularExpressions;
using Cow.Core.Chat;

namespace Cow.Core.Proposals;

/// <summary>応答から取り出したファイル（全文）。</summary>
public sealed record ParsedFile(string Path, string Content, string Language)
{
    /// <summary>コードの一部しか取得できていない可能性がある（画面に表示された行だけから取った）。</summary>
    public bool MaybeIncomplete { get; init; }

    public bool FromZip { get; init; }
}

public sealed record ParseResult(IReadOnlyList<ParsedFile> Files, IReadOnlyList<string> Deletes, IReadOnlyList<string> Warnings)
{
    /// <summary>zip を受け取った場合の、その名前。</summary>
    public string? ZipName { get; init; }

    public bool IsEmpty => Files.Count == 0 && Deletes.Count == 0;
}

/// <summary>
/// 応答（文章とコードブロックの並び）から、取り決めた形式のファイル提案を取り出す。
/// <code>
/// FILE: src/Foo.cs      ← この行の直後のコードブロックがファイル全体
/// ```csharp
/// ...
/// ```
/// DELETE: src/Old.cs    ← 削除の提案
/// </code>
/// Copilot は Markdown を HTML にして表示するため、FILE: 行が太字・見出し・インラインコードに
/// なっていても受け付ける。FILE: 行がコードブロックの 1 行目（コメント内）に入ってしまった場合も救済する。
/// </summary>
public static partial class ResponseParser
{
    // 行頭の飾り（#, *, -, >, 絵文字など）を許容。パスはバッククォート・引用符・太字記号を外す。
    [GeneratedRegex(@"^[^\w\r\n]{0,8}(?<kind>FILE|DELETE)[ \t]*[:：][ \t`*""'「]*(?<path>[^`*""'」\r\n]+?)[ \t`*""'」]*$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DirectiveLine();

    // コードブロック 1 行目のコメントに入った FILE: （// FILE: x, # FILE: x, <!-- FILE: x --> など）
    [GeneratedRegex(@"^\s*(?://|#|--|;|'|<!--|/\*|REM\b)?\s*FILE\s*[:：]\s*(?<path>[^\s*]+?)\s*(?:-->|\*/)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileInCodeFirstLine();

    [GeneratedRegex(@"(\s*（[^）]*）|\s+\([^)]*\))\s*$")]
    private static partial Regex TrailingNote();

    public static ParseResult Parse(IReadOnlyList<ResponseSegment> segments)
    {
        var files = new List<ParsedFile>();
        var deletes = new List<string>();
        var warnings = new List<string>();
        string? pending = null;
        int codeIndex = 0;

        foreach (var seg in segments)
        {
            if (!seg.IsCode)
            {
                foreach (Match m in DirectiveLine().Matches(seg.Text))
                {
                    // 「FILE: src/a.cs（新規）」「FILE: src/a.cs (new)」のような注記を外す
                    string path = NormalizePath(TrailingNote().Replace(m.Groups["path"].Value, ""));
                    if (m.Groups["kind"].Value.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!deletes.Contains(path, StringComparer.OrdinalIgnoreCase)) deletes.Add(path);
                        continue;
                    }
                    if (pending is not null)
                        warnings.Add($"FILE: {pending} の直後にコードブロックがありません（無視しました）。");
                    pending = path;
                }
                continue;
            }

            codeIndex++;
            string content = seg.Text;
            string? path2 = pending;
            pending = null;

            if (path2 is null)
            {
                // 救済: 1 行目に FILE: が書かれている
                int nl = content.IndexOf('\n');
                string first = nl >= 0 ? content[..nl] : content;
                var m = FileInCodeFirstLine().Match(first.TrimEnd('\r'));
                if (m.Success)
                {
                    path2 = NormalizePath(m.Groups["path"].Value);
                    content = nl >= 0 ? content[(nl + 1)..] : "";
                }
            }

            if (path2 is null)
            {
                warnings.Add($"{codeIndex} 個目のコードブロックにはファイル名（FILE: 行）がないため、ファイル提案として扱いません。");
                continue;
            }

            int dup = files.FindIndex(f => f.Path.Equals(path2, StringComparison.OrdinalIgnoreCase));
            if (dup >= 0)
            {
                warnings.Add($"{path2} が複数回出てきました。最後のものを使います。");
                files.RemoveAt(dup);
            }
            files.Add(new ParsedFile(path2, content, seg.Language) { MaybeIncomplete = seg.MaybeIncomplete });
            if (seg.MaybeIncomplete)
                warnings.Add($"{path2}: コピーボタンで全文を取得できず、画面に表示された行だけを読みました。一部が欠けている可能性があります（差分を確認してください）。");
        }

        if (pending is not null)
            warnings.Add($"FILE: {pending} の後にコードブロックがありません（応答が途中で切れた可能性があります）。");

        foreach (var d in deletes.ToList())
        {
            if (files.Any(f => f.Path.Equals(d, StringComparison.OrdinalIgnoreCase)))
            {
                warnings.Add($"{d} は FILE: と DELETE: の両方に出てきました。削除は行いません。");
                deletes.Remove(d);
            }
        }

        return new ParseResult(files, deletes, warnings);
    }

    /// <summary>区切りを / にそろえ、先頭の ./ を除く（安全性の検証は Workspace が行う）。</summary>
    public static string NormalizePath(string path)
    {
        string p = path.Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
        return p;
    }
}
