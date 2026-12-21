using System.Net.WebSockets;
using System.Text;

namespace EewTelopApp.Core;

public enum FeedState { Connecting, Connected, Disconnected }

/// <summary>
/// 1本のWebSocket配信を受け続けるクライアント。
/// ・複数フレームに分かれたメッセージを最後まで結合してから渡す（大きな警報電文が切れない）
/// ・切断したら間隔をあけて再接続（正常切断でもビジーループにしない）
/// ・状態（接続中/受信中/切断）を外から見られる
/// </summary>
public sealed class FeedClient
{
    private const int MaxMessageBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan SnapshotWindow = TimeSpan.FromSeconds(5);

    private readonly Uri _uri;
    private readonly Action<string, bool> _onMessage;
    private readonly Action<FeedClient>? _onStatusChanged;
    private readonly Func<int, TimeSpan> _backoff;
    private readonly object _gate = new();

    private FeedState _state = FeedState.Connecting;
    private DateTimeOffset? _lastMessageAt;
    private string? _lastError;
    private DateTimeOffset _connectedAt = DateTimeOffset.MinValue;

    /// <param name="onMessage">(本文, 接続直後のメッセージか)。接続直後は最新の履歴を送ってくるサーバーがあるため区別する。</param>
    public FeedClient(string name, Uri uri, Action<string, bool> onMessage,
        Action<FeedClient>? onStatusChanged = null, Func<int, TimeSpan>? backoff = null)
    {
        Name = name;
        _uri = uri;
        _onMessage = onMessage;
        _onStatusChanged = onStatusChanged;
        _backoff = backoff ?? DefaultBackoff;
    }

    public string Name { get; }
    public FeedState State { get { lock (_gate) return _state; } }
    public DateTimeOffset? LastMessageAt { get { lock (_gate) return _lastMessageAt; } }
    public string? LastError { get { lock (_gate) return _lastError; } }

    public async Task RunAsync(CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            SetState(FeedState.Connecting, null);
            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);

                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                    await ws.ConnectAsync(_uri, connectCts.Token).ConfigureAwait(false);
                }

                lock (_gate) _connectedAt = DateTimeOffset.UtcNow;
                attempt = 0;
                SetState(FeedState.Connected, null);

                await ReceiveLoopAsync(ws, ct).ConfigureAwait(false);
                SetState(FeedState.Disconnected, "サーバーから切断されました");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                AppLog.Write($"[{Name}] 接続エラー", ex);
                SetState(FeedState.Disconnected, ex.Message);
            }

            attempt++;
            try
            {
                await Task.Delay(_backoff(attempt), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    try
                    {
                        if (ws.State == WebSocketState.CloseReceived)
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { /* 相手がもう閉じている */ }
                    return;
                }
                ms.Write(buffer, 0, result.Count);
                if (ms.Length > MaxMessageBytes) throw new InvalidDataException("メッセージが大きすぎます");
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text) continue;

            string text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            bool initial;
            lock (_gate)
            {
                _lastMessageAt = DateTimeOffset.UtcNow;
                initial = DateTimeOffset.UtcNow - _connectedAt <= SnapshotWindow;
            }

            try
            {
                _onMessage(text, initial);
            }
            catch (Exception ex)
            {
                // 処理側のバグで受信そのものを止めない
                AppLog.Write($"[{Name}] メッセージ処理で例外", ex);
            }
        }
    }

    private void SetState(FeedState state, string? error)
    {
        lock (_gate)
        {
            _state = state;
            if (error != null) _lastError = error;
        }
        try { _onStatusChanged?.Invoke(this); } catch { }
    }

    private static TimeSpan DefaultBackoff(int attempt)
    {
        double sec = Math.Min(30, 1 << Math.Min(attempt, 5)); // 2,4,8,16,30,30...
        return TimeSpan.FromSeconds(sec + Random.Shared.NextDouble());
    }
}
