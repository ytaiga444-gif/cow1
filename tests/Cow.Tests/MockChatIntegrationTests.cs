using Cow.Browser.Cdp;
using Cow.Core.Chat;
using Cow.Core.Sites;

namespace Cow.Tests;

/// <summary>
/// ヘッドレス Edge で模擬チャットページを開き、CDP 経由の送信〜応答取得を一通り確認する。
/// 実際の Copilot には接続しない。
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class MockChatIntegrationTests
{
    private static string? _profileDir;
    private static CdpBrowserDriver? _driver;
    private static CopilotSession? _session;

    [ClassInitialize]
    public static async Task Init(TestContext _)
    {
        try { CdpBrowserDriver.FindEdge(); }
        catch (CdpException) { Assert.Inconclusive("Edge が見つからないためスキップします。"); }

        var site = SiteLoader.Load(Path.Combine(AppContext.BaseDirectory, "sites", "mock.json"));
        _profileDir = Path.Combine(Path.GetTempPath(), "cow1-test-" + Guid.NewGuid().ToString("N"));
        _driver = new CdpBrowserDriver(new CdpBrowserOptions
        {
            UserDataDir = _profileDir,
            Port = 9555,
            Headless = true,
            StartUrl = site.StartUrl,
            ReuseTabUrlPrefixes = site.EffectiveUrlMatch,
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await _driver.StartAsync(cts.Token);
        _session = new CopilotSession(_driver, site);
        await _session.WaitUntilReadyAsync(null, cts.Token);
    }

    [ClassCleanup]
    public static async Task Cleanup()
    {
        var proc = _driver?.LaunchedProcess;
        if (_driver is not null) await _driver.DisposeAsync();
        try { proc?.Kill(entireProcessTree: true); proc?.WaitForExit(5000); } catch { }
        try { if (_profileDir is not null) Directory.Delete(_profileDir, true); } catch { }
    }

    [TestMethod]
    public async Task 送信して応答本文とコードブロックを取得できる()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var phases = new List<ChatPhase>();
        var resp = await _session!.SendAsync("テスト送信 123", new SyncProgress<ChatProgress>(p => phases.Add(p.Phase)), cts.Token);

        StringAssert.Contains(resp.Text, "受信しました: テスト送信 123");
        StringAssert.Contains(resp.Text, "FILE: hello.txt");
        Assert.HasCount(1, resp.CodeBlocks);
        Assert.AreEqual("text", resp.CodeBlocks[0].Language);
        // コードは textContent から取るので、特殊文字・日本語・改行がそのまま残る
        Assert.AreEqual("Hello from mock\n<tag> & \"quote\"\n日本語の行\n", resp.CodeBlocks[0].Text);
        CollectionAssert.Contains(phases, ChatPhase.Streaming);
        Assert.AreEqual(ChatPhase.Done, phases[^1]);
    }

    [TestMethod]
    public async Task 画像添付の調査は部品の増減を記録し中断しても結果を返す()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var survey = AttachmentSurvey.RunAsync(_driver!, _session!.Site, TimeSpan.FromSeconds(30), null, cts.Token);
        await Task.Delay(600);
        await _driver!.EvaluateAsync("""
            (() => {
              const d = document.createElement("div"); d.id = "att";
              d.innerHTML = "<div role=progressbar aria-label=up>.</div><img alt=pic src=data:image/gif;base64,R0lGODlhAQABAAAAACw=><input type=file accept=image/png hidden>";
              document.querySelector("#bar").append(d); return true;
            })()
            """, cts.Token);
        await Task.Delay(600);
        await _driver.EvaluateAsync("document.querySelector('#att').remove()", cts.Token);
        await Task.Delay(600);
        cts.Cancel();
        string s = await survey;

        StringAssert.Contains(s, "aria-label=\"送信\"");
        StringAssert.Contains(s, "+ img[alt=\"pic\"][src=data:]");
        StringAssert.Contains(s, "+ input[type=\"file\"][accept=\"image/png\"] (非表示)");
        StringAssert.Contains(s, "- div[role=\"progressbar\"][aria-label=\"up\"]");
        Assert.DoesNotContain("R0lGOD", s);
    }

    /// <summary>模擬ページの最後の応答として、リンクを 1 つ置く。</summary>
    private static Task AddLinkAsync(string href, CancellationToken ct) => _driver!.EvaluateAsync($$"""
        (() => {
          const d = document.createElement("div"); d.className = "msg bot added"; d.dataset.testid = "bot-message";
          const a = document.createElement("a"); a.textContent = "files.zip をダウンロード.zip"; a.href = "{{href}}"; a.download = "files.zip";
          d.append(a); document.querySelector("#log").append(d); return true;
        })()
        """, ct);

    private static string ZipDataUrl(params (string Name, string Text)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
            foreach (var (name, text) in files)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(text);
            }
        return "data:application/zip;base64," + Convert.ToBase64String(ms.ToArray());
    }

    [TestMethod]
    public async Task zipのリンクから受け取れる_終わると一時フォルダは空になる()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string dir = Path.Combine(_profileDir!, "dl");
        await AddLinkAsync(ZipDataUrl(("src/Hello.cs", "a"), ("web/js/app.js", "bc")), cts.Token);
        try
        {
            for (int i = 0; i < 2; i++) // 続けて 2 回受け取れる
            {
                string s = await DownloadSurvey.RunAsync(_driver!, _session!.Site, dir, TimeSpan.FromSeconds(10), cts.Token);
                StringAssert.Contains(s, "成功: files.zip");
                StringAssert.Contains(s, "src/Hello.cs（1 バイト）");
                StringAssert.Contains(s, "web/js/app.js（2 バイト）");
            }
            Assert.IsEmpty(Directory.GetFileSystemEntries(dir));
        }
        finally { await _driver!.EvaluateAsync("document.querySelectorAll('.added').forEach(e => e.remove())", CancellationToken.None); }
    }

    [TestMethod]
    public async Task 応答のzipを受け取り_次の応答では新しい方だけを見る()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        for (int i = 0; i < 2; i++)
        {
            var resp = await _session!.SendAsync("zip でください", null, cts.Token);
            Assert.AreEqual(1, await _session.FindZipLinksAsync(cts.Token));
            using var dir = Cow.Core.Files.DownloadFolder.Create(Path.Combine(_profileDir!, "dl3"));
            var f = await _session.DownloadZipAsync(dir.FullPath, cts.Token);
            using var s = File.OpenRead(f.Path);
            var r = Cow.Core.Proposals.ZipProposalReader.Merge(
                Cow.Core.Proposals.ResponseParser.Parse(resp.Segments), Cow.Core.Proposals.ZipProposalReader.Read(s, f.SuggestedName, 100000));
            CollectionAssert.AreEqual(new[] { "src/Hello.cs", "web/js/app.js" }, r.Files.Select(x => x.Path).ToArray());
            StringAssert.Contains(r.Files[1].Content, "こんにちは");
            CollectionAssert.AreEqual(new[] { "old/Unused.cs" }, r.Deletes.ToArray());
        }
        // 前の応答に zip があっても、最後の応答になければ受け取らない
        await _session!.SendAsync("ふつうの依頼", null, cts.Token);
        Assert.AreEqual(0, await _session.FindZipLinksAsync(cts.Token));
    }

    [TestMethod]
    public async Task ダウンロードが始まらなければ時間切れになる()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await AddLinkAsync("javascript:void(0)", cts.Token);
        try
        {
            string s = await DownloadSurvey.RunAsync(_driver!, _session!.Site, Path.Combine(_profileDir!, "dl2"), TimeSpan.FromSeconds(1), cts.Token);
            StringAssert.Contains(s, "失敗: TimeoutException");
        }
        finally { await _driver!.EvaluateAsync("document.querySelectorAll('.added').forEach(e => e.remove())", CancellationToken.None); }
    }

    [TestMethod]
    public async Task 複数行のテキストを送信できる_2回目は新しい応答を取る()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var resp = await _session!.SendAsync("1行目\n2行目", null, cts.Token);
        StringAssert.Contains(resp.Text, "1行目");
        StringAssert.Contains(resp.Text, "2行目");
        Assert.DoesNotContain("テスト送信 123", resp.Text);
    }

    [TestMethod]
    public async Task 送信のたびに準備確認しても会話は続く_ページを開き直さない()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var site = SiteLoader.Load(Path.Combine(AppContext.BaseDirectory, "sites", "mock.json"));
        // 会話ごとに URL が変わるサイト（copilot.cloud.microsoft/chat/conversation/...）を模して、ハッシュ付き URL にする
        await _driver!.NavigateAsync(site.StartUrl + "?fresh=1#conversation/abc", cts.Token); // クエリで必ず読み込み直す
        var session = new CopilotSession(_driver, site);

        await session.WaitUntilReadyAsync(null, cts.Token);
        await session.SendAsync("1通目", null, cts.Token);
        await session.WaitUntilReadyAsync(null, cts.Token);   // アプリは送信前に毎回これを呼ぶ
        await session.SendAsync("2通目", null, cts.Token);

        var n = await _driver.EvaluateAsync("document.querySelectorAll(\"[data-testid='bot-message']\").length", cts.Token);
        Assert.AreEqual(2, n.GetInt32(), "1 通目の応答が残っていない＝ページが開き直された");
    }

    /// <summary>安定待ちの時間。COW_TEST_STABLE_MS で上書きできる（0 にすると修正前の動きになり、失敗するはず）。</summary>
    private static int RerenderStableMillis =>
        int.TryParse(Environment.GetEnvironmentVariable("COW_TEST_STABLE_MS"), out var v) ? v : 2000;

    [TestMethod]
    public async Task 読み込み途中で入力欄が作り直されても_安定を待ってから送信する()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var site = SiteLoader.Load(Path.Combine(AppContext.BaseDirectory, "sites", "mock.json"));
        site.Ready.StableMillis = RerenderStableMillis; // 作り直し（1500ms 後）より長く待つ設定
        var session = new CopilotSession(_driver!, site);

        await _driver!.NavigateAsync(site.StartUrl + "?rerender=1500", cts.Token);
        try
        {
            var resp = await session.SendAsync("作り直し対策", null, cts.Token); // 画面が出た直後に送る
            StringAssert.Contains(resp.Text, "受信しました: 作り直し対策");
        }
        finally
        {
            await _driver.NavigateAsync(site.StartUrl, cts.Token);
        }
    }

    [TestMethod]
    public async Task Enterで送信されない画面では送信ボタンを押す()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var site = SiteLoader.Load(Path.Combine(AppContext.BaseDirectory, "sites", "mock.json"));
        var session = new CopilotSession(_driver!, site);

        await _driver!.NavigateAsync(site.StartUrl + "?noenter=1", cts.Token);
        try
        {
            var resp = await session.SendAsync("ボタン送信", null, cts.Token);
            StringAssert.Contains(resp.Text, "受信しました: ボタン送信");
        }
        finally
        {
            await _driver.NavigateAsync(site.StartUrl, cts.Token);
        }
    }

    [TestMethod]
    public async Task Copilot風のマークアップからファイル提案を取り出せる()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var site = SiteLoader.Load(Path.Combine(AppContext.BaseDirectory, "sites", "mock.json"));
        var session = new CopilotSession(_driver!, site);
        await _driver!.NavigateAsync(site.StartUrl + "?style=rich", cts.Token);
        try
        {
            var resp = await session.SendAsync("ファイルを作って", null, cts.Token);
            var parsed = Cow.Core.Proposals.ResponseParser.Parse(resp.Segments);

            Assert.IsEmpty(parsed.Warnings, string.Join("\n", parsed.Warnings));
            CollectionAssert.AreEqual(new[] { "hello.txt", "src/App.cs" }, parsed.Files.Select(f => f.Path).ToArray());
            Assert.AreEqual("namespace Demo;\n\npublic static class App\n{\n    public static string Name => \"デモ <App>\";\n}\n", parsed.Files[1].Content);
            Assert.AreEqual("csharp", parsed.Files[1].Language);
            CollectionAssert.AreEqual(new[] { "old/Unused.cs" }, parsed.Deletes.ToArray());
            Assert.IsFalse(resp.Segments.Any(s => !s.IsCode && s.Text.Contains("コピー")), "ボタンの文字は文章に含めない");
        }
        finally
        {
            await _driver.NavigateAsync(site.StartUrl, cts.Token);
        }
    }

    private const string ExpectedCsproj =
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n" +
        "    <TargetFramework>net10.0</TargetFramework>\n    <Nullable>enable</Nullable>\n  </PropertyGroup>\n\n</Project>\n";

    private async Task<(Cow.Core.Proposals.ParseResult parsed, ChatResponse resp)> SendOnEditorPage(string query)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var site = SiteLoader.Load(Path.Combine(AppContext.BaseDirectory, "sites", "mock.json"));
        var session = new CopilotSession(_driver!, site);
        await _driver!.NavigateAsync(site.StartUrl + query, cts.Token);
        try
        {
            var resp = await session.SendAsync("コンソールアプリを作って", null, cts.Token);
            return (Cow.Core.Proposals.ResponseParser.Parse(resp.Segments), resp);
        }
        finally
        {
            await _driver.NavigateAsync(site.StartUrl, cts.Token);
        }
    }

    [TestMethod]
    public async Task Copilotのコードエディター表示_コピーボタンで仮想スクロール外の行も全文取得する()
    {
        var (parsed, resp) = await SendOnEditorPage("?style=editor");

        var files = parsed.Files.Where(f => f.Path != "hello.txt").ToList();
        CollectionAssert.AreEqual(new[] { "HelloApp.csproj", "Program.cs" }, files.Select(f => f.Path).ToArray());
        Assert.AreEqual(ExpectedCsproj, files[0].Content);                          // 画面には 4 行しかないが全 9 行
        Assert.AreEqual("Console.WriteLine(\"Hello & <World>\");\n", files[1].Content);
        Assert.IsFalse(files.Any(f => f.MaybeIncomplete));
        Assert.IsTrue(resp.Segments.Where(s => s.IsCode && s.Text != "Hello from mock\n<tag> & \"quote\"\n日本語の行\n").All(s => s.Source == "copy"));
        Assert.IsEmpty(parsed.Warnings, string.Join("\n", parsed.Warnings));
    }

    [TestMethod]
    public async Task コピーボタンが無ければ画面の行から取り_欠けの可能性を警告する_応答全体のコピーは押さない()
    {
        var (parsed, _) = await SendOnEditorPage("?style=editor&nocopy=1");

        var csproj = parsed.Files.Single(f => f.Path == "HelloApp.csproj");
        // 画面にある 4 行（字下げの &nbsp; は空白に、空行は空に）
        Assert.AreEqual("<Project Sdk=\"Microsoft.NET.Sdk\">\n\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n", csproj.Content);
        Assert.IsTrue(csproj.MaybeIncomplete);
        Assert.HasCount(1, parsed.Warnings);
        StringAssert.Contains(parsed.Warnings[0], "HelloApp.csproj");

        var program = parsed.Files.Single(f => f.Path == "Program.cs");   // 全行表示されているので欠けなし
        Assert.AreEqual("Console.WriteLine(\"Hello & <World>\");\n", program.Content);
        Assert.IsFalse(program.MaybeIncomplete);
    }

    [TestMethod]
    public async Task セレクタ診断で必須キーが一致する()
    {
        var checks = await _session!.DiagnoseAsync(CancellationToken.None);
        Assert.IsGreaterThan(0, checks.Single(c => c.Key == SelectorKeys.Input).Count);
        Assert.IsGreaterThan(0, checks.Single(c => c.Key == SelectorKeys.SendButton).Count);
    }

    [TestMethod]
    public async Task 画面調査がJSONを返す()
    {
        string json = await _session!.SurveyAsync(CancellationToken.None);
        StringAssert.Contains(json, "\"inputs\"");
        StringAssert.Contains(json, "editor");
    }

    private sealed class SyncProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
