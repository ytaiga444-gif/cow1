using Cow.Core;
using Cow.Core.Chat;

namespace Cow.Tests;

[TestClass]
public sealed class SessionRecorderTests
{
    private static readonly DateTime T = new(2026, 12, 26, 9, 8, 7);
    private string _dir = "";

    [TestInitialize]
    public void Init() => Directory.CreateDirectory(_dir = Path.Combine(Path.GetTempPath(), "cow1-rec-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static string Read(string? dir, string file) => File.ReadAllText(Path.Combine(dir!, file)).ReplaceLineEndings("\n");

    [TestMethod]
    public void 会話とログを追記して残す()
    {
        var r = new SessionRecorder();
        r.Start(_dir);
        Assert.IsFalse(Directory.Exists(r.CurrentDir), "書くものがないうちはフォルダを作らない");

        r.Notice(T, "知らせ 1\n2 行目");
        r.Message(T, "あなた", "依頼");
        r.Message(T, "Copilot", [new ResponseSegment(false, "説明"), new ResponseSegment(true, "a ``` b\n", "csharp")]);
        r.Log(T, LogLevel.Warn, "警告");
        r.Log(T, LogLevel.Info, "情報");

        Assert.AreEqual(Path.Combine(_dir, ".cow", "sessions"), Path.GetDirectoryName(r.CurrentDir));
        Assert.AreEqual("> 09:08:07  知らせ 1\n> 2 行目\n\n## あなた  09:08:07\n\n依頼\n\n## Copilot  09:08:07\n\n説明\n\n````csharp\na ``` b\n````\n\n",
            Read(r.CurrentDir, "chat.md"));
        Assert.AreEqual("09:08:07.000 [Warn] 警告\n09:08:07.000 [Info] 情報\n", Read(r.CurrentDir, "log.txt"));
    }

    [TestMethod]
    public void 始め直すと別のフォルダに残す()
    {
        var r = new SessionRecorder();
        r.Notice(T, "始める前のものは残さない");
        var dirs = new List<string>();
        for (int i = 0; i < 3; i++)
        {
            r.Start(_dir);
            r.Notice(T, "記録" + i);
            dirs.Add(r.CurrentDir!);
        }
        Assert.HasCount(3, dirs.Distinct().ToList());
        for (int i = 0; i < 3; i++) Assert.AreEqual($"> 09:08:07  記録{i}\n\n", Read(dirs[i], "chat.md"));
    }

    [TestMethod]
    public void 書き込めないときは一度だけ知らせ_直れば続きを残す()
    {
        string blocker = Path.Combine(_dir, ".cow");
        File.WriteAllText(blocker, "フォルダを作れないようにする");
        var r = new SessionRecorder();
        int failed = 0;
        r.Failed += _ => { failed++; r.Notice(T, "知らせの中で書いても繰り返さない"); };
        r.Start(_dir);
        r.Notice(T, "1");
        r.Log(T, LogLevel.Info, "2");
        Assert.AreEqual(1, failed);

        File.Delete(blocker);
        r.Notice(T, "3");
        Assert.AreEqual("> 09:08:07  3\n\n", Read(r.CurrentDir, "chat.md"));
    }
}
