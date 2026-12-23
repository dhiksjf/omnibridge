using System.Text.Json;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;

namespace OmniBridge.Core.Security;

/// <summary>Loads/saves config.json (non-secret settings) with atomic writes.</summary>
public sealed class ConfigStore
{
    private readonly string _path;
    private readonly object _lock = new();
    public AppConfig Config { get; private set; }
    public string ConfigPath => _path;
    public string DirectoryPath { get; }

    public ConfigStore(string configDirectory)
    {
        DirectoryPath = configDirectory;
        _path = Path.Combine(configDirectory, "config.json");
        Config = new AppConfig();
        Load();
    }

    public void Load()
    {
        lock (_lock)
        {
            AppConfig cfg;
            try
            {
                cfg = File.Exists(_path)
                    ? Json.Deserialize<AppConfig>(File.ReadAllText(_path)) ?? new AppConfig()
                    : new AppConfig();
            }
            catch
            {
                cfg = new AppConfig();
            }
            Normalize(cfg);
            Config = cfg;
        }
    }

    public void Save()
    {
        lock (_lock)
        {
            Normalize(Config);
            Directory.CreateDirectory(DirectoryPath);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Config, Json.Indented));
            File.Move(tmp, _path, overwrite: true);
        }
    }

    public void Update(Action<AppConfig> mutate)
    {
        lock (_lock)
        {
            mutate(Config);
            Normalize(Config);
            Save();
        }
    }

    private static void Normalize(AppConfig cfg)
    {
        cfg.Permissions ??= new Dictionary<string, bool>();
        cfg.DeviceName = string.IsNullOrWhiteSpace(cfg.DeviceName) ? Environment.MachineName : cfg.DeviceName.Trim();
        if (cfg.DeviceName.Length > 64) cfg.DeviceName = cfg.DeviceName[..64];
        cfg.RelayUrl = (cfg.RelayUrl ?? "").Trim();
        cfg.WorkspacePath = (cfg.WorkspacePath ?? "").Trim();

        // Make sure every catalog category has a value, and level-3 categories can never be enabled.
        foreach (var cat in Catalog.Categories)
        {
            var enabled = cfg.Permissions.TryGetValue(cat.Id, out var stored) ? stored : cat.DefaultEnabled;
            cfg.Permissions[cat.Id] = cat.DefaultLevel >= 3 ? false : enabled;
        }
    }
}

/// <summary>Parsing/normalising relay URLs. Plain http is only allowed for loopback hosts.</summary>
public static class RelayUrl
{
    public static bool TryNormalize(string? input, out string httpBase, out string wsUrl, out string error)
    {
        httpBase = "";
        wsUrl = "";
        error = "";
        var raw = (input ?? "").Trim();
        if (raw.Length == 0)
        {
            error = "Enter the relay URL, for example https://omnibridge-relay-v1-e8cfab1d.cloud.mistral.run";
            return false;
        }
        if (!raw.Contains("://", StringComparison.Ordinal))
        {
            var isLocal = raw.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("127.0.0.1", StringComparison.Ordinal);
            raw = (isLocal ? "http://" : "https://") + raw;
        }
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            error = "That does not look like a valid URL.";
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            error = "Relay URL must use https:// (http:// is accepted only for localhost).";
            return false;
        }
        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
        {
            error = "Plain http:// is only allowed for localhost. Use an https:// relay URL.";
            return false;
        }
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            error = "Relay URL must not contain a query string or fragment.";
            return false;
        }
        var path = uri.AbsolutePath.TrimEnd('/');
        httpBase = $"{uri.Scheme}://{uri.Authority}{path}";
        wsUrl = (uri.Scheme == Uri.UriSchemeHttps ? "wss://" : "ws://") + uri.Authority + path + "/ws/device";
        return true;
    }

    public static string ResolveWsUrl(string httpBase)
    {
        var uri = new Uri(httpBase);
        var scheme = uri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        return $"{scheme}://{uri.Authority}{uri.AbsolutePath.TrimEnd('/')}/ws/device";
    }
}
