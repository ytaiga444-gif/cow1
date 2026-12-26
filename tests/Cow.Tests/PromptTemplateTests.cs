using Cow.Core.Chat;

namespace Cow.Tests;

[TestClass]
public sealed class PromptTemplateTests
{
    private string _dir = "";

    [TestInitialize]
    public void Init() => Directory.CreateDirectory(_dir = Path.Combine(Path.GetTempPath(), "cow1-tpl-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private void Put(string name, string text) => File.WriteAllText(Path.Combine(_dir, name), text);

    [TestMethod]
    [DataRow("\n")]
    [DataRow("\r\n")]
    public void 名前とルールと念押しを分けて読む(string nl)
    {
        var t = PromptTemplate.Parse("zip", string.Join(nl, "<!-- name: zip 形式 -->", "", "ルール1", "ルール2", "<!-- reminder -->", "念押し", ""));
        Assert.AreEqual("zip 形式", t.Name);
        Assert.AreEqual($"ルール1{nl}ルール2", t.Rules);
        Assert.AreEqual("念押し", t.Reminder);
    }

    [TestMethod]
    public void 標準を先頭にして読み_壊れたファイルは警告して飛ばす()
    {
        Put("a-review.md", "レビューしてください");
        Put("b-empty.md", "<!-- name: 空 -->\n<!-- reminder -->\nx");
        Put("c-twice.md", "r\n<!-- reminder -->\nx\n<!-- reminder -->\ny");
        Put("session-start.md", "標準ルール");
        Put("readme.txt", "対象外");
        var errors = new List<string>();

        var list = PromptTemplate.LoadAll(_dir, errors);

        CollectionAssert.AreEqual(new[] { "session-start", "a-review" }, list.Select(t => t.Name).ToArray());
        Assert.HasCount(2, errors);
        // 以前の書式の標準テンプレートには既定の念押しを付け、ほかには付けない
        Assert.AreEqual(PromptBuilder.DefaultReminder, list[0].Reminder);
        Assert.AreEqual("", list[1].Reminder);
    }

    [TestMethod]
    public void 以前の書式のreminderファイルは標準の念押しに使い_一覧には出さない()
    {
        Put("session-start.md", "標準ルール");
        Put("reminder.md", "独自の念押し\n");
        var t = PromptTemplate.LoadAll(_dir).Single();
        Assert.AreEqual("独自の念押し", t.Reminder);
    }

    [TestMethod]
    public void 同梱のテンプレートが読め_念押しが切り替わる()
    {
        var errors = new List<string>();
        var list = PromptTemplate.LoadAll(Path.Combine(AppContext.BaseDirectory, "templates"), errors);
        Assert.IsEmpty(errors);
        CollectionAssert.AreEqual(new[] { "01.session-start-zip", "02.session-start-codeblock", "03.change-zip", "04.change-codeblock" }, list.Select(t => t.Id).ToArray());

        string Later(PromptTemplate t) => new PromptBuilder(t.Rules, t.Reminder).Build("依頼", [], includeRules: false);
        foreach (int i in new[] { 0, 2 }) StringAssert.Contains(Later(list[i]), "1 つの zip");
        foreach (int i in new[] { 1, 3 }) StringAssert.Contains(Later(list[i]), "コードブロック");
        foreach (var t in list) Assert.DoesNotContain("<!--", t.Rules + t.Reminder);
    }
}
