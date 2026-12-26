using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Win32;

namespace Cow.Browser.Cdp;

public sealed class CdpBrowserOptions
{
    /// <summary>msedge.exe のパス。空なら自動検出。</summary>
    public string? EdgePath { get; set; }

    /// <summary>専用のユーザーデータフォルダ。既定プロファイルではリモートデバッグが無効なため必須。</summary>
    public required string UserDataDir { get; set; }

    public int Port { get; set; } = 9333;

    /// <summary>操作対象タブが無いときに開く URL。</summary>
    public string StartUrl { get; set; } = "about:blank";

    /// <summary>既存タブを再利用する条件（URL の前方一致。いずれか）。空なら再利用しない。</summary>
    public string[] ReuseTabUrlPrefixes { get; set; } = [];

    /// <summary>テスト用。画面を出さずに起動する。</summary>
    public bool Headless { get; set; }

    public TimeSpan LaunchTimeout { get; set; } = TimeSpan.FromSeconds(20);
}

/// <summary>
/// Edge を専用プロファイル + --remote-debugging-port で起動し、CDP で操作する。
/// アプリ終了時も Edge は閉じない（ログイン状態を保ち、次回は再接続する）。
/// </summary>
public sealed class CdpBrowserDriver(CdpBrowserOptions options) : IBrowserDriver
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    private CdpConnection? _conn;
    private string? _sessionId;
    private string? _targetId;
    private Process? _launched;

    /// <summary>このドライバが起動した Edge のプロセス（既存に接続した場合は null）。</summary>
    public Process? LaunchedProcess => _launched;

    public bool IsConnected => _conn?.IsOpen == true && _sessionId is not null;

    public async Task StartAsync(CancellationToken ct)
    {
        if (IsConnected) return;
        await DisconnectAsync().ConfigureAwait(false);

        var version = await TryGetVersionAsync(ct).ConfigureAwait(false);
        if (version is null)
        {
            Launch();
            var sw = Stopwatch.StartNew();
            while (version is null)
            {
                if (sw.Elapsed > options.LaunchTimeout)
                    throw new CdpException(
                        $"Edge のデバッグポート {options.Port} に接続できません。" +
                        "ポリシー (RemoteDebuggingAllowed) で禁止されているか、ポートが他で使われている可能性があります。");
                await Task.Delay(300, ct).ConfigureAwait(false);
                version = await TryGetVersionAsync(ct).ConfigureAwait(false);
            }
        }

        string wsUrl = version.Value.GetProperty("webSocketDebuggerUrl").GetString()
            ?? throw new CdpException("webSocketDebuggerUrl が取得できません。");

        _conn = new CdpConnection();
        _conn.EventReceived += OnEvent;
        await _conn.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);
        await AttachAsync(ct).ConfigureAwait(false);
    }

    private async Task AttachAsync(CancellationToken ct)
    {
        var conn = _conn!;
        var targets = await conn.SendAsync("Target.getTargets", ct: ct).ConfigureAwait(false);
        var pages = targets.GetProperty("targetInfos").EnumerateArray()
            .Where(t => t.GetProperty("type").GetString() == "page")
            .Select(t => (id: t.GetProperty("targetId").GetString(), url: t.GetProperty("url").GetString() ?? ""))
            .ToList();

        // 1) サイトの URL のタブがあれば再利用（会話を続けられる）
        string? targetId = pages.FirstOrDefault(p => options.ReuseTabUrlPrefixes.Any(
            pre => p.url.StartsWith(pre, StringComparison.OrdinalIgnoreCase))).id;

        // 2) 起動直後の空タブ（about:blank / 新しいタブ）があれば、それを使ってサイトを開く
        bool navigate = false;
        if (targetId is null)
        {
            targetId = pages.FirstOrDefault(p => p.url is "about:blank" || p.url.StartsWith("edge://newtab", StringComparison.OrdinalIgnoreCase)).id;
            navigate = targetId is not null;
        }

        // 3) なければ新しいタブ
        if (targetId is null)
        {
            var created = await conn.SendAsync("Target.createTarget", new { url = options.StartUrl }, ct: ct).ConfigureAwait(false);
            targetId = created.GetProperty("targetId").GetString();
        }

        var attached = await conn.SendAsync("Target.attachToTarget", new { targetId, flatten = true }, ct: ct).ConfigureAwait(false);
        _targetId = targetId;
        _sessionId = attached.GetProperty("sessionId").GetString();

        await SendAsync("Page.enable", null, ct).ConfigureAwait(false);
        await SendAsync("Runtime.enable", null, ct).ConfigureAwait(false);
        if (navigate && options.StartUrl != "about:blank")
            await NavigateAsync(options.StartUrl, ct).ConfigureAwait(false);
    }

    private void OnEvent(string method, JsonElement p, string? sessionId)
    {
        // 人が操作対象のタブを閉じた場合など。次の StartAsync で取り直す。
        if (method == "Target.detachedFromTarget" &&
            p.TryGetProperty("sessionId", out var s) && s.GetString() == _sessionId)
        {
            _sessionId = null;
        }
    }

    private Task<JsonElement> SendAsync(string method, object? parameters, CancellationToken ct, TimeSpan? timeout = null)
    {
        if (_conn is null || _sessionId is null)
            throw new CdpException("ブラウザに接続していません。");
        return _conn.SendAsync(method, parameters, _sessionId, ct, timeout);
    }

    public async Task<string> GetUrlAsync(CancellationToken ct)
    {
        var v = await EvaluateAsync("location.href", ct).ConfigureAwait(false);
        return v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    }

    public async Task NavigateAsync(string url, CancellationToken ct)
    {
        await SendAsync("Page.navigate", new { url }, ct).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
        await Task.Delay(200, ct).ConfigureAwait(false);
        while (sw.Elapsed < TimeSpan.FromSeconds(30))
        {
            try
            {
                var state = await EvaluateAsync("document.readyState", ct).ConfigureAwait(false);
                if (state.ValueKind == JsonValueKind.String && state.GetString() == "complete") return;
            }
            catch (CdpException) { /* 遷移中は評価に失敗することがある */ }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    public async Task<JsonElement> EvaluateAsync(string expression, CancellationToken ct)
    {
        var r = await SendAsync("Runtime.evaluate", new
        {
            expression,
            returnByValue = true,
            awaitPromise = true,
            userGesture = true,
        }, ct).ConfigureAwait(false);

        if (r.TryGetProperty("exceptionDetails", out var ex))
        {
            string msg = ex.TryGetProperty("exception", out var e) && e.TryGetProperty("description", out var d)
                ? d.GetString() ?? ""
                : ex.GetProperty("text").GetString() ?? "";
            throw new CdpException("JS 実行エラー: " + msg);
        }
        var result = r.GetProperty("result");
        return result.TryGetProperty("value", out var v) ? v : default;
    }

    public Task InsertTextAsync(string text, CancellationToken ct)
        => SendAsync("Input.insertText", new { text }, ct);

    public async Task PressKeyAsync(string key, CancellationToken ct)
    {
        if (key != "Enter") throw new NotSupportedException($"未対応のキー: {key}");
        await SendAsync("Input.dispatchKeyEvent", new
        {
            type = "keyDown", key = "Enter", code = "Enter", text = "\r", unmodifiedText = "\r",
            windowsVirtualKeyCode = 13, nativeVirtualKeyCode = 13,
        }, ct).ConfigureAwait(false);
        await SendAsync("Input.dispatchKeyEvent", new
        {
            type = "keyUp", key = "Enter", code = "Enter", windowsVirtualKeyCode = 13, nativeVirtualKeyCode = 13,
        }, ct).ConfigureAwait(false);
    }

    public async Task ClickAsync(string cssSelector, CancellationToken ct)
    {
        string js = $$"""
            (() => {
              const el = document.querySelector({{JsonSerializer.Serialize(cssSelector)}});
              if (!el) return null;
              el.scrollIntoView({ block: 'center', inline: 'center' });
              const r = el.getBoundingClientRect();
              return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
            })()
            """;
        var pos = await EvaluateAsync(js, ct).ConfigureAwait(false);
        if (pos.ValueKind != JsonValueKind.Object)
            throw new CdpException($"クリック対象が見つかりません: {cssSelector}");
        double x = pos.GetProperty("x").GetDouble(), y = pos.GetProperty("y").GetDouble();

        await SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, ct).ConfigureAwait(false);
        await SendAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
        await SendAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
    }

    public async Task<DownloadedFile> DownloadAsync(string cssSelector, string directory, TimeSpan startTimeout, TimeSpan timeout, CancellationToken ct)
    {
        var conn = _conn ?? throw new CdpException("ブラウザに接続していません。");
        var began = new TaskCompletionSource<(string Guid, string Name, string Url)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(); // guid → completed / canceled
        using var progress = new SemaphoreSlim(0);

        void OnDownload(string method, JsonElement p, string? _)
        {
            if (method == "Browser.downloadWillBegin")
                began.TrySetResult((p.GetProperty("guid").GetString()!, p.GetProperty("suggestedFilename").GetString() ?? "", p.GetProperty("url").GetString() ?? ""));
            else if (method == "Browser.downloadProgress" && p.GetProperty("state").GetString() is "completed" or "canceled")
            {
                ended[p.GetProperty("guid").GetString()!] = p.GetProperty("state").GetString()!;
                progress.Release();
            }
        }

        var sw = Stopwatch.StartNew();
        string? guid = null;
        bool done = false;
        conn.EventReceived += OnDownload;
        try
        {
            // allowAndName: 保存の確認を出さず、ファイル名を guid にして保存する
            await conn.SendAsync("Browser.setDownloadBehavior",
                new { behavior = "allowAndName", downloadPath = Path.GetFullPath(directory), eventsEnabled = true }, ct: ct).ConfigureAwait(false);
            await ClickAsync(cssSelector, ct).ConfigureAwait(false);

            (string Guid, string Name, string Url) b;
            try { b = await began.Task.WaitAsync(startTimeout, ct).ConfigureAwait(false); }
            catch (TimeoutException) { throw new TimeoutException($"クリックしましたが、{startTimeout.TotalSeconds:F0} 秒以内にダウンロードが始まりませんでした。"); }
            guid = b.Guid;

            string? state;
            while (!ended.TryGetValue(b.Guid, out state))
            {
                var left = timeout - sw.Elapsed;
                if (left <= TimeSpan.Zero || !await progress.WaitAsync(left, ct).ConfigureAwait(false))
                    throw new TimeoutException($"ダウンロードが {timeout.TotalSeconds:F0} 秒以内に終わりませんでした。");
            }
            done = true;
            if (state == "canceled") throw new CdpException("ダウンロードが取り消されました（ブラウザまたは組織の設定で止められた可能性があります）。");
            string path = Path.Combine(directory, b.Guid);
            if (!File.Exists(path)) throw new CdpException("ダウンロードは完了しましたが、ファイルが見つかりません。");
            return new DownloadedFile(path, b.Name, b.Url, sw.Elapsed);
        }
        finally
        {
            conn.EventReceived -= OnDownload;
            // 中断されていても必ず戻す。戻さないと、人が行うダウンロードの保存先まで変わったままになる
            if (conn.IsOpen)
            {
                if (guid is not null && !done)
                    try { await conn.SendAsync("Browser.cancelDownload", new { guid }, timeout: TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (CdpException) { }
                try { await conn.SendAsync("Browser.setDownloadBehavior", new { behavior = "default" }, timeout: TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (CdpException) { }
            }
        }
    }

    public async Task BringToFrontAsync(CancellationToken ct)
    {
        await SendAsync("Page.bringToFront", null, ct).ConfigureAwait(false);
        if (_conn is not null && _targetId is not null)
            await _conn.SendAsync("Target.activateTarget", new { targetId = _targetId }, ct: ct).ConfigureAwait(false);
    }

    private async Task<JsonElement?> TryGetVersionAsync(CancellationToken ct)
    {
        try
        {
            return await Http.GetFromJsonAsync<JsonElement>($"http://127.0.0.1:{options.Port}/json/version", ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private void Launch()
    {
        string exe = string.IsNullOrWhiteSpace(options.EdgePath) ? FindEdge() : options.EdgePath!;
        if (!File.Exists(exe)) throw new CdpException($"Edge が見つかりません: {exe}");
        Directory.CreateDirectory(options.UserDataDir);

        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        psi.ArgumentList.Add($"--remote-debugging-port={options.Port}");
        psi.ArgumentList.Add($"--user-data-dir={options.UserDataDir}");
        psi.ArgumentList.Add("--no-first-run");
        psi.ArgumentList.Add("--no-default-browser-check");
        if (options.Headless) psi.ArgumentList.Add("--headless=new");
        psi.ArgumentList.Add("about:blank");
        _launched = Process.Start(psi) ?? throw new CdpException("Edge の起動に失敗しました。");
    }

    public static string FindEdge()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application\msedge.exe"),
        ];
        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        if (OperatingSystem.IsWindows())
        {
            const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe";
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using var k = hive.OpenSubKey(key);
                if (k?.GetValue(null) is string p && File.Exists(p)) return p;
            }
        }
        throw new CdpException("Edge (msedge.exe) が見つかりません。設定で edgePath を指定してください。");
    }

    private async Task DisconnectAsync()
    {
        if (_conn is not null)
        {
            _conn.EventReceived -= OnEvent;
            await _conn.DisposeAsync().ConfigureAwait(false);
        }
        _conn = null;
        _sessionId = null;
        _targetId = null;
    }

    public ValueTask DisposeAsync() => new(DisconnectAsync());
}
