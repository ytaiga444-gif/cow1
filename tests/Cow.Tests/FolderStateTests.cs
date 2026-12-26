using Cow.Core.Files;

namespace Cow.Tests;

[TestClass]
public sealed class FolderStateTests
{
    private string _dir = "";

    [TestInitialize]
    public void Init() => Directory.CreateDirectory(_dir = Path.Combine(Path.GetTempPath(), "cow1-fs-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [TestMethod]
    public void 既定はOFFで_フォルダごとに覚える()
    {
        string a = Path.Combine(_dir, "a"), b = Path.Combine(_dir, "b");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        Assert.IsFalse(FolderState.Load(a).SkipApplyConfirm);

        new FolderState { SkipApplyConfirm = true }.Save(a);
        Assert.IsTrue(FolderState.Load(a).SkipApplyConfirm);
        Assert.IsFalse(FolderState.Load(b).SkipApplyConfirm);

        new FolderState().Save(a);
        Assert.IsFalse(FolderState.Load(a).SkipApplyConfirm);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("{ 壊れている")]
    [DataRow("null")]
    [DataRow("{ \"SkipApplyConfirm\": \"yes\" }")]
    public void 読めないときは確認を省略しない(string json)
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".cow"));
        File.WriteAllText(Path.Combine(_dir, ".cow", "state.json"), json);
        Assert.IsFalse(FolderState.Load(_dir).SkipApplyConfirm);
    }
}
