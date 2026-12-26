using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cow.Core.Sites;

/// <summary>sites/*.json の内容。Copilot の画面に依存する情報はすべてここに置く。</summary>
public sealed class SiteDefinition
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string StartUrl { get; set; } = "";

    /// <summary>
    /// サイト内とみなす URL の前方一致（複数可。リダイレクト先のドメインも書く）。
    /// このいずれかに一致するタブを操作対象として再利用し、一致している間は開き直さない。
    /// 省略時は StartUrl のオリジン。
    /// </summary>
    public string[] UrlMatch { get; set; } = [];

    /// <summary>キー: <see cref="SelectorKeys"/>。値: 先頭から順に試す CSS セレクタ。</summary>
    public Dictionary<string, string[]> Selectors { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>"enter" または "click"（sendButton をクリック）。</summary>
    public string Submit { get; set; } = "enter";

    /// <summary>応答の文章から取り除く正規表現（複数行モード）。例: 読み上げ用の "Copilot said:"。</summary>
    public string[] TextCleanup { get; set; } = [];

    public ReadySettings Ready { get; set; } = new();
    public CompletionSettings Completion { get; set; } = new();
    public LimitSettings Limits { get; set; } = new();

    [JsonIgnore] public string? SourcePath { get; set; }

    public string[] EffectiveUrlMatch =>
        UrlMatch.Length > 0 ? UrlMatch
        : Uri.TryCreate(StartUrl, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? [u.GetLeftPart(UriPartial.Authority) + "/"]
        : [StartUrl];

    public bool IsSiteUrl(string url)
        => EffectiveUrlMatch.Any(p => url.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    public string[] Get(string key) => Selectors.TryGetValue(key, out var v) ? v : [];

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id)) throw new InvalidDataException("id がありません。");
        if (string.IsNullOrWhiteSpace(StartUrl)) throw new InvalidDataException($"{Id}: startUrl がありません。");
        foreach (var k in new[] { SelectorKeys.Input, SelectorKeys.ResponseItem })
            if (Get(k).Length == 0) throw new InvalidDataException($"{Id}: selectors.{k} がありません。");
        if (Submit is not ("enter" or "click")) throw new InvalidDataException($"{Id}: submit は enter か click です。");
        if (Submit == "click" && Get(SelectorKeys.SendButton).Length == 0)
            throw new InvalidDataException($"{Id}: submit=click には selectors.sendButton が必要です。");
    }
}

public static class SelectorKeys
{
    public const string Input = "input";
    public const string SendButton = "sendButton";
    public const string StopButton = "stopButton";
    public const string ResponseItem = "responseItem";
    public const string CodeBlock = "codeBlock";
    public const string NewChatButton = "newChatButton";

    /// <summary>（任意）表示中は「読み込み中」とみなす要素（スピナーなど）。</summary>
    public const string Loading = "loading";

    /// <summary>（任意）コードブロック内の 1 行を表す要素。無ければコードブロックの textContent を使う。</summary>
    public const string CodeLine = "codeLine";

    /// <summary>（任意）コードブロックの近くにある「コピー」ボタン。押して全文を受け取る。</summary>
    public const string CodeCopyButton = "codeCopyButton";

    /// <summary>（任意）応答の中にある、zip をダウンロードするリンク。</summary>
    public const string DownloadLink = "downloadLink";

    public static readonly string[] All = [Input, SendButton, StopButton, ResponseItem, CodeBlock, CodeLine, CodeCopyButton, DownloadLink, NewChatButton, Loading];
}

public sealed class ReadySettings
{
    /// <summary>
    /// 入力欄が「同じ要素のまま」この時間続いたら準備完了とみなす。
    /// 読み込み途中で仮の入力欄を出し、後から作り直す画面への対策。
    /// </summary>
    public int StableMillis { get; set; } = 3000;

    /// <summary>送信時に準備完了を待つ最大時間。</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>送信後、送信されたこと（入力欄が空になる等）を確認する最大時間。</summary>
    public int SubmitConfirmSeconds { get; set; } = 10;
}

public sealed class CompletionSettings
{
    /// <summary>停止ボタンが消え、本文がこの時間変化しなければ完了とみなす。</summary>
    public int StableMillis { get; set; } = 2000;

    /// <summary>送信後、応答が出始めるまでの最大待ち時間。</summary>
    public int FirstResponseTimeoutSeconds { get; set; } = 60;

    /// <summary>応答全体の最大待ち時間。</summary>
    public int TimeoutSeconds { get; set; } = 300;

    public int PollMillis { get; set; } = 500;
}

public sealed class LimitSettings
{
    public int MaxPromptChars { get; set; } = 12000;
}

public static class SiteLoader
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static SiteDefinition Parse(string json, string? sourcePath = null)
    {
        var site = JsonSerializer.Deserialize<SiteDefinition>(json, JsonOptions)
            ?? throw new InvalidDataException("サイト定義が空です。");
        site.Selectors = new Dictionary<string, string[]>(site.Selectors, StringComparer.OrdinalIgnoreCase);
        site.SourcePath = sourcePath;
        // {siteDir} はサイト定義ファイルのあるフォルダ（file:// URL）に置き換える。同梱の模擬ページ用。
        if (sourcePath is not null && site.StartUrl.Contains("{siteDir}", StringComparison.OrdinalIgnoreCase))
        {
            string dirUrl = new Uri(Path.GetDirectoryName(Path.GetFullPath(sourcePath))! + Path.DirectorySeparatorChar).AbsoluteUri;
            site.StartUrl = site.StartUrl.Replace("{siteDir}/", dirUrl, StringComparison.OrdinalIgnoreCase)
                                         .Replace("{siteDir}", dirUrl, StringComparison.OrdinalIgnoreCase);
        }
        site.Validate();
        return site;
    }

    public static SiteDefinition Load(string path) => Parse(File.ReadAllText(path), path);

    /// <summary>フォルダ内の *.json をすべて読む。壊れたファイルは errors に入れて飛ばす。</summary>
    public static List<SiteDefinition> LoadAll(string dir, List<string>? errors = null)
    {
        var list = new List<SiteDefinition>();
        if (!Directory.Exists(dir)) return list;
        foreach (var f in Directory.EnumerateFiles(dir, "*.json").Order())
        {
            try { list.Add(Load(f)); }
            catch (Exception ex) { errors?.Add($"{Path.GetFileName(f)}: {ex.Message}"); }
        }
        return list;
    }
}
