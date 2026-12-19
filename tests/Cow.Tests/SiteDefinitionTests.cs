using Cow.Core.Sites;

namespace Cow.Tests;

[TestClass]
public sealed class SiteDefinitionTests
{
    private static string SitesDir => Path.Combine(AppContext.BaseDirectory, "sites");

    [TestMethod]
    public void 同梱のサイト定義はすべて読み込める()
    {
        var errors = new List<string>();
        var sites = SiteLoader.LoadAll(SitesDir, errors);
        Assert.IsEmpty(errors, string.Join("\n", errors));
        CollectionAssert.IsSubsetOf(new[] { "mock", "m365-copilot" }, sites.Select(s => s.Id).ToArray());
    }

    [TestMethod]
    public void コメントと末尾カンマを許容し_キーは大小文字を区別しない()
    {
        var s = SiteLoader.Parse("""
            // comment
            {
              "id": "x", "startUrl": "https://example.com/chat",
              "selectors": { "Input": ["#a"], "responseItem": ["#b",], },
            }
            """);
        CollectionAssert.AreEqual(new[] { "#a" }, s.Get(SelectorKeys.Input));
        CollectionAssert.AreEqual(new[] { "https://example.com/" }, s.EffectiveUrlMatch);
        Assert.IsEmpty(s.Get(SelectorKeys.StopButton));
    }

    [TestMethod]
    public void M365はリダイレクト先のURLもサイト内とみなす()
    {
        var s = SiteLoader.Load(Path.Combine(SitesDir, "m365-copilot.json"));
        Assert.IsTrue(s.IsSiteUrl("https://copilot.cloud.microsoft/chat/conversation/6c7219d8-0000"));
        Assert.IsTrue(s.IsSiteUrl("https://m365.cloud.microsoft/chat"));
        Assert.IsFalse(s.IsSiteUrl("about:blank"));
        Assert.IsFalse(s.IsSiteUrl("https://login.microsoftonline.com/"));
    }

    [TestMethod]
    public void 必須セレクタが無いとエラー()
    {
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SiteLoader.Parse("""{ "id": "x", "startUrl": "https://e", "selectors": { "input": ["#a"] } }"""));
    }

    [TestMethod]
    public void submitがclickならsendButtonが必要()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => SiteLoader.Parse("""
            { "id": "x", "startUrl": "https://e", "submit": "click",
              "selectors": { "input": ["#a"], "responseItem": ["#b"] } }
            """));
    }

    [TestMethod]
    public void siteDirはファイルURLに展開される()
    {
        var s = SiteLoader.Load(Path.Combine(SitesDir, "mock.json"));
        StringAssert.StartsWith(s.StartUrl, "file:///");
        StringAssert.EndsWith(s.StartUrl, "/sites/mock/mock-chat.html");
        Assert.IsTrue(File.Exists(new Uri(s.StartUrl).LocalPath));
    }
}
