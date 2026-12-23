using System.Runtime.InteropServices;
using System.Text.Json;
using OmniBridge.Core.Communication;
using OmniBridge.Core.Models;
using OmniBridge.Core.Operations;
using OmniBridge.Core.Protocol;
using OmniBridge.Core.Security;
using OmniBridge.Core.Tasks;

namespace OmniBridge.Core.Agent;

/// <summary>
/// The device-side orchestrator: local identity, relay registration, outbound WebSocket,
/// pairing approvals, sessions, credential rotation/revocation and the task engine.
/// </summary>
public sealed class OmniBridgeAgent : IAsyncDisposable
{
    public const string AgentVersion = "1.0.0";
    public const string DefaultRelayUrl = "";

    private readonly ConfigStore _configStore;
    private readonly IdentityStore _identityStore;
    private readonly AuditLog _audit;
    private readonly RelayApi _api;
    private readonly OperationDispatcher _dispatcher;
    private readonly TaskEngine _engine;
    private readonly IUserInteraction _interaction;

    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly object _sessionsLock = new();
    private readonly List<SessionSummary> _sessions = [];

    private RelayClient? _client;
    private string _clientWsUrl = "";
    private string _relayBase = "";
    private string _wsUrl = "";
    private ConnectionState _state = ConnectionState.Disconnected;
    private volatile bool _wantConnection;
    private volatile bool _manualStop = true;
    private int _reEnrollFlag;
    private TaskCompletionSource<JsonElement>? _disconnectAck;
    private PairingCodeInfo? _currentPairingCode;

    private readonly object _pairingLock = new();
    private readonly Dictionary<string, PendingPairing> _pendingPairings = new(StringComparer.Ordinal);

    public string ConfigDirectory { get; }
    public AppConfig Config => _configStore.Config;
    public string ConfigPath => _configStore.ConfigPath;
    public string IdentityPath => _identityStore.FilePath;
    public bool HasIdentity => _identityStore.HasIdentity;
    public string DeviceId => _identityStore.Current?.DeviceId ?? "";
    public bool HasDeviceToken => !string.IsNullOrEmpty(_identityStore.Current?.DeviceToken);
    /// <summary>Creates (and DPAPI-protects) the local identity if it does not exist yet.</summary>
    public IdentityData EnsureIdentity() => _identityStore.Current ?? _identityStore.LoadOrCreate();
    public ConnectionState State => _state;
    public bool IsConnected => _state == ConnectionState.Connected;
    public PairingCodeInfo? CurrentPairingCode => _currentPairingCode;
    public string RelayBase => _relayBase;
    public TaskEngine Engine => _engine;

    public event Action<AgentEvent>? Event;

    public OmniBridgeAgent(string configDirectory, IUserInteraction interaction)
    {
        ConfigDirectory = configDirectory;
        _interaction = interaction;
        _configStore = new ConfigStore(configDirectory);
        _identityStore = new IdentityStore(configDirectory);
        _audit = new AuditLog(configDirectory);
        _api = new RelayApi();
        _dispatcher = new OperationDispatcher(() => _configStore.Config);
        _engine = new TaskEngine(_dispatcher, interaction, _audit, SendOverSocket);
        _engine.TaskChanged += snapshot => Emit(new AgentEvent
        {
            Kind = AgentEventKind.TaskUpdated,
            Data = snapshot,
            Message = $"{snapshot.Operation} → {snapshot.Status}",
        });
        ApplyRelayUrl();
    }

    // ------------------------------------------------------------ configuration

    public string StatusText => _state switch
    {
        ConnectionState.Connected => "Connected",
        ConnectionState.Connecting => "Connecting…",
        ConnectionState.Authenticating => "Authenticating…",
        ConnectionState.Reconnecting => "Reconnecting…",
        _ => "Disconnected",
    };

    /// <summary>Update relay URL, workspace and device name. Throws ArgumentException on invalid input.</summary>
    public void Configure(string relayUrl, string workspacePath, string deviceName, bool? startWithWindows = null, bool? minimizeToTray = null)
    {
        if (!RelayUrl.TryNormalize(relayUrl, out _, out _, out var error))
        {
            throw new ArgumentException(error, nameof(relayUrl));
        }
        var root = PathGuard.NormalizeRoot(workspacePath);
        if (root.Length == 0) throw new ArgumentException("Choose a workspace folder.", nameof(workspacePath));
        if (!Directory.Exists(root)) throw new ArgumentException($"Workspace folder '{workspacePath}' does not exist.", nameof(workspacePath));
        _configStore.Update(cfg =>
        {
            cfg.RelayUrl = (relayUrl ?? "").Trim().TrimEnd('/');
            // Keep the normalised form (adds https:// for bare host names).
            if (RelayUrl.TryNormalize(cfg.RelayUrl, out var normalized, out _, out _)) cfg.RelayUrl = normalized;
            cfg.WorkspacePath = root;
            cfg.DeviceName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName.Trim();
            if (startWithWindows.HasValue) cfg.StartWithWindows = startWithWindows.Value;
            if (minimizeToTray.HasValue) cfg.MinimizeToTray = minimizeToTray.Value;
        });
        ApplyRelayUrl();
    }

    public void UpdateConfig(Action<AppConfig> mutate)
    {
        _configStore.Update(mutate);
        ApplyRelayUrl();
        if (IsConnected) SendHello(); // permissions / workspace changes are announced to the relay
        Emit(new AgentEvent { Kind = AgentEventKind.Info, Message = "Settings saved." });
    }

    public void SetPermission(string categoryId, bool enabled)
    {
        var cat = Catalog.Category(categoryId);
        if (cat == null) return;
        if (cat.DefaultLevel >= 3 || !enabled)
        {
            _configStore.Update(cfg => cfg.Permissions[categoryId] = false);
        }
        else
        {
            _configStore.Update(cfg => cfg.Permissions[categoryId] = true);
        }
        _audit.Write("permission.changed", new { category = categoryId, enabled = PolicyEnabled(categoryId) });
        if (IsConnected) SendHello();
        Emit(new AgentEvent { Kind = AgentEventKind.Info, Message = "Permissions updated." });
    }

    private bool PolicyEnabled(string categoryId)
    {
        var cat = Catalog.Category(categoryId);
        return cat != null && PermissionPolicy.IsEnabled(Config, cat);
    }

    private void ApplyRelayUrl()
    {
        if (RelayUrl.TryNormalize(_configStore.Config.RelayUrl, out var httpBase, out var wsUrl, out _))
        {
            _relayBase = httpBase;
            _wsUrl = wsUrl;
            _api.SetBaseUrl(httpBase);
        }
        else
        {
            _relayBase = "";
            _wsUrl = "";
        }
    }

    // ------------------------------------------------------------ connect / disconnect

    /// <summary>
    /// Registers (or re-enrolls) when needed, opens the outbound WebSocket and waits until the
    /// connection is authenticated. Returns the registration result, or null when an existing
    /// credential was reused.
    /// </summary>
    public async Task<RegisterResult?> ConnectAsync(CancellationToken ct = default)
    {
        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!RelayUrl.TryNormalize(Config.RelayUrl, out _, out _, out var urlError))
            {
                throw new RelayApiException(400, "INVALID_RELAY_URL", urlError);
            }
            var root = PathGuard.NormalizeRoot(Config.WorkspacePath);
            if (root.Length == 0) throw new RelayApiException(400, "WORKSPACE_REQUIRED", "Choose a workspace folder in the device settings before connecting.");
            if (!Directory.Exists(root)) throw new RelayApiException(400, "WORKSPACE_NOT_FOUND", $"The workspace folder '{root}' no longer exists. Choose a folder that exists.");
            ApplyRelayUrl();

            // Already connected on the same relay: nothing to do (do not tear down the live socket).
            if (_state == ConnectionState.Connected && !_manualStop && _client is { IsConnected: true } && _clientWsUrl == _wsUrl)
            {
                return null;
            }

            SetState(ConnectionState.Connecting);
            _audit.Write("connect.started", new { relay = _relayBase, workspace = Path.GetFileName(root) });

            var identity = _identityStore.Current ?? _identityStore.LoadOrCreate();
            var existing = _identityStore.Current!;
            RegisterResult? registerResult = null;
            var needsRegister = string.IsNullOrEmpty(existing.DeviceToken) ||
                                !string.Equals(existing.DeviceTokenRelay, _relayBase, StringComparison.OrdinalIgnoreCase);
            if (needsRegister)
            {
                registerResult = await RegisterWithRecoveryAsync(existing, ct).ConfigureAwait(false);
                HandleReEnrollment(registerResult);
            }
            else
            {
                _ = RefreshSessionsAsync(ct);
            }

            _manualStop = false;
            _wantConnection = true;
            var client = EnsureClient();
            client.Start();

            var deadline = DateTime.UtcNow.AddSeconds(20);
            try
            {
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_state == ConnectionState.Connected) break;
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                await AbortClientAsync().ConfigureAwait(false);
                throw;
            }

            if (_state != ConnectionState.Connected)
            {
                await AbortClientAsync().ConfigureAwait(false);
                throw new RelayApiException(0, "RELAY_UNREACHABLE", $"Could not open the secure WebSocket connection to {_wsUrl}. Check the relay URL and your network connection.");
            }

            _audit.Write("connect.completed", new { device_id = DeviceId, relay = _relayBase });
            return registerResult;
        }
        catch (Exception ex)
        {
            _audit.Write("connect.failed", new { error = ex.Message, code = (ex as RelayApiException)?.Code });
            if (!_wantConnection || _state != ConnectionState.Reconnecting) SetState(ConnectionState.Disconnected);
            throw;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task AbortClientAsync()
    {
        _wantConnection = false;
        _manualStop = true;
        var client = _client;
        if (client != null)
        {
            try { await client.StopAsync().ConfigureAwait(false); } catch { /* ignore */ }
        }
        SetState(ConnectionState.Disconnected);
    }

    private void HandleReEnrollment(RegisterResult result)
    {
        if (!result.ReEnrolled) return;
        _audit.Write("device.re_enrolled", new { device_id = result.DeviceId, revoked_sessions = result.RevokedSessionIds.Length });
        foreach (var id in result.RevokedSessionIds) RemoveSession(id);
        Emit(new AgentEvent
        {
            Kind = AgentEventKind.SessionChanged,
            Message = "The relay re-issued this device's credential; existing AI sessions were revoked and must pair again.",
        });
    }

    private RelayClient EnsureClient()
    {
        if (_client != null && _clientWsUrl == _wsUrl) return _client;
        if (_client != null)
        {
            try { _client.StopAsync().GetAwaiter().GetResult(); } catch { /* ignore */ }
            _client = null;
            _clientWsUrl = "";
        }
        _client = new RelayClient(
            _wsUrl,
            () =>
            {
                var id = _identityStore.Current;
                return (id?.DeviceId ?? "", id?.DeviceToken);
            },
            OnClientState,
            OnRelayMessage);
        _clientWsUrl = _wsUrl;
        return _client;
    }

    /// <summary>Gracefully disconnect: optionally revokes AI sessions, tells the relay, closes the socket.</summary>
    public async Task DisconnectAsync(bool revokeSessions = true, CancellationToken ct = default)
    {
        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _wantConnection = false;
            _manualStop = true;
            _engine.CancelActive("disconnect");
            CancelPendingPairings();

            var client = _client;
            if (client != null && client.IsConnected)
            {
                var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                _disconnectAck = tcs;
                client.TrySend(new Dictionary<string, object?>
                {
                    ["type"] = "device.disconnect",
                    ["revoke_sessions"] = revokeSessions,
                });
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(3000);
                try { await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false); } catch { /* ack timeout: continue closing */ }
                _disconnectAck = null;
                if (revokeSessions)
                {
                    lock (_sessionsLock) _sessions.Clear();
                }
            }
            if (client != null)
            {
                try { await client.StopAsync().ConfigureAwait(false); } catch { /* ignore */ }
            }
            SetState(ConnectionState.Disconnected);
            _audit.Write("device.disconnected", new { revoke_sessions = revokeSessions });
            Emit(new AgentEvent { Kind = AgentEventKind.SessionChanged, Message = "Disconnected from the relay." });
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>Stop the agent without the disconnect handshake (app exit / shutdown).</summary>
    public async Task StopAsync()
    {
        _wantConnection = false;
        _manualStop = true;
        _engine.CancelActive("shutdown");
        CancelPendingPairings();
        var client = _client;
        if (client != null)
        {
            try { await client.StopAsync().ConfigureAwait(false); } catch { /* ignore */ }
        }
        SetState(ConnectionState.Disconnected);
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync().ConfigureAwait(false); } catch { /* ignore */ }
        _connectLock.Dispose();
    }

    // ------------------------------------------------------------ registration

    private async Task<RegisterResult> RegisterWithRecoveryAsync(IdentityData identity, CancellationToken ct)
    {
        try
        {
            return await RegisterAndStoreAsync(identity, ct).ConfigureAwait(false);
        }
        catch (RelayApiException ex) when (ex.Code == "DEVICE_ID_CONFLICT")
        {
            _audit.Write("identity.reset_conflict", new { previous_device_id = identity.DeviceId });
            var fresh = _identityStore.Reset();
            Emit(new AgentEvent
            {
                Kind = AgentEventKind.IdentityChanged,
                Message = "The relay already had a different enrollment key for this device id. A fresh local identity was generated and registered.",
            });
            return await RegisterAndStoreAsync(fresh, ct).ConfigureAwait(false);
        }
    }

    private async Task<RegisterResult> RegisterAndStoreAsync(IdentityData identity, CancellationToken ct)
    {
        var result = await _api.RegisterAsync(identity, Config.DeviceName, OsName(), AgentVersion, ct).ConfigureAwait(false);
        _identityStore.Update(id =>
        {
            id.DeviceToken = result.DeviceToken;
            id.DeviceTokenIssuedAt = Json.NowIso();
            id.DeviceTokenRelay = _relayBase;
        });
        return result;
    }

    private static string OsName()
    {
        var desc = RuntimeInformation.OSDescription;
        if (string.IsNullOrWhiteSpace(desc)) desc = $"Windows {Environment.OSVersion.Version}";
        return desc.Length > 64 ? desc[..64] : desc;
    }

    private void TriggerReEnrollment(string code)
    {
        if (code is not ("INVALID_DEVICE_CREDENTIALS" or "UNKNOWN_DEVICE")) return;
        if (Interlocked.Exchange(ref _reEnrollFlag, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300).ConfigureAwait(false);
                var identity = _identityStore.Current;
                if (identity == null) return;
                var result = await RegisterWithRecoveryAsync(identity, CancellationToken.None).ConfigureAwait(false);
                HandleReEnrollment(result);
                _audit.Write("device.re_enrolled_after_auth_error", new { device_id = result.DeviceId, code, revoked_sessions = result.RevokedSessionIds.Length });
                _client?.ReconnectNow();
            }
            catch (Exception ex)
            {
                _audit.Write("device.re_enroll_failed", new { error = ex.Message });
                Emit(new AgentEvent { Kind = AgentEventKind.Error, Message = $"Could not re-enroll this device with the relay: {ex.Message}" });
            }
            finally
            {
                Interlocked.Exchange(ref _reEnrollFlag, 0);
            }
        });
    }

    // ------------------------------------------------------------ connection state

    private void OnClientState(ConnectionState state)
    {
        if (state == ConnectionState.Disconnected)
        {
            SetState(_wantConnection && !_manualStop ? ConnectionState.Reconnecting : ConnectionState.Disconnected);
            return;
        }
        SetState(state);
    }

    private void SetState(ConnectionState state)
    {
        if (_state == state) return;
        _state = state;
        Emit(new AgentEvent { Kind = AgentEventKind.ConnectionChanged, Message = StatusText, Data = state });
    }

    private bool SendOverSocket(Dictionary<string, object?> message)
    {
        var client = _client;
        return client != null && client.TrySend(message);
    }

    private void Emit(AgentEvent ev)
    {
        try { Event?.Invoke(ev); } catch { /* listeners must never break the agent */ }
    }

    // ------------------------------------------------------------ relay messages

    private void OnRelayMessage(JsonElement root)
    {
        var type = root.Str("type") ?? "";
        switch (type)
        {
            case "auth.ok":
                _audit.Write("relay.authenticated", new { device_id = DeviceId });
                SetState(ConnectionState.Connected);
                SendHello();
                break;

            case "auth.error":
            {
                var (code, message) = ReadError(root, "AUTH_FAILED", "The relay rejected the device credential.");
                _audit.Write("relay.auth_error", new { code, message });
                Emit(new AgentEvent { Kind = AgentEventKind.Error, Message = $"Relay authentication failed ({code}): {message}" });
                TriggerReEnrollment(code);
                break;
            }

            case "pong":
                break;

            case "task.request":
            {
                var taskEl = root.Prop("task");
                if (taskEl == null) break;
                DeviceTask? task;
                try { task = Json.Deserialize<DeviceTask>(taskEl.Value.GetRawText()); }
                catch { task = null; }
                if (task != null) _engine.HandleTaskRequest(task);
                break;
            }

            case "task.cancel":
                _engine.HandleCancel(root.Str("task_id") ?? "", root.Str("reason"));
                break;

            case "task.result.ack":
                _engine.HandleResultAck(root.Str("task_id") ?? "", root.Bool("accepted") ?? false, root.Str("reason"));
                break;

            case "pairing.request":
                HandlePairingRequest(root);
                break;

            case "pairing.expired":
                HandlePairingExpired(root.Str("claim_id") ?? "");
                break;

            case "pairing.result":
                HandlePairingResult(root);
                break;

            case "session.created":
                HandleSessionCreated(root);
                break;

            case "session.revoked":
                HandleSessionRevoked(root);
                break;

            case "device.disconnect.ack":
                _disconnectAck?.TrySetResult(root.Clone());
                break;

            case "error":
            {
                var (code, message) = ReadError(root, "RELAY_ERROR", "The relay reported an error.");
                _audit.Write("relay.error", new { code, message });
                Emit(new AgentEvent { Kind = AgentEventKind.Error, Message = $"{code}: {message}" });
                break;
            }
        }
    }

    private void SendHello()
    {
        var cfg = Config;
        var root = PathGuard.NormalizeRoot(cfg.WorkspacePath);
        var workspaceName = "";
        if (root.Length > 0)
        {
            var leaf = Path.GetFileName(root);
            workspaceName = string.IsNullOrEmpty(leaf) ? root : leaf;
        }
        var tools = Catalog.Tools.Select(t => new Dictionary<string, object?>
        {
            ["name"] = t.Name,
            ["title"] = t.Title,
            ["description"] = t.Description.Length > 400 ? t.Description[..400] : t.Description,
            ["category"] = t.Category,
            ["level"] = t.Level,
            ["destructive"] = t.Destructive,
            ["dynamic_level"] = t.DynamicLevel,
        }).ToList();
        var message = new Dictionary<string, object?>
        {
            ["type"] = "device.hello",
            ["name"] = cfg.DeviceName,
            ["agent_version"] = AgentVersion,
            ["os"] = OsName(),
            ["workspace"] = new Dictionary<string, object?> { ["name"] = workspaceName },
            ["tools"] = tools,
            ["permissions"] = PermissionPolicy.Snapshot(cfg),
        };
        SendOverSocket(message);
        _audit.Write("device.hello_sent", new { tools = tools.Count, workspace = workspaceName });
    }

    private static (string Code, string Message) ReadError(JsonElement root, string fallbackCode, string fallbackMessage)
    {
        var err = root.Prop("error");
        if (err is { ValueKind: JsonValueKind.Object } e)
        {
            return (e.Str("code") ?? fallbackCode, e.Str("message") ?? fallbackMessage);
        }
        return (fallbackCode, fallbackMessage);
    }

    // ------------------------------------------------------------ pairing

    private sealed class PendingPairing
    {
        public required PairingRequestInfo Info { get; init; }
        public required CancellationTokenSource Cts { get; init; }
    }

    private void HandlePairingRequest(JsonElement root)
    {
        var claimId = root.Str("claim_id") ?? "";
        if (claimId.Length == 0) return;
        var info = new PairingRequestInfo
        {
            ClaimId = claimId,
            ClientName = root.Str("client_name") ?? "unknown client",
            RequestedAt = root.Str("requested_at"),
            ExpiresAt = root.Str("expires_at"),
        };
        PendingPairing pending;
        lock (_pairingLock)
        {
            if (_pendingPairings.TryGetValue(claimId, out var previous))
            {
                try { previous.Cts.Cancel(); } catch { /* ignore */ }
            }
            pending = new PendingPairing { Info = info, Cts = new CancellationTokenSource() };
            _pendingPairings[claimId] = pending;
        }
        _audit.Write("pairing.request_received", new { claim_id = claimId, client_name = info.ClientName });
        Emit(new AgentEvent { Kind = AgentEventKind.PairingRequest, Data = info, Message = $"Pairing request from '{info.ClientName}'" });

        _ = Task.Run(async () =>
        {
            bool approved;
            try
            {
                approved = await _interaction.RequestPairingApprovalAsync(info, pending.Cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // expired or agent stopping: relay already resolved the claim
            }
            catch
            {
                approved = false;
            }
            lock (_pairingLock)
            {
                if (!_pendingPairings.TryGetValue(claimId, out var current) || !ReferenceEquals(current, pending)) return;
                _pendingPairings.Remove(claimId);
            }
            try { pending.Cts.Dispose(); } catch { /* ignore */ }
            _audit.Write("pairing.decision_sent", new { claim_id = claimId, approved });
            var sent = SendOverSocket(new Dictionary<string, object?>
            {
                ["type"] = "pairing.decision",
                ["claim_id"] = claimId,
                ["approved"] = approved,
            });
            if (!sent)
            {
                Emit(new AgentEvent { Kind = AgentEventKind.Error, Message = "The relay connection was lost before the pairing decision could be sent." });
            }
        });
    }

    private void HandlePairingExpired(string claimId)
    {
        PendingPairing? pending;
        lock (_pairingLock)
        {
            _pendingPairings.Remove(claimId, out pending);
        }
        if (pending == null) return;
        try { pending.Cts.Cancel(); } catch { /* ignore */ }
        _audit.Write("pairing.expired", new { claim_id = claimId, client_name = pending.Info.ClientName });
        Emit(new AgentEvent
        {
            Kind = AgentEventKind.PairingResult,
            Message = $"Pairing request from '{pending.Info.ClientName}' expired before it was approved.",
            Data = new PairingDecisionEvent
            {
                ClaimId = claimId,
                ClientName = pending.Info.ClientName,
                Approved = false,
                Status = "expired",
                ErrorCode = "CLAIM_EXPIRED",
            },
        });
    }

    private void HandlePairingResult(JsonElement root)
    {
        var claimId = root.Str("claim_id") ?? "";
        var approved = root.Bool("approved") ?? false;
        var status = root.Str("status");
        var (errCode, errMsg) = ReadError(root, "", "");
        // The relay omits "status" on a plain approve/reject result; derive it for UI and logs.
        if (string.IsNullOrEmpty(status)) status = approved ? "approved" : (errCode.Length > 0 ? "error" : "rejected");
        string? sessionId = null;
        var sessionEl = root.Prop("session");
        if (sessionEl is { ValueKind: JsonValueKind.Object } s) sessionId = s.Str("session_id");

        if (approved)
        {
            _audit.Write("pairing.approved", new { claim_id = claimId, session_id = sessionId });
        }
        else if (errCode.Length > 0)
        {
            _audit.Write("pairing.decision_error", new { claim_id = claimId, code = errCode, message = errMsg });
        }
        var message = approved
            ? "Pairing approved - a new AI client session was created."
            : errCode.Length > 0 ? $"Pairing failed: {errMsg} ({errCode})" : "Pairing request rejected.";
        Emit(new AgentEvent
        {
            Kind = AgentEventKind.PairingResult,
            Message = message,
            Data = new PairingDecisionEvent
            {
                ClaimId = claimId,
                Approved = approved,
                Status = status,
                ErrorCode = errCode.Length > 0 ? errCode : null,
                ErrorMessage = errMsg.Length > 0 ? errMsg : null,
                SessionId = sessionId,
            },
        });
    }

    private void CancelPendingPairings()
    {
        List<PendingPairing> list;
        lock (_pairingLock)
        {
            list = _pendingPairings.Values.ToList();
            _pendingPairings.Clear();
        }
        foreach (var p in list)
        {
            try { p.Cts.Cancel(); } catch { /* ignore */ }
        }
    }

    public async Task<PairingCodeInfo> CreatePairingCodeAsync(CancellationToken ct = default)
    {
        var info = await WithDeviceTokenAsync(token => _api.CreatePairingSessionAsync(token, ct), ct).ConfigureAwait(false);
        _currentPairingCode = info;
        _audit.Write("pairing.code_created", new { pairing_id = info.PairingId, expires_at = info.ExpiresAt, ttl_seconds = info.TtlSeconds });
        Emit(new AgentEvent { Kind = AgentEventKind.PairingCode, Data = info, Message = "New pairing code generated." });
        return info;
    }

    // ------------------------------------------------------------ sessions / credentials

    public IReadOnlyList<SessionSummary> GetSessions()
    {
        lock (_sessionsLock) return _sessions.OrderByDescending(s => s.CreatedAt, StringComparer.Ordinal).ToList();
    }

    public async Task RefreshSessionsAsync(CancellationToken ct = default)
    {
        var identity = _identityStore.Current;
        if (identity == null || string.IsNullOrEmpty(identity.DeviceToken)) return;
        try
        {
            var list = await _api.ListSessionsAsync(identity.DeviceId, identity.DeviceToken, ct).ConfigureAwait(false);
            lock (_sessionsLock)
            {
                _sessions.Clear();
                _sessions.AddRange(list.OrderByDescending(s => s.CreatedAt, StringComparer.Ordinal));
            }
            Emit(new AgentEvent { Kind = AgentEventKind.SessionChanged });
        }
        catch
        {
            // best effort: the Security page still shows events received over the socket
        }
    }

    public async Task<RotateResult> RotateTokenAsync(bool revokeSessions = true, CancellationToken ct = default)
    {
        var result = await WithDeviceTokenAsync(token => _api.RotateTokenAsync(token, revokeSessions, ct), ct).ConfigureAwait(false);
        _identityStore.Update(id =>
        {
            id.DeviceToken = result.DeviceToken;
            id.DeviceTokenIssuedAt = string.IsNullOrEmpty(result.RotatedAt) ? Json.NowIso() : result.RotatedAt;
            id.DeviceTokenRelay = _relayBase;
        });
        foreach (var sid in result.RevokedSessionIds) RemoveSession(sid);
        _audit.Write("device.credential_rotated", new { revoked_sessions = result.RevokedSessionIds.Length });
        Emit(new AgentEvent
        {
            Kind = AgentEventKind.SessionChanged,
            Message = $"Device credential rotated. {(revokeSessions ? $"{result.RevokedSessionIds.Length} AI session(s) revoked." : "Existing AI sessions stay valid.")}",
        });
        _client?.ReconnectNow();
        return result;
    }

    public async Task<RevokeSessionsResult> RevokeSessionsAsync(string? sessionId = null, CancellationToken ct = default)
    {
        var deviceId = DeviceId;
        if (string.IsNullOrEmpty(deviceId)) throw new RelayApiException(401, "NOT_REGISTERED", "This device is not registered yet.");
        var result = await WithDeviceTokenAsync(token => _api.RevokeSessionsAsync(deviceId, token, sessionId, ct), ct).ConfigureAwait(false);
        foreach (var sid in result.RevokedSessionIds) RemoveSession(sid);
        _audit.Write("sessions.revoked", new { session_id = sessionId, revoked_session_ids = result.RevokedSessionIds });
        Emit(new AgentEvent
        {
            Kind = AgentEventKind.SessionChanged,
            Message = result.RevokedSessionIds.Length > 0 ? $"Revoked {result.RevokedSessionIds.Length} AI session(s)." : "No active sessions to revoke.",
        });
        return result;
    }

    /// <summary>Revokes the device credential at the relay. The next Connect registers a fresh credential.</summary>
    public async Task RevokeCredentialAsync(CancellationToken ct = default)
    {
        var identity = _identityStore.Current;
        if (identity == null || string.IsNullOrEmpty(identity.DeviceToken))
        {
            throw new RelayApiException(401, "NOT_REGISTERED", "This device has no relay credential to revoke.");
        }
        var result = await _api.RevokeTokenAsync(identity.DeviceToken, ct).ConfigureAwait(false);
        _identityStore.Update(id =>
        {
            id.DeviceToken = null;
            id.DeviceTokenIssuedAt = null;
            id.DeviceTokenRelay = null;
        });
        lock (_sessionsLock) _sessions.Clear();
        _audit.Write("device.credential_revoked", new { revoked_sessions = result.RevokedSessionIds.Length });
        Emit(new AgentEvent
        {
            Kind = AgentEventKind.SessionChanged,
            Message = "Device credential revoked and all AI sessions ended. Reconnect to register a new credential.",
        });
        _wantConnection = false;
        _manualStop = true;
        var client = _client;
        if (client != null)
        {
            try { await client.StopAsync().ConfigureAwait(false); } catch { /* ignore */ }
        }
        SetState(ConnectionState.Disconnected);
    }

    private async Task<T> WithDeviceTokenAsync<T>(Func<string, Task<T>> action, CancellationToken ct)
    {
        var identity = _identityStore.Current;
        if (identity == null || string.IsNullOrEmpty(identity.DeviceToken))
        {
            throw new RelayApiException(401, "NOT_REGISTERED", "This device is not registered with the relay yet. Connect first.");
        }
        var token = identity.DeviceToken;
        try
        {
            return await action(token).ConfigureAwait(false);
        }
        catch (RelayApiException ex) when (ex.StatusCode == 401)
        {
            // The relay may have lost its state or the credential was revoked: re-enroll once and retry.
            var refreshed = await RegisterWithRecoveryAsync(identity, ct).ConfigureAwait(false);
            HandleReEnrollment(refreshed);
            var newToken = _identityStore.Current?.DeviceToken;
            if (string.IsNullOrEmpty(newToken)) throw;
            return await action(newToken).ConfigureAwait(false);
        }
    }

    private void HandleSessionCreated(JsonElement root)
    {
        var session = new SessionSummary
        {
            SessionId = root.Str("session_id") ?? "",
            DeviceId = DeviceId,
            ClientName = root.Str("client_name") ?? "ai-client",
            CreatedAt = root.Str("created_at") ?? Json.NowIso(),
            ExpiresAt = root.Str("expires_at") ?? "",
            Active = true,
        };
        if (session.SessionId.Length == 0) return;
        lock (_sessionsLock)
        {
            _sessions.RemoveAll(s => s.SessionId == session.SessionId);
            _sessions.Insert(0, session);
        }
        _audit.Write("session.created", new { session_id = session.SessionId, client_name = session.ClientName, expires_at = session.ExpiresAt });
        Emit(new AgentEvent { Kind = AgentEventKind.SessionChanged, Message = $"AI client '{session.ClientName}' paired.", Data = session });
    }

    private void HandleSessionRevoked(JsonElement root)
    {
        var ids = new List<string>();
        var single = root.Str("session_id");
        if (!string.IsNullOrEmpty(single)) ids.Add(single);
        var arr = root.Prop("session_ids");
        if (arr is { ValueKind: JsonValueKind.Array } a)
        {
            foreach (var item in a.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var id = item.GetString();
                    if (!string.IsNullOrEmpty(id)) ids.Add(id);
                }
            }
        }
        var reason = root.Str("reason") ?? "revoked";
        var removed = 0;
        lock (_sessionsLock)
        {
            foreach (var id in ids) removed += _sessions.RemoveAll(s => s.SessionId == id);
        }
        _audit.Write("session.revoked", new { session_ids = ids, reason });
        if (ids.Count > 0 || removed > 0)
        {
            Emit(new AgentEvent { Kind = AgentEventKind.SessionChanged, Message = $"AI session revoked ({reason})." });
        }
    }

    private void RemoveSession(string sessionId)
    {
        bool removed;
        lock (_sessionsLock) removed = _sessions.RemoveAll(s => s.SessionId == sessionId) > 0;
        if (removed) Emit(new AgentEvent { Kind = AgentEventKind.SessionChanged });
    }

    // ------------------------------------------------------------ audit

    public IReadOnlyList<AuditEntry> RecentAudit(int max = 200) => _audit.ReadRecent(max);
    public AuditLog Audit => _audit;
}
