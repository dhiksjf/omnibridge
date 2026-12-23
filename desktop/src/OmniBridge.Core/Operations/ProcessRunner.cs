using System.Diagnostics;
using System.Text;
using OmniBridge.Core.Models;

namespace OmniBridge.Core.Operations;

public sealed class ProcessRunResult
{
    public int ExitCode { get; init; }
    public string StdOut { get; init; } = "";
    public string StdErr { get; init; } = "";
    public bool TimedOut { get; init; }
    public bool Truncated { get; init; }
    public long DurationMs { get; init; }
}

/// <summary>
/// Runs a resolved executable directly (UseShellExecute=false, no shell), with:
/// - argument list (no quoting/escaping through a shell)
/// - stdout/stderr captured with a byte cap
/// - stdin closed so interactive prompts get EOF instead of hanging
/// - process-tree kill on cancellation or timeout
/// </summary>
public static class ProcessRunner
{
    public static async Task<ProcessRunResult> RunAsync(
        ResolvedCommand command,
        IReadOnlyList<string> args,
        string cwd,
        int timeoutMs,
        int maxOutputBytes,
        CancellationToken ct,
        Action<string>? onOutputLine = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = command.FileName,
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var prefix in command.PrefixArgs) psi.ArgumentList.Add(prefix);
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        // Make CLI tools non-interactive where they honour these variables.
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["CI"] = "1";

        var sw = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        if (!process.Start()) throw new OperationException("COMMAND_START_FAILED", $"Could not start '{command.FileName}'.");
        try { process.StandardInput.Close(); } catch { /* ignore */ }

        var stdout = new CappedBuffer(maxOutputBytes, onOutputLine);
        var stderr = new CappedBuffer(maxOutputBytes, null);
        var outTask = PumpAsync(process.StandardOutput, stdout, ct);
        var errTask = PumpAsync(process.StandardError, stderr, ct);

        var timedOut = false;
        var cancelled = false;
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeoutCts.CancelAfter(timeoutMs > 0 ? timeoutMs : Timeout.Infinite);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) cancelled = true;
                else timedOut = true;
                TryKillTree(process);
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { /* ignore */ }
            }
        }

        // Let the pumps drain; leftover grandchildren holding the pipe must not hang us.
        try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { /* ignore */ }

        sw.Stop();
        if (cancelled) throw new OperationCanceledException("Command cancelled.", ct);

        var exitCode = -1;
        if (!timedOut)
        {
            try { exitCode = process.ExitCode; } catch { /* ignore */ }
        }
        return new ProcessRunResult
        {
            ExitCode = timedOut ? -1 : exitCode,
            StdOut = stdout.ToString(),
            StdErr = stderr.ToString(),
            TimedOut = timedOut,
            Truncated = stdout.Truncated || stderr.Truncated,
            DurationMs = sw.ElapsedMilliseconds,
        };
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // already gone
        }
    }

    private static async Task PumpAsync(StreamReader reader, CappedBuffer buffer, CancellationToken ct)
    {
        var chunk = new char[4096];
        try
        {
            while (true)
            {
                var n = await reader.ReadAsync(chunk.AsMemory(0, chunk.Length), ct).ConfigureAwait(false);
                if (n <= 0) break;
                buffer.Append(chunk, 0, n);
            }
        }
        catch (OperationCanceledException)
        {
            // cancelled: stop reading
        }
        catch
        {
            // stream closed
        }
    }

    private sealed class CappedBuffer
    {
        private readonly int _maxBytes;
        private readonly StringBuilder _sb = new();
        private readonly object _lock = new();
        private readonly Action<string>? _onLine;
        private readonly StringBuilder _line = new();
        private int _bytes;

        public bool Truncated { get; private set; }

        public CappedBuffer(int maxBytes, Action<string>? onLine)
        {
            _maxBytes = Math.Max(1024, maxBytes);
            _onLine = onLine;
        }

        public void Append(char[] chars, int offset, int count)
        {
            var text = new string(chars, offset, count);
            lock (_lock)
            {
                if (_bytes < _maxBytes)
                {
                    var remaining = _maxBytes - _bytes;
                    var slice = Encoding.UTF8.GetByteCount(text) <= remaining ? text : text[..Math.Min(text.Length, remaining)];
                    _sb.Append(slice);
                    _bytes += Encoding.UTF8.GetByteCount(slice);
                    if (slice.Length < text.Length) Truncated = true;
                }
                else
                {
                    Truncated = true;
                }
                if (_onLine != null)
                {
                    foreach (var ch in text)
                    {
                        if (ch == '\n')
                        {
                            var line = _line.ToString().TrimEnd('\r');
                            _line.Clear();
                            if (line.Length > 0)
                            {
                                try { _onLine(line.Length > 400 ? line[..400] : line); } catch { /* ignore */ }
                            }
                        }
                        else if (_line.Length < 600)
                        {
                            _line.Append(ch);
                        }
                    }
                }
            }
        }

        public override string ToString()
        {
            lock (_lock) return _sb.ToString();
        }
    }
}
