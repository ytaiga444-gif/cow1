using Cow.Core.Files;

namespace Cow.Core.Chat;

public sealed record AttachmentError(string Path, string Reason);

/// <summary>読み込みの結果。Errors が 1 件でもあれば送信してはいけない。</summary>
public sealed record AttachmentLoadResult(IReadOnlyList<Attachment> Attachments, IReadOnlyList<AttachmentError> Errors);

/// <summary>添付するファイルを送信の直前に読み込む。</summary>
public static class AttachmentLoader
{
    /// <summary>名前順に全件を読む。読めないものがあっても止めず、理由をまとめて返す。</summary>
    public static AttachmentLoadResult Load(Workspace workspace, IEnumerable<string> paths)
    {
        var attachments = new List<Attachment>();
        var errors = new List<AttachmentError>();
        foreach (var path in paths.Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var text = workspace.ReadText(path, out var error);
                if (text is null) errors.Add(new AttachmentError(path, error ?? "読み込めません。"));
                else attachments.Add(new Attachment(path, text.Text));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(new AttachmentError(path, ex.Message)); // 他のアプリが使用中など
            }
        }
        return new AttachmentLoadResult(attachments, errors);
    }
}
