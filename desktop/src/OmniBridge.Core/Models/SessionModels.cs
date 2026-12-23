namespace OmniBridge.Core.Models;

/// <summary>A paired AI client session as reported by the relay.</summary>
public sealed class SessionSummary
{
    public string SessionId { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string ClientName { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
    public string? LastUsedAt { get; set; }
    public string? RevokedAt { get; set; }
    public bool Active { get; set; }
}

public sealed class SessionListResult
{
    public List<SessionSummary> Sessions { get; set; } = [];
}

/// <summary>Pairing decision/result surfaced to the UI and audit log.</summary>
public sealed class PairingDecisionEvent
{
    public string ClaimId { get; init; } = "";
    public string ClientName { get; init; } = "";
    public bool? Approved { get; init; }
    public string? Status { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? SessionId { get; init; }
}
