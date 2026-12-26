using System.Security.Cryptography;
using System.Text.Json;
using Cow.Core.Diff;
using Cow.Core.Proposals;

namespace Cow.Core.Files;

public sealed class WorkspaceSettings
{
    public string[] Exclude { get; set; } = [".git/", ".vs/", "bin/", "obj/", "node_modules/", "*.exe", "*.dll", "*.pdb", "*.zip"];
    public string NewFileEncoding { get; set; } = "utf-8";
    public string NewFileLineEnding { get; set; } = "crlf";

    /// <summary>これより大きいファイルは添付・変更しない。</summary>
    public int MaxFileBytes { get; set; } = 1024 * 1024;

    /// <summary>ファイルツリーに出す最大件数。</summary>
    public int MaxTreeFiles { get; set; } = 5000;
}

public enum ChangeKind { Create, Modify, Unchanged, Delete, Invalid }

/// <summary>ファイル提案 1 件を作業フォルダに当てはめた結果（まだ書き込んでいない）。</summary>
public sealed class PlannedChange
{
    public required string Path { get; init; }
    public required ChangeKind Kind { get; init; }
    public string FullPath { get; init; } = "";
    public string? Error { get; init; }
    public string? OldText { get; init; }
    public string? NewText { get; init; }
    public TextFormat? Format { get; init; }
    public int Added { get; init; }
    public int Removed { get; init; }

    /// <summary>計画時点の元ファイルのハッシュ（適用時に、その後変更されていないか確認する）。</summary>
    internal string? OriginalHash { get; init; }

    /// <summary>適用はできるが注意が必要なこと（内容が欠けている可能性など）。一覧では最初からチェックを外す。</summary>
    public string? Warning { get; set; }

    public bool CanApply => Kind is ChangeKind.Create or ChangeKind.Modify or ChangeKind.Delete;

    public string KindLabel => Kind switch
    {
        ChangeKind.Create => "新規",
        ChangeKind.Modify => "更新",
        ChangeKind.Unchanged => "変更なし",
        ChangeKind.Delete => "削除",
        _ => "不可",
    };
}

public sealed record ApplyResult(string BackupId, int Created, int Modified, int Deleted);

public sealed record UndoResult(string BackupId, IReadOnlyList<string> Restored, IReadOnlyList<string> Removed, IReadOnlyList<string> Skipped);

/// <summary>
/// 作業フォルダ。読み書きはすべてここを通し、作業フォルダ外・除外対象には触れない。
/// 適用のたびに &lt;作業フォルダ&gt;/.cow/backup/&lt;日時&gt;/ へ元ファイルを退避し、元に戻せるようにする。
/// </summary>
public sealed class Workspace
{
    public const string CowDir = ".cow";

    private readonly WorkspaceSettings _settings;
    private readonly ExcludeMatcher _exclude;
    private readonly PathGuard _guard;

    public Workspace(string root, WorkspaceSettings settings)
    {
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        _settings = settings;
        _exclude = new ExcludeMatcher(settings.Exclude.Append(CowDir + "/"));
        _guard = new PathGuard(root, _exclude);
    }

    public string Root => _guard.Root;
    private string BackupRoot => System.IO.Path.Combine(Root, CowDir, "backup");

    public bool TryResolve(string relative, out string fullPath, out string normalized, out string? error)
        => _guard.TryResolve(relative, out fullPath, out normalized, out error);

    // ---- 一覧・読み込み ----

    /// <summary>除外対象を除いたファイルの相対パス（/ 区切り、並び順はフォルダ優先の名前順）。</summary>
    public List<string> EnumerateFiles()
    {
        var list = new List<string>();
        Walk(Root, "");
        return list;

        void Walk(string dir, string rel)
        {
            if (list.Count >= _settings.MaxTreeFiles) return;
            IEnumerable<string> subdirs, files;
            try
            {
                subdirs = Directory.EnumerateDirectories(dir).Order(StringComparer.OrdinalIgnoreCase).ToList();
                files = Directory.EnumerateFiles(dir).Order(StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (UnauthorizedAccessException) { return; }

            foreach (var d in subdirs)
            {
                string name = System.IO.Path.GetFileName(d);
                if (_exclude.IsExcludedDirName(name)) continue;
                if (File.GetAttributes(d).HasFlag(FileAttributes.ReparsePoint)) continue;
                Walk(d, rel + name + "/");
            }
            foreach (var f in files)
            {
                if (list.Count >= _settings.MaxTreeFiles) return;
                string r = rel + System.IO.Path.GetFileName(f);
                if (!_exclude.IsExcluded(r)) list.Add(r);
            }
        }
    }

    /// <summary>ファイルのバイト数（中身は読まない）。ファイルがないか、対象外のパスなら null。</summary>
    public long? GetFileSize(string relative)
    {
        if (!TryResolve(relative, out var full, out _, out _)) return null;
        var info = new FileInfo(full);
        return info.Exists ? info.Length : null;
    }

    /// <summary>添付用にテキストとして読む。読めない場合は error。</summary>
    public TextContent? ReadText(string relative, out string? error)
    {
        if (!TryResolve(relative, out var full, out _, out error)) return null;
        if (!File.Exists(full)) { error = "ファイルがありません。"; return null; }
        var info = new FileInfo(full);
        if (info.Length > _settings.MaxFileBytes) { error = $"大きすぎます（{info.Length:N0} バイト）。"; return null; }
        byte[] bytes = File.ReadAllBytes(full);
        if (TextFileCodec.LooksBinary(bytes)) { error = "バイナリファイルです。"; return null; }
        return TextFileCodec.Decode(bytes, DefaultNewLine);
    }

    private string DefaultNewLine => _settings.NewFileLineEnding.Equals("lf", StringComparison.OrdinalIgnoreCase) ? "\n" : "\r\n";

    // ---- 計画 ----

    public List<PlannedChange> Plan(ParseResult parsed)
    {
        var list = new List<PlannedChange>();
        string? wrapper = SuspectedWrapper(parsed);
        foreach (var f in parsed.Files)
        {
            var c = PlanWrite(f.Path, f.Content);
            if (f.MaybeIncomplete && c.CanApply) c.Warning = "一部が欠けている可能性（画面の行から取得）";
            if (f.FromZip && wrapper is not null && c.CanApply) c.Warning = $"余分なフォルダ「{wrapper}」に入っている可能性（書き込む場所を確認）";
            list.Add(c);
        }
        foreach (var d in parsed.Deletes) list.Add(PlanDelete(d));
        return list;
    }

    /// <summary>
    /// zip の中身全体が余分なフォルダ 1 つに包まれていそうなら、そのフォルダ名。
    /// 本当に必要なフォルダかは判断できないため、呼び出し側は警告だけにとどめる。
    /// </summary>
    private string? SuspectedWrapper(ParseResult parsed)
    {
        var paths = parsed.Files.Where(f => f.FromZip).Select(f => f.Path).ToList();
        if (paths.Count == 0 || !paths[0].Contains('/')) return null;
        string top = paths[0][..paths[0].IndexOf('/')];
        if (!paths.All(p => p.StartsWith(top + "/", StringComparison.OrdinalIgnoreCase))) return null;
        // 不正なパスは PlanWrite が拒否するので、ここでは調べない
        if (paths.Any(p => !TryResolve(p, out _, out _, out _)) || Directory.Exists(System.IO.Path.Combine(Root, top))) return null;

        // 「hello.zip をダウンロード.zip」→「hello」
        string zipName = parsed.ZipName ?? "";
        int ext = zipName.IndexOf(".zip", StringComparison.OrdinalIgnoreCase);
        if (ext >= 0) zipName = zipName[..ext];
        if (top.Equals(zipName, StringComparison.OrdinalIgnoreCase) ||
            top.Equals(System.IO.Path.GetFileName(Root), StringComparison.OrdinalIgnoreCase)) return top;

        bool fitsWithoutTop = paths.Select(p => p[(top.Length + 1)..]).Any(p =>
            TryResolve(p, out var full, out _, out _) &&
            (File.Exists(full) || (p.Contains('/') && Directory.Exists(System.IO.Path.Combine(Root, p[..p.IndexOf('/')])))));
        return fitsWithoutTop ? top : null;
    }

    public PlannedChange PlanWrite(string relative, string content)
    {
        if (!TryResolve(relative, out var full, out var rel, out var error))
            return new PlannedChange { Path = rel, Kind = ChangeKind.Invalid, Error = error };

        if (!File.Exists(full))
        {
            var fmt = TextFileCodec.NewFileFormat(_settings.NewFileEncoding, _settings.NewFileLineEnding);
            string text = TextFileCodec.NormalizeNewLines(content, fmt.NewLine);
            if (!TextFileCodec.CanEncode(text, fmt))
                return new PlannedChange { Path = rel, Kind = ChangeKind.Invalid, Error = $"{fmt.EncodingName} で表せない文字を含んでいます。" };
            return new PlannedChange
            {
                Path = rel, Kind = ChangeKind.Create, FullPath = full, NewText = text, Format = fmt,
                Added = LineDiff.SplitLines(text).Length,
            };
        }

        byte[] bytes = File.ReadAllBytes(full);
        if (bytes.Length > _settings.MaxFileBytes)
            return new PlannedChange { Path = rel, Kind = ChangeKind.Invalid, Error = "既存ファイルが大きすぎるため変更しません。" };
        if (TextFileCodec.LooksBinary(bytes))
            return new PlannedChange { Path = rel, Kind = ChangeKind.Invalid, Error = "既存ファイルがバイナリのため変更しません。" };

        var old = TextFileCodec.Decode(bytes, DefaultNewLine);
        string newText = TextFileCodec.NormalizeNewLines(content, old.Format.NewLine);
        if (!TextFileCodec.CanEncode(newText, old.Format))
            return new PlannedChange { Path = rel, Kind = ChangeKind.Invalid, Error = $"元の文字コード（{old.Format.EncodingName}）で表せない文字を含んでいます。" };

        if (newText == old.Text)
            return new PlannedChange { Path = rel, Kind = ChangeKind.Unchanged, FullPath = full, OldText = old.Text, NewText = newText, Format = old.Format };

        var (added, removed) = LineDiff.Stats(LineDiff.Compute(old.Text, newText));
        return new PlannedChange
        {
            Path = rel, Kind = ChangeKind.Modify, FullPath = full, OldText = old.Text, NewText = newText, Format = old.Format,
            Added = added, Removed = removed, OriginalHash = Hash(bytes),
        };
    }

    public PlannedChange PlanDelete(string relative)
    {
        if (!TryResolve(relative, out var full, out var rel, out var error))
            return new PlannedChange { Path = rel, Kind = ChangeKind.Invalid, Error = error };
        if (!File.Exists(full))
            return new PlannedChange { Path = rel, Kind = ChangeKind.Invalid, Error = "削除対象のファイルがありません。" };

        byte[] bytes = File.ReadAllBytes(full);
        string? oldText = TextFileCodec.LooksBinary(bytes) ? null : TextFileCodec.Decode(bytes, DefaultNewLine).Text;
        return new PlannedChange
        {
            Path = rel, Kind = ChangeKind.Delete, FullPath = full, OldText = oldText,
            Removed = LineDiff.SplitLines(oldText).Length, OriginalHash = Hash(bytes),
        };
    }

    // ---- 適用・元に戻す ----

    private sealed class Manifest
    {
        public string Id { get; set; } = "";
        public DateTime Time { get; set; }
        public bool Undone { get; set; }
        public List<ManifestEntry> Entries { get; set; } = [];
    }

    private sealed class ManifestEntry
    {
        public string Path { get; set; } = "";
        public string Action { get; set; } = "";      // created | modified | deleted
        public string? WrittenHash { get; set; }      // 書き込んだ内容のハッシュ（元に戻す前の確認用）
    }

    private static readonly JsonSerializerOptions ManifestJson = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// 選ばれた変更を適用する。先に全件の前提（計画後に変更されていないか）を確認し、
    /// 1 件でも合わなければ何も書き込まずに例外を投げる。
    /// </summary>
    public ApplyResult Apply(IEnumerable<PlannedChange> changes)
    {
        var list = changes.Where(c => c.CanApply).ToList();
        if (list.Count == 0) throw new InvalidOperationException("適用する変更がありません。");

        var problems = new List<string>();
        foreach (var c in list)
        {
            bool exists = File.Exists(c.FullPath);
            if (c.Kind == ChangeKind.Create && exists) problems.Add($"{c.Path}: 提案後に同名のファイルが作られています。");
            if (c.Kind is ChangeKind.Modify or ChangeKind.Delete)
            {
                if (!exists) problems.Add($"{c.Path}: 提案後にファイルが削除されています。");
                else if (Hash(File.ReadAllBytes(c.FullPath)) != c.OriginalHash) problems.Add($"{c.Path}: 提案後にファイルが変更されています。");
            }
        }
        if (problems.Count > 0)
            throw new InvalidOperationException("適用を中止しました（何も書き込んでいません）。\n" + string.Join("\n", problems));

        string id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        string dir = System.IO.Path.Combine(BackupRoot, id);
        string filesDir = System.IO.Path.Combine(dir, "files");
        Directory.CreateDirectory(filesDir);

        var manifest = new Manifest { Id = id, Time = DateTime.Now };
        foreach (var c in list)
        {
            if (c.Kind is ChangeKind.Modify or ChangeKind.Delete)
            {
                string bak = System.IO.Path.Combine(filesDir, c.Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(bak)!);
                File.Copy(c.FullPath, bak, overwrite: true);
            }
        }

        int created = 0, modified = 0, deleted = 0;
        foreach (var c in list)
        {
            if (c.Kind == ChangeKind.Delete)
            {
                File.Delete(c.FullPath);
                manifest.Entries.Add(new ManifestEntry { Path = c.Path, Action = "deleted" });
                deleted++;
            }
            else
            {
                byte[] bytes = TextFileCodec.Encode(c.NewText!, c.Format!);
                WriteAtomic(c.FullPath, bytes);
                manifest.Entries.Add(new ManifestEntry { Path = c.Path, Action = c.Kind == ChangeKind.Create ? "created" : "modified", WrittenHash = Hash(bytes) });
                if (c.Kind == ChangeKind.Create) created++; else modified++;
            }
            SaveManifest(dir, manifest); // 途中で失敗しても、そこまでを元に戻せるように毎回保存
        }
        return new ApplyResult(id, created, modified, deleted);
    }

    /// <summary>まだ元に戻していない適用の一覧（新しい順）。</summary>
    public IReadOnlyList<(string Id, DateTime Time, int Count)> ListBackups()
    {
        if (!Directory.Exists(BackupRoot)) return [];
        return Directory.EnumerateDirectories(BackupRoot)
            .Select(d => LoadManifest(d))
            .Where(m => m is not null && !m.Undone && m.Entries.Count > 0)
            .OrderByDescending(m => m!.Id, StringComparer.Ordinal)
            .Select(m => (m!.Id, m.Time, m.Entries.Count))
            .ToList();
    }

    public UndoResult? UndoLast()
    {
        var last = ListBackups().FirstOrDefault();
        return last.Id is null ? null : Undo(last.Id);
    }

    /// <summary>
    /// 適用を元に戻す。適用後に人が手で変更したファイルは上書き・削除せずに skipped に入れる。
    /// </summary>
    public UndoResult Undo(string id)
    {
        string dir = System.IO.Path.Combine(BackupRoot, id);
        var m = LoadManifest(dir) ?? throw new InvalidOperationException($"バックアップが見つかりません: {id}");
        if (m.Undone) throw new InvalidOperationException($"すでに元に戻しています: {id}");

        var restored = new List<string>();
        var removed = new List<string>();
        var skipped = new List<string>();
        foreach (var e in Enumerable.Reverse(m.Entries))
        {
            if (!TryResolve(e.Path, out var full, out _, out var err)) { skipped.Add($"{e.Path}: {err}"); continue; }
            string bak = System.IO.Path.Combine(dir, "files", e.Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
            switch (e.Action)
            {
                case "created":
                    if (!File.Exists(full)) { skipped.Add($"{e.Path}: すでにありません。"); break; }
                    if (Hash(File.ReadAllBytes(full)) != e.WrittenHash) { skipped.Add($"{e.Path}: 適用後に変更されているため削除しません。"); break; }
                    File.Delete(full);
                    RemoveEmptyParents(full);
                    removed.Add(e.Path);
                    break;
                case "modified":
                    if (File.Exists(full) && Hash(File.ReadAllBytes(full)) != e.WrittenHash) { skipped.Add($"{e.Path}: 適用後に変更されているため戻しません。"); break; }
                    WriteAtomic(full, File.ReadAllBytes(bak));
                    restored.Add(e.Path);
                    break;
                case "deleted":
                    if (File.Exists(full)) { skipped.Add($"{e.Path}: 同名のファイルがあるため戻しません。"); break; }
                    WriteAtomic(full, File.ReadAllBytes(bak));
                    restored.Add(e.Path);
                    break;
            }
        }
        m.Undone = true;
        SaveManifest(dir, m);
        return new UndoResult(id, restored, removed, skipped);
    }

    private void RemoveEmptyParents(string fullFile)
    {
        var d = System.IO.Path.GetDirectoryName(fullFile);
        while (d is not null && d.Length > Root.Length && d.StartsWith(Root, StringComparison.OrdinalIgnoreCase)
               && Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any())
        {
            Directory.Delete(d);
            d = System.IO.Path.GetDirectoryName(d);
        }
    }

    private static void WriteAtomic(string full, byte[] bytes)
    {
        string dir = System.IO.Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        string tmp = System.IO.Path.Combine(dir, $".cowtmp-{Guid.NewGuid():N}");
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, full, overwrite: true);
    }

    private static void SaveManifest(string dir, Manifest m)
        => File.WriteAllText(System.IO.Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(m, ManifestJson));

    private static Manifest? LoadManifest(string dir)
    {
        string p = System.IO.Path.Combine(dir, "manifest.json");
        if (!File.Exists(p)) return null;
        try { return JsonSerializer.Deserialize<Manifest>(File.ReadAllText(p), ManifestJson); }
        catch (JsonException) { return null; }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
