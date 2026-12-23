using System.Runtime.InteropServices;

namespace OmniBridge.Core.Operations;

public enum CommandVerdict
{
    Auto,
    Approval,
    Restricted,
    NotAllowed,
}

public sealed class CommandClassification
{
    public CommandVerdict Verdict { get; init; }
    public string Reason { get; init; } = "";
    public string[] Argv { get; init; } = [];
    public string Exe { get; init; } = "";
    public string Display { get; init; } = "";
}

/// <summary>
/// Local command policy. Commands are never passed to a shell: the command line is parsed
/// into argv and executed directly. Classification:
///   Restricted  - shells, system/security/installer tools (always refused)
///   Auto        - allowlisted version queries, builds, tests and read-only dev commands
///   Approval    - everything else (dependency installs, network, scripts, inline eval, ...)
/// </summary>
public static class CommandPolicy
{
    private static readonly HashSet<string> DeniedExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "wscript", "cscript", "mshta", "reg", "regedit", "regedt32", "sc", "net", "net1",
        "netsh", "schtasks", "bcdedit", "diskpart", "format", "vssadmin", "icacls", "takeown", "winget", "choco", "scoop",
        "msiexec", "certutil", "bitsadmin", "rundll32", "regsvr32", "bash", "sh", "zsh", "wsl", "taskkill", "shutdown",
        "restart-computer", "stop-computer", "wmic", "fsutil", "cipher", "auditpol", "secedit", "gpupdate", "gpresult",
        "installutil", "at", "runas", "mmc", "wevtutil", "ntdsutil", "psexec", "psexecsvc", "procdump", "procexp",
        "tscon", "qwinsta", "control", "dcomcnfg", "eventvwr", "taskschd", "services", "lusrmgr", "secpol", "gpedit",
        "diskmgmt", "devmgmt", "firewall", "wf", "appwiz", "systempropertiesadvanced", "ncpa", "compmgmt", "perfmon",
        "resmon", "msconfig", "cleanmgr", "sigverif", "verifier", "sfc", "dism", "bootrec", "chkdsk", "cacls", "subinacl",
        "setx", "mmagent", "mimikatz",
    };

    private static readonly HashSet<string> ScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cmd", ".bat", ".ps1", ".psm1", ".vbs", ".vbe", ".wsf", ".wsh", ".msi", ".msp", ".scr", ".hta", ".lnk",
    };

    private static readonly HashSet<string> NetworkExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "curl", "wget", "ssh", "scp", "sftp", "ftp", "telnet", "nc", "ncat", "socat", "rsync", "aws", "az", "gcloud",
        "gh", "kubectl", "helm", "terraform", "vagrant", "docker", "git-lfs",
    };

    private static readonly HashSet<string> GitReadOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "log", "diff", "show", "rev-parse", "ls-files", "ls-tree", "blame", "describe", "shortlog", "cat-file",
        "rev-list", "name-rev", "check-ignore", "diff-tree", "merge-base", "grep", "show-ref", "for-each-ref", "version",
        "help", "reflog",
    };

    private static readonly HashSet<string> GitNetwork = new(StringComparer.OrdinalIgnoreCase)
    {
        "push", "pull", "fetch", "clone", "ls-remote", "submodule", "archive",
    };

    private static readonly HashSet<string> GitMutating = new(StringComparer.OrdinalIgnoreCase)
    {
        "add", "commit", "checkout", "switch", "merge", "rebase", "reset", "restore", "clean", "rm", "mv", "cherry-pick",
        "revert", "apply", "am", "init", "tag", "stash", "bisect", "worktree", "notes", "update-ref", "gc", "prune",
    };

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static string[] ParseArgv(string commandLine)
    {
        var line = (commandLine ?? "").Trim();
        if (line.Length == 0) return [];
        try
        {
            var ptr = CommandLineToArgvW(line, out var count);
            if (ptr == IntPtr.Zero) return FallbackSplit(line);
            try
            {
                var result = new string[count];
                for (var i = 0; i < count; i++)
                {
                    var p = Marshal.ReadIntPtr(ptr, i * IntPtr.Size);
                    result[i] = Marshal.PtrToStringUni(p) ?? "";
                }
                return result;
            }
            finally
            {
                LocalFree(ptr);
            }
        }
        catch
        {
            return FallbackSplit(line);
        }
    }

    private static string[] FallbackSplit(string line)
    {
        var list = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        foreach (var ch in line)
        {
            if (ch == '"') { inQuotes = !inQuotes; continue; }
            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0) { list.Add(current.ToString()); current.Clear(); }
                continue;
            }
            current.Append(ch);
        }
        if (current.Length > 0) list.Add(current.ToString());
        return list.ToArray();
    }

    /// <summary>Executable identity used for policy checks: file name without directory or extension.</summary>
    public static string ExeName(string arg0)
    {
        var name = arg0.Replace('/', '\\');
        var idx = name.LastIndexOf('\\');
        if (idx >= 0) name = name[(idx + 1)..];
        var ext = Path.GetExtension(name);
        if (ext is ".exe" or ".EXE" or ".com" or ".COM" or ".cmd" or ".CMD" or ".bat" or ".BAT")
        {
            name = name[..^ext.Length];
        }
        return name.ToLowerInvariant();
    }

    private static CommandClassification Result(CommandVerdict verdict, string reason, string[] argv, string display) =>
        new() { Verdict = verdict, Reason = reason, Argv = argv, Exe = argv.Length > 0 ? ExeName(argv[0]) : "", Display = display };

    /// <summary>Build allowlist for build.run. Anything outside it is NotAllowed.</summary>
    public static CommandClassification ClassifyBuild(string commandLine)
    {
        var display = (commandLine ?? "").Trim();
        var argv = ParseArgv(display);
        if (argv.Length == 0) return Result(CommandVerdict.NotAllowed, "Empty command.", argv, display);
        var exe = ExeName(argv[0]);
        if (DeniedExes.Contains(exe)) return Result(CommandVerdict.Restricted, $"'{exe}' is a restricted system or shell tool.", argv, display);
        if (HasUnsafePathExe(argv[0])) return Result(CommandVerdict.Restricted, "Script files and installers cannot be executed directly.", argv, display);
        var sub = argv.Length > 1 ? argv[1].ToLowerInvariant() : "";
        switch (exe)
        {
            case "dotnet":
                if (sub is "build" or "msbuild" or "restore" or "clean" or "publish" or "pack" or "--version" or "--info" or "--list-sdks" or "--list-runtimes")
                    return Auto(argv, display, "Allowlisted .NET build command.");
                break;
            case "msbuild":
                return Auto(argv, display, "Allowlisted MSBuild command.");
            case "npm":
            case "pnpm":
            case "yarn":
                if (sub == "build" || sub == "compile") return Auto(argv, display, "Allowlisted package-script build.");
                if (sub == "run" && argv.Length > 2 && (argv[2].StartsWith("build", StringComparison.OrdinalIgnoreCase) || argv[2].StartsWith("compile", StringComparison.OrdinalIgnoreCase)))
                    return Auto(argv, display, "Allowlisted package-script build.");
                break;
            case "npx":
                if (argv.Length > 1 && argv[1] is "tsc" or "vue-tsc" or "esbuild" or "webpack" or "rollup") return Auto(argv, display, "Allowlisted build tool.");
                if (argv.Length > 2 && argv[1] == "vite" && argv[2] == "build") return Auto(argv, display, "Allowlisted Vite build.");
                break;
            case "tsc":
                return Auto(argv, display, "Allowlisted TypeScript compiler.");
            case "vite":
                if (sub is "build" or "--version" or "-v") return Auto(argv, display, "Allowlisted Vite build.");
                break;
            case "cargo":
                if (sub is "build" or "check") return Auto(argv, display, "Allowlisted Cargo build.");
                break;
            case "go":
                if (sub is "build" or "vet") return Auto(argv, display, "Allowlisted Go build.");
                break;
            case "cmake":
                if (argv.Any(a => a == "--build") || argv.Any(a => a == "-S" || a == "-B" || a.StartsWith("-S") || a.StartsWith("-B")) || sub is "--version")
                    return Auto(argv, display, "Allowlisted CMake build.");
                break;
            case "make":
                return Auto(argv, display, "Allowlisted make invocation.");
            case "gcc":
            case "g++":
            case "clang":
            case "clang++":
            case "cl":
            case "javac":
            case "rustc":
                return Auto(argv, display, "Allowlisted compiler.");
            case "gradle":
                if (sub is "build" or "assemble" or "compilejava" or "compilekotlin" or "classes" or "jar" or "bootjar" or "--version")
                    return Auto(argv, display, "Allowlisted Gradle build.");
                break;
            case "mvn":
                var goal = argv.Skip(1).FirstOrDefault(a => !a.StartsWith('-'))?.ToLowerInvariant() ?? "";
                if (goal is "package" or "compile" or "test-compile" or "verify" || sub is "-v" or "--version")
                    return Auto(argv, display, "Allowlisted Maven build.");
                break;
        }
        return Result(CommandVerdict.NotAllowed, $"'{display}' is not in the build allowlist. Use build.run only with allowlisted build commands, or terminal.exec for other commands.", argv, display);
    }

    /// <summary>Test allowlist for test.run. Anything outside it is NotAllowed.</summary>
    public static CommandClassification ClassifyTest(string commandLine)
    {
        var display = (commandLine ?? "").Trim();
        var argv = ParseArgv(display);
        if (argv.Length == 0) return Result(CommandVerdict.NotAllowed, "Empty command.", argv, display);
        var exe = ExeName(argv[0]);
        if (DeniedExes.Contains(exe)) return Result(CommandVerdict.Restricted, $"'{exe}' is a restricted system or shell tool.", argv, display);
        if (HasUnsafePathExe(argv[0])) return Result(CommandVerdict.Restricted, "Script files and installers cannot be executed directly.", argv, display);
        var sub = argv.Length > 1 ? argv[1].ToLowerInvariant() : "";
        switch (exe)
        {
            case "dotnet":
                if (sub == "test") return Auto(argv, display, "Allowlisted .NET test command.");
                break;
            case "npm":
            case "pnpm":
            case "yarn":
                if (sub == "test" || sub == "t") return Auto(argv, display, "Allowlisted package-script test.");
                if (sub == "run" && argv.Length > 2 && argv[2].StartsWith("test", StringComparison.OrdinalIgnoreCase))
                    return Auto(argv, display, "Allowlisted package-script test.");
                break;
            case "pytest":
                return Auto(argv, display, "Allowlisted pytest invocation.");
            case "python":
            case "python3":
            case "py":
                if (argv.Length > 2 && argv[1] == "-m" && argv[2] is "pytest" or "unittest")
                    return Auto(argv, display, "Allowlisted Python test module.");
                break;
            case "node":
                if (sub == "--test") return Auto(argv, display, "Allowlisted Node test runner.");
                break;
            case "npx":
                if (sub is "vitest" or "jest" or "mocha") return Auto(argv, display, "Allowlisted JavaScript test runner.");
                break;
            case "vitest":
            case "jest":
            case "mocha":
                return Auto(argv, display, "Allowlisted JavaScript test runner.");
            case "cargo":
                if (sub == "test") return Auto(argv, display, "Allowlisted Cargo test command.");
                break;
            case "go":
                if (sub == "test") return Auto(argv, display, "Allowlisted Go test command.");
                break;
            case "mvn":
                var goal = argv.Skip(1).FirstOrDefault(a => !a.StartsWith('-'))?.ToLowerInvariant() ?? "";
                if (goal == "test") return Auto(argv, display, "Allowlisted Maven test command.");
                break;
            case "gradle":
                if (sub == "test") return Auto(argv, display, "Allowlisted Gradle test command.");
                break;
        }
        return Result(CommandVerdict.NotAllowed, $"'{display}' is not in the test allowlist. Use test.run only with allowlisted test commands, or terminal.exec for other commands.", argv, display);
    }

    private static bool HasUnsafePathExe(string arg0)
    {
        if (arg0.IndexOfAny(['\\', '/']) < 0) return false;
        var ext = Path.GetExtension(arg0);
        return ext.Length > 0 && ScriptExtensions.Contains(ext);
    }

    private static CommandClassification Auto(string[] argv, string display, string reason) =>
        Result(CommandVerdict.Auto, reason, argv, display);

    private static CommandClassification Approval(string[] argv, string display, string reason) =>
        Result(CommandVerdict.Approval, reason, argv, display);

    private static CommandClassification Restricted(string[] argv, string display, string reason) =>
        Result(CommandVerdict.Restricted, reason, argv, display);

    /// <summary>Terminal policy for terminal.exec.</summary>
    public static CommandClassification ClassifyTerminal(string commandLine, string cwd)
    {
        var display = (commandLine ?? "").Trim();
        var argv = ParseArgv(display);
        if (argv.Length == 0) return Restricted(argv, display, "Empty command.");
        var rawExe = argv[0];
        var exe = ExeName(rawExe);

        if (DeniedExes.Contains(exe))
        {
            return Restricted(argv, display, $"'{exe}' is restricted: shells, system configuration, security and installer tools are never executed. Use direct development commands instead.");
        }
        if (HasUnsafePathExe(rawExe))
        {
            return Restricted(argv, display, "Script files (.cmd/.bat/.ps1/.vbs/...) and installers cannot be executed directly because they require a shell.");
        }
        var exeDir = rawExe.IndexOfAny(['\\', '/']) >= 0;
        if (exeDir)
        {
            // Explicit path: must stay inside the workspace to be treated as a workspace tool.
            string? full = null;
            try { full = Path.GetFullPath(Path.IsPathRooted(rawExe) ? rawExe : Path.Combine(cwd, rawExe)); } catch { /* invalid path handled below */ }
            if (full == null || !Security.PathGuard.IsInside(cwd, full))
            {
                return Approval(argv, display, "Executable path is outside the working directory.");
            }
        }

        var rest = argv.Skip(1).ToArray();
        var lower = rest.Select(a => a.ToLowerInvariant()).ToArray();
        var isVersionOnly = rest.Length == 0 || lower.All(a => a is "--version" or "-version" or "-v" or "-vv" or "--info" or "-version" or "version");

        switch (exe)
        {
            case "dotnet":
            {
                var sub = lower.Length > 0 ? lower[0] : "";
                if (sub is "--version" or "--info" or "--list-sdks" or "--list-runtimes") return Auto(argv, display, "Version query.");
                if (sub is "build" or "test" or "restore" or "clean" or "msbuild" or "publish" or "pack" or "format" or "new")
                    return Auto(argv, display, "Allowlisted .NET development command.");
                if (sub == "run") return Approval(argv, display, "Running an application executes project code.");
                if (sub is "add" or "remove" or "tool" or "workload" or "nuget" or "package")
                    return Approval(argv, display, "Dependency, tool or workload changes require approval.");
                return Approval(argv, display, "Not on the automatic allowlist.");
            }
            case "msbuild":
                return Auto(argv, display, "Allowlisted build tool.");
            case "node":
            {
                var sub = lower.Length > 0 ? lower[0] : "";
                if (sub is "--version" or "-v") return Auto(argv, display, "Version query.");
                if (sub is "--test") return Auto(argv, display, "Node test runner.");
                if (sub is "-e" or "--eval" or "-p" or "--print") return Approval(argv, display, "Inline code evaluation (-e/--eval) requires approval.");
                if (sub is "-c" or "--check") return Auto(argv, display, "Syntax check.");
                if (sub == "--run") return Approval(argv, display, "Running project scripts requires approval.");
                return Approval(argv, display, "Running a script with node requires approval.");
            }
            case "npm":
                return ClassifyNpmLike(argv, lower, display, "npm");
            case "pnpm":
            case "yarn":
                return ClassifyNpmLike(argv, lower, display, exe);
            case "npx":
            {
                var sub = lower.Length > 0 ? lower[0] : "";
                if (sub is "--version" or "-v") return Auto(argv, display, "Version query.");
                if (sub is "tsc" or "vue-tsc") return Auto(argv, display, "Allowlisted TypeScript compiler.");
                if (sub == "vite" && lower.Length > 1 && lower[1] == "build") return Auto(argv, display, "Allowlisted Vite build.");
                if (sub is "vitest" or "jest" or "mocha") return Auto(argv, display, "Allowlisted test runner.");
                return Approval(argv, display, "npx may download and execute a package from the network.");
            }
            case "tsc":
            case "vite":
                if (exe == "vite" && lower.Length > 0 && lower[0] is not ("build" or "--version" or "-v"))
                    return Approval(argv, display, "Vite dev server / preview requires approval.");
                return Auto(argv, display, "Allowlisted frontend build tool.");
            case "git":
                return ClassifyGit(argv, lower, display);
            case "python":
            case "python3":
            case "py":
            {
                var sub = lower.Length > 0 ? lower[0] : "";
                if (sub is "--version" or "-v" or "-vv") return Auto(argv, display, "Version query.");
                if (sub == "-c") return Approval(argv, display, "Inline code evaluation (python -c) requires approval.");
                if (sub == "-m" && lower.Length > 1)
                {
                    var mod = lower[1];
                    if (mod is "pytest" or "unittest") return Auto(argv, display, "Allowlisted test runner.");
                    if (mod == "pip")
                    {
                        var pipSub = lower.Length > 2 ? lower[2] : "";
                        if (pipSub is "list" or "show" or "freeze" or "--version") return Auto(argv, display, "Read-only pip query.");
                        return Approval(argv, display, "pip changes packages and may use the network.");
                    }
                    return Approval(argv, display, "Running a Python module executes code.");
                }
                if (sub == "-m") return Approval(argv, display, "Running a Python module executes code.");
                return Approval(argv, display, "Running Python executes code.");
            }
            case "pip":
            case "pip3":
            {
                var sub = lower.Length > 0 ? lower[0] : "";
                if (sub is "list" or "show" or "freeze" or "--version") return Auto(argv, display, "Read-only pip query.");
                return Approval(argv, display, "pip changes packages and may use the network.");
            }
            case "pytest":
            case "vitest":
            case "jest":
            case "mocha":
                return Auto(argv, display, "Allowlisted test runner.");
            case "cargo":
            {
                var sub = lower.Length > 0 ? lower[0] : "";
                if (sub is "--version" or "-v" or "-vv") return Auto(argv, display, "Version query.");
                if (sub is "build" or "check" or "test" or "clippy" or "fmt" or "doc" or "metadata" or "tree" or "bench")
                    return Auto(argv, display, "Allowlisted Cargo development command.");
                if (sub == "run") return Approval(argv, display, "Running an application executes project code.");
                return Approval(argv, display, "Cargo dependency or install operations require approval.");
            }
            case "rustc":
                return Auto(argv, display, "Allowlisted compiler.");
            case "go":
            {
                var sub = lower.Length > 0 ? lower[0] : "";
                if (sub is "version" or "env" or "list") return Auto(argv, display, "Read-only Go command.");
                if (sub is "build" or "test" or "vet" or "fmt") return Auto(argv, display, "Allowlisted Go development command.");
                if (sub == "run") return Approval(argv, display, "Running an application executes project code.");
                return Approval(argv, display, "Go module/dependency operations require approval.");
            }
            case "java":
            case "javaw":
                return Approval(argv, display, "Running a Java program executes code.");
            case "javac":
                return Auto(argv, display, "Allowlisted compiler.");
            case "gcc":
            case "g++":
            case "clang":
            case "clang++":
            case "cl":
                return Auto(argv, display, "Allowlisted compiler.");
            case "mvn":
            {
                var goal = lower.FirstOrDefault(a => !a.StartsWith('-')) ?? "";
                if (goal is "test" or "package" or "compile" or "verify" or "test-compile") return Auto(argv, display, "Allowlisted Maven build/test goal.");
                return Approval(argv, display, "Maven goal requires approval.");
            }
            case "gradle":
            {
                var goal = lower.FirstOrDefault(a => !a.StartsWith('-')) ?? "";
                if (goal is "test" or "build" or "assemble" or "compilejava" or "classes" or "jar") return Auto(argv, display, "Allowlisted Gradle build/test goal.");
                return Approval(argv, display, "Gradle goal requires approval.");
            }
            case "cmake":
                if (lower.Length > 0 && lower.All(a => a == "--version")) return Auto(argv, display, "Version query.");
                if (lower.Any(a => a == "--build") || lower.Any(a => a == "-s" || a == "-b")) return Auto(argv, display, "Allowlisted CMake build.");
                return Approval(argv, display, "CMake configure/script invocation requires approval.");
            case "make":
                return Auto(argv, display, "Allowlisted build tool.");
            case "docker":
                if (lower.Length > 0 && lower[0] is "--version" or "-v" or "version") return Auto(argv, display, "Version query.");
                return Approval(argv, display, "Docker commands can run containers and use the network.");
            case "curl":
            case "wget":
            case "ssh":
            case "scp":
            case "sftp":
            case "ftp":
            case "telnet":
            case "nc":
            case "ncat":
            case "socat":
            case "rsync":
            case "aws":
            case "az":
            case "gcloud":
            case "gh":
            case "kubectl":
            case "helm":
            case "terraform":
            case "vagrant":
            case "ping":
            case "nslookup":
            case "tracert":
            case "ipconfig":
                return Approval(argv, display, "Network command.");
            default:
                if (isVersionOnly && exe is "where" or "which") return Auto(argv, display, "Lookup command.");
                return Approval(argv, display, "Command is not on the automatic allowlist; the user must approve it.");
        }
    }

    private static CommandClassification ClassifyNpmLike(string[] argv, string[] lower, string display, string exe)
    {
        var sub = lower.Length > 0 ? lower[0] : "";
        if (sub is "--version" or "-v") return Auto(argv, display, "Version query.");
        if (sub == "test" || sub == "t") return Auto(argv, display, "Allowlisted test script.");
        if (sub == "run" || sub == "run-script")
        {
            var script = lower.Length > 1 ? lower[1] : "";
            if (script.StartsWith("test", StringComparison.Ordinal) || script.StartsWith("build", StringComparison.Ordinal) ||
                script.StartsWith("compile", StringComparison.Ordinal) || script.StartsWith("lint", StringComparison.Ordinal) ||
                script.StartsWith("typecheck", StringComparison.Ordinal) || script.StartsWith("format", StringComparison.Ordinal))
            {
                return Auto(argv, display, "Allowlisted package script.");
            }
            return Approval(argv, display, "Running an arbitrary project script executes project code.");
        }
        if (sub == "build" || sub == "compile") return Auto(argv, display, "Allowlisted build script.");
        if (sub is "ls" or "list") return Auto(argv, display, "Read-only package listing.");
        if (sub is "install" or "i" or "ci" or "add" or "uninstall" or "remove" or "rm" or "update" or "upgrade" or "link" or "dedupe" or "prune" or "publish" or "view" or "info" or "outdated" or "audit" or "audit fix" or "exec" or "dlx" or "pack" or "init" or "version" or "config" or "cache" or "login" or "logout" or "owner" or "deprecate" or "token" or "team" or "org" or "search" or "why" or "fund" or "doctor" or "explain" or "sbom")
        {
            return Approval(argv, display, "Dependency installs, publishing and registry access require approval.");
        }
        if (sub is "start" or "stop" or "restart" or "dev" or "serve") return Approval(argv, display, "Starting a project service executes project code.");
        return Approval(argv, display, "Not on the automatic allowlist.");
    }

    private static CommandClassification ClassifyGit(string[] argv, string[] lower, string display)
    {
        var sub = lower.Length > 0 ? lower[0] : "";
        if (sub.Length == 0 || sub is "--version" or "--help" or "-v" or "version" or "help") return Auto(argv, display, "Git version/help query.");
        if (GitNetwork.Contains(sub)) return Approval(argv, display, "Network command (git " + sub + ").");
        if (sub == "remote")
        {
            var action = lower.Length > 1 ? lower[1] : "";
            if (lower.Length == 1 || action is "-v" or "--verbose" or "show" or "get-url") return Auto(argv, display, "Read-only git remote query.");
            return Approval(argv, display, "Modifying git remotes requires approval.");
        }
        if (sub == "config")
        {
            var action = lower.Length > 1 ? lower[1] : "";
            if (action is "--get" or "--get-all" or "--list" or "-l" or "--show-origin") return Auto(argv, display, "Read-only git config query.");
            return Approval(argv, display, "Modifying git configuration requires approval.");
        }
        if (sub == "branch")
        {
            if (lower.Skip(1).All(a => a is "-a" or "-r" or "-v" or "-vv" or "--list" or "--all" or "--remotes" or "--show-current" or "--no-color"))
                return Auto(argv, display, "Read-only git branch listing.");
            return Approval(argv, display, "Modifying branches requires approval.");
        }
        if (sub == "stash")
        {
            var action = lower.Length > 1 ? lower[1] : "";
            if (action is "list" or "show") return Auto(argv, display, "Read-only git stash query.");
            return Approval(argv, display, "Changing the stash requires approval.");
        }
        if (sub == "tag")
        {
            if (lower.Length == 1 || lower.Skip(1).All(a => a is "-l" or "--list" or "-n" or "--sort=-creatordate")) return Auto(argv, display, "Read-only git tag listing.");
            return Approval(argv, display, "Creating or deleting tags requires approval.");
        }
        if (GitReadOnly.Contains(sub)) return Auto(argv, display, "Read-only git command.");
        if (GitMutating.Contains(sub)) return Approval(argv, display, "Git command modifies the repository.");
        return Approval(argv, display, "Git command is not on the automatic allowlist.");
    }
}
