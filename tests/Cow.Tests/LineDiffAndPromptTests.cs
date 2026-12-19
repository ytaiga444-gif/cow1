using Cow.Core.Chat;
using Cow.Core.Diff;

namespace Cow.Tests;

[TestClass]
public sealed class LineDiffTests
{
    [TestMethod]
    public void 追加と削除を数える()
    {
        var d = LineDiff.Compute("a\nb\nc\nd\n", "a\nB\nc\nd\ne\n");
        Assert.AreEqual((2, 1), LineDiff.Stats(d));
        string u = LineDiff.ToUnified(d);
        StringAssert.Contains(u, "-b");
        StringAssert.Contains(u, "+B");
        StringAssert.Contains(u, "+e");
    }

    [TestMethod]
    public void 同じならunifiedは空_改行コードの違いは無視()
    {
        var d = LineDiff.Compute("a\r\nb\r\n", "a\nb\n");
        Assert.AreEqual((0, 0), LineDiff.Stats(d));
        Assert.AreEqual("", LineDiff.ToUnified(d));
    }

    [TestMethod]
    public void 離れた変更は別のまとまりになる()
    {
        string old = string.Join("\n", Enumerable.Range(1, 40)) + "\n";
        string nw = old.Replace("\n5\n", "\nfive\n").Replace("\n35\n", "\nthirty-five\n");
        string u = LineDiff.ToUnified(LineDiff.Compute(old, nw));
        Assert.AreEqual(2, u.Split('\n').Count(l => l.StartsWith("@@")));
    }

    [TestMethod]
    public void 巨大な差分は全削除全追加にする()
    {
        var a = Enumerable.Range(0, 3000).Select(i => "a" + i).ToArray();
        var b = Enumerable.Range(0, 3000).Select(i => "b" + i).ToArray();
        var d = LineDiff.Compute(a, b);
        Assert.AreEqual((3000, 3000), LineDiff.Stats(d));
    }
}

[TestClass]
public sealed class PromptBuilderTests
{
    [TestMethod]
    public void 最初はルール付き_以降は念押しのみ()
    {
        var pb = new PromptBuilder("RULES", "REMIND");
        string first = pb.Build("作って", [], includeRules: true);
        StringAssert.StartsWith(first, "RULES");
        Assert.DoesNotContain("REMIND", first);

        string next = pb.Build("直して", [], includeRules: false);
        Assert.DoesNotContain("RULES", next);
        StringAssert.Contains(next, "REMIND");
        StringAssert.Contains(next, "## 依頼\n直して");
    }

    [TestMethod]
    public void 添付はFILE形式で_本文のバッククォートより長いフェンスを使う()
    {
        var pb = new PromptBuilder("", "");
        string s = pb.Build("見て", [new Attachment("docs/a.md", "```cs\nx\n```\n"), new Attachment("src/B.cs", "class B{}")], false);
        StringAssert.Contains(s, "FILE: docs/a.md\n````markdown\n```cs\nx\n```\n````\n");
        StringAssert.Contains(s, "FILE: src/B.cs\n```csharp\nclass B{}\n```\n");
    }
}
