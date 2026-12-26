using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Cow.Browser;
using Cow.Core.Sites;

namespace Cow.Core.Chat;

/// <summary>
/// 最後の応答にあるリンクとボタンを調べ、zip のリンクがあれば実際に受け取れるかを試す。
/// サイト定義に書くダウンロード用セレクタを決めるために使う。作業フォルダには書き込まない。
/// </summary>
public static class DownloadSurvey
{
    private const string Mark = "data-cow-download";

    private const string FindScript = """
        (() => {
          let items = [];
          for (const s of __ITEMS__) { try { items = [...document.querySelectorAll(s)]; } catch (e) {} if (items.length) break; }
          for (const e of document.querySelectorAll('[__MARK__]')) e.removeAttribute('__MARK__');
          const last = items[items.length - 1];
          if (!last) return { count: 0, parts: [], found: false };
          const href = (e) => {   // 宛先はスキームとホストだけ。パスやクエリは出さない
            const h = e.getAttribute('href');
            if (h === null) return '';
            try { const u = new URL(h, location.href); return `[href=${u.protocol}${u.host ? '//' + u.host : ''}]`; } catch (x) { return '[href=?]'; }
          };
          const desc = (e) => {
            let s = e.tagName.toLowerCase();
            for (const a of ['type', 'role', 'aria-label', 'title', 'data-testid', 'download', 'target'])
              if (e.hasAttribute(a)) s += `[${a}="${e.getAttribute(a).slice(0, 80)}"]`;
            return s + href(e) + ` 「${(e.innerText || '').trim().replace(/\s+/g, ' ').slice(0, 80)}」` + (e.getClientRects().length ? '' : ' (非表示)');
          };
          const parts = [...last.querySelectorAll('a, button, [role="link"], [role="button"]')];
          const zips = parts.filter(e => e.getClientRects().length
            && /\.zip\b/i.test([e.innerText, e.getAttribute('download'), e.getAttribute('aria-label'), e.getAttribute('title')].join(' ')));
          const hit = zips[zips.length - 1];
          let chain = '';
          if (hit) {
            hit.setAttribute('__MARK__', '1');
            for (let e = hit.parentElement, i = 0; e && i < 5; e = e.parentElement, i++)
              chain += ' < ' + e.tagName.toLowerCase() + (e.getAttribute('data-testid') ? `[data-testid="${e.getAttribute('data-testid')}"]` : '');
          }
          return { count: items.length, parts: parts.slice(0, 60).map(desc), found: !!hit, hit: hit ? desc(hit) + chain : '' };
        })()
        """;

    /// <param name="tempDir">受け取りに使う一時フォルダ。なければ作り、終わったら受け取ったファイルごと消す。</param>
    public static async Task<string> RunAsync(IBrowserDriver driver, SiteDefinition site, string tempDir, TimeSpan startTimeout, CancellationToken ct)
    {
        string script = FindScript.Replace("__ITEMS__", JsonSerializer.Serialize(site.Get(SelectorKeys.ResponseItem))).Replace("__MARK__", Mark);
        var r = await driver.EvaluateAsync(script, ct).ConfigureAwait(false);
        var sb = new StringBuilder();
        sb.AppendLine($"■ 最後の応答（{r.GetProperty("count").GetInt32()} 件目）にあるリンクとボタン");
        foreach (var p in r.GetProperty("parts").EnumerateArray()) sb.AppendLine("    " + p.GetString());
        if (!r.GetProperty("found").GetBoolean())
        {
            sb.AppendLine("■ zip のリンクが見つかりません。zip のリンクがある応答を表示した状態で実行してください。");
            return sb.ToString();
        }
        sb.AppendLine("■ クリックするリンク").AppendLine("    " + r.GetProperty("hit").GetString());

        sb.AppendLine("■ 受け取りの結果");
        string dir = Path.Combine(tempDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var f = await driver.DownloadAsync($"[{Mark}]", dir, startTimeout, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            string scheme = Uri.TryCreate(f.Url, UriKind.Absolute, out var u) ? u.Scheme + (u.Host.Length > 0 ? "://" + u.Host : ":") : "?";
            sb.AppendLine($"    成功: {f.SuggestedName}（{new FileInfo(f.Path).Length:N0} バイト、{f.Elapsed.TotalSeconds:F1} 秒、取得元 {scheme}）");
            using var zip = ZipFile.OpenRead(f.Path);
            sb.AppendLine($"    中身: {zip.Entries.Count} 件");
            foreach (var e in zip.Entries.Take(50)) sb.AppendLine($"      {e.FullName}（{e.Length:N0} バイト）");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sb.AppendLine($"    失敗: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            try { await driver.EvaluateAsync($"document.querySelectorAll('[{Mark}]').forEach(e => e.removeAttribute('{Mark}'))", CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { /* ページが移動した場合など。目印が残っても害はない */ }
        }
        return sb.ToString();
    }
}
