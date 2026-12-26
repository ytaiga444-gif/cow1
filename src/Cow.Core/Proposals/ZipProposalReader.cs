using System.IO.Compression;
using Cow.Core.Files;

namespace Cow.Core.Proposals;

/// <summary>
/// Copilot から受け取った zip を読み、ファイル提案にする。ディスクには展開しない。
/// パスの安全性の検証は、コードブロックの提案と同じく <see cref="Workspace"/> が行う。
/// </summary>
public static class ZipProposalReader
{
    public const int MaxFiles = 500;
    public const long MaxTotalBytes = 20 * 1024 * 1024;

    /// <param name="zipName">画面に出す名前（ダウンロード時にページが付けた名前など）。</param>
    /// <param name="maxFileBytes">これより大きいファイルは飛ばして警告する。</param>
    /// <exception cref="InvalidDataException">zip として読めない、または全体の上限を超えている。</exception>
    public static ParseResult Read(Stream stream, string zipName, int maxFileBytes, int maxFiles = MaxFiles, long maxTotalBytes = MaxTotalBytes)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var files = new List<ParsedFile>();
        var warnings = new List<string>();
        long total = 0;
        int count = 0;

        foreach (var e in zip.Entries)
        {
            string path = ResponseParser.NormalizePath(e.FullName);
            if (path.EndsWith('/') || path.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)) continue; // フォルダだけの項目など
            if (++count > maxFiles) throw new InvalidDataException($"zip のファイル数が多すぎます（上限 {maxFiles:N0} 件）。");

            // 項目に書かれたサイズは偽れるので、実際に展開した量で数える
            byte[]? bytes = ReadLimited(e, maxFileBytes);
            if (bytes is null)
            {
                warnings.Add($"{path} は大きすぎるため、対象外にしました（上限 {maxFileBytes:N0} バイト）。");
                continue;
            }
            total += bytes.Length;
            if (total > maxTotalBytes) throw new InvalidDataException($"zip の中身が大きすぎます（上限 {maxTotalBytes:N0} バイト）。");
            if (TextFileCodec.LooksBinary(bytes))
            {
                warnings.Add($"{path} は画像などのバイナリのため、対象外にしました。");
                continue;
            }

            int dup = files.FindIndex(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (dup >= 0)
            {
                warnings.Add($"{path} が zip の中に複数あります。最後のものを使います。");
                files.RemoveAt(dup);
            }
            files.Add(new ParsedFile(path, TextFileCodec.Decode(bytes, "\n").Text, "") { FromZip = true });
        }
        if (count == 0) warnings.Add("zip にファイルが入っていません。");
        return new ParseResult(files, [], warnings) { ZipName = zipName };
    }

    /// <summary>応答の本文から取り出した提案（DELETE: など）と、zip の中身を合わせる。同じファイルは zip を優先する。</summary>
    public static ParseResult Merge(ParseResult text, ParseResult zip)
    {
        var inZip = zip.Files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var warnings = text.Warnings.Concat(zip.Warnings).ToList();
        foreach (var f in text.Files.Where(f => inZip.Contains(f.Path)))
            warnings.Add($"{f.Path} は本文と zip の両方にあります。zip のものを使います。");
        foreach (var d in text.Deletes.Where(inZip.Contains))
            warnings.Add($"{d} は zip と DELETE: の両方に出てきました。削除は行いません。");
        return new ParseResult(
            [.. zip.Files, .. text.Files.Where(f => !inZip.Contains(f.Path))],
            text.Deletes.Where(d => !inZip.Contains(d)).ToList(),
            warnings) { ZipName = zip.ZipName };
    }

    /// <summary>limit を超えたら null（それ以上は展開しない）。</summary>
    private static byte[]? ReadLimited(ZipArchiveEntry entry, int limit)
    {
        using var s = entry.Open();
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = s.Read(buf)) > 0)
        {
            if (ms.Length + n > limit) return null;
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }
}
