using System.IO.Compression;
using System.Text;
using Cow.Core.Chat;
using Cow.Core.Files;
using Cow.Core.Proposals;

namespace Cow.Tests;

[TestClass]
public sealed class ZipProposalReaderTests
{
    private string _root = "";
    private Workspace _ws = null!;

    [TestInitialize]
    public void Init()
    {
        _root = Path.Combine(Path.GetTempPath(), "cow1-zip-" + Guid.NewGuid().ToString("N"), "app");
        Directory.CreateDirectory(_root);
        _ws = new Workspace(_root, new WorkspaceSettings());
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(Path.GetDirectoryName(_root)!, true); } catch { }
    }

    private void Put(string rel, string text)
    {
        string p = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    private static MemoryStream Zip(params (string Name, byte[] Data)[] entries)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (name, data) in entries)
            {
                using var s = zip.CreateEntry(name).Open();
                s.Write(data);
            }
        ms.Position = 0;
        return ms;
    }

    private static byte[] T(string s) => Encoding.UTF8.GetBytes(s);

    private static ParseResult Read(string name, params (string, byte[])[] entries) => ZipProposalReader.Read(Zip(entries), name, 1000);

    [TestMethod]
    public void フォルダだけの項目を飛ばして読み_既存ファイルの改行を保って適用できる()
    {
        Put("src/a.txt", "1\r\n2\r\n");
        var r = Read("x.zip", ("src/", []), ("src/a.txt", T("1\n3\n")), ("./web\\js/日本語.js", T("x")));
        CollectionAssert.AreEqual(new[] { "src/a.txt", "web/js/日本語.js" }, r.Files.Select(f => f.Path).ToArray());
        Assert.IsEmpty(r.Warnings);

        var plan = _ws.Plan(r);
        CollectionAssert.AreEqual(new[] { ChangeKind.Modify, ChangeKind.Create }, plan.Select(c => c.Kind).ToArray());
        Assert.IsTrue(plan.All(c => c.Warning is null));
        _ws.Apply(plan);
        Assert.AreEqual("1\r\n3\r\n", File.ReadAllText(Path.Combine(_root, "src/a.txt")));
    }

    [TestMethod]
    [DataRow("../evil.txt")]
    [DataRow("a/../../evil.txt")]
    [DataRow("C:/evil.txt")]
    [DataRow("/evil.txt")]
    [DataRow(".git/config")]
    public void 作業フォルダの外や除外対象は適用できない(string name)
    {
        var plan = _ws.Plan(Read("x.zip", (name, T("x"))));
        Assert.AreEqual(ChangeKind.Invalid, plan.Single().Kind);
    }

    [TestMethod]
    public void バイナリと大きすぎるファイルは警告して飛ばす()
    {
        var r = Read("x.zip", ("a.png", [1, 0, 2]), ("big.txt", new byte[1001]), ("ok.txt", T("ok")));
        Assert.AreEqual("ok.txt", r.Files.Single().Path);
        Assert.HasCount(2, r.Warnings);
    }

    [TestMethod]
    public void 全体の上限を超えたzipと壊れたzipは読まない()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => ZipProposalReader.Read(Zip(("a", T("1")), ("b", T("2"))), "x", 100, maxFiles: 1));
        Assert.ThrowsExactly<InvalidDataException>(() => ZipProposalReader.Read(Zip(("a", T("123")), ("b", T("456"))), "x", 100, maxTotalBytes: 5));
        Assert.ThrowsExactly<InvalidDataException>(() => ZipProposalReader.Read(new MemoryStream(T("not a zip")), "x", 100));
    }

    [TestMethod]
    [DataRow("my_app/src/a.txt", "x.zip", true, DisplayName = "外すと既存のフォルダに合う")]
    [DataRow("hello/lib/n.txt", "hello.zip をダウンロード.zip", true, DisplayName = "zip と同じ名前")]
    [DataRow("app/lib/n.txt", "x.zip", true, DisplayName = "作業フォルダと同じ名前")]
    [DataRow("lib/n.txt", "x.zip", false, DisplayName = "ただの新しいフォルダ")]
    [DataRow("src/n.txt", "src.zip", false, DisplayName = "実在するフォルダ")]
    public void 余分なフォルダに入っていそうなら警告する(string path, string zipName, bool warned)
    {
        Put("src/a.txt", "old");
        var c = _ws.Plan(Read(zipName, (path, T("new")))).Single();
        Assert.IsTrue(c.CanApply);
        Assert.AreEqual(warned, c.Warning is not null);
    }

    [TestMethod]
    public void 本文のDELETEと合わせ_重なったら知らせる()
    {
        var text = ResponseParser.Parse([
            new ResponseSegment(false, "FILE: a.txt"), new ResponseSegment(true, "本文の a"),
            new ResponseSegment(false, "DELETE: old.txt\nDELETE: b.txt")]);
        var r = ZipProposalReader.Merge(text, Read("x.zip", ("a.txt", T("zip の a")), ("b.txt", T("b"))));

        Assert.AreEqual("zip の a", r.Files.Single(f => f.Path == "a.txt").Content);
        CollectionAssert.AreEqual(new[] { "old.txt" }, r.Deletes.ToArray());
        Assert.HasCount(2, r.Warnings);
        Assert.AreEqual("x.zip", r.ZipName);
    }

    [TestMethod]
    public void 一時フォルダは使い終わると消え_残りものは自分で作った名前だけ掃除する()
    {
        string root = Path.Combine(_root, "dl");
        string path;
        using (var d = DownloadFolder.Create(root)) { path = d.FullPath; File.WriteAllText(Path.Combine(path, "f"), "x"); }
        Assert.IsFalse(Directory.Exists(path));

        var left = DownloadFolder.Create(root);
        Directory.CreateDirectory(Path.Combine(root, "mine"));
        DownloadFolder.CleanUp(root, TimeSpan.FromHours(1));
        Assert.IsTrue(Directory.Exists(left.FullPath));
        DownloadFolder.CleanUp(root, TimeSpan.Zero);
        Assert.IsFalse(Directory.Exists(left.FullPath));
        Assert.IsTrue(Directory.Exists(Path.Combine(root, "mine")));
    }
}
