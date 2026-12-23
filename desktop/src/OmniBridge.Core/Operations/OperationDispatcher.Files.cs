using System.Text;
using System.Text.RegularExpressions;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;
using OmniBridge.Core.Security;

namespace OmniBridge.Core.Operations;

public sealed partial class OperationDispatcher
{
    private const int MaxTextFileBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private static string Iso(DateTime utc) => Json.ToIso(utc);

    private static bool IsHidden(FileSystemInfo info)
    {
        if (info.Name.StartsWith('.')) return true;
        try
        {
            return (info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static IEnumerable<FileSystemInfo> SafeEnumerate(DirectoryInfo dir)
    {
        try
        {
            return dir.EnumerateFileSystemInfos().ToList();
        }
        catch
        {
            return [];
        }
    }

    private static bool LooksBinary(byte[] sample)
    {
        var n = Math.Min(sample.Length, 8192);
        for (var i = 0; i < n; i++)
        {
            if (sample[i] == 0) return true;
        }
        return false;
    }

    // ------------------------------------------------------------------- fs.list

    private OperationEvaluation EvalList(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path", "include_hidden");
        var target = PathGuard.Resolve(ctx.Root, args.OptString("path") ?? ".");
        var includeHidden = args.OptBool("include_hidden", false);
        if (target.IsSensitive) return Restricted($"'{target.Display}' matches a sensitive-file pattern and cannot be listed for remote clients.");
        if (!Directory.Exists(target.FullPath)) return OperationEvaluation.Fail("DIRECTORY_NOT_FOUND", $"Directory '{target.Display}' does not exist.");
        var what = $"List directory '{target.Display}'" + (includeHidden ? " including hidden entries" : "") + (target.InsideWorkspace ? "" : " (outside the workspace)");
        return Make(ctx, "file_read", OutsideLevel(target.InsideWorkspace, 1), what, [target.Display],
            "Reads directory entry names and metadata.", reversible: true, (ct, progress) =>
            {
                var entries = new List<object>();
                var truncated = false;
                var infos = SafeEnumerate(new DirectoryInfo(target.FullPath))
                    .Where(i => includeHidden || !IsHidden(i))
                    .OrderByDescending(i => i is DirectoryInfo)
                    .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                foreach (var info in infos)
                {
                    if (entries.Count >= 1000) { truncated = true; break; }
                    if (info is DirectoryInfo d)
                    {
                        entries.Add(new { Name = d.Name, Type = "directory", Size = 0L, ModifiedAt = Iso(d.LastWriteTimeUtc) });
                    }
                    else if (info is FileInfo f)
                    {
                        entries.Add(new { Name = f.Name, Type = "file", Size = SafeLength(f), ModifiedAt = Iso(f.LastWriteTimeUtc) });
                    }
                }
                return Task.FromResult<object?>(new { Path = target.Display, Entries = entries, EntryCount = entries.Count, Truncated = truncated });
            });
    }

    private static long SafeLength(FileInfo f)
    {
        try { return f.Length; } catch { return 0; }
    }

    // ------------------------------------------------------------------- fs.stat

    private OperationEvaluation EvalStat(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path");
        var target = PathGuard.Resolve(ctx.Root, args.ReqString("path", 1024));
        if (target.IsSensitive) return Restricted($"'{target.Display}' matches a sensitive-file pattern and is restricted.");
        var isFile = File.Exists(target.FullPath);
        var isDir = Directory.Exists(target.FullPath);
        if (!isFile && !isDir) return OperationEvaluation.Fail("PATH_NOT_FOUND", $"'{target.Display}' does not exist.");
        var what = $"Read metadata of '{target.Display}'" + (target.InsideWorkspace ? "" : " (outside the workspace)");
        return Make(ctx, "file_read", OutsideLevel(target.InsideWorkspace, 1), what, [target.Display],
            "Reads file metadata only.", reversible: true, (ct, progress) =>
            {
                if (isDir)
                {
                    var d = new DirectoryInfo(target.FullPath);
                    return Task.FromResult<object?>(new
                    {
                        Path = target.Display,
                        Type = "directory",
                        Size = 0L,
                        CreatedAt = Iso(d.CreationTimeUtc),
                        ModifiedAt = Iso(d.LastWriteTimeUtc),
                        Readonly = (d.Attributes & FileAttributes.ReadOnly) != 0,
                        InsideWorkspace = target.InsideWorkspace,
                    });
                }
                var f = new FileInfo(target.FullPath);
                return Task.FromResult<object?>(new
                {
                    Path = target.Display,
                    Type = "file",
                    Size = SafeLength(f),
                    CreatedAt = Iso(f.CreationTimeUtc),
                    ModifiedAt = Iso(f.LastWriteTimeUtc),
                    Readonly = f.IsReadOnly,
                    InsideWorkspace = target.InsideWorkspace,
                });
            });
    }

    // ------------------------------------------------------------------- fs.read

    private OperationEvaluation EvalRead(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path", "offset", "limit");
        var target = PathGuard.Resolve(ctx.Root, args.ReqString("path", 1024));
        var offset = args.OptInt("offset", 0, 0, long.MaxValue / 2);
        var limit = (int)args.OptInt("limit", 65_536, 1, 1_048_576);
        if (target.IsSensitive) return Restricted($"'{target.Display}' matches a sensitive-file pattern (credentials, keys, .env, ...) and can never be read by remote clients.");
        if (!File.Exists(target.FullPath)) return OperationEvaluation.Fail("FILE_NOT_FOUND", $"File '{target.Display}' does not exist.");
        var what = $"Read text file '{target.Display}' (offset {offset}, up to {limit} bytes)" + (target.InsideWorkspace ? "" : " (outside the workspace)");
        return Make(ctx, "file_read", OutsideLevel(target.InsideWorkspace, 1), what, [target.Display],
            "Reads file content.", reversible: true, (ct, progress) => Task.FromResult<object?>(ReadTextFile(target, offset, limit)));
    }

    private static object ReadTextFile(ResolvedPath target, long offset, int limit)
    {
        using var fs = new FileStream(target.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var size = fs.Length;
        var sampleLen = (int)Math.Min(8192, size);
        var sample = new byte[sampleLen];
        var read = fs.Read(sample, 0, sampleLen);
        if (LooksBinary(sample.AsSpan(0, read).ToArray()))
        {
            throw new OperationException("BINARY_FILE", $"'{target.Display}' looks like a binary file. fs.read only returns UTF-8 text.");
        }
        if (offset > size) offset = size;
        fs.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[Math.Min(limit, (int)Math.Min(int.MaxValue, Math.Max(0, size - offset)))];
        var total = 0;
        while (total < buffer.Length)
        {
            var n = fs.Read(buffer, total, buffer.Length - total);
            if (n <= 0) break;
            total += n;
        }
        var content = Encoding.UTF8.GetString(buffer, 0, total);
        return new
        {
            Path = target.Display,
            Size = size,
            Offset = offset,
            BytesRead = total,
            Content = content,
            Truncated = offset + total < size,
            Encoding = "utf-8",
        };
    }

    // ----------------------------------------------------------------- fs.search

    private OperationEvaluation EvalSearch(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("query", "path", "glob", "regex", "case_sensitive", "max_results");
        var query = args.ReqString("query", 500);
        var start = PathGuard.Resolve(ctx.Root, args.OptString("path") ?? ".");
        var glob = args.OptString("glob") ?? "*";
        var isRegex = args.OptBool("regex", false);
        var caseSensitive = args.OptBool("case_sensitive", false);
        var maxResults = (int)args.OptInt("max_results", 100, 1, 500);
        if (start.IsSensitive) return Restricted($"'{start.Display}' matches a sensitive-file pattern and cannot be searched.");
        if (!Directory.Exists(start.FullPath)) return OperationEvaluation.Fail("DIRECTORY_NOT_FOUND", $"Directory '{start.Display}' does not exist.");

        Regex pattern;
        try
        {
            var opts = RegexOptions.CultureInvariant;
            if (!caseSensitive) opts |= RegexOptions.IgnoreCase;
            pattern = new Regex(isRegex ? query : Regex.Escape(query), opts, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            throw new OperationException("INVALID_ARGUMENTS", $"Invalid regular expression: {ex.Message}");
        }
        var globRegex = GlobToRegex(glob);

        var what = $"Search {start.Display} for {(isRegex ? "regex" : "text")} \"{Short(query, 80)}\" (glob {glob}, max {maxResults} results)";
        return Make(ctx, "file_read", OutsideLevel(start.InsideWorkspace, 1), what, [start.Display],
            "Reads text files inside the workspace to find matches. Binary files, symlinks, sensitive files and heavy build folders are skipped.", reversible: true,
            (ct, progress) => Task.FromResult<object?>(SearchFiles(ctx.Root, start, pattern, globRegex, maxResults, ct, progress)));
    }

    private static Regex GlobToRegex(string glob)
    {
        var sb = new StringBuilder("^");
        foreach (var ch in (glob ?? "*").Trim())
        {
            switch (ch)
            {
                case '*': sb.Append(".*"); break;
                case '?': sb.Append('.'); break;
                default: sb.Append(Regex.Escape(ch.ToString())); break;
            }
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static readonly HashSet<string> SearchSkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "bin", "obj", "dist", "target", ".venv", "venv", "__pycache__", ".vs", ".idea", ".next", ".nuxt",
        "build", "out", ".cache", "packages", "vendor",
    };

    private static object SearchFiles(string root, ResolvedPath start, Regex pattern, Regex globRegex, int maxResults, CancellationToken ct, IProgress<OperationProgress> progress)
    {
        var matches = new List<object>();
        var filesScanned = 0;
        var truncated = false;
        var stack = new Stack<string>();
        stack.Push(start.FullPath);

        while (stack.Count > 0 && !truncated)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            DirectoryInfo d;
            try { d = new DirectoryInfo(dir); } catch { continue; }
            if (d.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            foreach (var info in SafeEnumerate(d))
            {
                ct.ThrowIfCancellationRequested();
                if (info is DirectoryInfo sub)
                {
                    if (SearchSkippedDirs.Contains(sub.Name)) continue;
                    if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (PathGuard.IsSensitivePath(sub.FullName)) continue;
                    stack.Push(sub.FullName);
                    continue;
                }
                if (info is not FileInfo file) continue;
                if (!globRegex.IsMatch(file.Name)) continue;
                if (PathGuard.IsSensitivePath(file.FullName)) continue;
                long length;
                try { length = file.Length; } catch { continue; }
                if (length == 0 || length > 2 * 1024 * 1024) continue;

                filesScanned++;
                if (filesScanned % 100 == 0) progress.Report(new OperationProgress(null, $"scanned {filesScanned} files", "search"));
                try
                {
                    using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var probe = new byte[(int)Math.Min(8192, length)];
                    var probeRead = fs.Read(probe, 0, probe.Length);
                    if (LooksBinary(probe)) continue;
                    fs.Seek(0, SeekOrigin.Begin);
                    using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    var lineNo = 0;
                    var rel = PathGuard.Relative(root, file.FullName);
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        var line = reader.ReadLine();
                        if (line == null) break;
                        lineNo++;
                        if (line.Length > 20_000) line = line[..20_000];
                        Match m;
                        try { m = pattern.Match(line); } catch (RegexMatchTimeoutException) { break; }
                        if (!m.Success) continue;
                        var text = line.Trim();
                        if (text.Length > 300) text = text[..300];
                        matches.Add(new { Path = rel, Line = lineNo, Column = m.Index + 1, Text = text });
                        if (matches.Count >= maxResults)
                        {
                            truncated = true;
                            break;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // unreadable or locked file: skip
                }
            }
        }
        return new { Matches = matches, MatchCount = matches.Count, FilesScanned = filesScanned, Truncated = truncated };
    }

    // ------------------------------------------------------------------ fs.write

    private OperationEvaluation EvalWrite(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path", "content", "create_parents");
        var target = PathGuard.Resolve(ctx.Root, args.ReqString("path", 1024));
        var content = args.OptString("content") ?? throw new OperationException("INVALID_ARGUMENTS", "Argument 'content' is required and must be a string.");
        if (content.Length > 4_000_000) throw new OperationException("INVALID_ARGUMENTS", "Argument 'content' exceeds 4,000,000 characters.");
        var createParents = args.OptBool("create_parents", true);
        if (target.IsSensitive) return Restricted($"'{target.Display}' matches a sensitive-file pattern (credentials, keys, .env, ...) and can never be written by remote clients.");
        if (Directory.Exists(target.FullPath)) return OperationEvaluation.Fail("IS_A_DIRECTORY", $"'{target.Display}' is a directory.");
        if (PathGuard.IsRoot(ctx.Root, target.FullPath)) return OperationEvaluation.Fail("IS_A_DIRECTORY", "Cannot write a file over the workspace root.");

        var exists = File.Exists(target.FullPath);
        var bytes = Utf8NoBom.GetByteCount(content);
        var category = exists ? "file_edit" : "file_create";
        var level = OutsideLevel(target.InsideWorkspace, exists ? 2 : 1);
        var what = exists
            ? $"Overwrite existing file '{target.Display}' with {bytes} bytes"
            : $"Create file '{target.Display}' ({bytes} bytes)";
        var consequences = exists
            ? "The current file content will be replaced completely."
            : (createParents ? "A new file (and missing parent folders) will be created." : "A new file will be created.");
        return Make(ctx, category, level, what, [target.Display], consequences, reversible: !exists, (ct, progress) =>
        {
            var parent = Path.GetDirectoryName(target.FullPath);
            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
            {
                if (!createParents) throw new OperationException("PARENT_NOT_FOUND", $"Parent directory of '{target.Display}' does not exist and create_parents is false.");
                Directory.CreateDirectory(parent);
            }
            var data = Utf8NoBom.GetBytes(content);
            File.WriteAllBytes(target.FullPath, data);
            return Task.FromResult<object?>(new
            {
                Path = target.Display,
                BytesWritten = data.Length,
                Created = !exists,
                InsideWorkspace = target.InsideWorkspace,
            });
        });
    }

    // ------------------------------------------------------------------- fs.edit

    private static int CountOccurrences(string text, string find)
    {
        var count = 0;
        var idx = 0;
        while (true)
        {
            var hit = text.IndexOf(find, idx, StringComparison.Ordinal);
            if (hit < 0) break;
            count++;
            idx = hit + find.Length;
            if (idx > text.Length) break;
        }
        return count;
    }

    private OperationEvaluation EvalEdit(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path", "find", "replace", "all");
        var target = PathGuard.Resolve(ctx.Root, args.ReqString("path", 1024));
        var find = args.ReqString("find", 100_000);
        var replace = args.OptString("replace") ?? throw new OperationException("INVALID_ARGUMENTS", "Argument 'replace' is required and must be a string.");
        if (replace.Length > 100_000) throw new OperationException("INVALID_ARGUMENTS", "Argument 'replace' is too long.");
        var all = args.OptBool("all", false);
        if (target.IsSensitive) return Restricted($"'{target.Display}' matches a sensitive-file pattern and cannot be edited by remote clients.");
        if (!File.Exists(target.FullPath)) return OperationEvaluation.Fail("FILE_NOT_FOUND", $"File '{target.Display}' does not exist.");
        if (new FileInfo(target.FullPath).Length > MaxTextFileBytes) return OperationEvaluation.Fail("FILE_TOO_LARGE", $"File '{target.Display}' is larger than 4 MB and cannot be edited with fs.edit.");

        string original;
        try { original = File.ReadAllText(target.FullPath); }
        catch (Exception ex) { return OperationEvaluation.Fail("FILE_READ_FAILED", $"Could not read '{target.Display}': {ex.Message}"); }
        var occurrences = CountOccurrences(original, find);
        if (occurrences == 0) return OperationEvaluation.Fail("FRAGMENT_NOT_FOUND", $"The text to replace was not found in '{target.Display}'.");
        if (occurrences > 1 && !all)
        {
            return OperationEvaluation.Fail("AMBIGUOUS_MATCH", $"The text to replace occurs {occurrences} times in '{target.Display}'. Provide more surrounding context or set all=true.", new { occurrences });
        }
        var planned = all ? occurrences : 1;
        var what = $"Edit '{target.Display}': replace {planned} occurrence(s) of \"{Short(find, 60)}\" with \"{Short(replace, 60)}\"";
        return Make(ctx, "file_edit", 2, what, [target.Display],
            "Modifies the file content in place. Use fs.read afterwards to verify the result.", reversible: false, (ct, progress) =>
            {
                var current = File.ReadAllText(target.FullPath);
                int replaced;
                string updated;
                if (all)
                {
                    replaced = CountOccurrences(current, find);
                    if (replaced == 0) throw new OperationException("FRAGMENT_NOT_FOUND", "The text to replace is no longer present in the file (it changed after approval).");
                    updated = current.Replace(find, replace, StringComparison.Ordinal);
                }
                else
                {
                    var first = current.IndexOf(find, StringComparison.Ordinal);
                    if (first < 0) throw new OperationException("FRAGMENT_NOT_FOUND", "The text to replace is no longer present in the file (it changed after approval).");
                    var second = current.IndexOf(find, first + find.Length, StringComparison.Ordinal);
                    if (second >= 0) throw new OperationException("AMBIGUOUS_MATCH", "The text to replace now occurs more than once in the file (it changed after approval).");
                    replaced = 1;
                    updated = string.Concat(current.AsSpan(0, first), replace, current.AsSpan(first + find.Length));
                }
                var data = Utf8NoBom.GetBytes(updated);
                File.WriteAllBytes(target.FullPath, data);
                return Task.FromResult<object?>(new { Path = target.Display, Replacements = replaced, BytesWritten = data.Length });
            });
    }

    // ------------------------------------------------------------------ fs.mkdir

    private OperationEvaluation EvalMkdir(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path");
        var target = PathGuard.Resolve(ctx.Root, args.ReqString("path", 1024));
        if (target.IsSensitive) return Restricted($"'{target.Display}' matches a sensitive-file pattern and cannot be created by remote clients.");
        if (File.Exists(target.FullPath)) return OperationEvaluation.Fail("ALREADY_EXISTS", $"A file named '{target.Display}' already exists.");
        var already = Directory.Exists(target.FullPath);
        var what = $"Create directory '{target.Display}'" + (target.InsideWorkspace ? "" : " (outside the workspace)");
        return Make(ctx, "file_create", OutsideLevel(target.InsideWorkspace, 1), what, [target.Display],
            "Creates the directory and any missing parents.", reversible: true, (ct, progress) =>
            {
                var existed = Directory.Exists(target.FullPath);
                Directory.CreateDirectory(target.FullPath);
                return Task.FromResult<object?>(new { Path = target.Display, Created = !existed });
            });
    }

    // ----------------------------------------------------------------- fs.rename

    private OperationEvaluation EvalRename(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path", "new_path");
        var src = PathGuard.Resolve(ctx.Root, args.ReqString("path", 1024));
        var dst = PathGuard.Resolve(ctx.Root, args.ReqString("new_path", 1024));
        if (src.IsSensitive || dst.IsSensitive) return Restricted("The source or destination matches a sensitive-file pattern and is restricted.");
        var isDir = Directory.Exists(src.FullPath);
        if (!isDir && !File.Exists(src.FullPath)) return OperationEvaluation.Fail("PATH_NOT_FOUND", $"'{src.Display}' does not exist.");
        if (string.Equals(src.FullPath, dst.FullPath, StringComparison.OrdinalIgnoreCase)) return OperationEvaluation.Fail("INVALID_ARGUMENTS", "Source and destination are the same path.");
        if (PathGuard.IsRoot(ctx.Root, src.FullPath)) return OperationEvaluation.Fail("WORKSPACE_ROOT_PROTECTED", "The workspace root cannot be renamed.");
        if (File.Exists(dst.FullPath) || Directory.Exists(dst.FullPath)) return OperationEvaluation.Fail("ALREADY_EXISTS", $"'{dst.Display}' already exists.");
        var level = OutsideLevel(src.InsideWorkspace && dst.InsideWorkspace, 2);
        var what = $"Rename {(isDir ? "directory" : "file")} '{src.Display}' to '{dst.Display}'";
        return Make(ctx, "file_edit", level, what, [src.Display, dst.Display], "Moves the item to a new name. The old path stops existing.", reversible: true, (ct, progress) =>
        {
            if (Directory.Exists(src.FullPath)) Directory.Move(src.FullPath, dst.FullPath);
            else File.Move(src.FullPath, dst.FullPath);
            return Task.FromResult<object?>(new { From = src.Display, To = dst.Display });
        });
    }

    // ------------------------------------------------------------------- fs.copy

    private OperationEvaluation EvalCopy(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path", "destination", "overwrite");
        var src = PathGuard.Resolve(ctx.Root, args.ReqString("path", 1024));
        var dst = PathGuard.Resolve(ctx.Root, args.ReqString("destination", 1024));
        var overwrite = args.OptBool("overwrite", false);
        if (src.IsSensitive || dst.IsSensitive) return Restricted("The source or destination matches a sensitive-file pattern and is restricted.");
        var isDir = Directory.Exists(src.FullPath);
        if (!isDir && !File.Exists(src.FullPath)) return OperationEvaluation.Fail("PATH_NOT_FOUND", $"'{src.Display}' does not exist.");
        if (string.Equals(src.FullPath, dst.FullPath, StringComparison.OrdinalIgnoreCase)) return OperationEvaluation.Fail("INVALID_ARGUMENTS", "Source and destination are the same path.");
        if (isDir && PathGuard.IsInside(src.FullPath, dst.FullPath)) return OperationEvaluation.Fail("INVALID_ARGUMENTS", "Cannot copy a directory into itself.");
        var dstExists = File.Exists(dst.FullPath) || Directory.Exists(dst.FullPath);
        if (dstExists && !overwrite) return OperationEvaluation.Fail("ALREADY_EXISTS", $"'{dst.Display}' already exists. Set overwrite=true to replace it.");
        var level = OutsideLevel(src.InsideWorkspace && dst.InsideWorkspace, 2);
        var what = $"Copy {(isDir ? "directory" : "file")} '{src.Display}' to '{dst.Display}'" + (dstExists ? " (overwriting the existing destination)" : "");
        return Make(ctx, "file_edit", level, what, [src.Display, dst.Display],
            dstExists ? "The existing destination will be replaced by the copy." : "Creates a copy; the source is unchanged.", reversible: true, (ct, progress) =>
            {
                var parent = Path.GetDirectoryName(dst.FullPath);
                if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) throw new OperationException("PARENT_NOT_FOUND", $"Parent directory of '{dst.Display}' does not exist.");
                return Task.FromResult<object?>(CopyItem(src, dst, overwrite, isDir, ct, progress));
            });
    }

    private static object CopyItem(ResolvedPath src, ResolvedPath dst, bool overwrite, bool isDir, CancellationToken ct, IProgress<OperationProgress> progress)
    {
        if (!isDir)
        {
            if (File.Exists(dst.FullPath) && !overwrite) throw new OperationException("ALREADY_EXISTS", $"'{dst.Display}' already exists.");
            File.Copy(src.FullPath, dst.FullPath, overwrite);
            return new { From = src.Display, To = dst.Display, Type = "file", BytesCopied = new FileInfo(dst.FullPath).Length };
        }
        if (File.Exists(dst.FullPath))
        {
            if (!overwrite) throw new OperationException("ALREADY_EXISTS", $"'{dst.Display}' already exists as a file.");
            File.Delete(dst.FullPath);
        }
        if (Directory.Exists(dst.FullPath) && overwrite)
        {
            Directory.Delete(dst.FullPath, recursive: true);
        }
        long bytes = 0;
        var files = 0;
        CopyDirectoryRecursive(src.FullPath, dst.FullPath, ref bytes, ref files, ct, progress);
        return new { From = src.Display, To = dst.Display, Type = "directory", BytesCopied = bytes };
    }

    private static void CopyDirectoryRecursive(string from, string to, ref long bytes, ref int files, CancellationToken ct, IProgress<OperationProgress> progress)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(to);
        foreach (var info in SafeEnumerate(new DirectoryInfo(from)))
        {
            ct.ThrowIfCancellationRequested();
            if (PathGuard.IsSensitivePath(info.FullName)) continue; // never copy credential stores
            if (info is DirectoryInfo d)
            {
                if ((d.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                CopyDirectoryRecursive(d.FullName, Path.Combine(to, d.Name), ref bytes, ref files, ct, progress);
            }
            else if (info is FileInfo f)
            {
                var destFile = Path.Combine(to, f.Name);
                File.Copy(f.FullName, destFile, overwrite: true);
                bytes += SafeLength(f);
                files++;
                if (files % 50 == 0) progress.Report(new OperationProgress(null, $"copied {files} files", "copy"));
            }
        }
    }

    // ------------------------------------------------------------------- fs.move

    private OperationEvaluation EvalMove(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path", "destination", "overwrite");
        var src = PathGuard.Resolve(ctx.Root, args.ReqString("path", 1024));
        var dst = PathGuard.Resolve(ctx.Root, args.ReqString("destination", 1024));
        var overwrite = args.OptBool("overwrite", false);
        if (src.IsSensitive || dst.IsSensitive) return Restricted("The source or destination matches a sensitive-file pattern and is restricted.");
        var isDir = Directory.Exists(src.FullPath);
        if (!isDir && !File.Exists(src.FullPath)) return OperationEvaluation.Fail("PATH_NOT_FOUND", $"'{src.Display}' does not exist.");
        if (string.Equals(src.FullPath, dst.FullPath, StringComparison.OrdinalIgnoreCase)) return OperationEvaluation.Fail("INVALID_ARGUMENTS", "Source and destination are the same path.");
        if (PathGuard.IsRoot(ctx.Root, src.FullPath)) return OperationEvaluation.Fail("WORKSPACE_ROOT_PROTECTED", "The workspace root cannot be moved.");
        if (isDir && PathGuard.IsInside(src.FullPath, dst.FullPath)) return OperationEvaluation.Fail("INVALID_ARGUMENTS", "Cannot move a directory into itself.");
        var dstExists = File.Exists(dst.FullPath) || Directory.Exists(dst.FullPath);
        if (dstExists && !overwrite) return OperationEvaluation.Fail("ALREADY_EXISTS", $"'{dst.Display}' already exists. Set overwrite=true to replace it.");
        var level = OutsideLevel(src.InsideWorkspace && dst.InsideWorkspace, 2);
        var what = $"Move {(isDir ? "directory" : "file")} '{src.Display}' to '{dst.Display}'" + (dstExists ? " (overwriting the existing destination)" : "");
        return Make(ctx, "file_edit", level, what, [src.Display, dst.Display],
            dstExists ? "The destination will be replaced and the source removed from its old location." : "The item moves; the old path stops existing.", reversible: true, (ct, progress) =>
            {
                var parent = Path.GetDirectoryName(dst.FullPath);
                if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) throw new OperationException("PARENT_NOT_FOUND", $"Parent directory of '{dst.Display}' does not exist.");
                if (dstExists)
                {
                    if (File.Exists(dst.FullPath)) File.Delete(dst.FullPath);
                    else Directory.Delete(dst.FullPath, recursive: true);
                }
                if (isDir) Directory.Move(src.FullPath, dst.FullPath);
                else File.Move(src.FullPath, dst.FullPath);
                return Task.FromResult<object?>(new { From = src.Display, To = dst.Display });
            });
    }

    // ----------------------------------------------------------------- fs.delete

    private OperationEvaluation EvalDelete(OpContext ctx, ArgReader args)
    {
        args.EnsureAllowed("path", "recursive");
        var target = PathGuard.Resolve(ctx.Root, args.ReqString("path", 1024));
        var recursive = args.OptBool("recursive", false);
        if (PathGuard.IsRoot(ctx.Root, target.FullPath)) return OperationEvaluation.Fail("WORKSPACE_ROOT_PROTECTED", "The workspace root itself cannot be deleted.");
        if (target.IsSensitive) return Restricted($"'{target.Display}' matches a sensitive-file pattern and cannot be deleted by remote clients.");
        var isDir = Directory.Exists(target.FullPath);
        var isFile = File.Exists(target.FullPath);
        if (!isDir && !isFile) return OperationEvaluation.Fail("PATH_NOT_FOUND", $"'{target.Display}' does not exist.");
        if (isDir && !recursive) return OperationEvaluation.Fail("DIRECTORY_REQUIRES_RECURSIVE", $"'{target.Display}' is a directory. Set recursive=true to delete it and its contents.");
        var what = isDir ? $"Delete directory '{target.Display}' and everything inside it" : $"Delete file '{target.Display}'";
        return Make(ctx, "file_delete", OutsideLevel(target.InsideWorkspace, 2), what, [target.Display],
            isDir ? "Permanently deletes the directory and all files inside it." : "Permanently deletes the file.", reversible: false, (ct, progress) =>
            {
                if (Directory.Exists(target.FullPath)) Directory.Delete(target.FullPath, recursive: true);
                else File.Delete(target.FullPath);
                return Task.FromResult<object?>(new { Path = target.Display, Deleted = true, Type = isDir ? "directory" : "file" });
            });
    }
}
