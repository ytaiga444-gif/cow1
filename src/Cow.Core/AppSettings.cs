using System.Text.Json;
using Cow.Core.Files;
using Cow.Core.Sites;

namespace Cow.Core;

/// <summary>exe と同じフォルダの settings.json。</summary>
public sealed class AppSettings
{
    public BrowserSettings Browser { get; set; } = new();

    /// <summary>既定で選ぶサイト定義の id。</summary>
    public string Site { get; set; } = "m365-copilot";

    public WorkspaceSettings Workspace { get; set; } = new();

    /// <summary>ファイルツリーでダブルクリックしたファイルを開くプログラム（引数にファイルの絶対パスを渡す）。</summary>
    public string Viewer { get; set; } = "notepad.exe";

    public LogSettings Log { get; set; } = new();

    public static AppSettings Load(string path)
    {
        if (!File.Exists(path)) return new AppSettings();
        return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), SiteLoader.JsonOptions) ?? new AppSettings();
    }

    public static string Expand(string path) => Environment.ExpandEnvironmentVariables(path);
}

public sealed class BrowserSettings
{
    /// <summary>"cdp"（現状これのみ）。</summary>
    public string Driver { get; set; } = "cdp";
    public string EdgePath { get; set; } = "";
    public string UserDataDir { get; set; } = @"%LOCALAPPDATA%\cow1\edge-profile";
    public int DebugPort { get; set; } = 9333;
}

public sealed class LogSettings
{
    public string Dir { get; set; } = @"%LOCALAPPDATA%\cow1\logs";
}

/// <summary>ユーザーごとの状態（%LOCALAPPDATA%\cow1\state.json）。最後に使った作業フォルダなど。</summary>
public sealed class UserState
{
    public string? LastWorkspace { get; set; }

    public static string DefaultPath => Path.Combine(AppSettings.Expand(@"%LOCALAPPDATA%\cow1"), "state.json");

    public static UserState Load(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<UserState>(File.ReadAllText(path), SiteLoader.JsonOptions) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
