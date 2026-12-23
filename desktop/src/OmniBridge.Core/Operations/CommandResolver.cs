using System.Text.RegularExpressions;

namespace OmniBridge.Core.Operations;

/// <summary>An executable ready to be launched directly (no shell). PrefixArgs holds shim-resolved script paths.</summary>
public sealed class ResolvedCommand
{
    public string FileName { get; init; } = "";
    public List<string> PrefixArgs { get; init; } = [];
    public string Source { get; init; } = "";
}

/// <summary>
/// Resolves a command name to a real executable, searching the working directory's
/// node_modules\.bin first and then PATH. Windows npm/npx/yarn/.bin shims are .cmd scripts
/// that normally require cmd.exe; instead of spawning a shell we parse the shim and run
/// node.exe with the JavaScript entry point it points at.
/// </summary>
public static class CommandResolver
{
    private static readonly Regex Dp0Js = new(@"dp0%?\\?([^""\r\n]+?\.(?:js|mjs|cjs))", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Dp0Any = new(@"%dp0%\\([^""\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static ResolvedCommand? Resolve(string exe, string cwd)
    {
        if (string.IsNullOrWhiteSpace(exe)) return null;
        var name = exe.Trim().Trim('"');

        // Explicit path (relative to cwd or absolute).
        if (name.IndexOfAny(['\\', '/']) >= 0 || Path.IsPathRooted(name))
        {
            string full;
            try
            {
                full = Path.GetFullPath(Path.IsPathRooted(name) ? name : Path.Combine(cwd, name));
            }
            catch
            {
                return null;
            }
            return TryCandidatePath(full, cwd);
        }

        foreach (var dir in SearchDirectories(cwd))
        {
            var hit = TryInDirectory(dir, name, cwd);
            if (hit != null) return hit;
        }
        return null;
    }

    private static IEnumerable<string> SearchDirectories(string cwd)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var localBin = Path.Combine(cwd, "node_modules", ".bin");
        if (seen.Add(localBin)) yield return localBin;
        var cwdNodeBin = Path.Combine(cwd, "node_modules", ".bin");
        _ = cwdNodeBin;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = entry.Trim().Trim('"');
            if (dir.Length == 0) continue;
            if (seen.Add(dir)) yield return dir;
        }
    }

    private static ResolvedCommand? TryInDirectory(string dir, string name, string cwd)
    {
        var hasExt = Path.HasExtension(name);
        var extensions = hasExt ? new[] { "" } : new[] { ".exe", ".com", ".cmd", ".bat" };
        foreach (var ext in extensions)
        {
            var candidate = Path.Combine(dir, name + ext);
            var resolved = TryCandidatePath(candidate, cwd);
            if (resolved != null) return resolved;
        }
        return null;
    }

    private static ResolvedCommand? TryCandidatePath(string path, string cwd)
    {
        try
        {
            if (File.Exists(path))
            {
                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is ".exe" or ".com") return new ResolvedCommand { FileName = path, Source = path };
                if (ext is ".cmd" or ".bat") return TryParseShim(path, cwd);
                if (ext.Length == 0)
                {
                    // Extensionless file: try appending PATHEXT-style extensions next to it.
                    foreach (var extra in new[] { ".exe", ".cmd", ".bat" })
                    {
                        var alt = path + extra;
                        if (!File.Exists(alt)) continue;
                        var r = TryCandidatePath(alt, cwd);
                        if (r != null) return r;
                    }
                }
                return null;
            }
            // Exact file without extension given: probe common extensions.
            if (Path.GetExtension(path).Length == 0)
            {
                foreach (var extra in new[] { ".exe", ".com", ".cmd", ".bat" })
                {
                    var alt = path + extra;
                    if (File.Exists(alt)) return TryCandidatePath(alt, cwd);
                }
            }
        }
        catch
        {
            // invalid path characters etc.
        }
        return null;
    }

    private static ResolvedCommand? TryParseShim(string shimPath, string cwd)
    {
        try
        {
            var text = File.ReadAllText(shimPath);
            var shimDir = Path.GetDirectoryName(shimPath) ?? cwd;
            string? script = null;

            // 1) Prefer explicit .js/.mjs/.cjs entry points referenced via %~dp0 / %dp0%.
            var jsMatches = Dp0Js.Matches(text);
            for (var i = jsMatches.Count - 1; i >= 0 && script == null; i--)
            {
                var rel = jsMatches[i].Groups[1].Value.Trim().TrimStart('\\', '/');
                var candidate = SafeCombine(shimDir, rel);
                if (candidate != null && File.Exists(candidate)) script = candidate;
            }
            // 2) Otherwise take the last "%dp0%\..." path (covers extensionless bin shims like tsc).
            if (script == null)
            {
                var anyMatches = Dp0Any.Matches(text);
                for (var i = anyMatches.Count - 1; i >= 0 && script == null; i--)
                {
                    var rel = anyMatches[i].Groups[1].Value.Trim();
                    var candidate = SafeCombine(shimDir, rel);
                    if (candidate != null && File.Exists(candidate)) script = candidate;
                }
            }
            if (script == null) return null;

            var node = FindNode(shimDir);
            if (node == null) return null;
            return new ResolvedCommand
            {
                FileName = node,
                PrefixArgs = [script],
                Source = shimPath,
            };
        }
        catch
        {
            return null;
        }
    }

    private static string? SafeCombine(string baseDir, string relative)
    {
        try
        {
            var combined = Path.GetFullPath(Path.Combine(baseDir, relative.Replace('/', '\\')));
            return combined;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindNode(string shimDir)
    {
        // node.exe next to the shim (official Node installer layout: npm.cmd + node.exe)
        var local = Path.Combine(shimDir, "node.exe");
        if (File.Exists(local)) return local;
        var parent = Path.GetDirectoryName(shimDir);
        if (!string.IsNullOrEmpty(parent))
        {
            var up = Path.Combine(parent, "node.exe");
            if (File.Exists(up)) return up;
        }
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = entry.Trim().Trim('"');
            if (dir.Length == 0) continue;
            var candidate = Path.Combine(dir, "node.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
