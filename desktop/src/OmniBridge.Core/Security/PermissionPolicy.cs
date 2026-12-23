using OmniBridge.Core.Models;

namespace OmniBridge.Core.Security;

public sealed class PolicyDecision
{
    public bool Allowed { get; init; }
    public int Level { get; init; }
    public string Category { get; init; } = "";
    public string? DenyCode { get; init; }
    public string? DenyMessage { get; init; }

    public static PolicyDecision Deny(string code, string message, string category = "") =>
        new() { Allowed = false, DenyCode = code, DenyMessage = message, Category = category };
}

/// <summary>
/// Local permission policy evaluated on the device for every incoming request.
/// - Level 3 categories (installation, system_config) are permanently restricted and cannot be enabled.
/// - Disabled categories refuse even level-1 operations.
/// - The tool's own level decides whether local approval is needed (level 2+ = approval).
/// </summary>
public static class PermissionPolicy
{
    public static PolicyDecision Check(string categoryId, int level, AppConfig config)
    {
        var category = Catalog.Category(categoryId);
        if (category == null)
        {
            return PolicyDecision.Deny("UNKNOWN_OPERATION", $"Unknown permission category '{categoryId}'.", categoryId);
        }
        if (category.DefaultLevel >= 3 || level >= 3)
        {
            return PolicyDecision.Deny(
                "RESTRICTED_OPERATION",
                $"'{category.Name}' is a restricted category on this device. Restricted operations are always refused for remote requests and cannot be enabled or approved remotely.",
                categoryId);
        }
        var enabled = config.Permissions.TryGetValue(categoryId, out var stored) ? stored : category.DefaultEnabled;
        if (!enabled)
        {
            return PolicyDecision.Deny(
                "PERMISSION_DENIED",
                $"The '{category.Name}' permission category is disabled in the OmniBridge desktop app on the device.",
                categoryId);
        }
        return new PolicyDecision { Allowed = true, Level = level, Category = categoryId };
    }

    /// <summary>Effective enabled state for a category (level-3 categories are always disabled).</summary>
    public static bool IsEnabled(AppConfig config, PermissionCategoryDef cat) =>
        cat.DefaultLevel < 3 && (config.Permissions.TryGetValue(cat.Id, out var stored) ? stored : cat.DefaultEnabled);

    /// <summary>Permissions map in the shape the relay stores/display: {category: {enabled, level}}.</summary>
    public static Dictionary<string, object> Snapshot(AppConfig config)
    {
        var map = new Dictionary<string, object>();
        foreach (var cat in Catalog.Categories)
        {
            map[cat.Id] = new Dictionary<string, object>
            {
                ["enabled"] = IsEnabled(config, cat),
                ["level"] = cat.DefaultLevel,
            };
        }
        return map;
    }
}
