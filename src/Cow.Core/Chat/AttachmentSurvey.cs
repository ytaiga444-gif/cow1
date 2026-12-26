using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Cow.Browser;
using Cow.Core.Sites;

namespace Cow.Core.Chat;

/// <summary>
/// 人がブラウザで画像を添付する間、入力欄の周りの部品の増減を記録する。
/// サイト定義に書く、画像添付用のセレクタを決めるために使う。画面は読むだけで、操作はしない。
/// </summary>
public static class AttachmentSurvey
{
    private const string SnapshotScript = """
        (() => {
          const vis = (e) => e.getClientRects().length > 0;
          const desc = (e) => {
            let s = e.tagName.toLowerCase();
            if (e.id) s += '#' + e.id.slice(0, 60);
            for (const a of ['type', 'accept', 'multiple', 'role', 'aria-label', 'title', 'data-testid', 'alt', 'aria-busy', 'aria-valuenow'])
              if (e.hasAttribute(a)) s += `[${a}="${e.getAttribute(a).slice(0, 80)}"]`;
            if (e.tagName === 'IMG') s += `[src=${(e.currentSrc || e.src).split(':')[0]}:]`; // 中身や URL は出さない
            if (e.disabled || e.getAttribute('aria-disabled') === 'true') s += ' (無効)';
            if (!vis(e)) s += ' (非表示)';
            return s;
          };
          const sels = __INPUT__;
          let input = null;
          for (const s of sels) { try { input = document.querySelector(s); } catch (e) {} if (input) break; }
          // 入力欄を含む枠: 画面の高さの 6 割に収まる範囲で、できるだけ外側の要素
          let box = input;
          while (box && box.parentElement && box.parentElement !== document.body
                 && box.parentElement.getBoundingClientRect().height <= innerHeight * 0.6) box = box.parentElement;
          const found = new Set();
          if (box) for (const e of box.querySelectorAll('button, [role="button"], img, input, [data-testid], [role="status"], [aria-busy="true"]')) found.add(e);
          for (const e of document.querySelectorAll('input[type="file"], [role="progressbar"], [role="menuitem"], [role="dialog"], [role="alert"]')) found.add(e);
          return [...found].slice(0, 300).map(desc);
        })()
        """;

    /// <summary>duration の間（または中断されるまで）記録し、最初の状態とその後の変化を返す。</summary>
    public static async Task<string> RunAsync(IBrowserDriver driver, SiteDefinition site, TimeSpan duration, IProgress<TimeSpan>? remaining, CancellationToken ct)
    {
        string script = SnapshotScript.Replace("__INPUT__", JsonSerializer.Serialize(site.Get(SelectorKeys.Input)));
        var sb = new StringBuilder();
        Dictionary<string, int>? prev = null;
        var sw = Stopwatch.StartNew();
        try
        {
            while (sw.Elapsed < duration)
            {
                remaining?.Report(duration - sw.Elapsed);
                var now = await SnapshotAsync(driver, script, ct).ConfigureAwait(false);
                if (prev is null)
                {
                    sb.AppendLine("■ 最初の状態");
                    foreach (var (d, n) in now) sb.AppendLine($"    {d}{Times(n)}");
                    sb.AppendLine("■ その後の変化（+ 現れた / - 消えた）");
                }
                else
                {
                    var diff = prev.Keys.Union(now.Keys)
                        .Select(d => (d, n: now.GetValueOrDefault(d) - prev.GetValueOrDefault(d))).Where(x => x.n != 0).ToList();
                    if (diff.Count > 0)
                    {
                        sb.AppendLine($"  {sw.Elapsed.TotalSeconds:F1} 秒");
                        foreach (var (d, n) in diff) sb.AppendLine($"    {(n > 0 ? '+' : '-')} {d}{Times(Math.Abs(n))}");
                    }
                }
                prev = now;
                await Task.Delay(150, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (prev is not null) { } // 中断 = 早めの終了。そこまでの記録を返す
        return sb.ToString();
    }

    private static string Times(int n) => n > 1 ? $"  ×{n}" : "";

    private static async Task<Dictionary<string, int>> SnapshotAsync(IBrowserDriver driver, string script, CancellationToken ct)
    {
        var r = await driver.EvaluateAsync(script, ct).ConfigureAwait(false);
        var map = new Dictionary<string, int>();
        if (r.ValueKind == JsonValueKind.Array)
            foreach (var e in r.EnumerateArray())
            {
                string d = e.GetString() ?? "";
                map[d] = map.GetValueOrDefault(d) + 1;
            }
        return map;
    }
}
