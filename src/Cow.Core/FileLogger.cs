namespace Cow.Core;

public enum LogLevel { Info, Warn, Error, Debug }

/// <summary>日付ごとのテキストファイルへ追記する最小ロガー。表示用に Written イベントも出す。</summary>
public sealed class FileLogger
{
    private readonly string? _dir;
    private readonly Lock _lock = new();

    public event Action<DateTime, LogLevel, string>? Written;

    public FileLogger(string? dir)
    {
        _dir = dir;
        if (_dir is not null)
        {
            try { Directory.CreateDirectory(_dir); } catch { _dir = null; }
        }
    }

    public void Info(string m) => Write(LogLevel.Info, m);
    public void Warn(string m) => Write(LogLevel.Warn, m);
    public void Error(string m) => Write(LogLevel.Error, m);
    public void Debug(string m) => Write(LogLevel.Debug, m);

    public void Write(LogLevel level, string message)
    {
        var now = DateTime.Now;
        if (_dir is not null)
        {
            string line = $"{now:HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
            lock (_lock)
            {
                try { File.AppendAllText(Path.Combine(_dir, $"{now:yyyyMMdd}.log"), line); } catch { }
            }
        }
        Written?.Invoke(now, level, message);
    }
}
