using System.Text;
using Cow.Core.Chat;
using Cow.Core.Files;

namespace Cow.Core;

/// <summary>
/// 会話とログを &lt;作業フォルダ&gt;/.cow/sessions/&lt;日時&gt;/ の chat.md と log.txt に残す。
/// 異常終了しても残るよう、1 件ごとに追記する。書き込めなくても例外は投げず、1 つの記録につき一度だけ <see cref="Failed"/> で知らせる。
/// </summary>
public sealed class SessionRecorder
{
    private readonly Lock _lock = new();
    private string? _dir;
    private bool _failed;

    /// <summary>保存に失敗した（引数は理由）。ログを書いたスレッドから呼ばれることがある。</summary>
    public event Action<string>? Failed;

    /// <summary>今の保存先。まだ始めていなければ null。</summary>
    public string? CurrentDir { get { lock (_lock) return _dir; } }

    /// <summary>新しい記録を始める。フォルダは最初の 1 件を書くときに作る。</summary>
    public void Start(string workspaceRoot)
    {
        string root = Path.Combine(workspaceRoot, Workspace.CowDir, "sessions");
        string id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        lock (_lock)
        {
            string dir = Path.Combine(root, id);
            for (int n = 2; Directory.Exists(dir) || dir == _dir; n++) dir = Path.Combine(root, $"{id}-{n}");
            _dir = dir;
            _failed = false;
        }
    }

    public void Message(DateTime time, string who, string body) =>
        Append("chat.md", $"## {who}  {time:HH:mm:ss}\n\n{body.TrimEnd()}\n\n");

    /// <summary>コードブロックを Markdown のコードブロックに戻して残す。</summary>
    public void Message(DateTime time, string who, IEnumerable<ResponseSegment> segments) =>
        Message(time, who, string.Join("\n\n", segments.Select(s => s.IsCode ? Fence(s.Text, s.Language) : s.Text.Trim()).Where(t => t.Length > 0)));

    /// <summary>cow1 からの知らせ。引用の形で残す。</summary>
    public void Notice(DateTime time, string text) =>
        Append("chat.md", $"> {time:HH:mm:ss}  {text.ReplaceLineEndings("\n").Replace("\n", "\n> ")}\n\n");

    public void Code(DateTime time, string title, string code) =>
        Append("chat.md", $"### {title}  {time:HH:mm:ss}\n\n{Fence(code, "")}\n\n");

    public void Log(DateTime time, LogLevel level, string message) =>
        Append("log.txt", $"{time:HH:mm:ss.fff} [{level}] {message}\n");

    private static string Fence(string code, string language)
    {
        string fence = PromptBuilder.FenceFor(code);
        return $"{fence}{language}\n{code.TrimEnd('\r', '\n')}\n{fence}";
    }

    private void Append(string file, string text)
    {
        string? error = null;
        lock (_lock)
        {
            if (_dir is null) return;
            try
            {
                Directory.CreateDirectory(_dir);
                File.AppendAllText(Path.Combine(_dir, file), text.ReplaceLineEndings(Environment.NewLine), Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!_failed) error = ex.Message;
                _failed = true;
            }
        }
        if (error is not null) Failed?.Invoke(error);
    }
}
