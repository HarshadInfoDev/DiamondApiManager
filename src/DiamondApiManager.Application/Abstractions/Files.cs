namespace DiamondApiManager.Application.Abstractions;

public enum RowHighlight
{
    None,
    Success,
    Warning,
    Error
}

/// <summary>A simple sheet of text cells, used for Excel and CSV import/export.</summary>
public sealed class TabularData
{
    public string Name { get; set; } = "Sheet1";
    public List<string> Headers { get; set; } = [];
    public List<string?[]> Rows { get; set; } = [];
    /// <summary>Column indexes that hold numbers (written as numeric cells in Excel).</summary>
    public HashSet<int> NumericColumns { get; set; } = [];
    /// <summary>Row index → colour (0-based, data rows only).</summary>
    public Dictionary<int, RowHighlight> Highlights { get; set; } = [];

    public int ColumnIndex(string header) =>
        Headers.FindIndex(h => string.Equals(h.Trim(), header.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>Reads and writes .xlsx and .csv files.</summary>
public interface ITableFileService
{
    /// <summary>Reads the first worksheet (xlsx) or the file (csv). Header row is the first non-empty row.</summary>
    Task<TabularData> ReadAsync(string path, CancellationToken ct = default);
    /// <summary>Writes one or more sheets. CSV files receive only the first sheet.</summary>
    Task WriteAsync(string path, IReadOnlyList<TabularData> sheets, CancellationToken ct = default);
    bool IsSupported(string path);
}
