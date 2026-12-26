using System.Text.Json;
using Cow.Core;
using Cow.Core.Sites;

namespace Cow.Tests;

[TestClass]
public sealed class AppSettingsTests
{
    private static AppSettings Parse(string json) => JsonSerializer.Deserialize<AppSettings>(json, SiteLoader.JsonOptions)!;

    private static List<SiteDefinition> Sites() =>
        [new() { Id = "a", Limits = { MaxPromptChars = 12000 } }, new() { Id = "b", Limits = { MaxPromptChars = 8000 } }];

    private static int[] Limits(List<SiteDefinition> sites) => sites.Select(s => s.Limits.MaxPromptChars).ToArray();

    [TestMethod]
    public void 文字数の上限を指定するとすべてのサイトで優先される()
    {
        var sites = Sites();
        Assert.IsNull(Parse("""{ "maxPromptChars": 20000 }""").ApplyPromptLimit(sites));
        CollectionAssert.AreEqual(new[] { 20000, 20000 }, Limits(sites));
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("""{ "maxPromptChars": null }""")]
    public void 文字数の上限を指定しなければサイト定義の値を使う(string json)
    {
        var sites = Sites();
        Assert.IsNull(Parse(json).ApplyPromptLimit(sites));
        CollectionAssert.AreEqual(new[] { 12000, 8000 }, Limits(sites));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-5)]
    public void 文字数の上限が0以下なら警告してサイト定義の値を使う(int value)
    {
        var sites = Sites();
        string? warning = Parse($$"""{ "maxPromptChars": {{value}} }""").ApplyPromptLimit(sites);
        StringAssert.Contains(warning, "maxPromptChars");
        CollectionAssert.AreEqual(new[] { 12000, 8000 }, Limits(sites));
    }
}
