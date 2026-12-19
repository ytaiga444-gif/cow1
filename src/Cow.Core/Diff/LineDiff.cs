using System.Text;

namespace Cow.Core.Diff;

public enum DiffOp { Equal, Insert, Delete }

public readonly record struct DiffLine(DiffOp Op, string Text, int OldNo, int NewNo);

/// <summary>
/// 行単位の差分（LCS）。共通の先頭・末尾を除いてから DP で計算する。
/// 中間部分が大きすぎる場合（行数の積が上限超え）は「全削除＋全追加」として扱う。
/// </summary>
public static class LineDiff
{
    public const long MaxCells = 4_000_000;

    public static string[] SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    public static List<DiffLine> Compute(string? oldText, string? newText)
        => Compute(SplitLines(oldText), SplitLines(newText));

    public static List<DiffLine> Compute(string[] a, string[] b)
    {
        int pre = 0;
        while (pre < a.Length && pre < b.Length && a[pre] == b[pre]) pre++;
        int suf = 0;
        while (suf < a.Length - pre && suf < b.Length - pre && a[a.Length - 1 - suf] == b[b.Length - 1 - suf]) suf++;

        var result = new List<DiffLine>(Math.Max(a.Length, b.Length) + 8);
        for (int i = 0; i < pre; i++) result.Add(new DiffLine(DiffOp.Equal, a[i], i + 1, i + 1));

        int n = a.Length - pre - suf, m = b.Length - pre - suf;
        if ((long)n * m > MaxCells)
        {
            for (int i = 0; i < n; i++) result.Add(new DiffLine(DiffOp.Delete, a[pre + i], pre + i + 1, 0));
            for (int j = 0; j < m; j++) result.Add(new DiffLine(DiffOp.Insert, b[pre + j], 0, pre + j + 1));
        }
        else
        {
            // lcs[i, j] = a[pre+i..] と b[pre+j..] の LCS 長
            var lcs = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
                for (int j = m - 1; j >= 0; j--)
                    lcs[i, j] = a[pre + i] == b[pre + j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

            int x = 0, y = 0;
            while (x < n || y < m)
            {
                if (x < n && y < m && a[pre + x] == b[pre + y])
                {
                    result.Add(new DiffLine(DiffOp.Equal, a[pre + x], pre + x + 1, pre + y + 1)); x++; y++;
                }
                else if (y < m && (x == n || lcs[x, y + 1] >= lcs[x + 1, y]))
                {
                    result.Add(new DiffLine(DiffOp.Insert, b[pre + y], 0, pre + y + 1)); y++;
                }
                else
                {
                    result.Add(new DiffLine(DiffOp.Delete, a[pre + x], pre + x + 1, 0)); x++;
                }
            }
        }

        for (int k = 0; k < suf; k++)
        {
            int i = a.Length - suf + k, j = b.Length - suf + k;
            result.Add(new DiffLine(DiffOp.Equal, a[i], i + 1, j + 1));
        }
        return result;
    }

    public static (int Added, int Removed) Stats(IEnumerable<DiffLine> lines)
        => (lines.Count(l => l.Op == DiffOp.Insert), lines.Count(l => l.Op == DiffOp.Delete));

    /// <summary>unified 形式に近いテキスト（前後 context 行）。変更がなければ空文字。</summary>
    public static string ToUnified(IReadOnlyList<DiffLine> lines, int context = 3)
    {
        var sb = new StringBuilder();
        int i = 0;
        while (i < lines.Count)
        {
            if (lines[i].Op == DiffOp.Equal) { i++; continue; }
            int start = Math.Max(0, i - context);
            int end = i;
            // 変更の塊を、間の一致行が 2*context 以下ならまとめる
            while (end < lines.Count)
            {
                if (lines[end].Op != DiffOp.Equal) { end++; continue; }
                int run = 0;
                while (end + run < lines.Count && lines[end + run].Op == DiffOp.Equal) run++;
                if (end + run >= lines.Count || run > context * 2) { end = Math.Min(lines.Count, end + context); break; }
                end += run;
            }
            int oldStart = lines.Skip(start).Take(end - start).Select(l => l.OldNo).FirstOrDefault(n => n > 0);
            int newStart = lines.Skip(start).Take(end - start).Select(l => l.NewNo).FirstOrDefault(n => n > 0);
            sb.Append("@@ -").Append(oldStart).Append(" +").Append(newStart).AppendLine(" @@");
            for (int k = start; k < end; k++)
            {
                char c = lines[k].Op switch { DiffOp.Insert => '+', DiffOp.Delete => '-', _ => ' ' };
                sb.Append(c).AppendLine(lines[k].Text);
            }
            i = end;
        }
        return sb.ToString();
    }
}
