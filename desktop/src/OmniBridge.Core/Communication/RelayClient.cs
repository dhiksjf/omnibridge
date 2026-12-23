using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;

namespace OmniBridge.Core.Communication;

/// <summary>
/// Outbound-only WebSocket connection to the relay (/ws/device).
/// - authenticates with the first frame: {"type":"auth","device_id","device_token"}
/// - sends periodic pings and detects dead links
/// - reconnects automatically with capped exponential backoff
/// - never listens on a port
/// </summary>
public sealed class RelayClient : IAsyncDisposable
{
    private readonly string _wsUrl;
    private readonly Func<(string DeviceId, string? Token)> _credentials;
    private readonly Action<ConnectionState> _onState;
    private readonly Action<JsonElement> _onMessage;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 4);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Task? _keepAlive;
    private ClientWebSocket? _ws;
    private volatile bool _wantConnected;
    private volatile bool _stopped = true;
    private int _state = (int)ConnectionState.Disconnected;
    private long _lastReceivedTicks;
    private int _attempt;

    public ConnectionState State => (ConnectionState)Volatile.Read(ref _state);
    public bool IsConnected => State == ConnectionState.Connected;

    public RelayClient(string wsUrl, Func<(string DeviceId, string? Token)> credentials, Action<ConnectionState> onState, Action<JsonElement> onMessage)
    {
        _wsUrl = wsUrl;
        _credentials = credentials;
        _onState = onState;
        _onMessage = onMessage;
    }

    public void Start()
    {
        _wantConnected = true;
        if (_stopped)
        {
            _stopped = false;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loop = Task.Run(() => LoopAsync(ct));
            _keepAlive = Task.Run(() => KeepAliveAsync(ct));
        }
        else
        {
            Wake();
        }
    }

    /// <summary>Graceful stop: closes the socket and waits for the loop to exit. No reconnect afterwards.</summary>
    public async Task StopAsync()
    {
        _wantConnected = false;
        var ws = _ws;
        if (ws != null && ws.State == WebSocketState.Open)
        {
            try
            {
                using var cts = new CancellationTokenSource(1500);
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "client stopping", cts.Token).ConfigureAwait(false);
            }
            catch
            {
                try { ws.Abort(); } catch { /* ignore */ }
            }
        }
        try { _cts?.Cancel(); } catch { /* ignore */ }
        Wake();
        var loop = _loop;
        if (loop != null)
        {
            try { await loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { /* ignore */ }
        }
        _stopped = true;
        _loop = null;
        _keepAlive = null;
        SetState(ConnectionState.Disconnected);
    }

    /// <summary>Abort the current socket (if any) and retry immediately - used after token rotation or re-enrollment.</summary>
    public void ReconnectNow()
    {
        try { _ws?.Abort(); } catch { /* ignore */ }
        Wake();
    }

    private void Wake()
    {
        try { if (_wake.CurrentCount < 3) _wake.Release(); } catch { /* ignore */ }
    }

    public bool TrySend(object message)
    {
        var ws = _ws;
        if (ws == null || ws.State != WebSocketState.Open || State != ConnectionState.Connected) return false;
        var json = JsonSerializer.Serialize(message, Json.Options);
        _ = Task.Run(() => SendRawAsync(ws, json, CancellationToken.None));
        return true;
    }

    private async Task SendRawAsync(ClientWebSocket ws, string json, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // send failures surface through the receive loop / keepalive
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void SetState(ConnectionState state)
    {
        var next = (int)state;
        if (Interlocked.Exchange(ref _state, next) == next) return;
        try { _onState(state); } catch { /* never let a listener kill the loop */ }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!_wantConnected)
            {
                try { await Task.Delay(150, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }
            var (deviceId, token) = _credentials();
            if (string.IsNullOrEmpty(token))
            {
                try { await Task.Delay(400, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }

            SetState(_attempt == 0 ? ConnectionState.Connecting : ConnectionState.Reconnecting);
            var authSucceeded = false;
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
            _ws = ws;
            try
            {
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                    await ws.ConnectAsync(new Uri(_wsUrl), connectCts.Token).ConfigureAwait(false);
                }
                SetState(ConnectionState.Authenticating);
                _lastReceivedTicks = Environment.TickCount64;
                var authFrame = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["type"] = "auth",
                    ["device_id"] = deviceId,
                    ["device_token"] = token,
                }, Json.Options);
                await SendRawAsync(ws, authFrame, ct).ConfigureAwait(false);

                var buffer = new byte[64 * 1024];
                using var ms = new MemoryStream();
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult result;
                    try
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    ms.Write(buffer, 0, result.Count);
                    while (!result.EndOfMessage)
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close) break;
                        ms.Write(buffer, 0, result.Count);
                        if (ms.Length > 16 * 1024 * 1024) throw new InvalidOperationException("Relay frame exceeded 16 MB.");
                    }
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    _lastReceivedTicks = Environment.TickCount64;

                    JsonElement root;
                    try
                    {
                        using var doc = JsonDocument.Parse(ms.ToArray());
                        root = doc.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        continue;
                    }
                    var type = root.Str("type");
                    if (!authSucceeded)
                    {
                        if (type == "auth.ok")
                        {
                            authSucceeded = true;
                            _attempt = 0;
                            SetState(ConnectionState.Connected);
                            Dispatch(root);
                            continue;
                        }
                        if (type == "auth.error")
                        {
                            Dispatch(root);
                            // The relay closes with 4001 right after auth.error; wait for the close frame.
                            continue;
                        }
                    }
                    Dispatch(root);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // Network/socket error: fall through to backoff and reconnect.
            }
            finally
            {
                _ws = null;
                if (authSucceeded || State != ConnectionState.Disconnected)
                {
                    SetState(ConnectionState.Disconnected);
                }
            }

            if (ct.IsCancellationRequested) break;
            if (!_wantConnected)
            {
                _attempt = 0;
                continue;
            }
            _attempt = Math.Min(_attempt + 1, 10);
            var delayMs = _attempt switch
            {
                1 => TimeSpan.FromSeconds(1),
                2 => TimeSpan.FromSeconds(2),
                3 => TimeSpan.FromSeconds(5),
                4 => TimeSpan.FromSeconds(10),
                _ => TimeSpan.FromSeconds(20),
            };
            delayMs += TimeSpan.FromMilliseconds(Random.Shared.Next(0, 400));
            try
            {
                await _wake.WaitAsync(delayMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        SetState(ConnectionState.Disconnected);
    }

    private void Dispatch(JsonElement root)
    {
        try
        {
            _onMessage(root);
        }
        catch
        {
            // Listener failures must not break the receive loop.
        }
    }

    private async Task KeepAliveAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            var ws = _ws;
            if (ws == null || ws.State != WebSocketState.Open || State != ConnectionState.Connected) continue;
            var silentMs = Environment.TickCount64 - Interlocked.Read(ref _lastReceivedTicks);
            if (silentMs > 75_000)
            {
                try { ws.Abort(); } catch { /* ignore */ }
                continue;
            }
            var ping = JsonSerializer.Serialize(new Dictionary<string, object?> { ["type"] = "ping" }, Json.Options);
            await SendRawAsync(ws, ping, ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _sendLock.Dispose();
        _wake.Dispose();
    }
}
