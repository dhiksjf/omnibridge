using System.Diagnostics;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;
using OmniBridge.Core.Security;

namespace OmniBridge.Core.Operations;

/// <summary>
/// Turns an incoming device task into an OperationEvaluation: validates arguments, resolves
/// paths, applies the local permission policy and, when needed, prepares the approval prompt.
/// Every tool in shared/protocol/tools.json is implemented here.
/// </summary>
public sealed partial class OperationDispatcher
{
    private readonly Func<AppConfig> _configProvider;

    public OperationDispatcher(Func<AppConfig> configProvider)
    {
        _configProvider = configProvider;
    }

    public OperationEvaluation Evaluate(DeviceTask task)
    {
        var config = _configProvider();
        var root = PathGuard.NormalizeRoot(config.WorkspacePath);
        if (root.Length == 0 || !Directory.Exists(root))
        {
            return OperationEvaluation.Fail("WORKSPACE_UNAVAILABLE", "No workspace folder is configured on the device, or the folder no longer exists. Choose a workspace folder in the OmniBridge desktop app.");
        }
        var ctx = new OpContext { Config = config, Root = root, Task = task };
        try
        {
            var args = new ArgReader(task.Arguments);
            return task.Operation switch
            {
                "fs.list" => EvalList(ctx, args),
                "fs.stat" => EvalStat(ctx, args),
                "fs.read" => EvalRead(ctx, args),
                "fs.search" => EvalSearch(ctx, args),
                "fs.write" => EvalWrite(ctx, args),
                "fs.edit" => EvalEdit(ctx, args),
                "fs.mkdir" => EvalMkdir(ctx, args),
                "fs.rename" => EvalRename(ctx, args),
                "fs.copy" => EvalCopy(ctx, args),
                "fs.move" => EvalMove(ctx, args),
                "fs.delete" => EvalDelete(ctx, args),
                "project.report" => EvalProjectReport(ctx, args),
                "dev.inspect" => EvalDevInspect(ctx, args),
                "dev.logs" => EvalDevLogs(ctx, args),
                "dev.tools" => EvalDevTools(ctx, args),
                "build.run" => EvalBuildRun(ctx, args),
                "test.run" => EvalTestRun(ctx, args),
                "terminal.exec" => EvalTerminalExec(ctx, args),
                "terminal.open" => EvalTerminalOpen(ctx, args),
                "app.list" => EvalAppList(ctx, args),
                "app.focus" => EvalAppFocus(ctx, args),
                "app.launch" => EvalAppLaunch(ctx, args),
                "app.open" => EvalAppOpen(ctx, args),
                _ => OperationEvaluation.Fail("UNKNOWN_OPERATION", $"Operation '{task.Operation}' is not supported by this agent."),
            };
        }
        catch (OperationException ex)
        {
            return OperationEvaluation.Fail(ex.Code, ex.Message, ex.Details);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static int OutsideLevel(bool inside, int baseLevel) => inside ? baseLevel : Math.Max(baseLevel, 2);

    private static string Short(string? text, int max)
    {
        var s = (text ?? "").Replace("\r", " ").Replace("\n", " ");
        return s.Length <= max ? s : s[..max] + "…";
    }

    private static OperationEvaluation Restricted(string message, object? details = null) =>
        OperationEvaluation.Fail("RESTRICTED_OPERATION", message, details);

    private OperationEvaluation Make(
        OpContext ctx,
        string category,
        int level,
        string what,
        string[] affected,
        string? consequences,
        bool reversible,
        Func<CancellationToken, IProgress<OperationProgress>, Task<object?>> execute)
    {
        var decision = PermissionPolicy.Check(category, level, ctx.Config);
        if (!decision.Allowed)
        {
            return OperationEvaluation.Fail(decision.DenyCode!, decision.DenyMessage!, new { category, operation = ctx.Task.Operation });
        }
        var requiresApproval = decision.Level >= 2 || ctx.Task.ApprovalRequired;
        ApprovalInfo? approval = null;
        if (requiresApproval)
        {
            approval = new ApprovalInfo
            {
                Required = true,
                State = "pending",
                PermissionLevel = Math.Max(decision.Level, 2),
                Category = category,
                What = what,
                Why = ctx.Task.Reason,
                Affected = affected,
                Consequences = consequences,
                Reversible = reversible,
                RequestedAt = Json.NowIso(),
            };
        }
        return new OperationEvaluation
        {
            Plan = new OperationPlan { Category = category, Level = decision.Level, What = what, Execute = execute },
            RequiresApproval = requiresApproval,
            Approval = approval,
        };
    }

    // -------------------------------------------------------- shell operations

    private OperationEvaluation EvalTerminalExec(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("command", "cwd", "timeout_ms", "max_output_bytes");
        var command = args.ReqString("command", 4000);
        var cwdArg = args.OptString("cwd") ?? ".";
        var timeoutMs = (int)args.OptInt("timeout_ms", 120_000, 1000, 1_800_000);
        var maxOutput = (int)args.OptInt("max_output_bytes", 65_536, 1024, 1_048_576);

        var cwdResolved = PathGuard.Resolve(ctx.Root, cwdArg);
        if (!cwdResolved.InsideWorkspace)
            throw new OperationException("CWD_OUTSIDE_WORKSPACE", "The working directory for terminal.exec must be inside the workspace.");
        if (!Directory.Exists(cwdResolved.FullPath))
            throw new OperationException("DIRECTORY_NOT_FOUND", $"Working directory '{cwdResolved.Display}' does not exist.");

        var classification = CommandPolicy.ClassifyTerminal(command, cwdResolved.FullPath);
        if (classification.Verdict == CommandVerdict.Restricted)
        {
            return OperationEvaluation.Fail("COMMAND_BLOCKED", classification.Reason, new { command = Short(command, 300), exe = classification.Exe });
        }
        var level = classification.Verdict == CommandVerdict.Auto ? 1 : 2;
        var argv = classification.Argv;
        var exe = argv[0];
        var rest = argv.Skip(1).ToArray();

        var resolved = CommandResolver.Resolve(exe, cwdResolved.FullPath);
        if (resolved == null)
        {
            return OperationEvaluation.Fail("COMMAND_NOT_FOUND", $"'{exe}' was not found in the workspace's node_modules\\.bin or on PATH.", new { exe });
        }

        var what = $"Run command: {Short(command, 400)}";
        var affected = new[] { cwdResolved.Display };
        var consequences = $"Starts '{Path.GetFileName(resolved.FileName)}' directly (no shell) in '{cwdResolved.Display}' with stdin closed. Output is capped at {maxOutput / 1024} KB and the process tree is killed at {timeoutMs / 1000}s or on cancel.";
        return Make(ctx, "terminal", level, what, affected, consequences, reversible: false, async (ct, progress) =>
        {
            progress.Report(new OperationProgress(null, "executing", "start"));
            var run = await ProcessRunner.RunAsync(
                resolved, rest, cwdResolved.FullPath, timeoutMs, maxOutput, ct,
                line => progress.Report(new OperationProgress(null, line, "output"))).ConfigureAwait(false);
            return TerminalOutput(command, cwdResolved.Display, run);
        });
    }

    private static object TerminalOutput(string command, string cwdDisplay, ProcessRunResult run) => new Dictionary<string, object?>
    {
        ["command"] = command,
        ["cwd"] = cwdDisplay,
        ["exit_code"] = run.ExitCode,
        ["stdout"] = run.StdOut,
        ["stderr"] = run.StdErr,
        ["timed_out"] = run.TimedOut,
        ["duration_ms"] = run.DurationMs,
        ["truncated"] = run.Truncated,
    };

    private OperationEvaluation EvalBuildRun(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("command", "cwd", "timeout_ms");
        var command = args.ReqString("command", 2000);
        var cwdResolved = ResolveCwd(ctx, args.OptString("cwd") ?? ".");
        var timeoutMs = (int)args.OptInt("timeout_ms", 300_000, 1000, 1_800_000);

        var classification = CommandPolicy.ClassifyBuild(command);
        if (classification.Verdict == CommandVerdict.Restricted)
            return OperationEvaluation.Fail("COMMAND_BLOCKED", classification.Reason, new { command = Short(command, 300) });
        if (classification.Verdict == CommandVerdict.NotAllowed)
            return OperationEvaluation.Fail("COMMAND_NOT_ALLOWED", classification.Reason, new { command = Short(command, 300) });

        var argv = classification.Argv;
        var resolved = CommandResolver.Resolve(argv[0], cwdResolved.FullPath);
        if (resolved == null)
            return OperationEvaluation.Fail("COMMAND_NOT_FOUND", $"'{argv[0]}' was not found in the workspace's node_modules\\.bin or on PATH.", new { exe = argv[0] });

        var rest = argv.Skip(1).ToArray();
        var what = $"Build: {Short(command, 400)} (in {cwdResolved.Display})";
        return Make(ctx, "project_build", 1, what, [cwdResolved.Display], $"Runs the allowlisted build command directly in '{cwdResolved.Display}'.", reversible: true, async (ct, progress) =>
        {
            progress.Report(new OperationProgress(null, "building", "start"));
            var run = await ProcessRunner.RunAsync(resolved, rest, cwdResolved.FullPath, timeoutMs, 128 * 1024, ct,
                line => progress.Report(new OperationProgress(null, line, "output"))).ConfigureAwait(false);
            return TerminalOutput(command, cwdResolved.Display, run);
        });
    }

    private OperationEvaluation EvalTestRun(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("command", "cwd", "timeout_ms");
        var command = args.ReqString("command", 2000);
        var cwdResolved = ResolveCwd(ctx, args.OptString("cwd") ?? ".");
        var timeoutMs = (int)args.OptInt("timeout_ms", 600_000, 1000, 1_800_000);

        var classification = CommandPolicy.ClassifyTest(command);
        if (classification.Verdict == CommandVerdict.Restricted)
            return OperationEvaluation.Fail("COMMAND_BLOCKED", classification.Reason, new { command = Short(command, 300) });
        if (classification.Verdict == CommandVerdict.NotAllowed)
            return OperationEvaluation.Fail("COMMAND_NOT_ALLOWED", classification.Reason, new { command = Short(command, 300) });

        var argv = classification.Argv;
        var resolved = CommandResolver.Resolve(argv[0], cwdResolved.FullPath);
        if (resolved == null)
            return OperationEvaluation.Fail("COMMAND_NOT_FOUND", $"'{argv[0]}' was not found in the workspace's node_modules\\.bin or on PATH.", new { exe = argv[0] });

        var rest = argv.Skip(1).ToArray();
        var what = $"Test: {Short(command, 400)} (in {cwdResolved.Display})";
        return Make(ctx, "project_test", 1, what, [cwdResolved.Display], $"Runs the allowlisted test command directly in '{cwdResolved.Display}'.", reversible: true, async (ct, progress) =>
        {
            progress.Report(new OperationProgress(null, "running tests", "start"));
            var run = await ProcessRunner.RunAsync(resolved, rest, cwdResolved.FullPath, timeoutMs, 128 * 1024, ct,
                line => progress.Report(new OperationProgress(null, line, "output"))).ConfigureAwait(false);
            return TerminalOutput(command, cwdResolved.Display, run);
        });
    }

    private ResolvedPath ResolveCwd(OpContext ctx, string cwdArg)
    {
        var cwdResolved = PathGuard.Resolve(ctx.Root, cwdArg);
        if (!cwdResolved.InsideWorkspace)
            throw new OperationException("CWD_OUTSIDE_WORKSPACE", "The working directory must be inside the workspace.");
        if (!Directory.Exists(cwdResolved.FullPath))
            throw new OperationException("DIRECTORY_NOT_FOUND", $"Working directory '{cwdResolved.Display}' does not exist.");
        return cwdResolved;
    }

    private OperationEvaluation EvalTerminalOpen(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path");
        var dir = PathGuard.Resolve(ctx.Root, args.OptString("path") ?? ".");
        if (!dir.InsideWorkspace)
            throw new OperationException("PATH_OUTSIDE_WORKSPACE", "terminal.open can only open a directory inside the workspace; remote approval cannot open folders outside it.");
        if (!Directory.Exists(dir.FullPath))
            throw new OperationException("DIRECTORY_NOT_FOUND", $"Directory '{dir.Display}' does not exist.");
        var what = $"Open an interactive terminal window at '{dir.Display}'";
        return Make(ctx, "terminal", 2, what, [dir.Display],
            "Opens a visible terminal window on the local desktop. The AI cannot type into it; it is for the local user.", reversible: true, (ct, progress) =>
        {
            var (terminal, exe, arguments) = BuildTerminalLaunch(dir.FullPath);
            var psi = new ProcessStartInfo { FileName = exe, Arguments = arguments, UseShellExecute = true };
            Process.Start(psi);
            return Task.FromResult<object?>(new Dictionary<string, object?>
            {
                ["opened"] = true,
                ["terminal"] = terminal,
                ["path"] = dir.Display,
            });
        });
    }

    private static (string Terminal, string Exe, string Arguments) BuildTerminalLaunch(string directory)
    {
        // Windows Terminal if available, otherwise Windows PowerShell in a new visible window.
        var wt = CommandResolver.Resolve("wt", directory);
        if (wt != null && wt.PrefixArgs.Count == 0)
        {
            return ("windows-terminal", wt.FileName, $"-d \"{directory.Replace("\"", "")}\"");
        }
        var escaped = directory.Replace("'", "''");
        return ("powershell", "powershell.exe", $"-NoExit -Command \"Set-Location -LiteralPath '{escaped}'\"");
    }
}
