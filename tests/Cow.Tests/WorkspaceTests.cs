using System.Text;
using Cow.Core.Files;
using Cow.Core.Proposals;

namespace Cow.Tests;

[TestClass]
public sealed class WorkspaceTests
{
    private string _root = "";
    private Workspace _ws = null!;

    [TestInitialize]
    public void Init()
    {
        _root = Path.Combine(Path.GetTempPath(), "cow1-ws-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _ws = new Workspace(_root, new WorkspaceSettings());
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string P(string rel) => Path.Combine(_root, rel.Replace('/', '\\'));

    private static ParseResult Files(params (string path, string content)[] files)
        => new(files.Select(f => new ParsedFile(f.path, f.content, "")).ToList(), [], []);

    // ---- パスの安全確認 ----

    [TestMethod]
    [DataRow("../x.txt")]
    [DataRow("a/../../x.txt")]
    [DataRow("C:/Windows/x.txt")]
    [DataRow("C:x.txt")]
    [DataRow("/etc/x")]
    [DataRow("\\\\server\\share\\x")]
    [DataRow("a.txt:stream")]
    [DataRow("con")]
    [DataRow("src/NUL.txt")]
    [DataRow("COM1")]
    [DataRow("a/b./c.txt")]
    [DataRow("a /c.txt")]
    [DataRow("a<b.txt")]
    [DataRow("")]
    [DataRow("src/")]
    [DataRow(".git/config")]
    [DataRow("src/bin/x.cs")]
    [DataRow(".cow/backup/x")]
    [DataRow("tool.exe")]
    public void 危険なパスや除外対象は拒否する(string rel)
    {
        Assert.IsFalse(_ws.TryResolve(rel, out _, out _, out var err), rel);
        Assert.IsNotNull(err);
    }

    [TestMethod]
    [DataRow("a.txt", "a.txt")]
    [DataRow("./src/A.cs", "src/A.cs")]
    [DataRow("src\\sub\\A.cs", "src/sub/A.cs")]
    [DataRow("日本語/ファイル.md", "日本語/ファイル.md")]
    [DataRow(".editorconfig", ".editorconfig")]
    public void 通常のパスは作業フォルダ内に解決する(string rel, string expected)
    {
        Assert.IsTrue(_ws.TryResolve(rel, out var full, out var norm, out var err), err);
        Assert.AreEqual(expected, norm);
        StringAssert.StartsWith(full, _root + "\\");
    }

    [TestMethod]
    public void ジャンクション経由のパスは拒否する()
    {
        string outside = Path.Combine(Path.GetTempPath(), "cow1-out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        // ジャンクションは管理者権限なしで作れる
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{P("link")}\" \"{outside}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using (var proc = System.Diagnostics.Process.Start(psi)!) proc.WaitForExit();
        if (!Directory.Exists(P("link"))) { Directory.Delete(outside); Assert.Inconclusive("ジャンクションを作成できない環境です。"); }
        try
        {
            Assert.IsFalse(_ws.TryResolve("link/x.txt", out _, out _, out var err));
            StringAssert.Contains(err, "リンク");
        }
        finally
        {
            Directory.Delete(P("link"));
            Directory.Delete(outside);
        }
    }

    // ---- 計画 ----

    [TestMethod]
    public void 新規ファイルは設定の文字コードと改行になる()
    {
        var plan = _ws.Plan(Files(("src/A.cs", "line1\nline2\n")));
        Assert.HasCount(1, plan);
        Assert.AreEqual(ChangeKind.Create, plan[0].Kind);
        Assert.AreEqual("line1\r\nline2\r\n", plan[0].NewText);
        Assert.AreEqual(2, plan[0].Added);
    }

    [TestMethod]
    public void 既存ファイルの文字コード_BOM_改行を保つ()
    {
        File.WriteAllBytes(P("bom.cs"), [.. new UTF8Encoding(true).GetPreamble(), .. Encoding.UTF8.GetBytes("a\nb\n")]);
        File.WriteAllBytes(P("sjis.txt"), TextFileCodec.ShiftJis.GetBytes("あ\r\nい\r\n"));

        var plan = _ws.Plan(Files(("bom.cs", "a\r\nB\r\n"), ("sjis.txt", "あ\nう\n")));
        _ws.Apply(plan);

        byte[] bom = File.ReadAllBytes(P("bom.cs"));
        CollectionAssert.AreEqual(new UTF8Encoding(true).GetPreamble(), bom[..3]);
        Assert.AreEqual("a\nB\n", Encoding.UTF8.GetString(bom[3..]));
        Assert.AreEqual("あ\r\nう\r\n", TextFileCodec.ShiftJis.GetString(File.ReadAllBytes(P("sjis.txt"))));
    }

    [TestMethod]
    public void 内容が同じなら変更なし_ShiftJISで表せない文字は不可()
    {
        File.WriteAllText(P("same.txt"), "x\r\ny\r\n");
        File.WriteAllBytes(P("sjis.txt"), TextFileCodec.ShiftJis.GetBytes("あ\r\n"));
        var plan = _ws.Plan(Files(("same.txt", "x\ny\n"), ("sjis.txt", "😀\n")));
        Assert.AreEqual(ChangeKind.Unchanged, plan[0].Kind);
        Assert.AreEqual(ChangeKind.Invalid, plan[1].Kind);
        Assert.IsFalse(plan[1].CanApply);
    }

    [TestMethod]
    public void バイナリと存在しない削除は不可()
    {
        File.WriteAllBytes(P("bin.dat"), [1, 0, 2, 3]);
        var plan = _ws.Plan(new ParseResult([new ParsedFile("bin.dat", "text", "")], ["nothing.txt"], []));
        Assert.AreEqual(ChangeKind.Invalid, plan[0].Kind);
        Assert.AreEqual(ChangeKind.Invalid, plan[1].Kind);
    }

    // ---- 適用・元に戻す ----

    [TestMethod]
    public void 適用して元に戻すと完全に元通りになる()
    {
        File.WriteAllText(P("keep.txt"), "old\r\n");
        File.WriteAllText(P("gone.txt"), "bye\r\n");
        var parsed = new ParseResult(
            [new ParsedFile("keep.txt", "new\n", ""), new ParsedFile("dir/sub/new.txt", "hello\n", "")], ["gone.txt"], []);

        var r = _ws.Apply(_ws.Plan(parsed));
        Assert.AreEqual((1, 1, 1), (r.Created, r.Modified, r.Deleted));
        Assert.AreEqual("new\r\n", File.ReadAllText(P("keep.txt")));
        Assert.IsTrue(File.Exists(P("dir/sub/new.txt")));
        Assert.IsFalse(File.Exists(P("gone.txt")));
        Assert.IsTrue(Directory.Exists(P(".cow/backup/" + r.BackupId)));

        var u = _ws.UndoLast()!;
        Assert.IsEmpty(u.Skipped);
        Assert.AreEqual("old\r\n", File.ReadAllText(P("keep.txt")));
        Assert.AreEqual("bye\r\n", File.ReadAllText(P("gone.txt")));
        Assert.IsFalse(File.Exists(P("dir/sub/new.txt")));
        Assert.IsFalse(Directory.Exists(P("dir")), "作成で増えた空フォルダも消える");
        Assert.IsNull(_ws.UndoLast(), "元に戻すのは 1 回だけ");
    }

    [TestMethod]
    public void 適用後に手で変更したファイルは元に戻さない()
    {
        File.WriteAllText(P("a.txt"), "1\r\n");
        _ws.Apply(_ws.Plan(Files(("a.txt", "2\n"), ("b.txt", "new\n"))));
        File.WriteAllText(P("a.txt"), "人が編集\r\n");
        File.WriteAllText(P("b.txt"), "人が編集\r\n");

        var u = _ws.UndoLast()!;
        Assert.HasCount(2, u.Skipped);
        Assert.AreEqual("人が編集\r\n", File.ReadAllText(P("a.txt")));
        Assert.AreEqual("人が編集\r\n", File.ReadAllText(P("b.txt")));
    }

    [TestMethod]
    public void 提案後にファイルが変わっていたら何も書き込まない()
    {
        File.WriteAllText(P("a.txt"), "1\r\n");
        var plan = _ws.Plan(Files(("a.txt", "2\n"), ("b.txt", "new\n")));
        File.WriteAllText(P("a.txt"), "別の変更\r\n");

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => _ws.Apply(plan));
        StringAssert.Contains(ex.Message, "a.txt");
        Assert.IsFalse(File.Exists(P("b.txt")));
        Assert.AreEqual("別の変更\r\n", File.ReadAllText(P("a.txt")));
    }

    [TestMethod]
    public void ファイル一覧は除外対象と_cowを含まない()
    {
        Directory.CreateDirectory(P("src/obj"));
        Directory.CreateDirectory(P(".git"));
        File.WriteAllText(P("src/A.cs"), "");
        File.WriteAllText(P("src/obj/x.cs"), "");
        File.WriteAllText(P(".git/config"), "");
        File.WriteAllText(P("app.exe"), "");
        File.WriteAllText(P("README.md"), "");
        _ws.Apply(_ws.Plan(Files(("new.txt", "x\n")))); // .cow/backup ができる

        CollectionAssert.AreEqual(new[] { "src/A.cs", "new.txt", "README.md" }, _ws.EnumerateFiles());
    }
}
