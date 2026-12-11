using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DiamondApiManager.Domain.Diamonds;

namespace DiamondApiManager.Application.Mapping;

/// <summary>
/// Extension point for companies whose data needs more than field mapping.
/// Adapters are compiled C# classes registered in the DI container, selected by name
/// in a company's mapping. Configuration can only choose an adapter; it can never supply code.
/// </summary>
public interface IDiamondAdapter
{
    string Name { get; }
    string Description { get; }
    void AfterInbound(JsonNode source, Diamond diamond);
    void AfterOutbound(Diamond diamond, JsonObject destination);
}

/// <summary>
/// Handles companies that send measurements as one text like "6.45x6.48x3.99" or "6.45 - 6.48 x 3.99"
/// in a property named measurements/dims/measurement, and expects the same format back.
/// </summary>
public sealed partial class MeasurementTextAdapter : IDiamondAdapter
{
    public const string AdapterName = "MeasurementText";
    private static readonly string[] Candidates = ["measurements", "measurement", "dims", "dimensions", "meas"];

    public string Name => AdapterName;
    public string Description => "Splits a measurement text such as 6.45x6.48x3.99 into Length, Width and Depth (and joins it back on upload).";

    public void AfterInbound(JsonNode source, Diamond diamond)
    {
        if (diamond.Length.HasValue && diamond.Width.HasValue && diamond.Depth.HasValue) return;
        if (source is not JsonObject obj) return;
        foreach (var name in Candidates)
        {
            var node = JsonPath.Get(obj, name);
            if (node is not JsonValue) continue;
            if (TryParse(ValueConverter.ToText(node), out var l, out var w, out var d))
            {
                diamond.Length ??= l;
                diamond.Width ??= w;
                diamond.Depth ??= d;
                diamond.AdditionalAttributes.Remove(name);
                return;
            }
        }
    }

    public void AfterOutbound(Diamond diamond, JsonObject destination)
    {
        if (diamond.Length is { } l && diamond.Width is { } w && diamond.Depth is { } d && destination["measurements"] is null)
            destination["measurements"] = string.Create(CultureInfo.InvariantCulture, $"{l:0.00}x{w:0.00}x{d:0.00}");
    }

    public static bool TryParse(string? text, out decimal length, out decimal width, out decimal depth)
    {
        length = width = depth = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = Measurement().Match(text);
        if (!m.Success) return false;
        return decimal.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out length)
            && decimal.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out width)
            && decimal.TryParse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out depth);
    }

    [GeneratedRegex(@"^\s*(\d+(?:\.\d+)?)\s*[x\*×\-]\s*(\d+(?:\.\d+)?)\s*[x\*×]\s*(\d+(?:\.\d+)?)\s*(?:mm)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Measurement();
}
