using System.Security.Cryptography;
using System.Text;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;

namespace OmniBridge.Core.Security;

public static class CryptoUtil
{
    /// <summary>base64url without padding - matches Node's Buffer.toString('base64url').</summary>
    public static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Sha256Hex(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static byte[] RandomBytes(int count) => RandomNumberGenerator.GetBytes(count);

    /// <summary>Same derivation as the relay: sha256("omnibridge-enrollment-v1:" + base64url(local_key)).</summary>
    public static string EnrollmentHash(string localKey) => Sha256Hex("omnibridge-enrollment-v1:" + localKey);

    public static string NewLocalKey() => Base64Url(RandomBytes(32));
}

/// <summary>
/// DPAPI-protected local identity: device_id + 256-bit enrollment key + relay-issued device token.
/// Stored as identity.bin inside the config directory. Nothing here is ever synced or exported.
/// </summary>
public sealed class IdentityStore
{
    private const string Entropy = "OmniBridge.Identity.v1";
    private readonly string _path;
    private readonly object _lock = new();
    private IdentityData? _data;

    public string FilePath => _path;
    public string DirectoryPath { get; }

    public IdentityStore(string configDirectory)
    {
        DirectoryPath = configDirectory;
        _path = Path.Combine(configDirectory, "identity.bin");
        Load();
    }

    public IdentityData? Current
    {
        get { lock (_lock) return _data; }
    }

    public bool HasIdentity => Current != null;

    public IdentityData LoadOrCreate()
    {
        lock (_lock)
        {
            if (_data != null) return _data;
            _data = NewIdentity();
            SaveLocked();
            return _data;
        }
    }

    /// <summary>Replace the local identity with a brand new one (new device_id and enrollment key).</summary>
    public IdentityData Reset()
    {
        lock (_lock)
        {
            _data = NewIdentity();
            SaveLocked();
            return _data;
        }
    }

    public void Update(Action<IdentityData> mutate)
    {
        lock (_lock)
        {
            var data = _data ?? throw new InvalidOperationException("No local identity exists yet.");
            mutate(data);
            SaveLocked();
        }
    }

    private static IdentityData NewIdentity() => new()
    {
        DeviceId = Guid.NewGuid().ToString("D"),
        LocalKey = CryptoUtil.NewLocalKey(),
        CreatedAt = Json.NowIso(),
    };

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var cipher = File.ReadAllBytes(_path);
            var plain = Dpapi.Unprotect(cipher, Entropy);
            var data = Json.Deserialize<IdentityData>(Encoding.UTF8.GetString(plain));
            if (data == null || !Guid.TryParse(data.DeviceId, out _) || string.IsNullOrEmpty(data.LocalKey))
            {
                Quarantine("invalid");
                return;
            }
            _data = data;
        }
        catch (Exception)
        {
            // DPAPI failure (copied from another user/machine) or corrupt file: keep a copy, start fresh.
            Quarantine("unreadable");
        }
    }

    private void Quarantine(string reason)
    {
        try
        {
            if (File.Exists(_path))
            {
                var backup = $"{_path}.{reason}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.bak";
                File.Move(_path, backup, overwrite: true);
            }
        }
        catch
        {
            // best effort
        }
        _data = null;
    }

    private void SaveLocked()
    {
        if (_data == null) return;
        System.IO.Directory.CreateDirectory(DirectoryPath);
        var plain = Encoding.UTF8.GetBytes(Json.Serialize(_data));
        var cipher = Dpapi.Protect(plain, Entropy);
        var tmp = _path + ".tmp";
        File.WriteAllBytes(tmp, cipher);
        File.Move(tmp, _path, overwrite: true);
    }
}
