using System.Text.Json;
using OmniBridge.Core.Models;
using OmniBridge.Core.Operations;
using OmniBridge.Core.Protocol;
using OmniBridge.Core.Security;

namespace OmniBridge.Tests;

public static class OperationTests
{
    private sealed class Env : IDisposable
    {
        public string Root { get; } = T.TempDir("op");
        public string Workspace { get; }
        public AppConfig Config { get; }
        public OperationDispatcher Dispatcher { get; }

        public Env()
        {
            Workspace = Path.Combine(Root, "ws");
            Directory.CreateDirectory(Workspace);
            Config = new AppConfig
            {
                WorkspacePath = Workspace,
                Permissions = Catalog.DefaultPermissions(),
            };
            Dispatcher = new OperationDispatcher(() => Config);
        }

        public string Ws(string relative) => Path.Combine(Workspace, relative.Replace('/', Path.DirectorySeparatorChar));

        public void Write(string relative, string content)
        {
            var path = Ws(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public void Dispose() => T.TryDelete(Root);
    }

    private static DeviceTask MakeTask(string op, object? args = null, string? id = null, bool approvalRequired = false, string? expiresAt = null, long timeoutMs = 30_000)
    {
        return new DeviceTask
        {
            TaskId = id ?? Guid.NewGuid().ToString("N"),
            DeviceId = "device-1",
            ClientName = "test-client",
            Operation = op,
            Arguments = args == null ? T.Args(new { }) : T.Args(args),
            TimeoutMs = timeoutMs,
            TtlMs = 600_000,
            Reason = "unit test",
            ApprovalRequired = approvalRequired,
            CreatedAt = Json.NowIso(),
            ExpiresAt = expiresAt ?? T.Iso(DateTime.UtcNow.AddMinutes(10)),
        };
    }

    private static async Task<JsonElement> Run(OperationPlan plan)
    {
        var result = await plan.Execute(CancellationToken.None, new Progress<OperationProgress>());
        var element = Json.ToElement(result);
        return element;
    }

    public static void Register()
    {
        T.Run("dispatcher: fs.list returns entries and metadata", () =>
        {
            using var env = new Env();
            env.Write("a.txt", "hello world");
            Directory.CreateDirectory(env.Ws("sub"));
            var eval = env.Dispatcher.Evaluate(MakeTask("fs.list", new { path = "." }));
            T.Null(eval.ErrorCode, "no error");
            T.False(eval.RequiresApproval, "no approval for level 1");
            T.Equal("file_read", eval.Plan!.Category, "category");
            var result = Run(eval.Plan).GetAwaiter().GetResult();
            T.Equal(2, result.GetProperty("entry_count").GetInt32(), "2 entries");
            var names = result.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToList();
            T.True(names.Contains("a.txt") && names.Contains("sub"), "entry names");
        });

        T.Run("dispatcher: fs.read returns UTF-8 content and honours offset/limit", () =>
        {
            using var env = new Env();
            env.Write("note.txt", "hello world");
            var eval = env.Dispatcher.Evaluate(MakeTask("fs.read", new { path = "note.txt", offset = 6, limit = 3 }));
            T.Null(eval.ErrorCode, "no error");
            var result = Run(eval.Plan!).GetAwaiter().GetResult();
            T.Equal("wor", result.GetProperty("content").GetString(), "content slice");
            T.True(result.GetProperty("truncated").GetBoolean(), "truncated flag");
            T.Equal("note.txt", result.GetProperty("path").GetString(), "path");
        });

        T.Run("dispatcher: sensitive files are always restricted", () =>
        {
            using var env = new Env();
            env.Write(".env", "API_KEY=supersecret");
            env.Write("certs/server.pem", "-----BEGIN PRIVATE KEY-----");
            foreach (var op in new[] { "read", "stat" })
            {
                var eval = env.Dispatcher.Evaluate(MakeTask("fs." + op, new { path = ".env" }));
                T.Equal("RESTRICTED_OPERATION", eval.ErrorCode, "fs." + op + " on .env");
            }
            var write = env.Dispatcher.Evaluate(MakeTask("fs.write", new { path = ".env", content = "x" }));
            T.Equal("RESTRICTED_OPERATION", write.ErrorCode, "write .env");
            var del = env.Dispatcher.Evaluate(MakeTask("fs.delete", new { path = "certs/server.pem" }));
            T.Equal("RESTRICTED_OPERATION", del.ErrorCode, "delete pem");
            var read = env.Dispatcher.Evaluate(MakeTask("fs.read", new { path = "certs/server.pem" }));
            T.Equal("RESTRICTED_OPERATION", read.ErrorCode, "read pem");
        });

        T.Run("dispatcher: fs.write new file is level 1, overwriting escalates to level 2 approval", () =>
        {
            using var env = new Env();
            var create = env.Dispatcher.Evaluate(MakeTask("fs.write", new { path = "sub/new.txt", content = "v1" }));
            T.Null(create.ErrorCode, "no error");
            T.False(create.RequiresApproval, "new file needs no approval");
            T.Equal("file_create", create.Plan!.Category, "category");
            Run(create.Plan).GetAwaiter().GetResult();
            T.Equal("v1", File.ReadAllText(env.Ws("sub/new.txt")), "file created");
            T.True(File.Exists(env.Ws("sub/new.txt")), "parent folder created");

            var overwrite = env.Dispatcher.Evaluate(MakeTask("fs.write", new { path = "sub/new.txt", content = "v2" }));
            T.Null(overwrite.ErrorCode, "no error");
            T.True(overwrite.RequiresApproval, "overwrite requires approval");
            T.Equal(2, overwrite.Approval!.PermissionLevel, "level 2");
            T.Equal("file_edit", overwrite.Approval.Category, "category");
            T.False(overwrite.Approval.Reversible ?? true, "overwrite not reversible");
            T.Contains("sub/new.txt", overwrite.Approval.What, "what mentions path");

            var forced = env.Dispatcher.Evaluate(MakeTask("fs.write", new { path = "another.txt", content = "x" }, approvalRequired: true));
            T.True(forced.RequiresApproval, "approval_required flag forces approval");
            T.Equal(2, forced.Approval!.PermissionLevel, "at least level 2");
        });

        T.Run("dispatcher: fs.edit ambiguity detection and replacement", () =>
        {
            using var env = new Env();
            env.Write("code.cs", "alpha beta alpha");
            var ambiguous = env.Dispatcher.Evaluate(MakeTask("fs.edit", new { path = "code.cs", find = "alpha", replace = "gamma" }));
            T.Equal("AMBIGUOUS_MATCH", ambiguous.ErrorCode, "ambiguous");
            var missing = env.Dispatcher.Evaluate(MakeTask("fs.edit", new { path = "code.cs", find = "zzz", replace = "y" }));
            T.Equal("FRAGMENT_NOT_FOUND", missing.ErrorCode, "missing");
            var eval = env.Dispatcher.Evaluate(MakeTask("fs.edit", new { path = "code.cs", find = "alpha", replace = "gamma", all = true }));
            T.Null(eval.ErrorCode, "no error");
            T.True(eval.RequiresApproval, "edit requires approval");
            T.Equal("file_edit", eval.Approval!.Category, "category");
            var result = Run(eval.Plan!).GetAwaiter().GetResult();
            T.Equal(2, result.GetProperty("replacements").GetInt32(), "2 replacements");
            T.Equal("gamma beta gamma", File.ReadAllText(env.Ws("code.cs")), "file content");
        });

        T.Run("dispatcher: fs.delete and fs.rename protections", () =>
        {
            using var env = new Env();
            env.Write("doomed.txt", "bye");
            Directory.CreateDirectory(env.Ws("folder"));
            env.Write("folder/child.txt", "x");

            var root = env.Dispatcher.Evaluate(MakeTask("fs.delete", new { path = "." }));
            T.Equal("WORKSPACE_ROOT_PROTECTED", root.ErrorCode, "root protected");
            var nonRecursive = env.Dispatcher.Evaluate(MakeTask("fs.delete", new { path = "folder" }));
            T.Equal("DIRECTORY_REQUIRES_RECURSIVE", nonRecursive.ErrorCode, "recursive required");
            var del = env.Dispatcher.Evaluate(MakeTask("fs.delete", new { path = "folder", recursive = true }));
            T.Null(del.ErrorCode, "no error");
            T.True(del.RequiresApproval, "delete requires approval");
            T.Equal("file_delete", del.Approval!.Category, "category");
            T.False(del.Approval.Reversible ?? true, "delete irreversible");
            Run(del.Plan!).GetAwaiter().GetResult();
            T.False(Directory.Exists(env.Ws("folder")), "folder deleted");

            var rootRename = env.Dispatcher.Evaluate(MakeTask("fs.rename", new { path = ".", new_path = "x" }));
            T.Equal("WORKSPACE_ROOT_PROTECTED", rootRename.ErrorCode, "root rename protected");
            var rename = env.Dispatcher.Evaluate(MakeTask("fs.rename", new { path = "doomed.txt", new_path = "renamed.txt" }));
            T.Null(rename.ErrorCode, "no error");
            T.True(rename.RequiresApproval, "rename requires approval");
            Run(rename.Plan!).GetAwaiter().GetResult();
            T.True(File.Exists(env.Ws("renamed.txt")) && !File.Exists(env.Ws("doomed.txt")), "renamed");
        });

        T.Run("dispatcher: fs.search finds text, skips sensitive files and bad args rejected", () =>
        {
            using var env = new Env();
            env.Write("a.txt", "first line\nfind the needle here\nlast");
            env.Write("b.txt", "nothing to see");
            env.Write(".env", "needle=should-not-match");
            env.Write("id_rsa", "needle");
            var eval = env.Dispatcher.Evaluate(MakeTask("fs.search", new { query = "needle" }));
            T.Null(eval.ErrorCode, "no error");
            var result = Run(eval.Plan!).GetAwaiter().GetResult();
            T.Equal(1, result.GetProperty("match_count").GetInt32(), "only one match");
            var match = result.GetProperty("matches")[0];
            T.Equal("a.txt", match.GetProperty("path").GetString(), "path");
            T.Equal(2, match.GetProperty("line").GetInt32(), "line");
            T.Contains("needle", match.GetProperty("text").GetString(), "text");

            var unknownArg = env.Dispatcher.Evaluate(MakeTask("fs.list", new { path = ".", bogus = 1 }));
            T.Equal("INVALID_ARGUMENTS", unknownArg.ErrorCode, "unknown argument");
            var badRegex = env.Dispatcher.Evaluate(MakeTask("fs.search", new { query = "(", regex = true }));
            T.Equal("INVALID_ARGUMENTS", badRegex.ErrorCode, "bad regex");
            var badType = env.Dispatcher.Evaluate(MakeTask("fs.read", new { path = 42 }));
            T.Equal("INVALID_ARGUMENTS", badType.ErrorCode, "wrong type");
        });

        T.Run("dispatcher: paths outside workspace escalate to level 2+ approval", () =>
        {
            using var env = new Env();
            var outsideDir = Path.Combine(env.Root, "outside");
            Directory.CreateDirectory(outsideDir);
            var outsideFile = Path.Combine(outsideDir, "secret.txt");
            File.WriteAllText(outsideFile, "outside data");

            var read = env.Dispatcher.Evaluate(MakeTask("fs.read", new { path = "../outside/secret.txt" }));
            T.Null(read.ErrorCode, "no error");
            T.True(read.RequiresApproval, "outside read needs approval");
            T.Equal(2, read.Approval!.PermissionLevel, "level 2");
            T.Equal("file_read", read.Approval.Category, "category");

            var write = env.Dispatcher.Evaluate(MakeTask("fs.write", new { path = "../outside/new.txt", content = "x" }));
            T.True(write.RequiresApproval, "outside new file needs approval");
            T.Equal(2, write.Approval!.PermissionLevel, "level 2");

            var listing = env.Dispatcher.Evaluate(MakeTask("fs.list", new { path = outsideDir }));
            T.True(listing.RequiresApproval, "outside listing needs approval");
        });

        T.Run("dispatcher: disabled permission categories refuse operations", () =>
        {
            using var env = new Env();
            env.Write("a.txt", "hello");
            env.Config.Permissions["file_read"] = false;
            var eval = env.Dispatcher.Evaluate(MakeTask("fs.read", new { path = "a.txt" }));
            T.Equal("PERMISSION_DENIED", eval.ErrorCode, "file_read disabled");
            env.Config.Permissions["file_read"] = true;
            env.Config.Permissions["file_create"] = false;
            var write = env.Dispatcher.Evaluate(MakeTask("fs.write", new { path = "new.txt", content = "x" }));
            T.Equal("PERMISSION_DENIED", write.ErrorCode, "file_create disabled");
        });

        T.Run("dispatcher: terminal.exec policy (blocked / auto / approval) and cwd guard", () =>
        {
            using var env = new Env();
            var blocked = env.Dispatcher.Evaluate(MakeTask("terminal.exec", new { command = "cmd /c dir" }));
            T.Equal("COMMAND_BLOCKED", blocked.ErrorCode, "cmd blocked");
            var shell = env.Dispatcher.Evaluate(MakeTask("terminal.exec", new { command = "powershell -Command Get-ChildItem" }));
            T.Equal("COMMAND_BLOCKED", shell.ErrorCode, "powershell blocked");
            var outsideCwd = env.Dispatcher.Evaluate(MakeTask("terminal.exec", new { command = "dotnet --version", cwd = ".." }));
            T.Equal("CWD_OUTSIDE_WORKSPACE", outsideCwd.ErrorCode, "cwd outside");
            var approvalEval = env.Dispatcher.Evaluate(MakeTask("terminal.exec", new { command = "node -e \"console.log(1)\"" }));
            if (approvalEval.ErrorCode == "COMMAND_NOT_FOUND")
            {
                // node is not on PATH in this environment: evaluation must still classify before resolving.
                throw new SkipException("node not on PATH");
            }
            T.Null(approvalEval.ErrorCode, "no error");
            T.True(approvalEval.RequiresApproval, "inline eval requires approval");
            T.Equal(2, approvalEval.Approval!.PermissionLevel, "level 2");
            T.Equal("terminal", approvalEval.Approval.Category, "category");
            var autoEval = env.Dispatcher.Evaluate(MakeTask("terminal.exec", new { command = "node --version" }));
            T.Null(autoEval.ErrorCode, "no error");
            T.False(autoEval.RequiresApproval, "version query is automatic");
        });

        T.Run("dispatcher: build.run and test.run enforce allowlists", () =>
        {
            using var env = new Env();
            var buildNotAllowed = env.Dispatcher.Evaluate(MakeTask("build.run", new { command = "dotnet run" }));
            T.Equal("COMMAND_NOT_ALLOWED", buildNotAllowed.ErrorCode, "dotnet run not a build");
            var buildBlocked = env.Dispatcher.Evaluate(MakeTask("build.run", new { command = "cmd /c dotnet build" }));
            T.Equal("COMMAND_BLOCKED", buildBlocked.ErrorCode, "shell in build.run");
            var testNotAllowed = env.Dispatcher.Evaluate(MakeTask("test.run", new { command = "npm install" }));
            T.Equal("COMMAND_NOT_ALLOWED", testNotAllowed.ErrorCode, "npm install not a test");
            var testOk = env.Dispatcher.Evaluate(MakeTask("test.run", new { command = "npm test" }));
            if (testOk.ErrorCode != "COMMAND_NOT_FOUND")
            {
                T.Null(testOk.ErrorCode, "npm test allowed");
                T.False(testOk.RequiresApproval, "allowlisted test runs automatically");
                T.Equal("project_test", testOk.Plan!.Category, "category");
            }
        });

        T.Run("dispatcher: project.report / dev.inspect / dev.logs", () =>
        {
            using var env = new Env();
            env.Write("Program.cs", "class P {}");
            env.Write("Demo.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
            env.Write("package.json", "{\"name\":\"demo\",\"scripts\":{\"build\":\"tsc\",\"test\":\"node --test\"}}");
            env.Write("app.log", "l1\nl2\nl3\nl4\nl5\n");
            env.Write(".env", "SECRET=1");

            var reportEval = env.Dispatcher.Evaluate(MakeTask("project.report", new { path = "." }));
            T.Null(reportEval.ErrorCode, "report no error");
            T.False(reportEval.RequiresApproval, "report auto");
            var report = Run(reportEval.Plan!).GetAwaiter().GetResult();
            T.Contains("files in", report.GetProperty("summary").GetString(), "summary");
            T.Equal(4, report.GetProperty("totals").GetProperty("files").GetInt32(), "sensitive .env excluded from totals");
            var tree = report.GetProperty("tree").EnumerateArray().Select(e => e.GetString()).ToList();
            T.False(tree.Any(t => t != null && t.Contains(".env", StringComparison.Ordinal)), "tree excludes .env");

            var inspectEval = env.Dispatcher.Evaluate(MakeTask("dev.inspect", new { path = "." }));
            T.Null(inspectEval.ErrorCode, "inspect no error");
            var inspect = Run(inspectEval.Plan!).GetAwaiter().GetResult();
            var types = inspect.GetProperty("project_types").EnumerateArray().Select(e => e.GetString()).ToList();
            T.True(types.Contains("dotnet") && types.Contains("node"), "project types detected");
            T.Equal(1, inspect.GetProperty("source_file_count").GetInt32(), "source files");
            var suggested = inspect.GetProperty("suggested_commands").EnumerateArray().Select(e => e.GetString()).ToList();
            T.True(suggested.Contains("dotnet build") && suggested.Contains("npm run build"), "suggested commands");

            var logsEval = env.Dispatcher.Evaluate(MakeTask("dev.logs", new { path = "app.log", lines = 2 }));
            T.Null(logsEval.ErrorCode, "logs no error");
            var logs = Run(logsEval.Plan!).GetAwaiter().GetResult();
            T.Equal(5, logs.GetProperty("total_lines").GetInt32(), "total lines");
            T.True(logs.GetProperty("truncated").GetBoolean(), "truncated");
            var lines = logs.GetProperty("lines").EnumerateArray().Select(e => e.GetString()).ToList();
            T.True(lines.SequenceEqual(["l4", "l5"]), "tail lines");
        });

        T.Run("dispatcher: app.open / terminal.open / app.launch argument guards", () =>
        {
            using var env = new Env();
            env.Write("doc.txt", "x");
            var openOutside = env.Dispatcher.Evaluate(MakeTask("app.open", new { path = "../outside.txt" }));
            T.Equal("PATH_OUTSIDE_WORKSPACE", openOutside.ErrorCode, "app.open outside");
            var openEval = env.Dispatcher.Evaluate(MakeTask("app.open", new { path = "doc.txt" }));
            T.Null(openEval.ErrorCode, "app.open inside");
            T.True(openEval.RequiresApproval, "app.open needs approval");
            T.Equal("app_interaction", openEval.Approval!.Category, "category");
            var termOutside = env.Dispatcher.Evaluate(MakeTask("terminal.open", new { path = ".." }));
            T.Equal("PATH_OUTSIDE_WORKSPACE", termOutside.ErrorCode, "terminal.open outside");
            var launchBad = env.Dispatcher.Evaluate(MakeTask("app.launch", new { application = "calc; rm -rf" }));
            T.Equal("INVALID_ARGUMENTS", launchBad.ErrorCode, "app.launch invalid app");
            var launchPath = env.Dispatcher.Evaluate(MakeTask("app.launch", new { application = "notepad", arguments = new[] { "C:\\Windows\\win.ini" } }));
            T.Equal("PATH_OUTSIDE_WORKSPACE", launchPath.ErrorCode, "app.launch arg outside");
            var launch = env.Dispatcher.Evaluate(MakeTask("app.launch", new { application = "notepad", arguments = new[] { "doc.txt" } }));
            T.Null(launch.ErrorCode, "app.launch valid");
            T.True(launch.RequiresApproval, "app.launch needs approval");
            var list = env.Dispatcher.Evaluate(MakeTask("app.list"));
            T.Null(list.ErrorCode, "app.list no error");
            T.False(list.RequiresApproval, "app.list auto");
            T.Equal("app_interaction", list.Plan!.Category, "category");
        });

        T.Run("dispatcher: unknown operation and missing workspace", () =>
        {
            using var env = new Env();
            var unknown = env.Dispatcher.Evaluate(MakeTask("fs.explode", new { path = "." }));
            T.Equal("UNKNOWN_OPERATION", unknown.ErrorCode, "unknown op");
            env.Config.WorkspacePath = Path.Combine(env.Root, "does-not-exist");
            var missing = env.Dispatcher.Evaluate(MakeTask("fs.list", new { path = "." }));
            T.Equal("WORKSPACE_UNAVAILABLE", missing.ErrorCode, "workspace gone");
        });

        T.Run("dispatcher: terminal.exec runs node directly from metadata without a shell", () =>
        {
            using var env = new Env();
            var eval = env.Dispatcher.Evaluate(MakeTask("terminal.exec", new { command = "node -e \"console.log('omb ' + (40 + 2))\"" }));
            if (eval.ErrorCode == "COMMAND_NOT_FOUND") throw new SkipException("node not on PATH");
            T.Null(eval.ErrorCode, "no error");
            T.True(eval.RequiresApproval, "inline eval needs approval");
            var result = Run(eval.Plan!).GetAwaiter().GetResult();
            T.Equal(0, result.GetProperty("exit_code").GetInt32(), "exit code");
            T.Contains("omb 42", result.GetProperty("stdout").GetString(), "stdout");
            T.False(result.GetProperty("timed_out").GetBoolean(), "not timed out");
        });
    }
}
