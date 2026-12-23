using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using OmniBridge.Core.Protocol;

namespace OmniBridge.Core.Security;

public sealed class PermissionCategoryDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int DefaultLevel { get; set; } = 1;
    public bool DefaultEnabled { get; set; } = true;
}

public sealed class ToolDef
{
    public string Name { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "";
    public int Level { get; set; } = 1;
    public bool Destructive { get; set; }
    public string? DynamicLevel { get; set; }
    [JsonPropertyName("input_schema")] public JsonElement InputSchema { get; set; }
    [JsonPropertyName("output_schema")] public JsonElement OutputSchema { get; set; }
    [JsonPropertyName("examples")] public JsonElement Examples { get; set; }
}

internal sealed class CatalogFile
{
    public string ProtocolVersion { get; set; } = "1.0";
    public string Description { get; set; } = "";
    public List<PermissionCategoryDef> PermissionCategories { get; set; } = [];
    public List<ToolDef> Tools { get; set; } = [];
}

/// <summary>
/// The canonical 23-tool catalog, embedded from shared/protocol/tools.json at build time.
/// The device reports these tools (with live availability) in its device.hello message.
/// </summary>
public static class Catalog
{
    public static string ProtocolVersion { get; private set; } = "1.0";
    public static string Description { get; private set; } = "";
    public static IReadOnlyList<PermissionCategoryDef> Categories { get; private set; } = [];
    public static IReadOnlyList<ToolDef> Tools { get; private set; } = [];
    private static readonly Dictionary<string, ToolDef> ByName = new(StringComparer.Ordinal);

    static Catalog()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("OmniBridge.Core.tools.json")
            ?? throw new InvalidOperationException("Embedded tool catalog is missing from this build.");
        using var reader = new StreamReader(stream);
        var parsed = Json.Deserialize<CatalogFile>(reader.ReadToEnd()) ?? throw new InvalidOperationException("Tool catalog is not valid JSON.");
        ProtocolVersion = parsed.ProtocolVersion;
        Description = parsed.Description;
        Categories = parsed.PermissionCategories;
        Tools = parsed.Tools;
        foreach (var tool in Tools) ByName[tool.Name] = tool;
    }

    public static ToolDef? Find(string name) => ByName.TryGetValue(name, out var t) ? t : null;

    public static PermissionCategoryDef? Category(string id) => Categories.FirstOrDefault(c => c.Id == id);

    public static Dictionary<string, bool> DefaultPermissions()
    {
        var map = new Dictionary<string, bool>();
        foreach (var c in Categories) map[c.Id] = c.DefaultLevel < 3 && c.DefaultEnabled;
        return map;
    }
}
