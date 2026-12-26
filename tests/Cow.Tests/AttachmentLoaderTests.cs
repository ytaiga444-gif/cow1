using Cow.Core.Chat;
using Cow.Core.Files;

namespace Cow.Tests;

[TestClass]
public sealed class AttachmentLoaderTests
{
    private string _root = "";
    private Workspace _ws = null!;

    [TestInitialize]
    public void Init()
    {
        _root = Path.Combine(Path.GetTempPath(), "cow1-att-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _ws = new Workspace(_root, new WorkspaceSettings { MaxFileBytes = 100 });
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string P(string name) => Path.Combine(_root, name);

    [TestMethod]
    public void 選んだ後に編集した内容が読み込まれる()
    {
        File.WriteAllText(P("a.txt"), "old");
        string[] selected = ["a.txt"];
        Assert.AreEqual(3L, _ws.GetFileSize("a.txt"));

        File.WriteAllText(P("a.txt"), "new content");
        var r = AttachmentLoader.Load(_ws, selected);

        Assert.IsEmpty(r.Errors);
        Assert.AreEqual("new content", r.Attachments.Single().Text);
    }

    [TestMethod]
    public void 選んだ後に削除したファイルはエラーになる()
    {
        File.WriteAllText(P("a.txt"), "a");
        File.WriteAllText(P("b.txt"), "b");
        string[] selected = ["b.txt", "a.txt"];

        File.Delete(P("a.txt"));
        var r = AttachmentLoader.Load(_ws, selected);

        Assert.AreEqual("a.txt", r.Errors.Single().Path);
        Assert.IsNull(_ws.GetFileSize("a.txt"));
    }

    [TestMethod]
    public void 読めないファイルは全件の理由を返す()
    {
        File.WriteAllBytes(P("bin.dat"), [1, 0, 2]);
        File.WriteAllText(P("big.txt"), new string('x', 101));
        File.WriteAllText(P("locked.txt"), "x");
        File.WriteAllText(P("ok.txt"), "ok");
        using var hold = new FileStream(P("locked.txt"), FileMode.Open, FileAccess.Read, FileShare.None);

        var r = AttachmentLoader.Load(_ws, ["ok.txt", "locked.txt", "big.txt", "bin.dat"]);

        CollectionAssert.AreEqual(new[] { "big.txt", "bin.dat", "locked.txt" }, r.Errors.Select(e => e.Path).ToArray());
        Assert.IsTrue(r.Errors.All(e => e.Reason.Length > 0));
        Assert.AreEqual("ok.txt", r.Attachments.Single().Path);
    }
}
