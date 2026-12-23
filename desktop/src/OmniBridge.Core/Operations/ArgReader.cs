using System.Text.Json;
using OmniBridge.Core.Models;

namespace OmniBridge.Core.Operations;

/// <summary>Strict reader for tool arguments. Unknown keys and wrong types raise INVALID_ARGUMENTS.</summary>
public readonly struct ArgReader
{
    private readonly JsonElement _obj;
    private readonly bool _hasObject;

    public ArgReader(JsonElement args)
    {
        if (args.ValueKind == JsonValueKind.Object)
        {
            _obj = args;
            _hasObject = true;
        }
        else
        {
            _obj = default;
            _hasObject = false;
        }
    }

    public void EnsureAllowed(params string[] names)
    {
        if (!_hasObject) return;
        foreach (var prop in _obj.EnumerateObject())
        {
            if (!names.Contains(prop.Name, StringComparer.Ordinal))
            {
                throw new OperationException("INVALID_ARGUMENTS", $"Unknown argument '{prop.Name}'. Allowed arguments: {(names.Length == 0 ? "(none)" : string.Join(", ", names))}.");
            }
        }
    }

    private JsonElement? Get(string name)
    {
        if (!_hasObject) return null;
        if (!_obj.TryGetProperty(name, out var v)) return null;
        return v.ValueKind == JsonValueKind.Null ? null : v;
    }

    public string? OptString(string name)
    {
        var v = Get(name);
        if (v == null) return null;
        if (v.Value.ValueKind != JsonValueKind.String)
        {
            throw new OperationException("INVALID_ARGUMENTS", $"Argument '{name}' must be a string.");
        }
        return v.Value.GetString();
    }

    public string ReqString(string name, int maxLength = 1_000_000)
    {
        var s = OptString(name);
        if (string.IsNullOrEmpty(s)) throw new OperationException("INVALID_ARGUMENTS", $"Argument '{name}' is required and must be a non-empty string.");
        if (s.Length > maxLength) throw new OperationException("INVALID_ARGUMENTS", $"Argument '{name}' exceeds the maximum length of {maxLength} characters.");
        return s;
    }

    public long OptInt(string name, long defaultValue, long min, long max)
    {
        var v = Get(name);
        if (v == null) return defaultValue;
        if (v.Value.ValueKind != JsonValueKind.Number)
        {
            throw new OperationException("INVALID_ARGUMENTS", $"Argument '{name}' must be an integer.");
        }
        long value;
        if (v.Value.TryGetInt64(out var l)) value = l;
        else if (v.Value.TryGetDouble(out var d) && Math.Abs(d % 1) < 1e-9 && d >= long.MinValue && d <= long.MaxValue) value = (long)d;
        else throw new OperationException("INVALID_ARGUMENTS", $"Argument '{name}' must be an integer.");
        if (value < min || value > max)
        {
            throw new OperationException("INVALID_ARGUMENTS", $"Argument '{name}' must be between {min} and {max}.");
        }
        return value;
    }

    public int? OptNullableInt(string name, int min, int max)
    {
        var v = Get(name);
        if (v == null) return null;
        return (int)OptInt(name, 0, min, max);
    }

    public bool OptBool(string name, bool defaultValue)
    {
        var v = Get(name);
        if (v == null) return defaultValue;
        if (v.Value.ValueKind == JsonValueKind.True) return true;
        if (v.Value.ValueKind == JsonValueKind.False) return false;
        throw new OperationException("INVALID_ARGUMENTS", $"Argument '{name}' must be a boolean.");
    }

    public List<string> OptStringArray(string name, int maxItems = 64)
    {
        var v = Get(name);
        if (v == null) return [];
        if (v.Value.ValueKind != JsonValueKind.Array)
        {
            throw new OperationException("INVALID_ARGUMENTS", $"Argument '{name}' must be an array of strings.");
        }
        var list = new List<string>();
        foreach (var item in v.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw new OperationException("INVALID_ARGUMENTS", $"Argument '{name}' must contain only strings.");
            if (list.Count >= maxItems) throw new OperationException("INVALID_ARGUMENTS", $"Argument '{name}' accepts at most {maxItems} items.");
            list.Add(item.GetString() ?? "");
        }
        return list;
    }
}
