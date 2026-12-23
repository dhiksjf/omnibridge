using System.Diagnostics;
using System.Text.Json;
using OmniBridge.Core.Protocol;

namespace OmniBridge.Tests;

/// <summary>Signals a test that cannot run in this environment (missing optional tool, etc.).</summary>
public sealed class SkipException(string reason) : Exception(reason);

/// <summary>Minimal dependency-free test harness so the suite runs offline with only the .NET SDK.</summary>
public static class T
{
    private static readonly List<(string Name, bool Ok, string? Error, long Ms)> Results = [];
    private static int _failed;
    private static int _skipped;

    public static void Run(string name, Action body)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            body();
            sw.Stop();
            Results.Add((name, true, null, sw.ElapsedMilliseconds));
            Console.WriteLine($"  PASS  {name} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (SkipException ex)
        {
            sw.Stop();
            _skipped++;
            Results.Add((name, true, "skip: " + ex.Message, sw.ElapsedMilliseconds));
            Console.WriteLine($"  SKIP  {name} ({ex.Message})");
        }
        catch (Exception ex)
        {
            sw.Stop();
            _failed++;
            Results.Add((name, false, ex.Message, sw.ElapsedMilliseconds));
            Console.WriteLine($"  FAIL  {name}: {ex.Message}");
        }
    }

    public static async Task RunAsync(string name, Func<Task> body)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await body();
            sw.Stop();
            Results.Add((name, true, null, sw.ElapsedMilliseconds));
            Console.WriteLine($"  PASS  {name} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (SkipException ex)
        {
            sw.Stop();
            _skipped++;
            Results.Add((name, true, "skip: " + ex.Message, sw.ElapsedMilliseconds));
            Console.WriteLine($"  SKIP  {name} ({ex.Message})");
        }
        catch (Exception ex)
        {
            sw.Stop();
            _failed++;
            Results.Add((name, false, ex.Message, sw.ElapsedMilliseconds));
            Console.WriteLine($"  FAIL  {name}: {ex.Message}");
        }
    }

    public static int Finish()
    {
        var passed = Results.Count(r => r.Ok && (r.Error == null || !r.Error.StartsWith("skip:", StringComparison.Ordinal)));
        Console.WriteLine();
        Console.WriteLine($"Total: {Results.Count}  passed: {passed}  failed: {_failed}  skipped: {_skipped}");
        return _failed == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- assertions

    public static void True(bool condition, string message)
    {
        if (!condition) throw new Exception("Assertion failed: " + message);
    }

    public static void False(bool condition, string message) => True(!condition, message);

    public static void Equal<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new Exception($"Assertion failed{(what.Length > 0 ? " (" + what + ")" : "")}: expected '{expected}', got '{actual}'");
        }
    }

    public static void NotNull(object? value, string what)
    {
        if (value == null) throw new Exception("Assertion failed: " + what + " was null");
    }

    public static void Null(object? value, string what)
    {
        if (value != null) throw new Exception("Assertion failed: " + what + " was not null");
    }

    public static void Contains(string needle, string? haystack, string what = "")
    {
        if (haystack == null || !haystack.Contains(needle, StringComparison.Ordinal))
        {
            throw new Exception($"Assertion failed{(what.Length > 0 ? " (" + what + ")" : "")}: expected to find '{needle}' in '{haystack}'");
        }
    }

    public static TException Throws<TException>(Action action, string what) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new Exception($"Assertion failed ({what}): expected {typeof(TException).Name}, got {ex.GetType().Name}: {ex.Message}");
        }
        throw new Exception($"Assertion failed ({what}): expected {typeof(TException).Name}, nothing was thrown");
    }

    public static async Task<TException> ThrowsAsync<TException>(Func<Task> action, string what) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new Exception($"Assertion failed ({what}): expected {typeof(TException).Name}, got {ex.GetType().Name}: {ex.Message}");
        }
        throw new Exception($"Assertion failed ({what}): expected {typeof(TException).Name}, nothing was thrown");
    }

    public static void WaitUntil(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return;
            Thread.Sleep(15);
        }
        throw new Exception($"Timed out after {timeoutMs} ms waiting for: {what}");
    }

    public static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return;
            await Task.Delay(15);
        }
        throw new Exception($"Timed out after {timeoutMs} ms waiting for: {what}");
    }

    // ---------------------------------------------------------------- helpers

    public static JsonElement Args(object value) => JsonSerializer.SerializeToElement(value);

    public static object? DictValue(Dictionary<string, object?> dict, string key) =>
        dict.TryGetValue(key, out var v) ? v : null;

    public static string? Str(Dictionary<string, object?> dict, string key) =>
        dict.TryGetValue(key, out var v) ? v as string : null;

    public static bool? Bool(Dictionary<string, object?> dict, string key) =>
        dict.TryGetValue(key, out var v) && v is bool b ? b : null;

    public static string? ErrorCode(Dictionary<string, object?> frame)
    {
        if (frame.TryGetValue("error", out var e) && e is Dictionary<string, object?> err) return err.GetValueOrDefault("code") as string;
        return null;
    }

    public static string TempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), "omb-tests", prefix + "-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }

    public static string Iso(DateTime utc) => Json.ToIso(utc);
}
