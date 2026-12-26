using System.Diagnostics;
using System.Text.Json;
using Cow.Browser;
using Cow.Core.Sites;

namespace Cow.Core.Chat;

public sealed record CodeBlock(string Language, string Text);

/// <summary>応答を表示順に「文章」と「コードブロック」に分けたもの。FILE: 行とコードの対応付けに使う。</summary>
public sealed record ResponseSegment(bool IsCode, string Text, string Language = "")
{
    /// <summary>コードの取得方法: "copy"（コピーボタン）/ "dom"（画面の行）。</summary>
    public string Source { get; init; } = "";

    /// <summary>画面に表示された行だけから取ったため、一部が欠けている可能性がある。</summary>
    public bool MaybeIncomplete { get; init; }
}

public sealed record ChatResponse(string Text, IReadOnlyList<ResponseSegment> Segments, TimeSpan Elapsed)
{
    public IReadOnlyList<CodeBlock> CodeBlocks { get; } =
        Segments.Where(s => s.IsCode).Select(s => new CodeBlock(s.Language, s.Text)).ToList();
}

public enum ChatPhase { Sending, WaitingFirstToken, Streaming, Done }

public sealed record ChatProgress(ChatPhase Phase, int Chars, TimeSpan Elapsed);

public sealed record SelectorCheck(string Key, string Selector, int Count, int Visible, string? Error);

public sealed class NotLoggedInException() : Exception("Copilot の入力欄が見つかりません。ブラウザでログインしてください。");

/// <summary>
/// サイト定義に従って Copilot の Web 画面を操作する（送信・完了待ち・応答取得・診断）。
/// </summary>
public sealed class CopilotSession(IBrowserDriver driver, SiteDefinition site, FileLogger? log = null)
{
    public SiteDefinition Site => site;

    // セレクタ配列の先頭から順に試す共通関数。各評価式の先頭に埋め込む。
    private const string Prelude = """
        const __q = (sels) => { for (const s of sels) { try { const e = document.querySelector(s); if (e) return e; } catch (e) {} } return null; };
        const __qa = (sels) => { for (const s of sels) { try { const l = document.querySelectorAll(s); if (l.length) return [...l]; } catch (e) {} } return []; };
        const __vis = (e) => !!(e && e.getClientRects().length > 0);
        """;

    private string Sel(string key) => JsonSerializer.Serialize(site.Get(key));

    private Task<JsonElement> Eval(string body, CancellationToken ct)
        => driver.EvaluateAsync($"(() => {{\n{Prelude}\n{body}\n}})()", ct);

    /// <summary>
    /// サイトを開き、入力欄が安定して存在する（＝ログイン済みで画面の構築が終わった）まで待つ。
    /// 未ログインならブラウザを前面に出して待ち続ける。
    /// </summary>
    public async Task WaitUntilReadyAsync(IProgress<string>? status, CancellationToken ct)
    {
        string url = await driver.GetUrlAsync(ct).ConfigureAwait(false);
        if (!site.IsSiteUrl(url))
        {
            log?.Info($"サイト外の URL のため開き直します: {url}");
            status?.Report($"{site.StartUrl} を開いています…");
            await driver.NavigateAsync(site.StartUrl, ct).ConfigureAwait(false);
        }

        status?.Report("画面の読み込み完了を待っています…");
        var firstTry = TimeSpan.FromMilliseconds(site.Ready.StableMillis) + TimeSpan.FromSeconds(8);
        if (await WaitInputStableAsync(firstTry, ct).ConfigureAwait(false) is not null)
        {
            status?.Report("準備完了");
            return;
        }

        log?.Warn("入力欄が見つからない、または安定しません。ログイン待ちに入ります。");
        status?.Report("ブラウザでログインしてください（入力欄が表示されるまで待機中）…");
        try { await driver.BringToFrontAsync(ct).ConfigureAwait(false); } catch (Exception ex) { log?.Debug(ex.Message); }

        while (await WaitInputStableAsync(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false) is null) { }
        status?.Report("準備完了");
    }

    /// <summary>入力欄の状態。Mark は要素ごとに振る識別子（要素が作り直されると変わる）。</summary>
    private sealed record InputProbe(string State, long Mark, int Len, string Head);

    private async Task<InputProbe> ProbeInputAsync(CancellationToken ct)
    {
        try
        {
            var r = await Eval($$"""
                const el = __q({{Sel(SelectorKeys.Input)}});
                if (!__vis(el)) return { state: 'none', mark: 0, len: 0, head: '' };
                if (document.readyState !== 'complete') return { state: 'loading', mark: 0, len: 0, head: '' };
                if (__vis(__q({{Sel(SelectorKeys.Loading)}}))) return { state: 'busy', mark: 0, len: 0, head: '' };
                if (!el.__cowMark) el.__cowMark = Math.floor(Math.random() * 1e9) + 1;
                const t = (el.isContentEditable ? el.innerText : (el.value ?? '')) || '';
                return { state: 'ok', mark: el.__cowMark, len: t.trim().length, head: t.replace(/\s+/g, '').slice(0, 40) };
                """, ct).ConfigureAwait(false);
            return new InputProbe(r.GetProperty("state").GetString() ?? "", r.GetProperty("mark").GetInt64(),
                r.GetProperty("len").GetInt32(), r.GetProperty("head").GetString() ?? "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new InputProbe("error", 0, 0, ""); // ページ遷移中など
        }
    }

    /// <summary>
    /// 入力欄が同じ要素のまま Ready.StableMillis 続くまで待つ。成功ならその要素の Mark、タイムアウトなら null。
    /// </summary>
    private async Task<long?> WaitInputStableAsync(TimeSpan timeout, CancellationToken ct)
    {
        var stable = TimeSpan.FromMilliseconds(site.Ready.StableMillis);
        var sw = Stopwatch.StartNew();
        long mark = 0;
        var since = TimeSpan.Zero;
        string lastState = "";
        while (sw.Elapsed < timeout)
        {
            var p = await ProbeInputAsync(ct).ConfigureAwait(false);
            if (p.State != lastState) { log?.Debug($"入力欄の状態: {p.State}"); lastState = p.State; }
            if (p.State == "ok")
            {
                if (p.Mark != mark)
                {
                    if (mark != 0) log?.Debug("入力欄が作り直されました。安定を待ち直します。");
                    mark = p.Mark;
                    since = sw.Elapsed;
                }
                else if (sw.Elapsed - since >= stable)
                {
                    return mark;
                }
            }
            else
            {
                mark = 0;
            }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        return null;
    }

    public async Task<bool> IsInputPresentAsync(CancellationToken ct)
        => (await ProbeInputAsync(ct).ConfigureAwait(false)).State == "ok";

    /// <summary>新しい会話を始める。newChatButton が無ければ startUrl を開き直す。</summary>
    public async Task NewChatAsync(CancellationToken ct)
    {
        string? sel = await ResolveAsync(SelectorKeys.NewChatButton, ct).ConfigureAwait(false);
        if (sel is not null) await driver.ClickAsync(sel, ct).ConfigureAwait(false);
        else await driver.NavigateAsync(site.StartUrl, ct).ConfigureAwait(false);
        await Task.Delay(800, ct).ConfigureAwait(false);
    }

    /// <summary>テキストを送信し、応答が完了するまで待って本文とコードブロックを返す。</summary>
    public async Task<ChatResponse> SendAsync(string text, IProgress<ChatProgress>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("送信テキストが空です。", nameof(text));
        if (text.Length > site.Limits.MaxPromptChars)
            throw new ArgumentException($"送信テキストが上限 {site.Limits.MaxPromptChars} 文字を超えています（{text.Length} 文字）。分割送信は未実装です。");

        var sw = Stopwatch.StartNew();
        var c = site.Completion;
        progress?.Report(new ChatProgress(ChatPhase.Sending, 0, sw.Elapsed));

        // 1)〜2) 入力欄の安定を待つ → 入力して確認 → 送信して確認。
        //        入力欄が作り直されて入力が失われていたら、最初からやり直す（最大 3 回）。
        string expectedHead = new string(text.Where(ch => !char.IsWhiteSpace(ch)).Take(10).ToArray());
        const int maxAttempts = 3;
        Snapshot before;
        for (int attempt = 1; ; attempt++)
        {
            if (attempt > maxAttempts)
                throw new InvalidOperationException(
                    "入力欄にテキストを入れて送信できませんでした。画面が読み込み中のままか、selectors.input が違う可能性があります。");

            long? mark = await TryInputAsync(text, expectedHead, attempt, maxAttempts, ct).ConfigureAwait(false);
            if (mark is null) continue;

            before = await SnapshotAsync(ct).ConfigureAwait(false);
            log?.Debug($"送信前: 応答数={before.Count}");
            if (await SubmitAndConfirmAsync(mark.Value, before, ct).ConfigureAwait(false)) break;

            log?.Warn($"送信前に入力欄が作り直され、入力が失われました。やり直します（試行 {attempt}/{maxAttempts}）。");
        }
        log?.Info($"送信しました（{text.Length} 文字）");

        // 3) 新しい応答要素が現れるのを待つ
        progress?.Report(new ChatProgress(ChatPhase.WaitingFirstToken, 0, sw.Elapsed));
        Snapshot snap;
        bool sawStop = false;
        while (true)
        {
            await Task.Delay(c.PollMillis, ct).ConfigureAwait(false);
            snap = await SnapshotAsync(ct).ConfigureAwait(false);
            sawStop |= snap.Stop;
            if (snap.Count > before.Count) break;
            if (sw.Elapsed > TimeSpan.FromSeconds(c.FirstResponseTimeoutSeconds))
                throw new TimeoutException(sawStop
                    ? $"送信と生成（停止ボタン）は確認できましたが、応答要素が見つかりません。selectors.responseItem を確認してください（現在の一致数 {snap.Count}）。"
                    : $"{c.FirstResponseTimeoutSeconds} 秒以内に応答が始まりませんでした。selectors.responseItem / stopButton を確認してください（現在の一致数 {snap.Count}）。");
        }

        // 2) 停止ボタンが消え、本文が一定時間変化しなくなるまで待つ
        string lastText = snap.Text;
        var lastChange = sw.Elapsed;
        while (true)
        {
            progress?.Report(new ChatProgress(ChatPhase.Streaming, lastText.Length, sw.Elapsed));
            if (!snap.Stop && lastText.Length > 0 && sw.Elapsed - lastChange >= TimeSpan.FromMilliseconds(c.StableMillis))
                break;
            if (sw.Elapsed > TimeSpan.FromSeconds(c.TimeoutSeconds))
            {
                log?.Warn($"応答が {c.TimeoutSeconds} 秒で完了しませんでした。途中までの内容を返します。");
                break;
            }
            await Task.Delay(c.PollMillis, ct).ConfigureAwait(false);
            snap = await SnapshotAsync(ct).ConfigureAwait(false);
            if (snap.Text != lastText) { lastText = snap.Text; lastChange = sw.Elapsed; }
        }

        var resp = await ExtractLastAsync(sw.Elapsed, ct).ConfigureAwait(false);
        progress?.Report(new ChatProgress(ChatPhase.Done, resp.Text.Length, sw.Elapsed));
        log?.Info($"応答を取得しました（{resp.Text.Length} 文字、コードブロック {resp.CodeBlocks.Count} 個、{sw.Elapsed.TotalSeconds:F1} 秒）");
        return resp;
    }

    private const string DownloadMark = "data-cow-zip";

    /// <summary>
    /// 最後の応答にある zip のリンクを探し、目印を付ける。戻り値は見つかった数（複数なら最後のものに付ける）。
    /// 本文に .zip とあるのにリンクがまだなければ、少しだけ待つ。
    /// </summary>
    public async Task<int> FindZipLinksAsync(CancellationToken ct)
    {
        if (site.Get(SelectorKeys.DownloadLink).Length == 0) return 0;
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var r = await Eval($$"""
                document.querySelectorAll('[{{DownloadMark}}]').forEach(e => e.removeAttribute('{{DownloadMark}}'));
                const items = __qa({{Sel(SelectorKeys.ResponseItem)}});
                const last = items[items.length - 1];
                if (!last) return { count: 0, wait: false };
                let links = [];
                for (const s of {{Sel(SelectorKeys.DownloadLink)}}) {
                  try { links = [...last.querySelectorAll(s)].filter(__vis); } catch (e) {}
                  if (links.length) break;
                }
                if (links.length) links[links.length - 1].setAttribute('{{DownloadMark}}', '1');
                return { count: links.length, wait: /\.zip/i.test(last.innerText) };
                """, ct).ConfigureAwait(false);
            int count = r.GetProperty("count").GetInt32();
            if (count > 0 || !r.GetProperty("wait").GetBoolean() || sw.Elapsed > TimeSpan.FromSeconds(3)) return count;
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
    }

    /// <summary><see cref="FindZipLinksAsync"/> で見つけたリンクをクリックし、directory に受け取る。</summary>
    public async Task<DownloadedFile> DownloadZipAsync(string directory, CancellationToken ct)
    {
        var f = await driver.DownloadAsync($"[{DownloadMark}]", directory, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        log?.Info($"zip を受け取りました: {f.SuggestedName}（{f.Elapsed.TotalSeconds:F1} 秒）");
        return f;
    }

    /// <summary>
    /// 入力欄の安定を待ってから入力し、同じ入力欄にテキストが入ったことを確認する。
    /// 成功なら入力欄の Mark、失敗（作り直された・反映されない）なら null。
    /// </summary>
    private async Task<long?> TryInputAsync(string text, string expectedHead, int attempt, int maxAttempts, CancellationToken ct)
    {
        long mark = await WaitInputStableAsync(TimeSpan.FromSeconds(site.Ready.TimeoutSeconds), ct).ConfigureAwait(false)
            ?? throw new NotLoggedInException();

        // 入力欄にフォーカスし、既存の内容を選択 → insertText で置き換える
        var focused = await Eval($$"""
            const el = __q({{Sel(SelectorKeys.Input)}});
            if (!el || el.__cowMark !== {{mark}}) return false;
            el.focus();
            if (el.isContentEditable) {
              const s = getSelection(); s.removeAllRanges();
              const r = document.createRange(); r.selectNodeContents(el); s.addRange(r);
            } else if (typeof el.select === 'function') { el.select(); }
            return true;
            """, ct).ConfigureAwait(false);
        if (focused.ValueKind != JsonValueKind.True)
        {
            log?.Warn($"入力欄が作り直されました（試行 {attempt}/{maxAttempts}）。");
            return null;
        }

        await driver.InsertTextAsync(text, ct).ConfigureAwait(false);
        await Task.Delay(400, ct).ConfigureAwait(false);
        var p = await ProbeInputAsync(ct).ConfigureAwait(false);
        if (p.State == "ok" && p.Mark == mark && p.Head.StartsWith(expectedHead, StringComparison.Ordinal))
            return mark;

        log?.Warn($"入力が反映されていません（試行 {attempt}/{maxAttempts}、状態={p.State}、要素{(p.Mark == mark ? "同一" : "変化")}）。");
        return null;
    }

    /// <summary>
    /// 送信し、送信されたことを確認する。true = 送信できた、false = 入力欄が作り直されて入力が失われた（やり直すべき）。
    /// 送信の判定: 応答の増加 / 停止ボタン / 「同じ」入力欄が空になった。
    /// 入力欄が「別の要素」に変わって空になっただけなら、2 秒待っても兆候がなければ入力が失われたとみなす（二重送信防止のため待つ）。
    /// </summary>
    private async Task<bool> SubmitAndConfirmAsync(long mark, Snapshot before, CancellationToken ct)
    {
        if (site.Submit == "click") await ClickSendAsync(ct).ConfigureAwait(false);
        else await driver.PressKeyAsync("Enter", ct).ConfigureAwait(false);

        bool fallbackClicked = site.Submit == "click";
        var sw = Stopwatch.StartNew();
        TimeSpan? lostSince = null;
        while (true)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            var snap = await SnapshotAsync(ct).ConfigureAwait(false);
            if (snap.Count > before.Count || snap.Stop) return true;

            var p = await ProbeInputAsync(ct).ConfigureAwait(false);
            if (p.State == "ok" && p.Len == 0)
            {
                if (p.Mark == mark) return true;
                lostSince ??= sw.Elapsed;
                if (sw.Elapsed - lostSince >= TimeSpan.FromSeconds(2)) return false;
                continue;
            }
            lostSince = null;

            if (!fallbackClicked && sw.Elapsed > TimeSpan.FromSeconds(3) && site.Get(SelectorKeys.SendButton).Length > 0)
            {
                fallbackClicked = true;
                log?.Warn("Enter で送信されなかったため、送信ボタンをクリックします。");
                try { await ClickSendAsync(ct).ConfigureAwait(false); } catch (InvalidOperationException ex) { log?.Warn(ex.Message); }
            }
            if (sw.Elapsed > TimeSpan.FromSeconds(site.Ready.SubmitConfirmSeconds))
                throw new InvalidOperationException(
                    "送信されたことを確認できません（入力欄にテキストが残っています）。selectors.sendButton と submit の設定を確認してください。");
        }
    }

    private async Task ClickSendAsync(CancellationToken ct)
    {
        string sel = await WaitResolveEnabledAsync(SelectorKeys.SendButton, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("送信ボタンが見つからないか、押せる状態になりません。");
        await driver.ClickAsync(sel, ct).ConfigureAwait(false);
    }

    private sealed record Snapshot(int Count, string Text, bool Stop);

    private async Task<Snapshot> SnapshotAsync(CancellationToken ct)
    {
        var r = await Eval($$"""
            const items = __qa({{Sel(SelectorKeys.ResponseItem)}});
            const last = items[items.length - 1];
            const stop = __q({{Sel(SelectorKeys.StopButton)}});
            return { count: items.length, text: last ? last.innerText : '', stop: __vis(stop) && !stop.disabled };
            """, ct).ConfigureAwait(false);
        return new Snapshot(r.GetProperty("count").GetInt32(), r.GetProperty("text").GetString() ?? "", r.GetProperty("stop").GetBoolean());
    }

    private async Task<ChatResponse> ExtractLastAsync(TimeSpan elapsed, CancellationToken ct)
    {
        string codeSels = JsonSerializer.Serialize(site.Get(SelectorKeys.CodeBlock) is { Length: > 0 } cs ? cs : ["pre code"]);
        // 応答要素を表示順にたどり、文章（ブロック要素の境目で改行）とコードブロックに分ける。ボタンの文字は除く。
        // コードの取り出し方（コードブロックごと）:
        //   1) 近くの「コピー」ボタン（codeCopyButton）を押し、ページが書こうとしたクリップボードの内容を横取りする
        //      → 仮想スクロールで画面外の行が DOM に無くても全文が取れる。実際のクリップボードは変更しない。
        //   2) 取れなければ、行要素（codeLine。例: [data-line-index]）をつなぐ。無ければ textContent。
        //      このとき行番号の欠けやスクロール可能な表示なら「一部しか取れていない可能性」として partial を立てる。
        var r = await driver.EvaluateAsync($$"""
            (async () => {
            {{Prelude}}
            const items = __qa({{Sel(SelectorKeys.ResponseItem)}});
            const last = items[items.length - 1];
            if (!last) return { text: '', segs: [] };
            const codeSels = {{codeSels}};
            const lineSels = {{Sel(SelectorKeys.CodeLine)}};
            const copySels = {{Sel(SelectorKeys.CodeCopyButton)}};
            const matchesAny = (e, sels) => sels.some(s => { try { return e.matches(s); } catch (x) { return false; } });
            const isCode = (e) => matchesAny(e, codeSels);
            const sleep = (ms) => new Promise(res => setTimeout(res, ms));

            // コードブロック（入れ子の内側は除く）
            const roots = [];
            const collect = (n) => { for (const c of n.children) { if (isCode(c)) roots.push(c); else collect(c); } };
            collect(last);

            // クリップボード書き込みの横取り（1 度だけ仕掛ける。capture 中以外は本来の動作）
            const clip = window.__cowClip || (window.__cowClip = (() => {
              const st = { capture: false, buf: null };
              const cb = navigator.clipboard;
              if (cb) {
                const wt = cb.writeText ? cb.writeText.bind(cb) : null;
                const w = cb.write ? cb.write.bind(cb) : null;
                cb.writeText = (t) => { if (st.capture) { st.buf = String(t); return Promise.resolve(); } return wt ? wt(t) : Promise.resolve(); };
                cb.write = async (list) => {
                  if (!st.capture) return w ? w(list) : undefined;
                  for (const it of list) {
                    if (it.types.includes('text/plain')) { st.buf = await (await it.getType('text/plain')).text(); return; }
                  }
                  st.buf = '';
                };
              }
              document.addEventListener('copy', (e) => {
                if (!st.capture) return;
                const a = document.activeElement;
                st.buf = (a && typeof a.value === 'string' && a.value)
                  ? a.value.slice(a.selectionStart ?? 0, a.selectionEnd ?? a.value.length)
                  : String(getSelection());
                e.preventDefault();
              }, true);
              return st;
            })());

            const findCopyButton = (root) => {
              let e = root.parentElement;
              // 応答要素そのもの（応答全体のコピーボタンがある階層）までは上がらない
              for (let i = 0; i < 6 && e && e !== last && last.contains(e); i++, e = e.parentElement) {
                if (roots.filter(x => e.contains(x)).length > 1) return null;   // 他のコードブロックの範囲に入った
                for (const s of copySels) {
                  try { const b = e.querySelector(s); if (b && !root.contains(b)) return b; } catch (x) {}
                }
              }
              return null;
            };

            // 仮想スクロールの検出: 縦スクロールする容器の中で、最後に描画された行より下に
            // まだ描画されていない領域（1 行分以上）が残っていれば、画面外の行が DOM に無いとみなす。
            // （横スクロールバーがあるだけ、の場合は対象外）
            const hasUnrenderedTail = (root, lastLine) => {
              const lr = lastLine.getBoundingClientRect();
              for (let e = root, i = 0; e && i < 4; e = e.parentElement, i++) {
                const oy = getComputedStyle(e).overflowY;
                if (!(oy === 'auto' || oy === 'scroll') || e.scrollHeight <= e.clientHeight + 4) continue;
                const contentBottom = lr.bottom - e.getBoundingClientRect().top + e.scrollTop;
                if (contentBottom < e.scrollHeight - Math.max(lr.height, 8)) return true;
              }
              return false;
            };

            const domText = (root) => {
              let lines = [];
              for (const s of lineSels) { try { lines = [...root.querySelectorAll(s)]; if (lines.length) break; } catch (x) {} }
              // 行要素の無い普通のコードブロック（pre code など）は textContent で全文が取れる
              if (!lines.length) return { text: root.textContent, partial: false };
              const idx = lines.map(l => parseInt(l.getAttribute('data-line-index') ?? 'x', 10));
              const hasIdx = idx.every(n => !isNaN(n));
              let arr = lines.map((l, i) => ({
                i: hasIdx ? idx[i] : i,
                t: l.getAttribute('data-line-empty') === 'true' ? '' : l.textContent.replace(/\u00a0/g, ' ')
              }));
              let partial = hasUnrenderedTail(root, lines[lines.length - 1]);
              if (hasIdx) {
                arr.sort((a, b) => a.i - b.i);
                arr = arr.filter((x, k) => k === 0 || x.i !== arr[k - 1].i);
                partial = partial || arr[0].i !== 0 || arr.some((x, k) => k > 0 && x.i !== arr[k - 1].i + 1);
              }
              return { text: arr.map(x => x.t).join('\n') + '\n', partial };
            };

            const info = new Map();
            for (const root of roots) {
              const d = domText(root);
              let res = { text: d.text, via: 'dom', partial: d.partial };
              const btn = findCopyButton(root);
              if (btn) {
                clip.capture = true; clip.buf = null;
                try {
                  btn.click();
                  for (let k = 0; k < 30 && clip.buf === null; k++) await sleep(50);
                } finally { clip.capture = false; }
                if (typeof clip.buf === 'string' && clip.buf.length > 0) {
                  let t = clip.buf.replace(/\r\n/g, '\n');
                  if (!t.endsWith('\n')) t += '\n';
                  // 照合: 画面に見えている最初の行がコピー内容に含まれること（別のボタンを押した場合の誤取得を防ぐ）
                  const first = (d.text.split('\n').find(l => l.trim()) || '').trim();
                  if (!first || t.includes(first)) res = { text: t, via: 'copy', partial: false };
                }
              }
              info.set(root, res);
            }

            const langOf = (e) => {
              for (const x of [e, e.parentElement]) {
                const m = ((x && typeof x.className === 'string') ? x.className : '').match(/language-([\w+#-]+)/);
                if (m) return m[1];
              }
              return '';
            };
            const BLOCK = /^(P|DIV|LI|UL|OL|H[1-6]|TR|TABLE|THEAD|TBODY|SECTION|ARTICLE|BLOCKQUOTE|HEADER|FOOTER|PRE|HR)$/;
            const SKIP = /^(BUTTON|SCRIPT|STYLE|TEMPLATE|svg|SVG)$/;
            const segs = []; let buf = '';
            const nl = () => { if (buf && !buf.endsWith('\n')) buf += '\n'; };
            const flush = () => { if (buf.trim()) segs.push({ code: false, text: buf, lang: '', via: '', partial: false }); buf = ''; };
            const walk = (n) => {
              if (n.nodeType === 3) { buf += n.nodeValue; return; }
              if (n.nodeType !== 1) return;
              if (isCode(n)) {
                flush();
                const c = info.get(n) || { text: n.textContent, via: 'dom', partial: false };
                segs.push({ code: true, text: c.text, lang: langOf(n), via: c.via, partial: c.partial });
                return;
              }
              const tag = n.tagName;
              if (SKIP.test(tag)) return;
              if (tag === 'BR') { buf += '\n'; return; }
              const block = BLOCK.test(tag);
              if (block) nl();
              for (const c of n.childNodes) walk(c);
              if (block) nl(); else if (tag === 'TD' || tag === 'TH') buf += '\t';
            };
            walk(last); flush();
            return { text: last.innerText, segs };
            })()
            """, ct).ConfigureAwait(false);

        var segs = r.GetProperty("segs").EnumerateArray()
            .Select(e => new ResponseSegment(e.GetProperty("code").GetBoolean(),
                e.GetProperty("text").GetString() ?? "", e.GetProperty("lang").GetString() ?? "")
            {
                Source = e.GetProperty("via").GetString() ?? "",
                MaybeIncomplete = e.GetProperty("partial").GetBoolean(),
            })
            .ToList();
        foreach (var s in segs.Where(s => s.IsCode))
            log?.Debug($"コードブロック: {LineCount(s.Text)} 行、取得方法={(s.Source == "copy" ? "コピーボタン" : "画面の行")}{(s.MaybeIncomplete ? "、一部欠けている可能性あり" : "")}");
        string text = CleanText(r.GetProperty("text").GetString() ?? "");
        segs = segs.Select(s => s.IsCode ? s : s with { Text = CleanText(s.Text) }).Where(s => s.IsCode || s.Text.Trim().Length > 0).ToList();
        return new ChatResponse(text, segs, elapsed);
    }

    private static int LineCount(string s) => s.Length == 0 ? 0 : s.TrimEnd('\n').Split('\n').Length;

    /// <summary>サイト定義の textCleanup（正規表現）で、読み上げ用の見出し（"Copilot said:" など）を除く。</summary>
    private string CleanText(string s)
    {
        foreach (var pattern in site.TextCleanup)
        {
            try { s = System.Text.RegularExpressions.Regex.Replace(s, pattern, "", System.Text.RegularExpressions.RegexOptions.Multiline); }
            catch (ArgumentException ex) { log?.Warn($"textCleanup の正規表現が不正です: {pattern} ({ex.Message})"); }
        }
        return s;
    }

    /// <summary>キーの候補セレクタのうち、最初に一致したものを返す。</summary>
    private async Task<string?> ResolveAsync(string key, CancellationToken ct)
    {
        var r = await Eval($$"""
            for (const s of {{Sel(key)}}) { try { if (document.querySelector(s)) return s; } catch (e) {} }
            return null;
            """, ct).ConfigureAwait(false);
        return r.ValueKind == JsonValueKind.String ? r.GetString() : null;
    }

    private async Task<string?> WaitResolveEnabledAsync(string key, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            var r = await Eval($$"""
                for (const s of {{Sel(key)}}) {
                  try { const e = document.querySelector(s); if (e && !e.disabled && e.getAttribute('aria-disabled') !== 'true') return s; } catch (e) {}
                }
                return null;
                """, ct).ConfigureAwait(false);
            if (r.ValueKind == JsonValueKind.String) return r.GetString();
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>セレクタ診断: すべての候補について一致数・表示数を調べる。</summary>
    public async Task<IReadOnlyList<SelectorCheck>> DiagnoseAsync(CancellationToken ct)
    {
        var list = new List<SelectorCheck>();
        foreach (var key in SelectorKeys.All.Concat(site.Selectors.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var s in site.Get(key))
            {
                var r = await driver.EvaluateAsync($$"""
                    (() => { try { const l = [...document.querySelectorAll({{JsonSerializer.Serialize(s)}})];
                      return { n: l.length, v: l.filter(e => e.getClientRects().length > 0).length };
                    } catch (e) { return { err: String(e.message) }; } })()
                    """, ct).ConfigureAwait(false);
                list.Add(r.TryGetProperty("err", out var err)
                    ? new SelectorCheck(key, s, 0, 0, err.GetString())
                    : new SelectorCheck(key, s, r.GetProperty("n").GetInt32(), r.GetProperty("v").GetInt32(), null));
            }
        }
        return list;
    }

    /// <summary>
    /// セレクタを決めるための画面調査。入力欄の候補、aria-label 付きボタン、data-testid の一覧などを JSON で返す。
    /// </summary>
    public async Task<string> SurveyAsync(CancellationToken ct)
    {
        var r = await driver.EvaluateAsync("""
            (() => {
              const desc = (e) => {
                let s = e.tagName.toLowerCase();
                if (e.id) s += '#' + e.id;
                for (const a of ['role', 'aria-label', 'data-testid', 'data-content', 'name', 'placeholder'])
                  if (e.hasAttribute(a)) s += `[${a}="${e.getAttribute(a).slice(0, 60)}"]`;
                return s;
              };
              const vis = (e) => e.getClientRects().length > 0;
              const inputs = [...document.querySelectorAll('textarea, [contenteditable="true"], input[type="text"], [role="textbox"]')]
                .filter(vis).map(desc);
              const buttons = [...document.querySelectorAll('button[aria-label], [role="button"][aria-label]')]
                .filter(vis).map(desc).slice(0, 80);
              const counts = {};
              for (const e of document.querySelectorAll('[data-testid]')) {
                const k = e.getAttribute('data-testid'); counts[k] = (counts[k] || 0) + 1;
              }
              const pres = [...document.querySelectorAll('pre')].slice(0, 10).map(p => {
                const chain = []; let e = p;
                for (let i = 0; i < 6 && e; i++, e = e.parentElement) chain.push(desc(e));
                return chain.join(' < ');
              });
              return { url: location.href, title: document.title, inputs, buttons, testids: counts, preAncestors: pres };
            })()
            """, ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(r, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }
}
