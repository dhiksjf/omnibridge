using OmniBridge.Core.Operations;

namespace OmniBridge.Tests;

public static class CommandTests
{
    private static CommandVerdict Terminal(string cmd, string cwd) => CommandPolicy.ClassifyTerminal(cmd, cwd).Verdict;

    public static void Register()
    {
        var cwd = T.TempDir("cmd-cwd");
        try
        {
            RegisterTerminal(cwd);
            RegisterAllowlists(cwd);
            RegisterResolver(cwd);
        }
        finally
        {
            T.TryDelete(cwd);
        }
    }

    private static void RegisterTerminal(string cwd)
    {
        T.Run("command policy: shells and system tools are restricted", () =>
        {
            foreach (var cmd in new[]
                     {
                         "cmd /c dir", "cmd.exe /c whoami", "powershell -Command Get-Process", "pwsh -c dir", "wscript script.vbs",
                         "mshta http://x", "reg add HKCU\\Software\\X", "regedit", "sc stop wuauserv", "net user", "netsh advfirewall reset",
                         "schtasks /create /tn x", "winget install x", "msiexec /i x.msi", "certutil -urlcache -f http://x y",
                         "rundll32 shell32.dll,OpenAs_RunDLL x", "wsl ls", "taskkill /F /IM x.exe", "shutdown /s /t 0", "icacls x /grant everyone:F",
                         "bcdedit /set x", "diskpart", "format c:", "vssadmin delete shadows /all", "bitsadmin /transfer x", "mimikatz",
                     })
            {
                var r = CommandPolicy.ClassifyTerminal(cmd, cwd);
                T.Equal(CommandVerdict.Restricted, r.Verdict, cmd);
            }
        });

        T.Run("command policy: scripts and installers executed by path are restricted", () =>
        {
            foreach (var cmd in new[] { @".\deploy.ps1", @"tools\build.cmd", @"C:\temp\run.bat", @".\setup.msi", @".\x.vbs", @".\x.hta", @".\x.scr" })
            {
                var r = CommandPolicy.ClassifyTerminal(cmd, cwd);
                T.Equal(CommandVerdict.Restricted, r.Verdict, cmd);
            }
        });

        T.Run("command policy: allowlisted developer commands run automatically", () =>
        {
            foreach (var cmd in new[]
                     {
                         "dotnet --version", "dotnet --info", "dotnet build", "dotnet test", "dotnet restore", "dotnet build MyApp.csproj -c Release",
                         "node --version", "node --test", "npm --version", "npm test", "npm t", "npm run build", "npm run test:unit",
                         "npm run lint", "npm run typecheck", "pnpm test", "yarn build", "npx tsc --noEmit", "tsc --noEmit",
                         "git status", "git log --oneline -5", "git diff", "git branch -a", "git remote -v", "git config --get user.name",
                         "python --version", "python -m pytest -q", "pip list", "cargo build", "cargo test", "go test ./...", "go build ./...",
                         "pytest", "vitest run", "where --version", "msbuild MyApp.sln /p:Configuration=Release", "cmake --build .", "make",
                     })
            {
                var r = CommandPolicy.ClassifyTerminal(cmd, cwd);
                T.Equal(CommandVerdict.Auto, r.Verdict, cmd);
            }
        });

        T.Run("command policy: installs, network, inline eval and arbitrary scripts need approval", () =>
        {
            foreach (var cmd in new[]
                     {
                         "npm install", "npm i lodash", "npm ci", "npm publish", "npm start", "npm run dev", "npm run start", "pnpm install", "yarn add x",
                         "npx some-package", "npx vite", "node -e \"console.log(1)\"", "node --eval 1", "node -p 1", "node script.js",
                         "python -c \"print(1)\"", "python app.py", "python -m http.server", "py script.py", "pip install requests",
                         "dotnet run", "dotnet add package x", "dotnet tool install -g x", "dotnet nuget push x",
                         "git push", "git pull", "git fetch", "git commit -m x", "git reset --hard", "git checkout main", "git add .",
                         "git remote add origin x", "git config user.name x",
                         "curl https://example.com", "wget https://example.com", "ssh user@host", "gh repo list", "docker build .", "docker run x",
                         "cargo run", "go run .", "java Main", "mystery-tool --flag", "vite preview",
                     })
            {
                var r = CommandPolicy.ClassifyTerminal(cmd, cwd);
                T.Equal(CommandVerdict.Approval, r.Verdict, cmd);
            }
        });

        T.Run("command policy: argv parsing keeps quoted arguments intact (no shell splitting)", () =>
        {
            var argv = CommandPolicy.ParseArgv("node -e \"console.log('a b'); require('fs')\"");
            T.Equal(3, argv.Length, "argc");
            T.Equal("node", argv[0], "argv0");
            T.Equal("-e", argv[1], "argv1");
            T.Equal("console.log('a b'); require('fs')", argv[2], "argv2");
            T.Equal(0, CommandPolicy.ParseArgv("   ").Length, "empty");
            var r = CommandPolicy.ClassifyTerminal("node -e \"console.log('a b'); require('fs')\"", cwd);
            T.Equal(CommandVerdict.Approval, r.Verdict, "inline eval verdict");
        });

        T.Run("command policy: executable identity ignores directories and extensions", () =>
        {
            T.Equal("cmd", CommandPolicy.ExeName(@"C:\Windows\System32\cmd.exe"), "cmd path");
            T.Equal("powershell", CommandPolicy.ExeName("powershell.EXE"), "case");
            T.Equal("npm", CommandPolicy.ExeName(@"C:\Program Files\nodejs\npm.CMD"), "cmd shim");
            T.Equal("mytool", CommandPolicy.ExeName("mytool"), "bare");
        });
    }

    private static void RegisterAllowlists(string cwd)
    {
        T.Run("build/test allowlists: allowlisted only, never shells", () =>
        {
            T.Equal(CommandVerdict.Auto, CommandPolicy.ClassifyBuild("dotnet build -c Release").Verdict, "dotnet build");
            T.Equal(CommandVerdict.Auto, CommandPolicy.ClassifyBuild("npm run build").Verdict, "npm run build");
            T.Equal(CommandVerdict.Auto, CommandPolicy.ClassifyBuild("cargo build").Verdict, "cargo build");
            T.Equal(CommandVerdict.NotAllowed, CommandPolicy.ClassifyBuild("dotnet run").Verdict, "dotnet run not a build");
            T.Equal(CommandVerdict.NotAllowed, CommandPolicy.ClassifyBuild("npm install").Verdict, "npm install not a build");
            T.Equal(CommandVerdict.NotAllowed, CommandPolicy.ClassifyBuild("python -c print(1)").Verdict, "inline eval not a build");
            T.Equal(CommandVerdict.Restricted, CommandPolicy.ClassifyBuild("cmd /c dotnet build").Verdict, "shell wrapper");
            T.Equal(CommandVerdict.Restricted, CommandPolicy.ClassifyBuild(@"tools\build.cmd").Verdict, "script by path");
            T.Equal(CommandVerdict.NotAllowed, CommandPolicy.ClassifyBuild("").Verdict, "empty");

            T.Equal(CommandVerdict.Auto, CommandPolicy.ClassifyTest("dotnet test --no-build").Verdict, "dotnet test");
            T.Equal(CommandVerdict.Auto, CommandPolicy.ClassifyTest("npm test").Verdict, "npm test");
            T.Equal(CommandVerdict.Auto, CommandPolicy.ClassifyTest("node --test").Verdict, "node --test");
            T.Equal(CommandVerdict.Auto, CommandPolicy.ClassifyTest("python -m pytest").Verdict, "pytest module");
            T.Equal(CommandVerdict.NotAllowed, CommandPolicy.ClassifyTest("npm install").Verdict, "install not a test");
            T.Equal(CommandVerdict.NotAllowed, CommandPolicy.ClassifyTest("node script.js").Verdict, "arbitrary script");
            T.Equal(CommandVerdict.Restricted, CommandPolicy.ClassifyTest("powershell -c dotnet test").Verdict, "shell wrapper");
        });

        T.Run("command policy: workspace-relative explicit executables inside cwd are classified normally, outside need approval", () =>
        {
            var inside = CommandPolicy.ClassifyTerminal(@".\tools\mytool.exe --version", cwd);
            T.Equal(CommandVerdict.Approval, inside.Verdict, "unknown exe inside workspace (isVersionOnly only for where/which)");
            var whereInside = CommandPolicy.ClassifyTerminal(@".\tools\where.exe node", cwd);
            T.True(whereInside.Verdict is CommandVerdict.Auto or CommandVerdict.Approval, "where inside workspace");
            var outside = CommandPolicy.ClassifyTerminal(@"C:\Windows\System32\where.exe node", cwd);
            T.Equal(CommandVerdict.Approval, outside.Verdict, "exe path outside cwd escalates");
        });
    }

    private static void RegisterResolver(string cwd)
    {
        T.Run("command resolver: .cmd shim is parsed to node.exe + JS entry (no cmd.exe)", () =>
        {
            var ws = T.TempDir("resolver");
            try
            {
                var bin = Path.Combine(ws, "node_modules", ".bin");
                var pkg = Path.Combine(ws, "node_modules", "fake-cli");
                Directory.CreateDirectory(bin);
                Directory.CreateDirectory(pkg);
                var nodeExe = Path.Combine(ws, "node_modules", "node.exe");
                File.WriteAllBytes(nodeExe, [0x4D, 0x5A]); // content irrelevant, only existence is checked
                var cliJs = Path.Combine(pkg, "cli.js");
                File.WriteAllText(cliJs, "console.log('hi');");
                File.WriteAllText(Path.Combine(bin, "fake-cli.cmd"),
                    "@ECHO off\r\nSETLOCAL\r\nCALL :find_dp0\r\nIF EXIST \"%dp0%\\node.exe\" (\r\n  SET \"_prog=%dp0%\\node.exe\"\r\n) ELSE (\r\n  SET \"_prog=node\"\r\n)\r\nendLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & \"%_prog%\"  \"%dp0%\\..\\fake-cli\\cli.js\" %*\r\n");

                var resolved = CommandResolver.Resolve("fake-cli", ws);
                T.NotNull(resolved, "shim resolved");
                T.Equal(Path.GetFullPath(nodeExe), Path.GetFullPath(resolved!.FileName), "runs node.exe directly");
                T.Equal("node.exe", Path.GetFileName(resolved.FileName).ToLowerInvariant(), "no cmd.exe involved");
                T.Equal(1, resolved.PrefixArgs.Count, "entry script prefix");
                T.Equal(Path.GetFullPath(cliJs), Path.GetFullPath(resolved.PrefixArgs[0]), "JS entry");
                T.Equal(Path.GetFullPath(Path.Combine(bin, "fake-cli.cmd")), Path.GetFullPath(resolved.Source), "source shim recorded");
            }
            finally { T.TryDelete(ws); }
        });

        T.Run("command resolver: explicit .exe path and missing executable", () =>
        {
            var ws = T.TempDir("resolver");
            try
            {
                var exe = Path.Combine(ws, "tool.exe");
                File.WriteAllBytes(exe, [0x4D, 0x5A]);
                var r = CommandResolver.Resolve(@".\tool.exe", ws);
                T.NotNull(r, "explicit relative exe");
                T.Equal(Path.GetFullPath(exe), Path.GetFullPath(r!.FileName), "path");
                var r2 = CommandResolver.Resolve(@".\tool", ws);
                T.NotNull(r2, "explicit extensionless path probes .exe");
                T.Equal(Path.GetFullPath(exe), Path.GetFullPath(r2!.FileName), "path via probe");
                T.Null(CommandResolver.Resolve("tool", ws), "bare names resolve from node_modules\\.bin and PATH only (never shadowing PATH with workspace files)");
                T.Null(CommandResolver.Resolve("definitely-not-installed-xyz-12345", ws), "missing exe");
                T.Null(CommandResolver.Resolve("", ws), "empty name");
            }
            finally { T.TryDelete(ws); }
        });
    }
}
