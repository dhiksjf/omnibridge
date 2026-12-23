using OmniBridge.Core.Models;
using OmniBridge.Core.Security;

namespace OmniBridge.Core.Operations;

public sealed record OperationProgress(int? Percent, string? Message, string? Stage = null);

/// <summary>A fully prepared operation: the exact action and how to run it once permitted.</summary>
public sealed class OperationPlan
{
    public required string Category { get; init; }
    public required int Level { get; init; }
    public required string What { get; init; }
    public required Func<CancellationToken, IProgress<OperationProgress>, Task<object?>> Execute { get; init; }
}

/// <summary>Result of policy evaluation for one incoming task.</summary>
public sealed class OperationEvaluation
{
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public object? ErrorDetails { get; init; }
    public OperationPlan? Plan { get; init; }
    public bool RequiresApproval { get; init; }
    public ApprovalInfo? Approval { get; init; }

    public bool IsError => ErrorCode != null;

    public static OperationEvaluation Fail(string code, string message, object? details = null) =>
        new() { ErrorCode = code, ErrorMessage = message, ErrorDetails = details };
}

/// <summary>Per-task context handed to operation builders.</summary>
public sealed class OpContext
{
    public required AppConfig Config { get; init; }
    public required string Root { get; init; }
    public required DeviceTask Task { get; init; }
}
