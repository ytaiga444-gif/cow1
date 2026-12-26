using System.Text.Json;

namespace Cow.Browser;

/// <summary>受け取ったファイル。Path は保存先（名前は一意な識別子）、SuggestedName はページが付けた名前。</summary>
public sealed record DownloadedFile(string Path, string SuggestedName, string Url, TimeSpan Elapsed);

/// <summary>
/// ブラウザ操作の抽象。CopilotSession はこのインターフェースだけを使う。
/// 実装: <see cref="Cdp.CdpBrowserDriver"/>（将来 WebView2 版を追加）。
/// </summary>
public interface IBrowserDriver : IAsyncDisposable
{
    /// <summary>ブラウザを起動（または既存に接続）し、操作対象のタブを確保する。</summary>
    Task StartAsync(CancellationToken ct);

    bool IsConnected { get; }

    /// <summary>操作対象タブの現在の URL。</summary>
    Task<string> GetUrlAsync(CancellationToken ct);

    /// <summary>URL を開き、document.readyState が complete になるまで待つ。</summary>
    Task NavigateAsync(string url, CancellationToken ct);

    /// <summary>JS 式を評価し、結果を JSON で返す（Promise は待つ）。undefined は default(JsonElement)。</summary>
    Task<JsonElement> EvaluateAsync(string expression, CancellationToken ct);

    /// <summary>フォーカス中の要素にテキストを挿入する（IME 確定入力と同等。選択範囲は置き換えられる）。</summary>
    Task InsertTextAsync(string text, CancellationToken ct);

    /// <summary>キーを押す。現状 "Enter" のみ対応。</summary>
    Task PressKeyAsync(string key, CancellationToken ct);

    /// <summary>CSS セレクタに一致する最初の要素の中心をマウスでクリックする。</summary>
    Task ClickAsync(string cssSelector, CancellationToken ct);

    /// <summary>
    /// 要素をクリックし、始まったダウンロードを directory に受け取って完了まで待つ。
    /// 受け取る間だけブラウザの保存先を変え、終わったら（失敗・中断でも）元に戻す。
    /// 始まらない、または終わらない場合は TimeoutException。
    /// </summary>
    Task<DownloadedFile> DownloadAsync(string cssSelector, string directory, TimeSpan startTimeout, TimeSpan timeout, CancellationToken ct);

    /// <summary>ブラウザのウィンドウ・タブを前面に出す（ログインなど人の操作が必要なとき）。</summary>
    Task BringToFrontAsync(CancellationToken ct);
}
