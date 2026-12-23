using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OmniBridge.Core.Models;
using OmniBridge.Core.Protocol;
using OmniBridge.Core.Security;

namespace OmniBridge.Core.Communication;

/// <summary>REST client for the relay (device-scoped endpoints + public pairing endpoints).</summary>
public sealed class RelayApi
{
    public const string GitHubRepo = "dhiksjf/omnibridge";
    private readonly HttpClient _http;
    private string _baseUrl = "";

    public string BaseUrl => _baseUrl;

    public RelayApi(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("OmniBridge-Agent/1.0.0");
        }
    }

    public void SetBaseUrl(string httpBase) => _baseUrl = httpBase.TrimEnd('/');

    public async Task<HealthInfo> GetHealthAsync(CancellationToken ct = default)
    {
        using var doc = await SendAsync(HttpMethod.Get, "/health", null, null, ct).ConfigureAwait(false);
        return Json.Deserialize<HealthInfo>(doc.RootElement.GetRawText()) ?? new HealthInfo();
    }

    public async Task<RegisterResult> RegisterAsync(IdentityData identity, string name, string os, string agentVersion, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["device_id"] = identity.DeviceId,
            ["name"] = name,
            ["os"] = os,
            ["agent_version"] = agentVersion,
            ["enrollment_hash"] = CryptoUtil.EnrollmentHash(identity.LocalKey),
        };
        using var doc = await SendAsync(HttpMethod.Post, "/v1/devices/register", null, body, ct).ConfigureAwait(false);
        var result = Json.Deserialize<RegisterResult>(doc.RootElement.GetRawText()) ?? throw new RelayApiException(500, "INVALID_RESPONSE", "Relay returned an empty registration response.");
        if (string.IsNullOrEmpty(result.DeviceToken)) throw new RelayApiException(500, "INVALID_RESPONSE", "Relay did not return a device token.");
        return result;
    }

    public async Task<PairingCodeInfo> CreatePairingSessionAsync(string deviceToken, CancellationToken ct = default)
    {
        using var doc = await SendAsync(HttpMethod.Post, "/v1/pairing/sessions", deviceToken, new Dictionary<string, object?>(), ct).ConfigureAwait(false);
        var info = Json.Deserialize<PairingCodeInfo>(doc.RootElement.GetRawText()) ?? throw new RelayApiException(500, "INVALID_RESPONSE", "Relay returned an empty pairing response.");
        return info;
    }

    public async Task<RotateResult> RotateTokenAsync(string deviceToken, bool revokeSessions, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?> { ["revoke_sessions"] = revokeSessions };
        using var doc = await SendAsync(HttpMethod.Post, "/v1/devices/token/rotate", deviceToken, body, ct).ConfigureAwait(false);
        return Json.Deserialize<RotateResult>(doc.RootElement.GetRawText()) ?? throw new RelayApiException(500, "INVALID_RESPONSE", "Relay returned an empty rotation response.");
    }

    public async Task<RevokeResult> RevokeTokenAsync(string deviceToken, CancellationToken ct = default)
    {
        using var doc = await SendAsync(HttpMethod.Post, "/v1/devices/token/revoke", deviceToken, new Dictionary<string, object?>(), ct).ConfigureAwait(false);
        return Json.Deserialize<RevokeResult>(doc.RootElement.GetRawText()) ?? new RevokeResult { Revoked = true };
    }

    public async Task<RevokeSessionsResult> RevokeSessionsAsync(string deviceId, string deviceToken, string? sessionId = null, CancellationToken ct = default)
    {
        var body = sessionId != null
            ? new Dictionary<string, object?> { ["session_id"] = sessionId }
            : new Dictionary<string, object?> { ["all"] = true };
        using var doc = await SendAsync(HttpMethod.Post, $"/v1/devices/{Uri.EscapeDataString(deviceId)}/sessions/revoke", deviceToken, body, ct).ConfigureAwait(false);
        return Json.Deserialize<RevokeSessionsResult>(doc.RootElement.GetRawText()) ?? new RevokeSessionsResult();
    }

    public async Task<List<SessionSummary>> ListSessionsAsync(string deviceId, string deviceToken, CancellationToken ct = default)
    {
        using var doc = await SendAsync(HttpMethod.Get, $"/v1/devices/{Uri.EscapeDataString(deviceId)}/sessions", deviceToken, null, ct).ConfigureAwait(false);
        var result = Json.Deserialize<SessionListResult>(doc.RootElement.GetRawText()) ?? new SessionListResult();
        return result.Sessions ?? [];
    }

    /// <summary>Checks the public GitHub release feed for a newer agent version.</summary>
    public static async Task<UpdateInfo> CheckForUpdatesAsync(string currentVersion, CancellationToken ct = default)
    {
        var info = new UpdateInfo { CurrentVersion = currentVersion, LatestVersion = currentVersion };
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("OmniBridge-Agent/1.0.0");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var res = await http.GetAsync($"https://api.github.com/repos/{GitHubRepo}/releases/latest", ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                info.Error = $"GitHub returned HTTP {(int)res.StatusCode}.";
                return info;
            }
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "") : "";
            var latest = tag.TrimStart('v', 'V');
            info.LatestVersion = latest.Length > 0 ? latest : currentVersion;
            info.ReleaseUrl = root.TryGetProperty("html_url", out var h) ? (h.GetString() ?? "") : $"https://github.com/{GitHubRepo}/releases";
            info.Notes = root.TryGetProperty("body", out var b) ? b.GetString() : null;
            info.UpdateAvailable = CompareVersions(latest, currentVersion) > 0;
        }
        catch (Exception ex)
        {
            info.Error = ex.Message;
        }
        return info;
    }

    private static int CompareVersions(string a, string b)
    {
        static int[] Parse(string v) => v.Split('-', '+')[0].Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        var pa = Parse(a);
        var pb = Parse(b);
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var x = i < pa.Length ? pa[i] : 0;
            var y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, string? bearerToken, object? body, CancellationToken ct)
    {
        if (_baseUrl.Length == 0) throw new RelayApiException(0, "NO_RELAY_URL", "No relay URL is configured.");
        using var req = new HttpRequestMessage(method, _baseUrl + path);
        if (bearerToken != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        if (body != null)
        {
            req.Content = new StringContent(Json.Serialize(body), Encoding.UTF8, "application/json");
        }
        HttpResponseMessage res;
        try
        {
            res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new RelayApiException(0, "NETWORK_TIMEOUT", "The relay did not respond in time.");
        }
        catch (HttpRequestException ex)
        {
            throw new RelayApiException(0, "NETWORK_ERROR", $"Could not reach the relay at {_baseUrl}: {ex.Message}");
        }
        var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (res.IsSuccessStatusCode)
        {
            try
            {
                return JsonDocument.Parse(text.Length == 0 ? "{}" : text);
            }
            catch (JsonException)
            {
                throw new RelayApiException((int)res.StatusCode, "INVALID_RESPONSE", "The relay returned a response that was not valid JSON.");
            }
        }
        // Structured error envelope: { error: { code, message, details? }, request_id }
        var code = $"HTTP_{(int)res.StatusCode}";
        var message = $"Relay returned HTTP {(int)res.StatusCode}.";
        string? details = null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                if (err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString() ?? code;
                if (err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString() ?? message;
                if (err.TryGetProperty("details", out var d)) details = d.GetRawText();
            }
        }
        catch
        {
            // non-JSON error body (proxy, gateway); keep the generic message
        }
        throw new RelayApiException((int)res.StatusCode, code, message, details);
    }
}
