namespace Cow.Core.Files;

/// <summary>ダウンロードの受け取りに使う一時フォルダ。Dispose で中身ごと消す。</summary>
public sealed class DownloadFolder : IDisposable
{
    public string FullPath { get; }

    private DownloadFolder(string path) => FullPath = path;

    public static DownloadFolder Create(string root)
        => new(Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName);

    /// <summary>
    /// 異常終了で残ったものを消す。このクラスが作った名前（GUID）のフォルダだけを対象にし、
    /// 別に起動中の cow1 が使っているかもしれないので、作成から olderThan たったものに限る。
    /// </summary>
    public static void CleanUp(string root, TimeSpan olderThan)
    {
        if (!Directory.Exists(root)) return;
        foreach (var d in Directory.EnumerateDirectories(root).ToList())
        {
            if (!Guid.TryParseExact(Path.GetFileName(d), "N", out _)) continue;
            if (DateTime.UtcNow - Directory.GetCreationTimeUtc(d) >= olderThan) TryDelete(d);
        }
    }

    public void Dispose() => TryDelete(FullPath);

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 次の起動時に消す */ }
    }
}
