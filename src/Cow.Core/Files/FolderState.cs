using System.Text.Json;
using Cow.Core.Sites;

namespace Cow.Core.Files;

/// <summary>作業フォルダごとに覚えておく設定（&lt;作業フォルダ&gt;/.cow/state.json）。</summary>
public sealed class FolderState
{
    /// <summary>適用のとき、確認メッセージを出さずに書き込む。</summary>
    public bool SkipApplyConfirm { get; set; }

    private static string PathOf(string workspaceRoot) => Path.Combine(workspaceRoot, Workspace.CowDir, "state.json");

    /// <summary>読めないときは既定値（確認メッセージを出す）に戻す。</summary>
    public static FolderState Load(string workspaceRoot)
    {
        try { return JsonSerializer.Deserialize<FolderState>(File.ReadAllText(PathOf(workspaceRoot)), SiteLoader.JsonOptions) ?? new(); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return new(); }
    }

    public void Save(string workspaceRoot)
    {
        string path = PathOf(workspaceRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
