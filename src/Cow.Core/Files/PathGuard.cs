using System.Text.RegularExpressions;

namespace Cow.Core.Files;

/// <summary>
/// 作業フォルダの外に出るパスや Windows で危険なパスを拒否する。
/// 拒否するもの: 空、絶対パス・ドライブ・UNC、"..", ":"（代替データストリーム）、使えない文字、
/// 末尾がピリオド・空白の名前、予約デバイス名（CON, NUL, COM1 など）、作業フォルダ外を指すジャンクション・シンボリックリンク、除外パターン。
/// </summary>
public sealed partial class PathGuard
{
    private readonly string _root;
    private readonly ExcludeMatcher _exclude;

    public PathGuard(string root, ExcludeMatcher exclude)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _exclude = exclude;
    }

    public string Root => _root;

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedName();

    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    /// <summary>相対パスを検証して絶対パスを返す。失敗時は error に理由。</summary>
    public bool TryResolve(string relative, out string fullPath, out string normalized, out string? error)
    {
        fullPath = "";
        normalized = (relative ?? "").Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        error = Check(normalized);
        if (error is not null) return false;

        string candidate = Path.GetFullPath(Path.Combine(_root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            error = "作業フォルダの外を指しています。";
            return false;
        }

        // 途中のフォルダがジャンクション・シンボリックリンクなら拒否（作業フォルダ外へ書き込めてしまうため）
        string cur = _root;
        var segs = normalized.Split('/');
        for (int i = 0; i < segs.Length; i++)
        {
            cur = Path.Combine(cur, segs[i]);
            bool exists = i < segs.Length - 1 ? Directory.Exists(cur) : (File.Exists(cur) || Directory.Exists(cur));
            if (!exists) break;
            if (File.GetAttributes(cur).HasFlag(FileAttributes.ReparsePoint))
            {
                error = "リンク（ジャンクション・シンボリックリンク）を経由するパスには書き込みません。";
                return false;
            }
            if (i == segs.Length - 1 && Directory.Exists(cur))
            {
                error = "フォルダです。";
                return false;
            }
        }

        fullPath = candidate;
        return true;
    }

    private string? Check(string p)
    {
        if (p.Length == 0) return "パスが空です。";
        if (p.Length > 240) return "パスが長すぎます。";
        if (p.StartsWith('/') || p.StartsWith("//", StringComparison.Ordinal)) return "絶対パスは使えません。";
        if (p.Contains(':')) return "「:」を含むパス（ドライブ指定・代替データストリーム）は使えません。";
        if (p.EndsWith('/')) return "ファイル名がありません。";

        foreach (var seg in p.Split('/'))
        {
            if (seg.Length == 0) return "空のフォルダ名があります。";
            if (seg is "." or "..") return "「.」「..」は使えません。";
            if (seg.IndexOfAny(InvalidChars) >= 0) return $"使えない文字を含んでいます: {seg}";
            if (seg.EndsWith('.') || seg.EndsWith(' ')) return $"末尾がピリオドや空白の名前は使えません: {seg}";
            if (ReservedName().IsMatch(seg)) return $"予約されたデバイス名は使えません: {seg}";
        }

        if (_exclude.IsExcluded(p)) return "除外対象のパスです（設定 workspace.exclude）。";
        return null;
    }
}

/// <summary>
/// 除外パターン。"name/" はどの階層でもそのフォルダ名、"*.ext" などはファイル名のワイルドカード、
/// "/" を含むものは作業フォルダからの相対パスのワイルドカード。
/// </summary>
public sealed class ExcludeMatcher
{
    private readonly HashSet<string> _dirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Regex> _names = [];
    private readonly List<Regex> _paths = [];

    public ExcludeMatcher(IEnumerable<string> patterns)
    {
        foreach (var raw in patterns)
        {
            string p = raw.Trim().Replace('\\', '/');
            if (p.Length == 0) continue;
            if (p.EndsWith('/') && !p.TrimEnd('/').Contains('/') && !p.Contains('*')) _dirs.Add(p.TrimEnd('/'));
            else if (!p.Contains('/')) _names.Add(Glob(p));
            else _paths.Add(Glob(p.TrimStart('/').TrimEnd('/') + (p.EndsWith('/') ? "/**" : "")));
        }
    }

    private static Regex Glob(string g)
    {
        string re = "^" + Regex.Escape(g).Replace(@"\*\*", "\u0001").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]").Replace("\u0001", ".*") + "$";
        return new Regex(re, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public bool IsExcludedDirName(string name) => _dirs.Contains(name);

    public bool IsExcluded(string relativePath)
    {
        var segs = relativePath.Split('/');
        for (int i = 0; i < segs.Length - 1; i++)
            if (_dirs.Contains(segs[i])) return true;
        if (_names.Any(r => r.IsMatch(segs[^1]))) return true;
        return _paths.Any(r => r.IsMatch(relativePath));
    }
}
