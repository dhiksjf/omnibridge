using System.Collections.Concurrent;
using System.Text;
using OmniBridge.Core.Agent;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;
using OmniBridge.Core.Security;
using OmniBridge.Core.Tasks;

namespace OmniBridge.App.Headless;

/// <summary>Thread-safe "@@OMNI@@ {json}" line writer used by headless mode.</summary>
internal sealed class HeadlessOutput
{
    private readonly object _lock = new();

    public void Emit(string type, Dictionary<string, object?>? payload = null)
    {
        var message = payload != null ? new Dictionary<string, object?>(payload) : new Dictionary<string, object?>();
        message["type"] = type;
        string json;
        try
        {
            json = Json.Serialize(message);
        }
        catch (Exception ex)
        {
            json = Json.Serialize(new Dictionary<string, object?> { ["type"] = "error", ["message"] = "serialization failed: " + ex.Message });
        }
        lock (_lock)
        {
            try
            {
                Console.Out.WriteLine("@@OMNI@@ " + json);
                Console.Out.Flush();
            }
            catch
            {
                // stdout closed
            }
        }
    }
}

/// <summary>
/// Headless IUserInteraction: announces prompts on stdout and waits for approve/reject commands on stdin.
/// </summary>
internal sealed class HeadlessInteraction : IUserInteraction
{
    private readonly HeadlessOutput _output;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ApprovalOutcome>> _taskApprovals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pairings = new(StringComparer.Ordinal);

    public HeadlessInteraction(HeadlessOutput output)
    {
        _output = output;
    }

    public async Task<ApprovalOutcome> RequestTaskApprovalAsync(TaskApprovalRequest request, CancellationToken ct)
    {
        var taskId = request.Task.TaskId;
        var tcs = new TaskCompletionSource<ApprovalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        _taskApprovals[taskId] = tcs;
        var a = request.Approval;
        _output.Emit("approval_request", new Dictionary<string, object?>
        {
            ["task_id"] = taskId,
            ["operation"] = request.Task.Operation,
            ["client_name"] = request.Task.ClientName,
            ["reason"] = request.Task.Reason,
            ["approval"] = new Dictionary<string, object?>
            {
                ["permission_level"] = a.PermissionLevel,
                ["category"] = a.Category,
                ["what"] = a.What,
                ["why"] = a.Why,
                ["affected"] = a.Affected,
                ["consequences"] = a.Consequences,
                ["reversible"] = a.Reversible,
            },
        });
        try
        {
            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _taskApprovals.TryRemove(taskId, out _);
            throw;
        }
    }

    public async Task<bool> RequestPairingApprovalAsync(PairingRequestInfo request, CancellationToken ct)
    {
        var claimId = request.ClaimId;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pairings[claimId] = tcs;
        _output.Emit("pairing_request", new Dictionary<string, object?>
        {
            ["claim_id"] = claimId,
            ["client_name"] = request.ClientName,
            ["requested_at"] = request.RequestedAt,
            ["expires_at"] = request.ExpiresAt,
        });
        try
        {
            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _pairings.TryRemove(claimId, out _);
            throw;
        }
    }

    public bool ResolveTask(string taskId, ApprovalOutcome outcome) =>
        _taskApprovals.TryGetValue(taskId, out var tcs) && tcs.TrySetResult(outcome);

    public bool ResolvePairing(string claimId, bool approved) =>
        _pairings.TryGetValue(claimId, out var tcs) && tcs.TrySetResult(approved);
}

/// <summary>
/// Headless runner used by integration tests and CI: no window, structured stdout lines,
/// plain-text commands on stdin. Same Core agent as the GUI.
/// </summary>
internal static class HeadlessRunner
{
    public static async Task<int> Run(string configDir, LaunchOptions options)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { /* no console */ }

        var output = new HeadlessOutput();
        var interaction = new HeadlessInteraction(output);
        await using var agent = new OmniBridgeAgent(configDir, interaction);

        var lastTaskLine = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        agent.Event += ev =>
        {
            try
            {
                switch (ev.Kind)
                {
                    case AgentEventKind.ConnectionChanged:
                        output.Emit("state", new Dictionary<string, object?>
                        {
                            ["state"] = StateName(agent.State),
                            ["connected"] = agent.State == ConnectionState.Connected,
                        });
                        break;

                    case AgentEventKind.PairingCode:
                        if (ev.Data is PairingCodeInfo code)
                        {
                            output.Emit("pairing_code", new Dictionary<string, object?>
                            {
                                ["pairing_id"] = code.PairingId,
                                ["code"] = code.Code,
                                ["expires_at"] = code.ExpiresAt,
                                ["ttl_seconds"] = code.TtlSeconds,
                            });
                        }
                        break;

                    case AgentEventKind.PairingResult:
                        if (ev.Data is PairingDecisionEvent d)
                        {
                            output.Emit("pairing_result", new Dictionary<string, object?>
                            {
                                ["claim_id"] = d.ClaimId,
                                ["client_name"] = d.ClientName,
                                ["approved"] = d.Approved,
                                ["status"] = d.Status,
                                ["error_code"] = d.ErrorCode,
                                ["error_message"] = d.ErrorMessage,
                                ["session_id"] = d.SessionId,
                                ["message"] = ev.Message,
                            });
                        }
                        break;

                    case AgentEventKind.TaskUpdated:
                        if (ev.Data is TaskSnapshot s)
                        {
                            var signature = $"{s.Status}|{s.Approval?.State}|{s.ErrorCode}|{s.Progress}";
                            if (lastTaskLine.TryGetValue(s.TaskId, out var previous) && previous == signature) break;
                            lastTaskLine[s.TaskId] = signature;
                            output.Emit("task", new Dictionary<string, object?>
                            {
                                ["task_id"] = s.TaskId,
                                ["operation"] = s.Operation,
                                ["client_name"] = s.ClientName,
                                ["status"] = s.Status,
                                ["progress"] = s.Progress,
                                ["stage"] = s.Stage,
                                ["progress_message"] = s.ProgressMessage,
                                ["approval_state"] = s.Approval?.State,
                                ["approval_level"] = s.Approval?.PermissionLevel,
                                ["approval_category"] = s.Approval?.Category,
                                ["error_code"] = s.ErrorCode,
                                ["error_message"] = s.ErrorMessage,
                                ["duration_ms"] = s.DurationMs,
                                ["output_preview"] = s.OutputPreview,
                            });
                        }
                        break;

                    case AgentEventKind.SessionChanged:
                        output.Emit("sessions_changed", new Dictionary<string, object?> { ["message"] = ev.Message });
                        break;

                    case AgentEventKind.Info:
                        output.Emit("info", new Dictionary<string, object?> { ["message"] = ev.Message });
                        break;

                    case AgentEventKind.Error:
                        output.Emit("error", new Dictionary<string, object?> { ["message"] = ev.Message });
                        break;

                    case AgentEventKind.IdentityChanged:
                        output.Emit("identity_changed", new Dictionary<string, object?>
                        {
                            ["device_id"] = agent.DeviceId,
                            ["message"] = ev.Message,
                        });
                        break;
                }
            }
            catch
            {
                // never let output failures break the agent
            }
        };

        // Apply command-line configuration overrides (saved to config.json so the GUI sees them too).
        try
        {
            if (!string.IsNullOrWhiteSpace(options.Relay) || !string.IsNullOrWhiteSpace(options.Workspace) || !string.IsNullOrWhiteSpace(options.Name))
            {
                var cfg = agent.Config;
                agent.Configure(
                    options.Relay ?? cfg.RelayUrl,
                    options.Workspace ?? cfg.WorkspacePath,
                    options.Name ?? cfg.DeviceName);
            }
        }
        catch (Exception ex)
        {
            output.Emit("error", new Dictionary<string, object?> { ["message"] = ex.Message });
            return 2;
        }

        var config = agent.Config;
        if (!RelayUrl.TryNormalize(config.RelayUrl, out _, out _, out var urlError))
        {
            output.Emit("error", new Dictionary<string, object?> { ["message"] = "Relay URL is not configured: " + urlError });
            return 2;
        }
        if (string.IsNullOrWhiteSpace(config.WorkspacePath) || !Directory.Exists(config.WorkspacePath))
        {
            output.Emit("error", new Dictionary<string, object?> { ["message"] = "Workspace folder does not exist: " + config.WorkspacePath });
            return 2;
        }

        agent.EnsureIdentity();
        output.Emit("ready", new Dictionary<string, object?>
        {
            ["version"] = OmniBridgeAgent.AgentVersion,
            ["config_dir"] = configDir,
            ["device_id"] = agent.DeviceId,
            ["relay"] = agent.RelayBase,
            ["workspace"] = Path.GetFileName(config.WorkspacePath),
        });

        Exception? connectError = null;
        var connectTask = Task.Run(async () =>
        {
            try
            {
                var registration = await agent.ConnectAsync().ConfigureAwait(false);
                await agent.RefreshSessionsAsync().ConfigureAwait(false);
                output.Emit("connected", new Dictionary<string, object?>
                {
                    ["device_id"] = agent.DeviceId,
                    ["relay"] = agent.RelayBase,
                    ["re_enrolled"] = registration?.ReEnrolled ?? false,
                    ["revoked_session_ids"] = registration?.RevokedSessionIds ?? [],
                });
            }
            catch (Exception ex)
            {
                connectError = ex;
                output.Emit("connect_failed", new Dictionary<string, object?>
                {
                    ["error"] = ex.Message,
                    ["code"] = (ex as RelayApiException)?.Code,
                });
            }
        });

        while (true)
        {
            string? line;
            try { line = await Console.In.ReadLineAsync().ConfigureAwait(false); }
            catch { line = null; }
            if (line == null) break;
            line = line.Trim();
            if (line.Length == 0) continue;

            var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var cmd = parts[0].ToLowerInvariant();
            var arg = parts.Length > 1 ? parts[1].Trim() : "";

            switch (cmd)
            {
                case "quit":
                case "exit":
                    goto done;

                case "status":
                    output.Emit("status", new Dictionary<string, object?>
                    {
                        ["state"] = StateName(agent.State),
                        ["connected"] = agent.State == ConnectionState.Connected,
                        ["device_id"] = agent.DeviceId,
                        ["relay"] = agent.RelayBase,
                        ["workspace"] = agent.Config.WorkspacePath,
                        ["has_identity"] = agent.HasIdentity,
                        ["has_device_token"] = agent.HasDeviceToken,
                        ["pairing_code"] = agent.CurrentPairingCode?.Code,
                        ["active_tasks"] = agent.Engine.ActiveCount,
                    });
                    break;

                case "new-pairing-code":
                    await RunCommand(output, "new-pairing-code", async () =>
                    {
                        var code = await agent.CreatePairingCodeAsync().ConfigureAwait(false);
                        return new Dictionary<string, object?>
                        {
                            ["pairing_id"] = code.PairingId,
                            ["code"] = code.Code,
                            ["expires_at"] = code.ExpiresAt,
                            ["ttl_seconds"] = code.TtlSeconds,
                        };
                    }, emitSuccess: false); // the PairingCode event emits the "pairing_code" line
                    break;

                case "approve-pairing":
                    EmitCommandResult(output, "approve-pairing", "claim_id", arg, interaction.ResolvePairing(arg, true), "no pending pairing request with that claim_id");
                    break;

                case "reject-pairing":
                    EmitCommandResult(output, "reject-pairing", "claim_id", arg, interaction.ResolvePairing(arg, false), "no pending pairing request with that claim_id");
                    break;

                case "approve-task":
                    EmitCommandResult(output, "approve-task", "task_id", arg, interaction.ResolveTask(arg, ApprovalOutcome.Approved), "no pending approval request for that task_id");
                    break;

                case "reject-task":
                    EmitCommandResult(output, "reject-task", "task_id", arg, interaction.ResolveTask(arg, ApprovalOutcome.Rejected), "no pending approval request for that task_id");
                    break;

                case "sessions":
                    await RunCommand(output, "sessions", async () =>
                    {
                        await agent.RefreshSessionsAsync().ConfigureAwait(false);
                        var list = agent.GetSessions().Select(s => new Dictionary<string, object?>
                        {
                            ["session_id"] = s.SessionId,
                            ["client_name"] = s.ClientName,
                            ["created_at"] = s.CreatedAt,
                            ["expires_at"] = s.ExpiresAt,
                            ["last_used_at"] = s.LastUsedAt,
                            ["revoked_at"] = s.RevokedAt,
                            ["active"] = s.Active,
                        }).ToList();
                        return new Dictionary<string, object?> { ["sessions"] = list };
                    });
                    break;

                case "revoke-sessions":
                    await RunCommand(output, "revoked_sessions", async () =>
                    {
                        var result = await agent.RevokeSessionsAsync(arg.Length > 0 ? arg : null).ConfigureAwait(false);
                        return new Dictionary<string, object?> { ["revoked_session_ids"] = result.RevokedSessionIds };
                    });
                    break;

                case "rotate":
                    await RunCommand(output, "rotated", async () =>
                    {
                        var result = await agent.RotateTokenAsync(revokeSessions: !string.Equals(arg, "keep", StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
                        return new Dictionary<string, object?>
                        {
                            ["rotated_at"] = result.RotatedAt,
                            ["revoked_session_ids"] = result.RevokedSessionIds,
                        };
                    });
                    break;

                case "revoke-credential":
                    await RunCommand(output, "credential_revoked", async () =>
                    {
                        await agent.RevokeCredentialAsync().ConfigureAwait(false);
                        return new Dictionary<string, object?> { ["revoked"] = true };
                    });
                    break;

                case "disconnect":
                    await RunCommand(output, "disconnected", async () =>
                    {
                        var revoke = !string.Equals(arg, "keep", StringComparison.OrdinalIgnoreCase);
                        await agent.DisconnectAsync(revokeSessions: revoke).ConfigureAwait(false);
                        return new Dictionary<string, object?> { ["revoke_sessions"] = revoke };
                    });
                    break;

                case "reconnect":
                    await RunCommand(output, "reconnected", async () =>
                    {
                        var registration = await agent.ConnectAsync().ConfigureAwait(false);
                        await agent.RefreshSessionsAsync().ConfigureAwait(false);
                        return new Dictionary<string, object?>
                        {
                            ["device_id"] = agent.DeviceId,
                            ["relay"] = agent.RelayBase,
                            ["re_enrolled"] = registration?.ReEnrolled ?? false,
                            ["revoked_session_ids"] = registration?.RevokedSessionIds ?? [],
                        };
                    });
                    break;

                default:
                    output.Emit("command_error", new Dictionary<string, object?>
                    {
                        ["command"] = line,
                        ["error"] = "unknown command",
                    });
                    break;
            }
        }

    done:
        try { await agent.StopAsync().ConfigureAwait(false); } catch { /* ignore */ }
        return connectError != null ? 3 : 0;
    }

    private static string StateName(ConnectionState state) => state switch
    {
        ConnectionState.Connected => "connected",
        ConnectionState.Connecting => "connecting",
        ConnectionState.Authenticating => "authenticating",
        ConnectionState.Reconnecting => "reconnecting",
        _ => "disconnected",
    };

    private static void EmitCommandResult(HeadlessOutput output, string command, string idKey, string id, bool accepted, string error)
    {
        output.Emit("command_result", new Dictionary<string, object?>
        {
            ["command"] = command,
            [idKey] = id,
            ["accepted"] = accepted,
            ["error"] = accepted ? null : error,
        });
    }

    private static async Task RunCommand(HeadlessOutput output, string okType, Func<Task<Dictionary<string, object?>>> action, bool emitSuccess = true)
    {
        try
        {
            var payload = await action().ConfigureAwait(false);
            if (emitSuccess) output.Emit(okType, payload);
        }
        catch (RelayApiException ex)
        {
            output.Emit("command_error", new Dictionary<string, object?>
            {
                ["command"] = okType,
                ["error"] = ex.Message,
                ["code"] = ex.Code,
            });
        }
        catch (Exception ex)
        {
            output.Emit("command_error", new Dictionary<string, object?>
            {
                ["command"] = okType,
                ["error"] = ex.Message,
            });
        }
    }
}
