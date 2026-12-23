using System.Diagnostics;
using System.Text;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;
using OmniBridge.Core.Security;

namespace OmniBridge.Core.Operations;

public sealed partial class OperationDispatcher
{
    // ------------------------------------------------------------ file tables

    private static readonly HashSet<string> BuildNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Makefile", "makefile", "GNUmakefile", "CMakeLists.txt", "meson.build", "build.gradle", "build.gradle.kts", "pom.xml",
        "build.xml", "tsconfig.json", "Dockerfile", "docker-compose.yml", "docker-compose.yaml", "vite.config.ts",
        "vite.config.js", "vite.config.mjs", "webpack.config.js", "webpack.config.ts", "rollup.config.js", "rollup.config.ts",
        "next.config.js", "next.config.mjs", "justfile", "Taskfile.yml", "build.sbt", "Package.swift",
    };

    private static readonly string[] BuildExts = [".csproj", ".sln", ".slnx", ".fsproj", ".vbproj", ".vcxproj", ".props", ".targets", ".iss"];

    private static readonly HashSet<string> DependencyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package.json", "package-lock.json", "pnpm-lock.yaml", "yarn.lock", "bun.lockb", "requirements.txt", "pyproject.toml",
        "Pipfile", "Pipfile.lock", "poetry.lock", "setup.py", "setup.cfg", "Gemfile", "Gemfile.lock", "composer.json",
        "composer.lock", "go.sum", "Cargo.lock", "packages.lock.json", "Directory.Packages.props", "nuget.config", "NuGet.Config",
        "paket.dependencies", "pubspec.yaml", "pubspec.lock", "mix.exs", "mix.lock", "gradle.lockfile", "packages.config",
    };

    private static readonly Dictionary<string, string> LanguageByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "C#", [".fs"] = "F#", [".vb"] = "VB.NET", [".ts"] = "TypeScript", [".tsx"] = "TypeScript", [".js"] = "JavaScript",
        [".jsx"] = "JavaScript", [".mjs"] = "JavaScript", [".cjs"] = "JavaScript", [".py"] = "Python", [".rs"] = "Rust", [".go"] = "Go",
        [".java"] = "Java", [".kt"] = "Kotlin", [".kts"] = "Kotlin", [".c"] = "C", [".h"] = "C", [".cpp"] = "C++", [".cc"] = "C++",
        [".cxx"] = "C++", [".hpp"] = "C++", [".hh"] = "C++", [".rb"] = "Ruby", [".php"] = "PHP", [".swift"] = "Swift",
        [".html"] = "HTML", [".htm"] = "HTML", [".css"] = "CSS", [".scss"] = "SCSS", [".sass"] = "Sass", [".less"] = "Less",
        [".vue"] = "Vue", [".svelte"] = "Svelte", [".dart"] = "Dart", [".lua"] = "Lua", [".r"] = "R", [".scala"] = "Scala",
        [".ex"] = "Elixir", [".exs"] = "Elixir", [".hs"] = "Haskell", [".groovy"] = "Groovy", [".sh"] = "Shell", [".bash"] = "Shell",
        [".ps1"] = "PowerShell", [".psm1"] = "PowerShell", [".sql"] = "SQL", [".json"] = "JSON", [".yaml"] = "YAML", [".yml"] = "YAML",
        [".toml"] = "TOML", [".xml"] = "XML", [".md"] = "Markdown", [".cshtml"] = "Razor", [".razor"] = "Razor",
    };

    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".fs", ".vb", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".py", ".rs", ".go", ".java", ".kt", ".kts", ".c", ".h",
        ".cpp", ".cc", ".cxx", ".hpp", ".hh", ".rb", ".php", ".swift", ".vue", ".svelte", ".dart", ".lua", ".scala", ".ex", ".exs",
        ".hs", ".groovy", ".cshtml", ".razor",
    };

    private static bool IsBuildFile(string name) => BuildNames.Contains(name) || BuildExts.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);

    private static bool IsDependencyFile(string name) => DependencyNames.Contains(name);

    private static string? LanguageOf(string name) =>
        LanguageByExtension.TryGetValue(Path.GetExtension(name), out var lang) ? lang : null;

    private static void AddUnique(List<string> list, string value)
    {
        if (!list.Contains(value, StringComparer.OrdinalIgnoreCase)) list.Add(value);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.0} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.00} GB";
    }

    private static readonly HashSet<string> ReportSkippedDirs = new(SearchSkippedDirs, StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "bin", "obj", "dist", "target", ".venv", "venv", "__pycache__", ".vs", ".idea", ".next", ".nuxt",
        "build", "out", ".cache", "packages", "vendor",
    };

    // ------------------------------------------------------------ project.report

    private OperationEvaluation EvalProjectReport(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path", "max_depth");
        var target = PathGuard.Resolve(ctx.Root, args.OptString("path") ?? ".");
        var maxDepth = (int)args.OptInt("max_depth", 3, 1, 6);
        if (target.IsSensitive) return Restricted($"'{target.Display}' matches a sensitive-file pattern and is restricted.");
        if (!Directory.Exists(target.FullPath)) return OperationEvaluation.Fail("DIRECTORY_NOT_FOUND", $"Directory '{target.Display}' does not exist.");
        var what = $"Generate a project report for '{target.Display}' (depth {maxDepth})" + (target.InsideWorkspace ? "" : " (outside the workspace)");
        return Make(ctx, "file_read", OutsideLevel(target.InsideWorkspace, 1), what, [target.Display],
            "Reads the directory tree and file metadata. Skips build output folders, symlinks, sensitive files and file contents.",
            reversible: true, (ct, progress) => Task.FromResult<object?>(BuildProjectReport(target, maxDepth, ct, progress)));
    }

    private static object BuildProjectReport(ResolvedPath target, int maxDepth, CancellationToken ct, IProgress<OperationProgress> progress)
    {
        var files = 0;
        var dirs = 0;
        long bytes = 0;
        var languages = new Dictionary<string, int>(StringComparer.Ordinal);
        var buildFiles = new List<string>();
        var depFiles = new List<string>();
        var tree = new List<string>();
        var visited = 0;
        var totalsTruncated = false;
        var treeTruncated = false;
        const int MaxTreeLines = 3000;
        const int MaxEntries = 25000;
        const int MaxTotalsDepth = 8;

        void Walk(string dirPath, string relBase, int depth)
        {
            ct.ThrowIfCancellationRequested();
            DirectoryInfo dirInfo;
            try { dirInfo = new DirectoryInfo(dirPath); } catch { return; }
            if (depth > 0 && (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) return;
            List<FileSystemInfo> children;
            try { children = dirInfo.EnumerateFileSystemInfos().ToList(); } catch { return; }
            children.Sort((a, b) =>
            {
                var c = (b is DirectoryInfo).CompareTo(a is DirectoryInfo);
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            foreach (var child in children)
            {
                if (++visited > MaxEntries)
                {
                    totalsTruncated = true;
                    return;
                }
                ct.ThrowIfCancellationRequested();
                var name = child.Name;
                if (PathGuard.IsSensitivePath(child.FullName)) continue;
                var rel = relBase.Length == 0 ? name : relBase + "/" + name;
                var childLevel = depth + 1;
                if (child is DirectoryInfo d)
                {
                    if (ReportSkippedDirs.Contains(name)) continue;
                    if ((d.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    dirs++;
                    if (childLevel <= maxDepth)
                    {
                        if (tree.Count < MaxTreeLines) tree.Add(new string(' ', (childLevel - 1) * 2) + name + "/");
                        else treeTruncated = true;
                    }
                    if (childLevel < MaxTotalsDepth) Walk(d.FullName, rel, childLevel);
                }
                else if (child is FileInfo f)
                {
                    files++;
                    long len = 0;
                    try { len = f.Length; } catch { /* ignore */ }
                    bytes += len;
                    var lang = LanguageOf(name);
                    if (lang != null) languages[lang] = languages.GetValueOrDefault(lang) + 1;
                    if (IsBuildFile(name)) AddUnique(buildFiles, rel);
                    else if (IsDependencyFile(name)) AddUnique(depFiles, rel);
                    if (childLevel <= maxDepth)
                    {
                        if (tree.Count < MaxTreeLines) tree.Add(new string(' ', (childLevel - 1) * 2) + name);
                        else treeTruncated = true;
                    }
                }
            }
        }

        Walk(target.FullPath, "", 0);
        if (treeTruncated) tree.Add($"… (tree truncated at {MaxTreeLines} entries)");

        buildFiles.Sort(StringComparer.OrdinalIgnoreCase);
        depFiles.Sort(StringComparer.OrdinalIgnoreCase);
        var sortedLanguages = languages.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        var langSummary = sortedLanguages.Count == 0
            ? "no recognised languages"
            : string.Join(", ", sortedLanguages.Take(6).Select(kv => $"{kv.Key} ({kv.Value})")) + (sortedLanguages.Count > 6 ? $", +{sortedLanguages.Count - 6} more" : "");
        var summary = $"Project '{target.Display}': {files} files in {dirs} directories ({FormatBytes(bytes)}). Languages: {langSummary}. Build files: {buildFiles.Count}; dependency files: {depFiles.Count}." +
                      (totalsTruncated ? $" Scan was capped at {MaxEntries} entries; totals are partial." : "");

        return new
        {
            Root = target.Display,
            GeneratedAt = Json.NowIso(),
            Totals = new { Files = files, Directories = dirs, Bytes = bytes, Truncated = totalsTruncated },
            Languages = sortedLanguages,
            BuildFiles = buildFiles,
            DependencyFiles = depFiles,
            Tree = tree,
            Summary = summary,
        };
    }

    // --------------------------------------------------------------- dev.inspect

    private OperationEvaluation EvalDevInspect(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path");
        var target = PathGuard.Resolve(ctx.Root, args.OptString("path") ?? ".");
        if (target.IsSensitive) return Restricted($"'{target.Display}' matches a sensitive-file pattern and is restricted.");
        if (!Directory.Exists(target.FullPath)) return OperationEvaluation.Fail("DIRECTORY_NOT_FOUND", $"Directory '{target.Display}' does not exist.");
        var what = $"Inspect the project at '{target.Display}'" + (target.InsideWorkspace ? "" : " (outside the workspace)");
        return Make(ctx, "file_read", OutsideLevel(target.InsideWorkspace, 1), what, [target.Display],
            "Reads top-level entries, project metadata files and the number of source files.", reversible: true,
            (ct, progress) => Task.FromResult<object?>(BuildDevInspect(target.FullPath, target.Display, ct)));
    }

    private static object BuildDevInspect(string fullPath, string display, CancellationToken ct)
    {
        List<FileSystemInfo> entries;
        try { entries = new DirectoryInfo(fullPath).EnumerateFileSystemInfos().ToList(); } catch { entries = []; }
        entries = entries.Where(e => !PathGuard.IsSensitivePath(e.FullName)).ToList();
        var topLevel = new List<object>();
        var projectTypes = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var buildFiles = new List<string>();
        var depFiles = new List<string>();
        var topFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.OrderBy(e => e is FileInfo).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (entry is DirectoryInfo d)
            {
                if (topLevel.Count < 200) topLevel.Add(new { Name = d.Name, Type = "directory", Size = 0L });
                continue;
            }
            if (entry is not FileInfo f) continue;
            topFileNames.Add(f.Name);
            long len = 0;
            try { len = f.Length; } catch { /* ignore */ }
            if (topLevel.Count < 200) topLevel.Add(new { Name = f.Name, Type = "file", Size = len });
            if (IsBuildFile(f.Name)) AddUnique(buildFiles, f.Name);
            else if (IsDependencyFile(f.Name)) AddUnique(depFiles, f.Name);
        }

        // Project type detection from top-level markers.
        bool HasAny(params string[] names) => names.Any(topFileNames.Contains);
        bool HasExt(string ext) => topFileNames.Any(n => n.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        if (HasExt(".csproj") || HasExt(".sln") || HasExt(".slnx") || HasExt(".fsproj") || HasExt(".vbproj") || topFileNames.Contains("global.json"))
            projectTypes.Add("dotnet");
        if (topFileNames.Contains("package.json")) projectTypes.Add("node");
        if (HasAny("pyproject.toml", "requirements.txt", "setup.py", "setup.cfg", "Pipfile") || HasExt(".py")) projectTypes.Add("python");
        if (HasExt(".csproj") && topFileNames.Contains("Package.appxmanifest")) projectTypes.Add("windows-app");
        if (topFileNames.Contains("Cargo.toml")) projectTypes.Add("rust");
        if (topFileNames.Contains("go.mod")) projectTypes.Add("go");
        if (HasAny("pom.xml", "build.gradle", "build.gradle.kts")) projectTypes.Add("java");
        if (HasAny("CMakeLists.txt", "Makefile", "meson.build") || HasExt(".vcxproj") || HasExt(".sln")) projectTypes.Add("cpp");
        if (topFileNames.Contains("Dockerfile") || topFileNames.Contains("docker-compose.yml")) projectTypes.Add("docker");
        if (HasAny("Package.swift")) projectTypes.Add("swift");
        if (topFileNames.Contains("Gemfile")) projectTypes.Add("ruby");
        if (topFileNames.Contains("composer.json")) projectTypes.Add("php");
        if (topFileNames.Contains("pubspec.yaml")) projectTypes.Add("dart");
        if (HasAny("build.sbt")) projectTypes.Add("scala");

        // Count source files with a bounded walk.
        var sourceCount = 0;
        var visited = 0;
        var stack = new Stack<string>();
        stack.Push(fullPath);
        while (stack.Count > 0 && visited < 20000)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            DirectoryInfo d;
            try { d = new DirectoryInfo(dir); } catch { continue; }
            if ((d.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            foreach (var info in SafeEnumerate(d))
            {
                if (++visited >= 20000) break;
                if (info is DirectoryInfo sub)
                {
                    if (SearchSkippedDirs.Contains(sub.Name)) continue;
                    if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (PathGuard.IsSensitivePath(sub.FullName)) continue;
                    stack.Push(sub.FullName);
                }
                else if (info is FileInfo file)
                {
                    if (SourceExtensions.Contains(Path.GetExtension(file.Name))) sourceCount++;
                }
            }
        }

        var suggested = new List<string>();
        void Suggest(string cmd) { if (!suggested.Contains(cmd)) suggested.Add(cmd); }
        if (projectTypes.Contains("dotnet")) { Suggest("dotnet build"); Suggest("dotnet test"); }
        if (projectTypes.Contains("node"))
        {
            Suggest("npm install");
            string? scriptsJson = null;
            try { scriptsJson = File.ReadAllText(Path.Combine(fullPath, "package.json")); } catch { /* ignore */ }
            if (scriptsJson != null)
            {
                if (scriptsJson.Contains("\"build\"", StringComparison.Ordinal)) Suggest("npm run build");
                if (scriptsJson.Contains("\"test\"", StringComparison.Ordinal)) Suggest("npm test");
            }
            else Suggest("npm test");
        }
        if (projectTypes.Contains("python")) { Suggest("python -m pytest"); Suggest("pip install -r requirements.txt"); }
        if (projectTypes.Contains("rust")) { Suggest("cargo build"); Suggest("cargo test"); }
        if (projectTypes.Contains("go")) { Suggest("go build ./..."); Suggest("go test ./..."); }
        if (topFileNames.Contains("pom.xml")) { Suggest("mvn test"); Suggest("mvn package"); }
        if (topFileNames.Contains("build.gradle") || topFileNames.Contains("build.gradle.kts")) { Suggest("gradle test"); Suggest("gradle build"); }
        if (topFileNames.Contains("CMakeLists.txt")) Suggest("cmake --build .");
        if (topFileNames.Contains("Makefile") || topFileNames.Contains("makefile")) Suggest("make");
        if (projectTypes.Contains("docker")) Suggest("docker build .");

        return new
        {
            Path = display,
            ProjectTypes = projectTypes.ToArray(),
            BuildFiles = buildFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            DependencyFiles = depFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            SourceFileCount = sourceCount,
            TopLevel = topLevel,
            Git = ReadGitInfo(fullPath),
            SuggestedCommands = suggested.ToArray(),
        };
    }

    private static Dictionary<string, object> ReadGitInfo(string projectDir)
    {
        var result = new Dictionary<string, object> { ["present"] = false };
        try
        {
            var gitPath = Path.Combine(projectDir, ".git");
            string? gitDir = null;
            if (Directory.Exists(gitPath))
            {
                gitDir = gitPath;
            }
            else if (File.Exists(gitPath))
            {
                var first = File.ReadLines(gitPath).FirstOrDefault() ?? "";
                if (first.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    var p = first["gitdir:".Length..].Trim();
                    gitDir = Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(projectDir, p));
                }
            }
            if (gitDir == null || !Directory.Exists(gitDir)) return result;
            result["present"] = true;

            var headFile = Path.Combine(gitDir, "HEAD");
            if (!File.Exists(headFile)) return result;
            var head = File.ReadAllText(headFile).Trim();
            if (head.StartsWith("ref:", StringComparison.Ordinal))
            {
                var refName = head[4..].Trim();
                result["branch"] = refName.StartsWith("refs/heads/", StringComparison.Ordinal) ? refName["refs/heads/".Length..] : refName;
                string? sha = null;
                var refPath = Path.Combine(gitDir, refName.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(refPath))
                {
                    sha = File.ReadAllText(refPath).Trim();
                }
                else
                {
                    var packed = Path.Combine(gitDir, "packed-refs");
                    if (File.Exists(packed))
                    {
                        foreach (var line in File.ReadLines(packed))
                        {
                            var parts = line.Split(' ', 2);
                            if (parts.Length == 2 && parts[1].Trim() == refName)
                            {
                                sha = parts[0].Trim();
                                break;
                            }
                        }
                    }
                }
                if (!string.IsNullOrEmpty(sha)) result["head"] = sha;
            }
            else
            {
                result["branch"] = "(detached)";
                result["head"] = head;
            }
        }
        catch
        {
            // unreadable git metadata: keep whatever was collected
        }
        return result;
    }

    // ------------------------------------------------------------------ dev.logs

    private OperationEvaluation EvalDevLogs(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path", "lines");
        var target = PathGuard.Resolve(ctx.Root, args.ReqString("path", 1024));
        var maxLines = (int)args.OptInt("lines", 100, 1, 2000);
        if (target.IsSensitive) return Restricted($"'{target.Display}' matches a sensitive-file pattern (credentials, keys, .env, ...) and cannot be read.");
        if (Directory.Exists(target.FullPath)) return OperationEvaluation.Fail("IS_A_DIRECTORY", $"'{target.Display}' is a directory, not a log file.");
        if (!File.Exists(target.FullPath)) return OperationEvaluation.Fail("FILE_NOT_FOUND", $"Log file '{target.Display}' does not exist.");
        var what = $"Read the last {maxLines} line(s) of '{target.Display}'" + (target.InsideWorkspace ? "" : " (outside the workspace)");
        return Make(ctx, "file_read", OutsideLevel(target.InsideWorkspace, 1), what, [target.Display],
            "Reads the tail of the text/log file.", reversible: true, (ct, progress) =>
            {
                var tail = new Queue<string>(maxLines);
                long totalLines = 0;
                using (var fs = new FileStream(target.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var probe = new byte[(int)Math.Min(8192, fs.Length)];
                    var read = fs.Read(probe, 0, probe.Length);
                    if (LooksBinary(probe.AsSpan(0, read).ToArray()))
                    {
                        throw new OperationException("BINARY_FILE", $"'{target.Display}' looks like a binary file and cannot be read with dev.logs.");
                    }
                    fs.Seek(0, SeekOrigin.Begin);
                    using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        ct.ThrowIfCancellationRequested();
                        totalLines++;
                        if (line.Length > 4000) line = line[..4000];
                        tail.Enqueue(line);
                        if (tail.Count > maxLines) tail.Dequeue();
                    }
                }
                return Task.FromResult<object?>(new
                {
                    Path = target.Display,
                    Lines = tail.ToArray(),
                    TotalLines = totalLines,
                    Truncated = totalLines > maxLines,
                });
            });
    }

    // ----------------------------------------------------------------- dev.tools

    private static readonly (string Name, string Exe, string[] Args)[] DevToolProbes =
    [
        ("dotnet", "dotnet", ["--version"]),
        ("node", "node", ["--version"]),
        ("npm", "npm", ["--version"]),
        ("python", "python", ["--version"]),
        ("git", "git", ["--version"]),
        ("cargo", "cargo", ["--version"]),
        ("rustc", "rustc", ["--version"]),
        ("go", "go", ["version"]),
        ("java", "java", ["-version"]),
        ("gcc", "gcc", ["--version"]),
        ("cl", "cl", []),
        ("msbuild", "msbuild", ["-version"]),
        ("cmake", "cmake", ["--version"]),
        ("make", "make", ["--version"]),
        ("docker", "docker", ["--version"]),
    ];

    private OperationEvaluation EvalDevTools(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed();
        return Make(ctx, "terminal", 1, "Discover installed development tools and their versions", [ctx.Root],
            "Runs only fixed version queries (--version / -version / version) for known development tools.",
            reversible: true, async (ct, progress) =>
            {
                progress.Report(new OperationProgress(null, "probing installed tools", "tools"));
                var results = new (string Name, bool Available, string Version, string Source)[DevToolProbes.Length];
                using var gate = new SemaphoreSlim(4, 4);
                var tasks = DevToolProbes.Select(async (probe, index) =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        results[index] = await ProbeToolAsync(probe.Name, probe.Exe, probe.Args, ctx.Root, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        results[index] = (probe.Name, false, "", "");
                    }
                    finally
                    {
                        gate.Release();
                    }
                }).ToArray();
                await Task.WhenAll(tasks).ConfigureAwait(false);
                return new
                {
                    CheckedAt = Json.NowIso(),
                    Tools = results.Select(r => new { r.Name, r.Available, r.Version, r.Source }).ToList(),
                };
            });
    }

    private static async Task<(string Name, bool Available, string Version, string Source)> ProbeToolAsync(
        string name, string exe, string[] args, string cwd, CancellationToken ct)
    {
        var resolved = CommandResolver.Resolve(exe, cwd);
        if (resolved == null) return (name, false, "", "");
        var fileName = resolved.FileName;
        if (name == "python" && fileName.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
        {
            // Windows' python.exe store alias is a stub that only opens the Microsoft Store.
            return (name, false, "", "");
        }
        try
        {
            var run = await ProcessRunner.RunAsync(resolved, args, cwd, 8000, 8192, ct).ConfigureAwait(false);
            var text = !string.IsNullOrWhiteSpace(run.StdOut) ? run.StdOut : run.StdErr;
            var version = FirstNonEmptyLine(text);
            if (version.Contains("was not found", StringComparison.OrdinalIgnoreCase) ||
                version.Contains("not recognized", StringComparison.OrdinalIgnoreCase))
            {
                return (name, false, "", "");
            }
            var available = version.Length > 0 || run.ExitCode == 0;
            return (name, available, version, resolved.Source.Length > 0 ? resolved.Source : fileName);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (name, false, "", "");
        }
    }

    private static string FirstNonEmptyLine(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            return line.Length > 200 ? line[..200] : line;
        }
        return "";
    }

    // --------------------------------------------------------------- app.list

    private OperationEvaluation EvalAppList(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed();
        return Make(ctx, "app_interaction", 1, "List running applications with a visible window", ["desktop session"],
            "Reads window titles and process names of visible top-level windows.", reversible: true, (ct, progress) =>
            {
                var windows = AppAutomation.ListVisible();
                var apps = windows.Select(w => new { Pid = w.Pid, Name = w.Name, Title = w.Title }).ToList();
                return Task.FromResult<object?>(new { Count = apps.Count, Apps = apps });
            });
    }

    // --------------------------------------------------------------- app.focus

    private OperationEvaluation EvalAppFocus(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("pid", "title");
        var pid = args.OptNullableInt("pid", 1, int.MaxValue);
        var title = args.OptString("title");
        if (!pid.HasValue && string.IsNullOrWhiteSpace(title))
        {
            throw new OperationException("INVALID_ARGUMENTS", "Provide either 'pid' or a 'title' substring to identify the window to focus.");
        }
        if (title != null && title.Length > 300) throw new OperationException("INVALID_ARGUMENTS", "Argument 'title' is too long.");
        var targetText = pid.HasValue ? $"pid {pid.Value}" : "";
        if (!string.IsNullOrWhiteSpace(title)) targetText += (targetText.Length > 0 ? " / " : "") + $"title containing \"{Short(title, 120)}\"";
        var what = $"Bring the application window ({targetText}) to the foreground";
        return Make(ctx, "app_interaction", 2, what, [$"window ({targetText})"],
            "Changes which window is in the foreground on the local desktop. The window content is not read or modified.",
            reversible: true, (ct, progress) =>
            {
                var match = AppAutomation.Find(pid, title);
                if (match == null)
                {
                    throw new OperationException("APP_NOT_FOUND", $"No visible application window matched {(pid.HasValue ? $"pid {pid.Value}" : $"title \"{title}\"")}. Use app.list to see the current windows.");
                }
                var focused = AppAutomation.Focus(match.Handle);
                return Task.FromResult<object?>(new { Focused = focused, Pid = match.Pid, Title = match.Title });
            });
    }

    // -------------------------------------------------------------- app.launch

    private static readonly string[] LaunchableApps = ["notepad", "code", "explorer", "calc"];

    private OperationEvaluation EvalAppLaunch(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("application", "arguments");
        var application = (args.ReqString("application", 32)).Trim().ToLowerInvariant();
        if (!LaunchableApps.Contains(application, StringComparer.Ordinal))
        {
            throw new OperationException("INVALID_ARGUMENTS", $"Argument 'application' must be one of: {string.Join(", ", LaunchableApps)}.");
        }
        var rawArgs = args.OptStringArray("arguments", 32);
        if (application == "calc" && rawArgs.Count > 0)
        {
            throw new OperationException("INVALID_ARGUMENTS", "The calculator application does not accept arguments.");
        }
        var launchArgs = new List<string>();
        foreach (var raw in rawArgs)
        {
            if (raw.Length == 0 || raw.Length > 1024) throw new OperationException("INVALID_ARGUMENTS", "Each argument must be between 1 and 1024 characters.");
            if (raw.StartsWith('-'))
            {
                launchArgs.Add(raw); // switch, not a path
                continue;
            }
            var resolvedArg = PathGuard.Resolve(ctx.Root, raw);
            if (!resolvedArg.InsideWorkspace)
            {
                return OperationEvaluation.Fail("PATH_OUTSIDE_WORKSPACE",
                    $"Argument '{Short(raw, 120)}' references a path outside the workspace. app.launch arguments must stay inside the workspace.",
                    new { argument = Short(raw, 120) });
            }
            if (resolvedArg.IsSensitive) return Restricted($"Argument '{Short(raw, 120)}' references a sensitive file and is restricted.");
            launchArgs.Add(resolvedArg.Display == "." ? "." : raw);
        }

        string? exe = null;
        if (application == "code") exe = AppAutomation.ResolveExecutable("code", ctx.Root);
        if (application == "code" && exe == null)
        {
            return OperationEvaluation.Fail("APP_NOT_FOUND", "Visual Studio Code was not found on this device (looked for Code.exe in the standard install folders and PATH).");
        }
        var argText = launchArgs.Count == 0 ? "" : " with arguments [" + string.Join(", ", launchArgs.Select(a => Short(a, 80))) + "]";
        var what = $"Launch {application}{argText}";
        return Make(ctx, "app_interaction", 2, what, [$"application {application}"],
            "Starts a visible desktop application for the local user. It stays open after the task completes.", reversible: true, (ct, progress) =>
            {
                var fileName = exe ?? AppAutomation.ResolveExecutable(application, ctx.Root) ?? application + ".exe";
                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    WorkingDirectory = ctx.Root,
                    UseShellExecute = true,
                };
                foreach (var a in launchArgs) psi.ArgumentList.Add(a);
                var started = Process.Start(psi);
                return Task.FromResult<object?>(new { Launched = started != null, Application = application, Pid = started?.Id ?? 0 });
            });
    }

    // ---------------------------------------------------------------- app.open

    private OperationEvaluation EvalAppOpen(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path");
        var target = PathGuard.Resolve(ctx.Root, args.ReqString("path", 1024));
        if (!target.InsideWorkspace)
        {
            throw new OperationException("PATH_OUTSIDE_WORKSPACE", "app.open can only open files and folders inside the workspace.");
        }
        if (target.IsSensitive) return Restricted($"'{target.Display}' matches a sensitive-file pattern and cannot be opened by remote clients.");
        var isFile = File.Exists(target.FullPath);
        var isDir = Directory.Exists(target.FullPath);
        if (!isFile && !isDir) return OperationEvaluation.Fail("PATH_NOT_FOUND", $"'{target.Display}' does not exist.");
        var what = $"Open {(isDir ? "folder" : "file")} '{target.Display}' with its default Windows application";
        return Make(ctx, "app_interaction", 2, what, [target.Display],
            "Opens the item in its associated desktop application (visible on the local desktop).", reversible: true, (ct, progress) =>
            {
                var psi = new ProcessStartInfo
                {
                    FileName = target.FullPath,
                    WorkingDirectory = ctx.Root,
                    UseShellExecute = true,
                };
                Process.Start(psi);
                return Task.FromResult<object?>(new { Opened = true, Path = target.Display });
            });
    }
}
