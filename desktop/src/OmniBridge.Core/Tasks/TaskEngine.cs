using System.Diagnostics;
using System.Text.Json;
using OmniBridge.Core.Models;
using OmniBridge.Core.Operations;
using OmniBridge.Core.Protocol;
using OmniBridge.Core.Security;

namespace OmniBridge.Core.Tasks;

/// <summary>UI-facing view of a task handled by the local engine.</summary>
public sealed class TaskSnapshot
{
    public string TaskId { get; init; } = "";
    public string Operation { get; init; } = "";
    public string ClientName { get; init; } = "";
    public string? Reason { get; init; }
    public string Status { get; set; } = "QUEUED";
    public int? Progress { get; set; }
    public string? ProgressMessage { get; set; }
    public string? Stage { get; set; }
    public ApprovalInfo? Approval { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public long? DurationMs { get; set; }
    public DateTime CreatedAtUtc { get; init; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public string? OutputPreview { get; set; }
    public bool CancelRequested { get; set; }
}

/// <summary>
/// Executes device tasks:
/// - evaluates every operation locally (permissions, path guard, command policy)
/// - asks the local user for approval when required and waits for the decision
/// - reports status/progress/result over the WebSocket transport
/// - supports cancellation (process tree kill), per-task timeouts and idempotent redelivery:
///   a task that already reached a terminal state is never executed again; when the relay
///   re-delivers it (lost result frame), the cached result is resent instead.
/// </summary>
public sealed class TaskEngine
{
    private readonly OperationDispatcher _dispatcher;
    private readonly IUserInteraction _interaction;
    private readonly AuditLog _audit;
    private readonly Func<Dictionary<string, object?>, bool> _send;

    private readonly object _lock = new();
    private readonly Dictionary<string, RunningTask> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, object?>> _completedResults = new(StringComparer.Ordinal);
    private readonly Queue<string> _completedOrder = new();
    private readonly HashSet<string> _cancelledBeforeStart = new(StringComparer.Ordinal);
    private readonly Queue<string> _cancelledOrder = new();
    private readonly Dictionary<string, TaskSnapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly Queue<string> _snapshotOrder = new();
    private const int MaxRemembered = 1500;

    public event Action<TaskSnapshot>? TaskChanged;

    public TaskEngine(OperationDispatcher dispatcher, IUserInteraction interaction, AuditLog audit, Func<Dictionary<string, object?>, bool> send)
    {
        _dispatcher = dispatcher;
        _interaction = interaction;
        _audit = audit;
        _send = send;
    }

    // ------------------------------------------------------------ incoming

    /// <summary>Entry point for a relay task.request. Never blocks the caller.</summary>
    public void HandleTaskRequest(DeviceTask task)
    {
        if (string.IsNullOrEmpty(task.TaskId))
        {
            _audit.Write("task.invalid", new { reason = "missing task_id" });
            return;
        }

        Dictionary<string, object?>? cachedResult = null;
        RunningTask? rt = null;
        lock (_lock)
        {
            if (_completedResults.TryGetValue(task.TaskId, out var cached))
            {
                // Redelivery of a task we already finished: resend the stored result, never re-execute.
                cachedResult = cached;
            }
            else if (_cancelledBeforeStart.Contains(task.TaskId))
            {
                _audit.Write("task.ignored_cancelled", new { task_id = task.TaskId, operation = task.Operation });
                return;
            }
            else if (_active.ContainsKey(task.TaskId))
            {
                // Already being executed or waiting for approval - duplicate delivery ignored.
                _audit.Write("task.duplicate_delivery_ignored", new { task_id = task.TaskId, operation = task.Operation });
                return;
            }
            else
            {
                var snapshot = new TaskSnapshot
                {
                    TaskId = task.TaskId,
                    Operation = task.Operation,
                    ClientName = task.ClientName,
                    Reason = task.Reason,
                    Status = "QUEUED",
                    CreatedAtUtc = DateTime.UtcNow,
                };
                rt = new RunningTask(task, snapshot);
                _active[task.TaskId] = rt;
                _snapshots[task.TaskId] = snapshot;
                _snapshotOrder.Enqueue(task.TaskId);
                while (_snapshotOrder.Count > 300)
                {
                    var old = _snapshotOrder.Dequeue();
                    if (_snapshots.TryGetValue(old, out var oldSnap) && IsTerminal(oldSnap.Status)) _snapshots.Remove(old);
                    else _snapshotOrder.Enqueue(old);
                    if (_snapshotOrder.Count <= 300) break;
                }
            }
        }

        if (cachedResult != null)
        {
            _audit.Write("task.redelivery_result_resent", new { task_id = task.TaskId, operation = task.Operation });
            SafeSend(cachedResult);
            return;
        }
        if (rt != null)
        {
            _audit.Write("task.received", new { task_id = task.TaskId, operation = task.Operation, client_name = task.ClientName, approval_required = task.ApprovalRequired });
            Raise(rt.Snapshot);
            _ = Task.Run(() => ProcessAsync(rt));
        }
    }

    /// <summary>Entry point for relay task.cancel.</summary>
    public void HandleCancel(string taskId, string? reason)
    {
        if (string.IsNullOrEmpty(taskId)) return;
        RunningTask? rt;
        lock (_lock)
        {
            if (_active.TryGetValue(taskId, out rt))
            {
                rt.CancelRequested = true;
                rt.Snapshot.CancelRequested = true;
            }
            else if (_completedResults.ContainsKey(taskId))
            {
                return; // already finished locally
            }
            else
            {
                // Cancel arrived before the task request (or for a task that was never delivered).
                if (_cancelledBeforeStart.Add(taskId))
                {
                    _cancelledOrder.Enqueue(taskId);
                    while (_cancelledOrder.Count > MaxRemembered) _cancelledBeforeStart.Remove(_cancelledOrder.Dequeue());
                }
                _audit.Write("task.cancel_before_start", new { task_id = taskId, reason });
                return;
            }
        }
        _audit.Write("task.cancel_received", new { task_id = taskId, reason });
        try { rt.Cts.Cancel(); } catch { /* already disposed */ }
        Raise(rt.Snapshot);
    }

    public void HandleResultAck(string taskId, bool accepted, string? reason)
    {
        if (!accepted && reason != "TASK_ALREADY_TERMINAL")
        {
            _audit.Write("task.result_rejected", new { task_id = taskId, reason });
        }
    }

    /// <summary>Cancel everything currently running or waiting (device disconnect / app exit). No result frames are sent.</summary>
    public void CancelActive(string reason)
    {
        List<RunningTask> tasks;
        lock (_lock) tasks = _active.Values.ToList();
        foreach (var rt in tasks)
        {
            rt.CancelRequested = true;
            try { rt.Cts.Cancel(); } catch { /* ignore */ }
        }
        if (tasks.Count > 0) _audit.Write("task.cancel_active", new { reason, count = tasks.Count });
    }

    public IReadOnlyList<TaskSnapshot> GetSnapshots()
    {
        lock (_lock) return _snapshots.Values.OrderByDescending(s => s.CreatedAtUtc).ToList();
    }

    public int ActiveCount
    {
        get { lock (_lock) return _active.Count; }
    }

    public bool IsTerminal(string status) => status is "COMPLETED" or "FAILED" or "CANCELLED" or "EXPIRED";

    // ------------------------------------------------------------ execution

    private async Task ProcessAsync(RunningTask rt)
    {
        var task = rt.Task;
        var startedIso = Json.ToIso(rt.WatchStart);
        rt.StartedAtUtc = DateTime.UtcNow;
        try
        {
            if (Json.IsExpired(task.ExpiresAt))
            {
                FinishError(rt, "TASK_EXPIRED", "The task expired before the device started executing it.", null, startedIso);
                return;
            }
            if (rt.Cts.IsCancellationRequested)
            {
                FinishLocalCancelled(rt, "Task cancelled before execution started.");
                return;
            }

            OperationEvaluation eval;
            try
            {
                eval = _dispatcher.Evaluate(task);
            }
            catch (OperationException ex)
            {
                eval = OperationEvaluation.Fail(ex.Code, ex.Message, ex.Details);
            }
            catch (Exception ex)
            {
                eval = OperationEvaluation.Fail("DEVICE_ERROR", $"The device could not prepare the operation: {ex.Message}");
            }

            if (eval.IsError || eval.Plan == null)
            {
                _audit.Write("task.rejected", new { task_id = task.TaskId, operation = task.Operation, code = eval.ErrorCode });
                FinishError(rt, eval.ErrorCode ?? "DEVICE_ERROR", eval.ErrorMessage ?? "The operation could not be prepared.", eval.ErrorDetails, startedIso);
                return;
            }

            // ---- approval gate
            if (eval.RequiresApproval && eval.Approval != null)
            {
                var approval = eval.Approval;
                lock (_lock)
                {
                    rt.Snapshot.Status = "WAITING_FOR_APPROVAL";
                    rt.Snapshot.Approval = approval;
                }
                Raise(rt.Snapshot);
                SafeSend(new Dictionary<string, object?>
                {
                    ["type"] = "approval.request",
                    ["task_id"] = task.TaskId,
                    ["approval"] = new Dictionary<string, object?>
                    {
                        ["permission_level"] = approval.PermissionLevel,
                        ["category"] = approval.Category,
                        ["what"] = approval.What,
                        ["why"] = approval.Why,
                        ["affected"] = approval.Affected,
                        ["consequences"] = approval.Consequences,
                        ["reversible"] = approval.Reversible,
                    },
                });
                _audit.Write("approval.requested", new
                {
                    task_id = task.TaskId,
                    operation = task.Operation,
                    category = approval.Category,
                    level = approval.PermissionLevel,
                    what = approval.What,
                });

                if (rt.Cts.IsCancellationRequested)
                {
                    FinishLocalCancelled(rt, "Task cancelled while waiting for approval.");
                    return;
                }

                ApprovalOutcome outcome;
                try
                {
                    outcome = await _interaction.RequestTaskApprovalAsync(new TaskApprovalRequest { Task = task, Approval = approval }, rt.Cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    outcome = ApprovalOutcome.Cancelled;
                }

                if (outcome == ApprovalOutcome.Cancelled || rt.Cts.IsCancellationRequested)
                {
                    FinishLocalCancelled(rt, "Task cancelled while waiting for local approval.");
                    return;
                }

                if (outcome == ApprovalOutcome.Rejected)
                {
                    approval.State = "rejected";
                    approval.DecidedAt = Json.NowIso();
                    _send(new Dictionary<string, object?>
                    {
                        ["type"] = "approval.result",
                        ["task_id"] = task.TaskId,
                        ["approved"] = false,
                        ["reason"] = "Rejected by the local user.",
                    });
                    _audit.Write("approval.rejected", new { task_id = task.TaskId, operation = task.Operation });
                    // The relay finalizes the task as FAILED / APPROVAL_REJECTED when approval.result arrives.
                    lock (_lock)
                    {
                        rt.Snapshot.Approval = approval;
                        rt.Snapshot.Status = "FAILED";
                        rt.Snapshot.ErrorCode = "APPROVAL_REJECTED";
                        rt.Snapshot.ErrorMessage = "The local user rejected the approval request on the device.";
                        rt.Snapshot.DurationMs = rt.Watch.ElapsedMilliseconds;
                        rt.Snapshot.CompletedAtUtc = DateTime.UtcNow;
                    }
                    CompleteBookkeeping(rt, rememberAsFinished: false);
                    Raise(rt.Snapshot);
                    return;
                }

                approval.State = "approved";
                approval.DecidedAt = Json.NowIso();
                lock (_lock) rt.Snapshot.Approval = approval;
                SafeSend(new Dictionary<string, object?>
                {
                    ["type"] = "approval.result",
                    ["task_id"] = task.TaskId,
                    ["approved"] = true,
                });
                _audit.Write("approval.approved", new { task_id = task.TaskId, operation = task.Operation });
                if (rt.Cts.IsCancellationRequested)
                {
                    FinishLocalCancelled(rt, "Task cancelled after approval.");
                    return;
                }
            }

            // ---- run
            rt.StartedAtUtc = DateTime.UtcNow;
            lock (_lock)
            {
                rt.Snapshot.Status = "RUNNING";
                rt.Snapshot.StartedAtUtc = rt.StartedAtUtc;
            }
            Raise(rt.Snapshot);
            SafeSend(new Dictionary<string, object?>
            {
                ["type"] = "task.status",
                ["task_id"] = task.TaskId,
                ["status"] = "RUNNING",
                ["stage"] = eval.Plan.Category,
            });

            var timeoutMs = Math.Clamp(task.TimeoutMs > 0 ? task.TimeoutMs : 120_000, 1_000, 1_800_000);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(rt.Cts.Token);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));

            var progressGate = new object();
            long lastSentAt = 0;
            string? lastStageSent = null;
            void OnProgress(OperationProgress p)
            {
                var now = Environment.TickCount64;
                var stageChanged = p.Stage != null && p.Stage != lastStageSent;
                lock (progressGate)
                {
                    if (!stageChanged && p.Stage == "output" && now - lastSentAt < 250) return;
                    lastSentAt = now;
                    if (p.Stage != null) lastStageSent = p.Stage;
                }
                lock (_lock)
                {
                    if (p.Percent.HasValue) rt.Snapshot.Progress = p.Percent;
                    if (p.Message != null) rt.Snapshot.ProgressMessage = p.Message;
                    if (p.Stage != null) rt.Snapshot.Stage = p.Stage;
                }
                SafeSend(new Dictionary<string, object?>
                {
                    ["type"] = "task.progress",
                    ["task_id"] = task.TaskId,
                    ["progress"] = p.Percent,
                    ["message"] = p.Message,
                    ["stage"] = p.Stage,
                });
                if (p.Stage != "output") Raise(rt.Snapshot);
            }

            object? output;
            try
            {
                output = await eval.Plan.Execute(timeoutCts.Token, new InlineProgress(OnProgress)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (rt.Cts.IsCancellationRequested)
                {
                    FinishError(rt, "CANCELLED", "The task was cancelled by the client.", null, startedIso);
                }
                else
                {
                    FinishError(rt, "TASK_TIMEOUT", $"The task exceeded its timeout of {timeoutMs} ms and was stopped.", null, startedIso);
                }
                return;
            }
            catch (OperationException ex)
            {
                FinishError(rt, ex.Code, ex.Message, ex.Details, startedIso);
                return;
            }
            catch (Exception ex)
            {
                FinishError(rt, "DEVICE_ERROR", $"The operation failed on the device: {ex.GetType().Name}: {ex.Message}", null, startedIso);
                return;
            }

            rt.Watch.Stop();
            var completedIso = Json.NowIso();
            var resultMessage = new Dictionary<string, object?>
            {
                ["type"] = "task.result",
                ["task_id"] = task.TaskId,
                ["ok"] = true,
                ["output"] = output == null ? null : Json.ToElement(output),
                ["duration_ms"] = rt.Watch.ElapsedMilliseconds,
                ["started_at"] = startedIso,
                ["completed_at"] = completedIso,
            };
            lock (_lock)
            {
                rt.Snapshot.Status = "COMPLETED";
                rt.Snapshot.DurationMs = rt.Watch.ElapsedMilliseconds;
                rt.Snapshot.CompletedAtUtc = DateTime.UtcNow;
                rt.Snapshot.OutputPreview = Preview(output);
                rt.Snapshot.Progress = 100;
                RememberResultLocked(task.TaskId, resultMessage);
                _active.Remove(task.TaskId);
            }
            SafeSend(resultMessage);
            _audit.Write("task.completed", new { task_id = task.TaskId, operation = task.Operation, duration_ms = rt.Watch.ElapsedMilliseconds });
            Raise(rt.Snapshot);
        }
        catch (Exception ex)
        {
            // Last-resort guard: never leave a task hanging because of an engine bug.
            try
            {
                FinishError(rt, "DEVICE_ERROR", $"Unexpected device error: {ex.Message}", null, startedIso);
            }
            catch
            {
                // ignore
            }
        }
    }

    private void FinishLocalCancelled(RunningTask rt, string message)
    {
        rt.Watch.Stop();
        lock (_lock)
        {
            rt.Snapshot.Status = "CANCELLED";
            rt.Snapshot.ErrorCode = "CANCELLED";
            rt.Snapshot.ErrorMessage = message;
            rt.Snapshot.DurationMs = rt.Watch.ElapsedMilliseconds;
            rt.Snapshot.CompletedAtUtc = DateTime.UtcNow;
            _active.Remove(rt.Task.TaskId);
        }
        _audit.Write("task.cancelled_locally", new { task_id = rt.Task.TaskId, operation = rt.Task.Operation, reason = message });
        Raise(rt.Snapshot);
    }

    private void FinishError(RunningTask rt, string code, string message, object? details, string startedIso)
    {
        rt.Watch.Stop();
        var completedIso = Json.NowIso();
        var error = new Dictionary<string, object?> { ["code"] = code, ["message"] = message };
        if (details != null) error["details"] = Json.ToElement(details);
        var resultMessage = new Dictionary<string, object?>
        {
            ["type"] = "task.result",
            ["task_id"] = rt.Task.TaskId,
            ["ok"] = false,
            ["output"] = null,
            ["error"] = error,
            ["duration_ms"] = rt.Watch.ElapsedMilliseconds,
            ["started_at"] = startedIso,
            ["completed_at"] = completedIso,
        };
        lock (_lock)
        {
            rt.Snapshot.Status = code == "CANCELLED" ? "CANCELLED" : "FAILED";
            rt.Snapshot.ErrorCode = code;
            rt.Snapshot.ErrorMessage = message;
            rt.Snapshot.DurationMs = rt.Watch.ElapsedMilliseconds;
            rt.Snapshot.CompletedAtUtc = DateTime.UtcNow;
            _active.Remove(rt.Task.TaskId);
            if (code != "CANCELLED") RememberResultLocked(rt.Task.TaskId, resultMessage);
            else RememberCancelledLocked(rt.Task.TaskId);
        }
        SafeSend(resultMessage);
        _audit.Write("task.failed", new { task_id = rt.Task.TaskId, operation = rt.Task.Operation, code, message });
        Raise(rt.Snapshot);
    }

    private void CompleteBookkeeping(RunningTask rt, bool rememberAsFinished)
    {
        lock (_lock)
        {
            _active.Remove(rt.Task.TaskId);
            if (rememberAsFinished) RememberCancelledLocked(rt.Task.TaskId);
        }
    }

    private void RememberResultLocked(string taskId, Dictionary<string, object?> result)
    {
        if (!_completedResults.ContainsKey(taskId)) _completedOrder.Enqueue(taskId);
        _completedResults[taskId] = result;
        while (_completedOrder.Count > MaxRemembered)
        {
            var old = _completedOrder.Dequeue();
            _completedResults.Remove(old);
        }
    }

    private void RememberCancelledLocked(string taskId)
    {
        if (!_cancelledBeforeStart.Add(taskId)) return;
        _cancelledOrder.Enqueue(taskId);
        while (_cancelledOrder.Count > MaxRemembered) _cancelledBeforeStart.Remove(_cancelledOrder.Dequeue());
    }

    private void SafeSend(Dictionary<string, object?> message)
    {
        try
        {
            _send(message);
        }
        catch
        {
            // transport failures are handled by reconnect + redelivery
        }
    }

    private static string Preview(object? output)
    {
        try
        {
            var text = Json.Serialize(output);
            return text.Length > 400 ? text[..400] + "…" : text;
        }
        catch
        {
            return "";
        }
    }

    private void Raise(TaskSnapshot snapshot)
    {
        try
        {
            TaskChanged?.Invoke(snapshot);
        }
        catch
        {
            // listeners must not break the engine
        }
    }

    private sealed class InlineProgress(Action<OperationProgress> handler) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => handler(value);
    }

    private sealed class RunningTask
    {
        public DeviceTask Task { get; }
        public TaskSnapshot Snapshot { get; }
        public CancellationTokenSource Cts { get; } = new();
        public Stopwatch Watch { get; } = Stopwatch.StartNew();
        public DateTime WatchStart { get; } = DateTime.UtcNow;
        public bool CancelRequested { get; set; }
        public DateTime? StartedAtUtc { get; set; }

        public RunningTask(DeviceTask task, TaskSnapshot snapshot)
        {
            Task = task;
            Snapshot = snapshot;
        }
    }
}
