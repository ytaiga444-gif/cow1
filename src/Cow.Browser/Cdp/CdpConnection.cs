using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

namespace Cow.Browser.Cdp;

public sealed class CdpException(string message) : Exception(message);

/// <summary>
/// Chrome DevTools Protocol の最小クライアント（ブラウザ単位の WebSocket 1 本、flatten セッション方式）。
/// BCL の ClientWebSocket と System.Text.Json のみで実装。
/// </summary>
public sealed class CdpConnection : IAsyncDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private Task? _receiveLoop;
    private int _nextId;

    public static TimeSpan DefaultCommandTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>CDP イベント (method, params, sessionId)。受信スレッドから呼ばれる。</summary>
    public event Action<string, JsonElement, string?>? EventReceived;

    /// <summary>接続が閉じたとき。受信スレッドから呼ばれる。</summary>
    public event Action<Exception?>? Closed;

    public bool IsOpen => _ws.State == WebSocketState.Open;

    public async Task ConnectAsync(Uri webSocketUrl, CancellationToken ct)
    {
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await _ws.ConnectAsync(webSocketUrl, ct).ConfigureAwait(false);
        _receiveLoop = Task.Run(ReceiveLoopAsync);
    }

    public async Task<JsonElement> SendAsync(string method, object? parameters = null, string? sessionId = null,
        CancellationToken ct = default, TimeSpan? timeout = null)
    {
        if (!IsOpen) throw new CdpException("CDP 接続が切れています。");

        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            var msg = new Dictionary<string, object?> { ["id"] = id, ["method"] = method };
            if (parameters is not null) msg["params"] = parameters;
            if (sessionId is not null) msg["sessionId"] = sessionId;
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(msg);

            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try { await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false); }
            finally { _sendLock.Release(); }

            return await tcs.Task.WaitAsync(timeout ?? DefaultCommandTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new CdpException($"CDP コマンドがタイムアウトしました: {method}");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new ArrayBufferWriter<byte>(64 * 1024);
        Exception? error = null;
        try
        {
            while (!_cts.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                buffer.Clear();
                ValueWebSocketReceiveResult r;
                do
                {
                    var mem = buffer.GetMemory(16 * 1024);
                    r = await _ws.ReceiveAsync(mem, _cts.Token).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    buffer.Advance(r.Count);
                } while (!r.EndOfMessage);

                Dispatch(buffer.WrittenSpan);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { error = ex; }
        finally
        {
            foreach (var p in _pending.Values)
                p.TrySetException(new CdpException("CDP 接続が閉じられました。"));
            Closed?.Invoke(error);
        }
    }

    private void Dispatch(ReadOnlySpan<byte> json)
    {
        using var doc = JsonDocument.Parse(json.ToArray());
        var root = doc.RootElement;

        if (root.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int id))
        {
            if (!_pending.TryGetValue(id, out var tcs)) return;
            if (root.TryGetProperty("error", out var err))
            {
                string m = err.TryGetProperty("message", out var mm) ? mm.GetString() ?? "" : err.ToString();
                tcs.TrySetException(new CdpException($"CDP エラー: {m}"));
            }
            else
            {
                tcs.TrySetResult(root.TryGetProperty("result", out var res) ? res.Clone() : default);
            }
            return;
        }

        if (root.TryGetProperty("method", out var methodEl))
        {
            string method = methodEl.GetString() ?? "";
            var p = root.TryGetProperty("params", out var pp) ? pp.Clone() : default;
            string? sid = root.TryGetProperty("sessionId", out var s) ? s.GetString() : null;
            try { EventReceived?.Invoke(method, p, sid); } catch { /* ハンドラの例外は無視 */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, t.Token).ConfigureAwait(false);
            }
        }
        catch { }
        if (_receiveLoop is not null)
        {
            try { await _receiveLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        _ws.Dispose();
        _cts.Dispose();
        _sendLock.Dispose();
    }
}
