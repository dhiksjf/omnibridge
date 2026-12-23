using System.Text;
using System.Text.Json;
using OmniBridge.Core.Protocol;

namespace OmniBridge.Core.Security;

public sealed class AuditEntry
{
    public string Timestamp { get; init; } = "";
    public string Event { get; init; } = "";
    public JsonElement? Detail { get; init; }
}

/// <summary>Append-only local audit trail (JSON lines) on the device. Never contains secrets or file contents.</summary>
public sealed class AuditLog
{
    private readonly string _path;
    private readonly object _lock = new();
    private const long MaxBytes = 2 * 1024 * 1024;

    public string FilePath => _path;

    public AuditLog(string configDirectory)
    {
        Directory.CreateDirectory(configDirectory);
        _path = Path.Combine(configDirectory, "audit.log");
    }

    public void Write(string eventName, object? detail = null)
    {
        try
        {
            var entry = new Dictionary<string, object?>
            {
                ["ts"] = Json.NowIso(),
                ["event"] = eventName,
                ["detail"] = detail,
            };
            var line = Json.Serialize(entry) + "\n";
            lock (_lock)
            {
                File.AppendAllText(_path, line, Encoding.UTF8);
                TrimIfNeeded();
            }
        }
        catch
        {
            // Audit failures must never break the agent.
        }
    }

    private void TrimIfNeeded()
    {
        try
        {
            var info = new FileInfo(_path);
            if (info.Length <= MaxBytes) return;
            var lines = File.ReadAllLines(_path);
            var keep = lines.Length > 1500 ? lines[^1500..] : lines;
            File.WriteAllLines(_path, keep, Encoding.UTF8);
        }
        catch
        {
            // best effort
        }
    }

    public IReadOnlyList<AuditEntry> ReadRecent(int max = 200)
    {
        var result = new List<AuditEntry>();
        try
        {
            string[] lines;
            lock (_lock)
            {
                if (!File.Exists(_path)) return result;
                using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            }
            foreach (var line in lines.Reverse().Take(max))
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    JsonElement? detail = root.TryGetProperty("detail", out var d) ? d.Clone() : null;
                    result.Add(new AuditEntry
                    {
                        Timestamp = root.TryGetProperty("ts", out var ts) ? ts.GetString() ?? "" : "",
                        Event = root.TryGetProperty("event", out var ev) ? ev.GetString() ?? "" : "",
                        Detail = detail,
                    });
                }
                catch
                {
                    // skip unparsable lines
                }
            }
        }
        catch
        {
            // ignore read errors
        }
        return result;
    }
}
