using System.Text.Json;
using System.Text.Json.Serialization;

namespace OmniBridge.Core.Models;

public sealed class AppConfig
{
    public int SchemaVersion { get; set; } = 1;
    public string RelayUrl { get; set; } = "";
    public string DeviceName { get; set; } = Environment.MachineName;
    public string WorkspacePath { get; set; } = "";
    /// <summary>Category id -> enabled. Absent categories fall back to catalog defaults.</summary>
    public Dictionary<string, bool> Permissions { get; set; } = new();
    public bool StartWithWindows { get; set; }
    public bool MinimizeToTray { get; set; } = true;
}

public sealed class IdentityData
{
    public string DeviceId { get; set; } = "";
    /// <summary>256-bit local enrollment key (base64url). Never leaves the device; only its hash is sent.</summary>
    public string LocalKey { get; set; } = "";
    public string? DeviceToken { get; set; }
    public string? DeviceTokenIssuedAt { get; set; }
    public string? DeviceTokenRelay { get; set; }
    public string CreatedAt { get; set; } = "";
}

public sealed class DeviceTask
{
    public string TaskId { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string ClientName { get; set; } = "";
    public string Operation { get; set; } = "";
    public JsonElement Arguments { get; set; }
    public string? Workspace { get; set; }
    public long TimeoutMs { get; set; } = 120_000;
    public long TtlMs { get; set; } = 600_000;
    public string? Reason { get; set; }
    public string? ExpectedOutput { get; set; }
    public bool ApprovalRequired { get; set; }
    public string CreatedAt { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
}

public sealed class ApprovalInfo
{
    public bool Required { get; set; } = true;
    public string State { get; set; } = "pending";
    public int PermissionLevel { get; set; } = 2;
    public string? Category { get; set; }
    public string? What { get; set; }
    public string? Why { get; set; }
    public string[] Affected { get; set; } = [];
    public string? Consequences { get; set; }
    public bool? Reversible { get; set; }
    public string? RequestedAt { get; set; }
    public string? DecidedAt { get; set; }
    public string? Reason { get; set; }
}

public sealed class PairingRequestInfo
{
    public string ClaimId { get; set; } = "";
    public string ClientName { get; set; } = "";
    public string? RequestedAt { get; set; }
    public string? ExpiresAt { get; set; }
}

public sealed class PairingCodeInfo
{
    public string PairingId { get; set; } = "";
    public string Code { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
    public int TtlSeconds { get; set; } = 300;
}

public sealed class RegisterResult
{
    public string DeviceId { get; set; } = "";
    public string DeviceToken { get; set; } = "";
    public string RegisteredAt { get; set; } = "";
    public bool ReEnrolled { get; set; }
    public string[] RevokedSessionIds { get; set; } = [];
}

public sealed class RotateResult
{
    public string DeviceToken { get; set; } = "";
    public string RotatedAt { get; set; } = "";
    public string[] RevokedSessionIds { get; set; } = [];
}

public sealed class RevokeResult
{
    public bool Revoked { get; set; }
    public string[] RevokedSessionIds { get; set; } = [];
}

public sealed class RevokeSessionsResult
{
    public string[] RevokedSessionIds { get; set; } = [];
}

public sealed class HealthInfo
{
    public string Status { get; set; } = "";
    public string Service { get; set; } = "";
    public string Version { get; set; } = "";
    public string ProtocolVersion { get; set; } = "";
    public int DevicesRegistered { get; set; }
    public int DevicesOnline { get; set; }
}

public sealed class UpdateInfo
{
    public string CurrentVersion { get; set; } = "";
    public string LatestVersion { get; set; } = "";
    public bool UpdateAvailable { get; set; }
    public string ReleaseUrl { get; set; } = "";
    public string? Notes { get; set; }
    public string? Error { get; set; }
}

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Authenticating,
    Connected,
    Reconnecting,
}

public enum ApprovalOutcome
{
    Approved,
    Rejected,
    Cancelled,
}

public sealed class TaskApprovalRequest
{
    public required DeviceTask Task { get; init; }
    public required ApprovalInfo Approval { get; init; }
}

public enum AgentEventKind
{
    Info,
    ConnectionChanged,
    PairingCode,
    PairingRequest,
    PairingResult,
    TaskUpdated,
    ApprovalRequested,
    ApprovalResolved,
    SessionChanged,
    Audit,
    Error,
    IdentityChanged,
}

public sealed class AgentEvent
{
    public AgentEventKind Kind { get; init; }
    public string? Message { get; init; }
    public object? Data { get; init; }
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>Approval prompt plumbing between the task engine and the UI (GUI dialogs or headless stdin).</summary>
public interface IUserInteraction
{
    Task<ApprovalOutcome> RequestTaskApprovalAsync(TaskApprovalRequest request, CancellationToken ct);
    Task<bool> RequestPairingApprovalAsync(PairingRequestInfo request, CancellationToken ct);
}

/// <summary>Error raised by the relay REST API with the structured error code preserved.</summary>
public sealed class RelayApiException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public string? Details { get; }

    public RelayApiException(int statusCode, string code, string message, string? details = null) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
        Details = details;
    }
}

/// <summary>Structured tool failure that is forwarded verbatim to the AI as the task error.</summary>
public sealed class OperationException : Exception
{
    public string Code { get; }
    public object? Details { get; }

    public OperationException(string code, string message, object? details = null) : base(message)
    {
        Code = code;
        Details = details;
    }
}
