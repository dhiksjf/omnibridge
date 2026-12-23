using System.Diagnostics;
using System.Text.Json;
using OmniBridge.Core.Models;
using OmniBridge.Core.Operations;
using OmniBridge.Core.Protocol;
using OmniBridge.Core.Security;
using OmniBridge.Core.Tasks;

namespace OmniBridge.Tests;

public static class TaskEngineTests
{
    // ------------------------------------------------------------------ test doubles

    private sealed class Sink
    {
        private readonly object _gate = new();
        private readonly List<Dictionary<string, object?>> _messages = [];

        public void Add(Dictionary<string, object?> message)
        {
            lock (_gate) _messages.Add(message);
        }

        public List<Dictionary<string, object?>> All()
        {
            lock (_gate) return [.. _messages];
        }

        public int CountOf(Func<Dictionary<string, object?>, bool> predicate)
        {
            lock (_gate) return _messages.Count(predicate);
        }

        public Dictionary<string, object?> WaitFor(Func<Dictionary<string, object?>, bool> predicate, string what, int timeoutMs = 10_000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                lock (_gate)
                {
                    var hit = _messages.FirstOrDefault(predicate);
                    if (hit != null) return hit;
                }
                Thread.Sleep(10);
            }
            string dump;
            lock (_gate) dump = string.Join("\n", _messages.Select(m => Json.Serialize(m)));
            throw new Exception($"Timed out waiting for frame: {what}\nFrames so far:\n{dump}");
        }

        public int IndexOf(Func<Dictionary<string, object?>, bool> predicate)
        {
            lock (_gate) return _messages.FindIndex(m => predicate(m));
        }
    }

    private sealed class FakeInteraction : IUserInteraction
    {
        public Func<TaskApprovalRequest, CancellationToken, Task<ApprovalOutcome>> OnTask { get; set; } =
            (_, _) => Task.FromResult(ApprovalOutcome.Approved);

        public Func<PairingRequestInfo, CancellationToken, Task<bool>> OnPairing { get; set; } =
            (_, _) => Task.FromResult(false);

        public int TaskCalls;
        public int PairingCalls;

        public Task<ApprovalOutcome> RequestTaskApprovalAsync(TaskApprovalRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref TaskCalls);
            return OnTask(request, ct);
        }

        public Task<bool> RequestPairingApprovalAsync(PairingRequestInfo request, CancellationToken ct)
        {
            Interlocked.Increment(ref PairingCalls);
            return OnPairing(request, ct);
        }
    }

    private sealed class EngineEnv : IDisposable
    {
        public string Root { get; } = T.TempDir("engine");
        public string Workspace { get; }
        public string ConfigDir { get; }
        public AppConfig Config { get; }
        public Sink Sink { get; } = new();
        public FakeInteraction Interaction { get; } = new();
        public AuditLog Audit { get; }
        public OperationDispatcher Dispatcher { get; }
        public TaskEngine Engine { get; }

        public EngineEnv()
        {
            Workspace = Path.Combine(Root, "ws");
            ConfigDir = Path.Combine(Root, "cfg");
            Directory.CreateDirectory(Workspace);
            Config = new AppConfig { WorkspacePath = Workspace, Permissions = Catalog.DefaultPermissions(), DeviceName = "TestPC" };
            Audit = new AuditLog(ConfigDir);
            Dispatcher = new OperationDispatcher(() => Config);
            Engine = new TaskEngine(Dispatcher, Interaction, Audit, m =>
            {
                Sink.Add(m);
                return true;
            });
        }

        public string Ws(string relative) => Path.Combine(Workspace, relative.Replace('/', Path.DirectorySeparatorChar));

        public void Write(string relative, string content)
        {
            var path = Ws(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public TaskSnapshot? Snap(string taskId) => Engine.GetSnapshots().FirstOrDefault(s => s.TaskId == taskId);

        public void Dispose() => T.TryDelete(Root);
    }

    private static DeviceTask MakeTask(string op, object? args = null, string? id = null, long timeoutMs = 30_000,
        string? expiresAt = null, bool approvalRequired = false, string? reason = "engine test")
    {
        return new DeviceTask
        {
            TaskId = id ?? Guid.NewGuid().ToString("N"),
            DeviceId = "device-1",
            ClientName = "ai-client",
            Operation = op,
            Arguments = args == null ? T.Args(new { }) : T.Args(args),
            TimeoutMs = timeoutMs,
            TtlMs = 600_000,
            Reason = reason,
            ApprovalRequired = approvalRequired,
            CreatedAt = Json.NowIso(),
            ExpiresAt = expiresAt ?? T.Iso(DateTime.UtcNow.AddMinutes(10)),
        };
    }

    private static bool IsType(Dictionary<string, object?> frame, string type, string? taskId = null) =>
        frame.GetValueOrDefault("type") as string == type &&
        (taskId == null || frame.GetValueOrDefault("task_id") as string == taskId);

    private static bool IsResultOk(Dictionary<string, object?> frame, string taskId) =>
        IsType(frame, "task.result", taskId) && T.Bool(frame, "ok") == true;

    private static bool IsResultError(Dictionary<string, object?> frame, string taskId, string code) =>
        IsType(frame, "task.result", taskId) && T.Bool(frame, "ok") == false && T.ErrorCode(frame) == code;

    // ------------------------------------------------------------------ tests

    public static void Register()
    {
        T.Run("engine: level-1 fs.read runs automatically and reports completion", () =>
        {
            using var env = new EngineEnv();
            env.Write("a.txt", "hello engine");
            var task = MakeTask("fs.read", new { path = "a.txt" });
            env.Engine.HandleTaskRequest(task);

            var result = env.Sink.WaitFor(f => IsResultOk(f, task.TaskId), "task.result ok");
            var output = (JsonElement)result["output"]!;
            T.Equal("hello engine", output.GetProperty("content").GetString(), "output content");
            T.True(env.Sink.CountOf(f => IsType(f, "task.status", task.TaskId) && T.Str(f, "status") == "RUNNING") >= 1, "RUNNING status frame sent");
            T.WaitUntil(() => env.Snap(task.TaskId)?.Status == "COMPLETED", "snapshot COMPLETED");
            var snap = env.Snap(task.TaskId)!;
            T.NotNull(snap.DurationMs, "duration recorded");
            T.Contains("hello engine", snap.OutputPreview, "output preview");
            T.Equal(0, env.Interaction.TaskCalls, "no approval needed");
            var resultIndex = env.Sink.IndexOf(f => IsResultOk(f, task.TaskId));
            var runningIndex = env.Sink.IndexOf(f => IsType(f, "task.status", task.TaskId) && T.Str(f, "status") == "RUNNING");
            T.True(runningIndex >= 0 && runningIndex < resultIndex, "RUNNING precedes result");
        });

        T.Run("engine: level-2 overwrite waits for approval, approval.request sent, approve executes once", () =>
        {
            using var env = new EngineEnv();
            env.Write("a.txt", "old content");
            var requestSeen = new TaskCompletionSource<TaskApprovalRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var decision = new TaskCompletionSource<ApprovalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            env.Interaction.OnTask = (req, ct) =>
            {
                requestSeen.TrySetResult(req);
                return decision.Task.WaitAsync(ct);
            };
            var task = MakeTask("fs.write", new { path = "a.txt", content = "new content" }, reason: "update greeting");
            env.Engine.HandleTaskRequest(task);

            var approvalFrame = env.Sink.WaitFor(f => IsType(f, "approval.request", task.TaskId), "approval.request frame");
            var approvalInfo = (Dictionary<string, object?>)approvalFrame["approval"]!;
            T.Equal(2, Convert.ToInt32(approvalInfo["permission_level"]), "permission level");
            T.Equal("file_edit", approvalInfo["category"] as string, "category");
            T.Contains("a.txt", approvalInfo["what"] as string, "what");
            T.Equal("update greeting", approvalInfo["why"] as string, "why uses task reason");

            T.True(requestSeen.Task.Wait(5000), "interaction invoked");
            var seen = requestSeen.Task.Result;
            T.Equal("file_edit", seen.Approval.Category, "approval category");
            T.Equal("update greeting", seen.Approval.Why, "approval why");
            T.WaitUntil(() => env.Snap(task.TaskId)?.Status == "WAITING_FOR_APPROVAL", "snapshot waiting");

            decision.SetResult(ApprovalOutcome.Approved);
            env.Sink.WaitFor(f => IsResultOk(f, task.TaskId), "task.result ok after approval");
            T.Equal("new content", File.ReadAllText(env.Ws("a.txt")), "file overwritten");
            var approvalResult = env.Sink.WaitFor(f => IsType(f, "approval.result", task.TaskId), "approval.result frame");
            T.Equal(true, T.Bool(approvalResult, "approved"), "approval.result approved");
            var iApproval = env.Sink.IndexOf(f => IsType(f, "approval.result", task.TaskId));
            var iRunning = env.Sink.IndexOf(f => IsType(f, "task.status", task.TaskId) && T.Str(f, "status") == "RUNNING");
            var iResult = env.Sink.IndexOf(f => IsResultOk(f, task.TaskId));
            T.True(iApproval < iRunning && iRunning < iResult, "frame order: approval.result → task.status RUNNING → task.result");
            T.WaitUntil(() => env.Snap(task.TaskId)?.Status == "COMPLETED", "snapshot completed");
            T.Equal("approved", env.Snap(task.TaskId)!.Approval!.State, "snapshot approval state");
            T.Equal(1, env.Interaction.TaskCalls, "approval asked exactly once");
        });

        T.Run("engine: rejected approval sends approval.result only, never task.result, file untouched", () =>
        {
            using var env = new EngineEnv();
            env.Write("a.txt", "keep me");
            env.Interaction.OnTask = (_, _) => Task.FromResult(ApprovalOutcome.Rejected);
            var task = MakeTask("fs.write", new { path = "a.txt", content = "destroyed" });
            env.Engine.HandleTaskRequest(task);

            var approvalResult = env.Sink.WaitFor(f => IsType(f, "approval.result", task.TaskId), "approval.result frame");
            T.Equal(false, T.Bool(approvalResult, "approved"), "approved=false");
            T.WaitUntil(() => env.Snap(task.TaskId)?.Status == "FAILED", "snapshot FAILED");
            T.Equal("APPROVAL_REJECTED", env.Snap(task.TaskId)!.ErrorCode, "local error code");
            Thread.Sleep(150);
            T.Equal(0, env.Sink.CountOf(f => IsType(f, "task.result", task.TaskId)), "device must not send task.result after rejection");
            T.Equal(1, env.Sink.CountOf(f => IsType(f, "approval.result", task.TaskId)), "one approval.result");
            T.Equal("keep me", File.ReadAllText(env.Ws("a.txt")), "file untouched");
            T.Equal("rejected", env.Snap(task.TaskId)!.Approval!.State, "approval state rejected");
        });

        T.Run("engine: cancel while waiting for approval cancels locally without any result frame", () =>
        {
            using var env = new EngineEnv();
            env.Write("a.txt", "keep me");
            env.Interaction.OnTask = async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return ApprovalOutcome.Approved;
            };
            var task = MakeTask("fs.write", new { path = "a.txt", content = "destroyed" });
            env.Engine.HandleTaskRequest(task);
            env.Sink.WaitFor(f => IsType(f, "approval.request", task.TaskId), "approval.request frame");
            T.WaitUntil(() => env.Snap(task.TaskId)?.Status == "WAITING_FOR_APPROVAL", "waiting");

            env.Engine.HandleCancel(task.TaskId, "cancelled by client");
            T.WaitUntil(() => env.Snap(task.TaskId)?.Status == "CANCELLED", "snapshot CANCELLED");
            Thread.Sleep(150);
            T.Equal(0, env.Sink.CountOf(f => IsType(f, "approval.result", task.TaskId)), "no approval.result");
            T.Equal(0, env.Sink.CountOf(f => IsType(f, "task.result", task.TaskId)), "no task.result");
            T.Equal("keep me", File.ReadAllText(env.Ws("a.txt")), "file untouched");
        });

        T.Run("engine: restricted, blocked and unknown operations fail without asking the user", () =>
        {
            using var env = new EngineEnv();
            env.Write(".env", "TOKEN=abc");
            var cases = new (string Op, object Args, string Code)[]
            {
                ("fs.read", new { path = ".env" }, "RESTRICTED_OPERATION"),
                ("terminal.exec", new { command = "cmd /c whoami" }, "COMMAND_BLOCKED"),
                ("terminal.exec", new { command = "powershell -Command Get-Process" }, "COMMAND_BLOCKED"),
                ("fs.delete", new { path = "." }, "WORKSPACE_ROOT_PROTECTED"),
                ("no.such.tool", new { }, "UNKNOWN_OPERATION"),
                ("build.run", new { command = "dotnet run" }, "COMMAND_NOT_ALLOWED"),
            };
            foreach (var (op, args, code) in cases)
            {
                var task = MakeTask(op, args);
                env.Engine.HandleTaskRequest(task);
                env.Sink.WaitFor(f => IsResultError(f, task.TaskId, code), $"{op} → {code}");
                T.WaitUntil(() => env.Snap(task.TaskId)?.Status == "FAILED", "snapshot FAILED for " + op);
                T.Equal(code, env.Snap(task.TaskId)!.ErrorCode, "snapshot error code for " + op);
            }
            T.Equal(0, env.Interaction.TaskCalls, "no approval prompts");
        });

        T.Run("engine: disabled permission category yields PERMISSION_DENIED", () =>
        {
            using var env = new EngineEnv();
            env.Write("a.txt", "hello");
            env.Config.Permissions["file_read"] = false;
            var task = MakeTask("fs.read", new { path = "a.txt" });
            env.Engine.HandleTaskRequest(task);
            env.Sink.WaitFor(f => IsResultError(f, task.TaskId, "PERMISSION_DENIED"), "PERMISSION_DENIED");
            T.Equal(0, env.Interaction.TaskCalls, "no approval prompt for disabled category");
        });

        T.Run("engine: duplicate delivery is ignored and finished tasks are never re-executed", () =>
        {
            using var env = new EngineEnv();
            env.Write("a.txt", "v0");
            var decision = new TaskCompletionSource<ApprovalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            env.Interaction.OnTask = (_, ct) => decision.Task.WaitAsync(ct);
            var task = MakeTask("fs.write", new { path = "a.txt", content = "v1" });
            env.Engine.HandleTaskRequest(task);
            env.Engine.HandleTaskRequest(task); // duplicate while waiting
            env.Sink.WaitFor(f => IsType(f, "approval.request", task.TaskId), "approval.request frame");
            Thread.Sleep(120);
            T.Equal(1, env.Sink.CountOf(f => IsType(f, "approval.request", task.TaskId)), "one approval.request");
            T.Equal(1, env.Interaction.TaskCalls, "one approval prompt");

            decision.SetResult(ApprovalOutcome.Approved);
            env.Sink.WaitFor(f => IsResultOk(f, task.TaskId), "first task.result");
            T.WaitUntil(() => env.Snap(task.TaskId)?.Status == "COMPLETED", "completed");
            File.WriteAllText(env.Ws("a.txt"), "changed later");

            // Relay lost the result frame and redelivers the task: cached result is resent, no re-execution.
            env.Engine.HandleTaskRequest(task);
            env.Sink.WaitFor(_ => env.Sink.CountOf(f => IsResultOk(f, task.TaskId)) == 2, "cached task.result resent");
            Thread.Sleep(120);
            T.Equal(2, env.Sink.CountOf(f => IsType(f, "task.result", task.TaskId)), "exactly two results (original + resend)");
            T.Equal(1, env.Sink.CountOf(f => IsType(f, "task.status", task.TaskId) && T.Str(f, "status") == "RUNNING"), "run status sent once");
            T.Equal(1, env.Interaction.TaskCalls, "still one approval prompt");
            T.Equal("changed later", File.ReadAllText(env.Ws("a.txt")), "finished task did not overwrite the file again");
            T.True(env.Audit.ReadRecent(50).Any(e => e.Event == "task.redelivery_result_resent"), "redelivery audit entry");
        });

        T.Run("engine: cancel before the task request arrives ignores the task", () =>
        {
            using var env = new EngineEnv();
            env.Write("a.txt", "x");
            var task = MakeTask("fs.read", new { path = "a.txt" });
            env.Engine.HandleCancel(task.TaskId, "already cancelled on relay");
            env.Engine.HandleTaskRequest(task);
            Thread.Sleep(200);
            T.Equal(0, env.Sink.All().Count(f => (f.GetValueOrDefault("task_id") as string) == task.TaskId), "no frames for cancelled task");
            T.Null(env.Snap(task.TaskId), "no snapshot");
            T.False(File.Exists(env.Ws("never-created.txt")), "nothing ran");
            T.True(env.Audit.ReadRecent(50).Any(e => e.Event == "task.ignored_cancelled"), "ignored audit entry");
        });

        T.Run("engine: expired task fails with TASK_EXPIRED", () =>
        {
            using var env = new EngineEnv();
            env.Write("a.txt", "x");
            var task = MakeTask("fs.list", new { path = "." }, expiresAt: T.Iso(DateTime.UtcNow.AddMinutes(-1)));
            env.Engine.HandleTaskRequest(task);
            env.Sink.WaitFor(f => IsResultError(f, task.TaskId, "TASK_EXPIRED"), "TASK_EXPIRED");
            T.WaitUntil(() => env.Snap(task.TaskId)?.Status == "FAILED", "FAILED");
        });

        T.Run("engine: approval_required flag forces level-2 approval for a level-1 operation", () =>
        {
            using var env = new EngineEnv();
            env.Write("a.txt", "x");
            var decision = new TaskCompletionSource<ApprovalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            env.Interaction.OnTask = (_, ct) => decision.Task.WaitAsync(ct);
            var task = MakeTask("fs.list", new { path = "." }, approvalRequired: true);
            env.Engine.HandleTaskRequest(task);
            var approvalFrame = env.Sink.WaitFor(f => IsType(f, "approval.request", task.TaskId), "approval.request");
            var approvalInfo = (Dictionary<string, object?>)approvalFrame["approval"]!;
            T.True(Convert.ToInt32(approvalInfo["permission_level"]) >= 2, "forced level ≥ 2");
            T.Equal("file_read", approvalInfo["category"] as string, "category");
            decision.SetResult(ApprovalOutcome.Approved);
            var result = env.Sink.WaitFor(f => IsResultOk(f, task.TaskId), "task.result");
            T.Equal(1, ((JsonElement)result["output"]!).GetProperty("entry_count").GetInt32(), "listing output");
        });

        T.Run("engine: outside-workspace read is escalated, approved, then returns content", () =>
        {
            using var env = new EngineEnv();
            var outsideDir = Path.Combine(env.Root, "outside");
            Directory.CreateDirectory(outsideDir);
            File.WriteAllText(Path.Combine(outsideDir, "secret.txt"), "outside data");
            env.Interaction.OnTask = (_, _) => Task.FromResult(ApprovalOutcome.Approved);
            var task = MakeTask("fs.read", new { path = "../outside/secret.txt" });
            env.Engine.HandleTaskRequest(task);
            var approvalFrame = env.Sink.WaitFor(f => IsType(f, "approval.request", task.TaskId), "approval.request");
            var approvalInfo = (Dictionary<string, object?>)approvalFrame["approval"]!;
            T.Equal(2, Convert.ToInt32(approvalInfo["permission_level"]), "level 2");
            T.Equal("file_read", approvalInfo["category"] as string, "category");
            var result = env.Sink.WaitFor(f => IsResultOk(f, task.TaskId), "task.result");
            T.Equal("outside data", ((JsonElement)result["output"]!).GetProperty("content").GetString(), "content");
            T.Equal(1, env.Interaction.TaskCalls, "one approval prompt");
        });

        T.Run("engine: approved inline eval executes directly and returns stdout", () =>
        {
            using var env = new EngineEnv();
            env.Interaction.OnTask = (_, _) => Task.FromResult(ApprovalOutcome.Approved);
            var task = MakeTask("terminal.exec", new { command = "node -e \"console.log('hi from engine ' + (6 * 7))\"" });
            env.Engine.HandleTaskRequest(task);
            var frame = env.Sink.WaitFor(f => IsType(f, "task.result", task.TaskId), "task.result", 20_000);
            if (T.Bool(frame, "ok") != true && T.ErrorCode(frame) == "COMMAND_NOT_FOUND") throw new SkipException("node not on PATH");
            T.Equal(true, T.Bool(frame, "ok"), "ok: " + T.ErrorCode(frame));
            var output = (JsonElement)frame["output"]!;
            T.Equal(0, output.GetProperty("exit_code").GetInt32(), "exit code");
            T.Contains("hi from engine 42", output.GetProperty("stdout").GetString(), "stdout");
            T.Equal(1, env.Interaction.TaskCalls, "approval prompt shown once");
        });

        T.Run("engine: cancel while RUNNING sends task.result CANCELLED and kills the process", () =>
        {
            using var env = new EngineEnv();
            env.Interaction.OnTask = (_, _) => Task.FromResult(ApprovalOutcome.Approved);
            var task = MakeTask("terminal.exec", new { command = "node -e \"setTimeout(() => {}, 60000)\"" }, timeoutMs: 60_000);
            var watch = Stopwatch.StartNew();
            env.Engine.HandleTaskRequest(task);
            var running = env.Sink.WaitFor(f => IsType(f, "task.status", task.TaskId) && T.Str(f, "status") == "RUNNING", "RUNNING frame", 15_000);
            _ = running;
            // Give node a moment to actually start, then cancel.
            Thread.Sleep(350);
            env.Engine.HandleCancel(task.TaskId, "user cancelled");
            var frame = env.Sink.WaitFor(f => IsType(f, "task.result", task.TaskId), "task.result after cancel", 15_000);
            watch.Stop();
            if (T.ErrorCode(frame) == "COMMAND_NOT_FOUND") throw new SkipException("node not on PATH");
            T.Equal(false, T.Bool(frame, "ok"), "ok=false");
            T.Equal("CANCELLED", T.ErrorCode(frame), "error code CANCELLED");
            T.True(watch.ElapsedMilliseconds < 12_000, $"cancel returned quickly ({watch.ElapsedMilliseconds} ms)");
            T.WaitUntil(() => env.Snap(task.TaskId)?.Status == "CANCELLED", "snapshot CANCELLED");
            T.Equal("CANCELLED", env.Snap(task.TaskId)!.ErrorCode, "snapshot code");
        });

        T.Run("engine: task exceeding its timeout fails with TASK_TIMEOUT", () =>
        {
            using var env = new EngineEnv();
            env.Interaction.OnTask = (_, _) => Task.FromResult(ApprovalOutcome.Approved);
            var task = MakeTask("terminal.exec", new { command = "node -e \"setTimeout(() => {}, 60000)\"" }, timeoutMs: 1200);
            var watch = Stopwatch.StartNew();
            env.Engine.HandleTaskRequest(task);
            var frame = env.Sink.WaitFor(f => IsType(f, "task.result", task.TaskId), "task.result after timeout", 15_000);
            watch.Stop();
            if (T.ErrorCode(frame) == "COMMAND_NOT_FOUND") throw new SkipException("node not on PATH");
            T.Equal(false, T.Bool(frame, "ok"), "ok=false");
            T.Equal("TASK_TIMEOUT", T.ErrorCode(frame), "error code TASK_TIMEOUT");
            T.True(watch.ElapsedMilliseconds < 10_000, $"timeout enforced promptly ({watch.ElapsedMilliseconds} ms)");
            T.WaitUntil(() => env.Snap(task.TaskId)?.Status == "FAILED", "snapshot FAILED");
        });

        T.Run("engine: CancelActive (disconnect) cancels waiting tasks without result frames", () =>
        {
            using var env = new EngineEnv();
            env.Write("a.txt", "keep");
            env.Interaction.OnTask = async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return ApprovalOutcome.Approved;
            };
            var task = MakeTask("fs.write", new { path = "a.txt", content = "nope" });
            env.Engine.HandleTaskRequest(task);
            env.Sink.WaitFor(f => IsType(f, "approval.request", task.TaskId), "approval.request");
            env.Engine.CancelActive("disconnect");
            T.WaitUntil(() => env.Snap(task.TaskId)?.Status == "CANCELLED", "snapshot CANCELLED");
            Thread.Sleep(150);
            T.Equal(0, env.Sink.CountOf(f => IsType(f, "task.result", task.TaskId)), "no result frame");
            T.Equal(0, env.Sink.CountOf(f => IsType(f, "approval.result", task.TaskId)), "no approval.result");
            T.Equal("keep", File.ReadAllText(env.Ws("a.txt")), "file untouched");
            T.Equal(0, env.Engine.ActiveCount, "no active tasks left");
        });
    }
}
