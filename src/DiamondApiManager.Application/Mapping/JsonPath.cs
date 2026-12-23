using System.Text;
using System.Text.Json.Nodes;

namespace DiamondApiManager.Application.Mapping;

/// <summary>
/// Minimal, safe dotted path accessor for JSON: <c>a.b</c>, <c>items[0].price</c>, <c>['odd.name'].x</c>.
/// Paths are data, never code. An empty path means the node itself.
/// </summary>
public static class JsonPath
{
    public abstract record Segment;
    public sealed record PropertySegment(string Name) : Segment;
    public sealed record IndexSegment(int Index) : Segment;

    public static IReadOnlyList<Segment> Parse(string? path)
    {
        var result = new List<Segment>();
        if (string.IsNullOrWhiteSpace(path)) return result;
        var p = path.Trim();
        if (p.StartsWith("$.", StringComparison.Ordinal)) p = p[2..];
        else if (p == "$") return result;

        var i = 0;
        var sb = new StringBuilder();
        void Flush()
        {
            if (sb.Length > 0) { result.Add(new PropertySegment(sb.ToString())); sb.Clear(); }
        }
        while (i < p.Length)
        {
            var c = p[i];
            if (c == '.') { Flush(); i++; continue; }
            if (c == '[')
            {
                Flush();
                var end = p.IndexOf(']', i);
                if (end < 0) throw new FormatException($"Missing ']' in path '{path}'.");
                var inner = p[(i + 1)..end].Trim();
                if (inner.Length >= 2 && (inner[0] == '\'' || inner[0] == '"') && inner[^1] == inner[0])
                    result.Add(new PropertySegment(inner[1..^1]));
                else if (int.TryParse(inner, out var idx) && idx >= 0)
                    result.Add(new IndexSegment(idx));
                else
                    throw new FormatException($"Invalid index '[{inner}]' in path '{path}'. Use a number like [0] or a quoted name like ['name'].");
                i = end + 1;
                continue;
            }
            sb.Append(c);
            i++;
        }
        Flush();
        return result;
    }

    public static bool IsValid(string? path, out string? error)
    {
        try { Parse(path); error = null; return true; }
        catch (FormatException ex) { error = ex.Message; return false; }
    }

    /// <summary>Returns the node at the path, or null. Property names match case-insensitively as a fallback.</summary>
    public static JsonNode? Get(JsonNode? root, string? path) => Get(root, Parse(path));

    public static JsonNode? Get(JsonNode? root, IEnumerable<Segment> path)
    {
        var node = root;
        foreach (var seg in path)
        {
            if (node is null) return null;
            switch (seg)
            {
                case PropertySegment ps when node is JsonObject obj:
                    if (!obj.TryGetPropertyValue(ps.Name, out var child))
                    {
                        var match = obj.FirstOrDefault(kv => string.Equals(kv.Key, ps.Name, StringComparison.OrdinalIgnoreCase));
                        child = match.Key is null ? null : match.Value;
                    }
                    node = child;
                    break;
                case IndexSegment ix when node is JsonArray arr:
                    node = ix.Index < arr.Count ? arr[ix.Index] : null;
                    break;
                default:
                    return null;
            }
        }
        return node;
    }

    /// <summary>Sets a value, creating intermediate objects/arrays as needed.</summary>
    public static void Set(JsonObject root, string path, JsonNode? value)
    {
        var segments = Parse(path);
        if (segments.Count == 0) throw new ArgumentException("Path cannot be empty when writing a value.", nameof(path));
        JsonNode current = root;
        for (var s = 0; s < segments.Count; s++)
        {
            var last = s == segments.Count - 1;
            var seg = segments[s];
            var nextIsIndex = !last && segments[s + 1] is IndexSegment;
            switch (seg)
            {
                case PropertySegment ps:
                {
                    if (current is not JsonObject obj) throw new InvalidOperationException($"Cannot write '{path}': '{ps.Name}' is not inside an object.");
                    if (last) { obj[ps.Name] = value; return; }
                    var child = obj[ps.Name];
                    if (child is null || (nextIsIndex ? child is not JsonArray : child is not JsonObject))
                    {
                        child = nextIsIndex ? new JsonArray() : new JsonObject();
                        obj[ps.Name] = child;
                    }
                    current = child;
                    break;
                }
                case IndexSegment ix:
                {
                    if (current is not JsonArray arr) throw new InvalidOperationException($"Cannot write '{path}': index [{ix.Index}] is not inside an array.");
                    while (arr.Count <= ix.Index) arr.Add(null);
                    if (last) { arr[ix.Index] = value; return; }
                    var child = arr[ix.Index];
                    if (child is null || (nextIsIndex ? child is not JsonArray : child is not JsonObject))
                    {
                        child = nextIsIndex ? new JsonArray() : new JsonObject();
                        arr[ix.Index] = child;
                    }
                    current = child;
                    break;
                }
            }
        }
    }

    /// <summary>First property name of a path ("specs" for "specs.carat").</summary>
    public static string? RootProperty(string? path)
    {
        try { return Parse(path).FirstOrDefault() is PropertySegment ps ? ps.Name : null; }
        catch (FormatException) { return null; }
    }
}
