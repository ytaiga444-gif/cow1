using Cow.Core.Chat;
using Cow.Core.Proposals;

namespace Cow.Tests;

[TestClass]
public sealed class ResponseParserTests
{
    private static ResponseSegment T(string s) => new(false, s);
    private static ResponseSegment C(string s, string lang = "") => new(true, s, lang);

    [TestMethod]
    public void FILE行の直後のコードブロックを全文として取り出す()
    {
        var r = ResponseParser.Parse([
            T("説明です。\nFILE: src/A.cs\n"), C("class A {}\n", "csharp"),
            T("FILE: src/B.cs"), C("class B {}\n"),
        ]);
        Assert.HasCount(2, r.Files);
        Assert.AreEqual("src/A.cs", r.Files[0].Path);
        Assert.AreEqual("class A {}\n", r.Files[0].Content);
        Assert.AreEqual("csharp", r.Files[0].Language);
        Assert.AreEqual("src/B.cs", r.Files[1].Path);
        Assert.IsEmpty(r.Warnings);
    }

    [TestMethod]
    [DataRow("**FILE:** `src/A.cs`")]
    [DataRow("### FILE: src/A.cs")]
    [DataRow("- FILE: \"src/A.cs\"")]
    [DataRow("📄 FILE：src/A.cs")]
    [DataRow("FILE: ./src/A.cs")]
    [DataRow("FILE: src\\A.cs")]
    [DataRow("FILE: src/A.cs（新規）")]
    [DataRow("FILE: src/A.cs (new)")]
    [DataRow("file: src/A.cs")]
    public void FILE行の飾りや表記ゆれを受け付ける(string line)
    {
        var r = ResponseParser.Parse([T(line + "\n"), C("x\n")]);
        Assert.HasCount(1, r.Files, string.Join("\n", r.Warnings));
        Assert.AreEqual("src/A.cs", r.Files[0].Path);
    }

    [TestMethod]
    public void 文中のFILEは指示とみなさない()
    {
        var r = ResponseParser.Parse([T("例えば FILE: a.cs のように書きます。\n"), C("x\n")]);
        Assert.IsEmpty(r.Files);
        Assert.HasCount(1, r.Warnings);
    }

    [TestMethod]
    [DataRow("// FILE: src/A.cs")]
    [DataRow("# FILE: src/A.cs")]
    [DataRow("<!-- FILE: src/A.cs -->")]
    public void コードブロック1行目のFILEも救済する(string first)
    {
        var r = ResponseParser.Parse([T("どうぞ\n"), C(first + "\nbody\n")]);
        Assert.HasCount(1, r.Files);
        Assert.AreEqual("src/A.cs", r.Files[0].Path);
        Assert.AreEqual("body\n", r.Files[0].Content);
    }

    [TestMethod]
    public void ファイル名のないコードブロックは警告して無視する()
    {
        var r = ResponseParser.Parse([T("実行例:\n"), C("dotnet build\n"), T("FILE: a.txt\n"), C("A\n")]);
        Assert.HasCount(1, r.Files);
        Assert.AreEqual("a.txt", r.Files[0].Path);
        Assert.HasCount(1, r.Warnings);
        StringAssert.Contains(r.Warnings[0], "1 個目");
    }

    [TestMethod]
    public void 同じパスが複数回なら最後を使う()
    {
        var r = ResponseParser.Parse([T("FILE: a.txt\n"), C("1\n"), T("FILE: A.TXT\n"), C("2\n")]);
        Assert.HasCount(1, r.Files);
        Assert.AreEqual("2\n", r.Files[0].Content);
        Assert.HasCount(1, r.Warnings);
    }

    [TestMethod]
    public void DELETEを取り出す_FILEと重なれば削除しない()
    {
        var r = ResponseParser.Parse([T("DELETE: old/x.cs\nDELETE: `keep.cs`\nFILE: keep.cs\n"), C("k\n")]);
        CollectionAssert.AreEqual(new[] { "old/x.cs" }, r.Deletes.ToArray());
        Assert.HasCount(1, r.Files);
        Assert.HasCount(1, r.Warnings);
    }

    [TestMethod]
    public void コードブロックが続かないFILEは警告する()
    {
        var r = ResponseParser.Parse([T("FILE: a.cs\nFILE: b.cs\n"), C("b\n"), T("FILE: c.cs\n")]);
        Assert.HasCount(1, r.Files);
        Assert.AreEqual("b.cs", r.Files[0].Path);
        Assert.HasCount(2, r.Warnings);
    }

    [TestMethod]
    public void 提案がなければ空()
    {
        var r = ResponseParser.Parse([T("こんにちは。")]);
        Assert.IsTrue(r.IsEmpty);
        Assert.IsEmpty(r.Warnings);
    }
}
