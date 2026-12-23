using OmniBridge.Core.Models;

namespace OmniBridge.Core.Security;

public sealed class ResolvedPath
{
    public string FullPath { get; init; } = "";
    public string Root { get; init; } = "";
    public bool InsideWorkspace { get; init; }
    public bool IsSensitive { get; init; }
    /// <summary>Relative path with '/' separators, or the absolute path when outside the workspace.</summary>
    public string Display { get; init; } = "";
}

/// <summary>
/// Workspace path guard: lexical normalisation, symlink/junction target resolution and
/// containment checks, plus the sensitive-file pattern list (credentials, keys, .env, ...).
/// </summary>
public static class PathGuard
{
    private static readonly string[] SensitiveExact = [".env", ".npmrc", ".netrc", ".pypirc", ".htpasswd", "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519"];
    private static readonly string[] SensitivePrefixes = [".env.", "credentials", "secrets", "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519"];
    private static readonly string[] SensitiveSuffixes = [".pem", ".key", ".pfx", ".p12", ".ppk", ".kdbx", ".jks", ".keystore"];

    /// <summary>True when any path segment looks like a credential/secret store.</summary>
    public static bool IsSensitivePath(string? fullPath)
    {
        if (string.IsNullOrEmpty(fullPath)) return false;
        var segments = fullPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in segments)
        {
            var seg = raw.Trim().ToLowerInvariant();
            if (seg.Length == 0 || seg == "." || seg == "..") continue;
            // Ignore a drive root like "c:"
            if (seg.Length == 2 && seg[1] == ':') continue;
            if (SensitiveExact.Contains(seg)) return true;
            foreach (var p in SensitivePrefixes) if (seg.StartsWith(p, StringComparison.Ordinal)) return true;
            foreach (var s in SensitiveSuffixes) if (seg.EndsWith(s, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static string NormalizeRoot(string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath)) return "";
        try
        {
            var full = Path.GetFullPath(workspacePath.Trim());
            return TrimTrailingSeparator(full);
        }
        catch
        {
            return "";
        }
    }

    private static string TrimTrailingSeparator(string path)
    {
        if (path.Length <= 3) return path; // "C:\" stays as-is
        return path.TrimEnd('\\', '/');
    }

    /// <summary>
    /// Resolve an AI-supplied path against the workspace root. Throws INVALID_PATH for
    /// malformed inputs. Paths outside the workspace are returned with InsideWorkspace=false
    /// (the caller decides to escalate to approval) - they are never silently clamped.
    /// </summary>
    public static ResolvedPath Resolve(string workspaceRoot, string? inputPath)
    {
        var root = NormalizeRoot(workspaceRoot);
        if (root.Length == 0) throw new OperationException("WORKSPACE_UNAVAILABLE", "No workspace folder is configured on the device.");
        var raw = (inputPath ?? "").Trim();
        if (raw.Length == 0) raw = ".";
        if (raw.IndexOf('\0') >= 0) throw new OperationException("INVALID_PATH", "Path contains a NUL character.");
        if (raw.Length > 1024) throw new OperationException("INVALID_PATH", "Path is too long.");

        string full;
        try
        {
            full = Path.IsPathRooted(raw) ? Path.GetFullPath(raw) : Path.GetFullPath(Path.Combine(root, raw));
        }
        catch (Exception ex)
        {
            throw new OperationException("INVALID_PATH", $"'{raw}' is not a valid path: {ex.Message}");
        }
        full = TrimTrailingSeparator(full);

        // Follow symlinks / junctions so a link inside the workspace cannot reach outside it.
        var effective = ResolveFinalTarget(full);
        var inside = IsInside(root, effective);
        var rel = inside ? Relative(root, effective) : effective;
        return new ResolvedPath
        {
            FullPath = effective,
            Root = root,
            InsideWorkspace = inside,
            IsSensitive = IsSensitivePath(effective) || IsSensitivePath(raw),
            Display = rel,
        };
    }

    /// <summary>Resolve the final target of an existing path, or of its nearest existing ancestor.</summary>
    private static string ResolveFinalTarget(string full)
    {
        try
        {
            var probe = full;
            var suffix = new Stack<string>();
            while (!string.IsNullOrEmpty(probe) && !File.Exists(probe) && !Directory.Exists(probe))
            {
                var parent = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(parent) || parent == probe) break;
                var name = Path.GetFileName(probe);
                if (!string.IsNullOrEmpty(name)) suffix.Push(name);
                probe = parent;
            }
            if (string.IsNullOrEmpty(probe) || (!File.Exists(probe) && !Directory.Exists(probe))) return full;
            FileSystemInfo info = Directory.Exists(probe) ? new DirectoryInfo(probe) : new FileInfo(probe);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            var effective = target != null ? TrimTrailingSeparator(Path.GetFullPath(target.FullName)) : probe;
            while (suffix.Count > 0) effective = Path.Combine(effective, suffix.Pop());
            return TrimTrailingSeparator(effective);
        }
        catch
        {
            return full;
        }
    }

    public static bool IsInside(string root, string fullPath)
    {
        var r = TrimTrailingSeparator(Path.GetFullPath(root));
        var f = TrimTrailingSeparator(Path.GetFullPath(fullPath));
        if (string.Equals(r, f, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = r.EndsWith('\\') || r.EndsWith('/') ? r : r + Path.DirectorySeparatorChar;
        return f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsRoot(string root, string fullPath)
    {
        var r = TrimTrailingSeparator(Path.GetFullPath(root));
        var f = TrimTrailingSeparator(Path.GetFullPath(fullPath));
        return string.Equals(r, f, StringComparison.OrdinalIgnoreCase);
    }

    public static string Relative(string root, string fullPath)
    {
        var r = TrimTrailingSeparator(Path.GetFullPath(root));
        var f = TrimTrailingSeparator(Path.GetFullPath(fullPath));
        if (string.Equals(r, f, StringComparison.OrdinalIgnoreCase)) return ".";
        if (!IsInside(r, f)) return f;
        var rel = Path.GetRelativePath(r, f);
        return rel.Replace('\\', '/');
    }
}
