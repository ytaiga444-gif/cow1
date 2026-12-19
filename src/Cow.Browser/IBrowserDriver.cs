using System.Text.Json;

namespace Cow.Browser;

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

    /// <summary>ブラウザのウィンドウ・タブを前面に出す（ログインなど人の操作が必要なとき）。</summary>
    Task BringToFrontAsync(CancellationToken ct);
}
