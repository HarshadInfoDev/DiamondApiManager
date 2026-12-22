using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using DiamondApiManager.Application.Abstractions;

namespace DiamondApiManager.Infrastructure.Files;

/// <summary>Excel (.xlsx via ClosedXML) and CSV (RFC 4180) reading/writing. All work runs off the UI thread.</summary>
public sealed class TableFileService : ITableFileService
{
    public const int MaxRows = 200_000;

    public bool IsSupported(string path) => Extension(path) is ".xlsx" or ".csv" or ".xlsm";

    public Task<TabularData> ReadAsync(string path, CancellationToken ct = default) => Task.Run(() =>
    {
        if (!File.Exists(path)) throw new FileNotFoundException("The file was not found.", path);
        return Extension(path) switch
        {
            ".csv" => ReadCsv(path, ct),
            ".xlsx" or ".xlsm" => ReadXlsx(path, ct),
            _ => throw new NotSupportedException("Only .xlsx and .csv files are supported.")
        };
    }, ct);

    public Task WriteAsync(string path, IReadOnlyList<TabularData> sheets, CancellationToken ct = default) => Task.Run(() =>
    {
        if (sheets.Count == 0) throw new ArgumentException("Nothing to write.", nameof(sheets));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        switch (Extension(path))
        {
            case ".csv": WriteCsv(tmp, sheets[0]); break;
            case ".xlsx": WriteXlsx(tmp, sheets, ct); break;
            default: throw new NotSupportedException("Only .xlsx and .csv files are supported.");
        }
        File.Move(tmp, path, overwrite: true);
    }, ct);

    // ------------------------------------------------------------------ Excel

    private static TabularData ReadXlsx(string path, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var wb = new XLWorkbook(stream);
        var ws = wb.Worksheets.FirstOrDefault(w => w.Visibility == XLWorksheetVisibility.Visible && w.LastRowUsed() is not null)
                 ?? wb.Worksheets.First();
        var table = new TabularData { Name = ws.Name };
        var used = ws.RangeUsed();
        if (used is null) return table;

        var firstRow = used.FirstRow().RowNumber();
        var lastRow = used.LastRow().RowNumber();
        var firstCol = used.FirstColumn().ColumnNumber();
        var lastCol = used.LastColumn().ColumnNumber();

        // Header = first row with any text.
        var headerRow = firstRow;
        while (headerRow <= lastRow && Enumerable.Range(firstCol, lastCol - firstCol + 1).All(c => string.IsNullOrWhiteSpace(CellText(ws.Cell(headerRow, c)))))
            headerRow++;
        if (headerRow > lastRow) return table;

        var cols = Enumerable.Range(firstCol, lastCol - firstCol + 1).ToList();
        table.Headers = cols.Select(c => CellText(ws.Cell(headerRow, c))?.Trim() ?? string.Empty).ToList();
        for (var i = 0; i < table.Headers.Count; i++)
            if (string.IsNullOrWhiteSpace(table.Headers[i])) table.Headers[i] = $"Column {i + 1}";

        for (var r = headerRow + 1; r <= lastRow; r++)
        {
            if (((r - headerRow) & 1023) == 0) ct.ThrowIfCancellationRequested();
            if (table.Rows.Count >= MaxRows) throw new InvalidOperationException($"The file has more than {MaxRows:N0} rows. Split it into smaller files.");
            table.Rows.Add(cols.Select(c => CellText(ws.Cell(r, c))).ToArray());
        }
        // Drop trailing empty rows.
        while (table.Rows.Count > 0 && table.Rows[^1].All(string.IsNullOrWhiteSpace)) table.Rows.RemoveAt(table.Rows.Count - 1);
        return table;
    }

    private static string? CellText(IXLCell cell)
    {
        var v = cell.Value;
        if (v.IsBlank) return null;
        if (v.IsNumber)
        {
            var n = v.GetNumber();
            return Math.Abs(n) < 7.9e27 ? ((decimal)n).ToString(CultureInfo.InvariantCulture) : n.ToString("R", CultureInfo.InvariantCulture);
        }
        if (v.IsBoolean) return v.GetBoolean() ? "true" : "false";
        if (v.IsDateTime) return v.GetDateTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (v.IsTimeSpan) return v.GetTimeSpan().ToString();
        if (v.IsError) return null;
        return v.GetText();
    }

    private static void WriteXlsx(string path, IReadOnlyList<TabularData> sheets, CancellationToken ct)
    {
        using var wb = new XLWorkbook();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in sheets)
        {
            var name = SafeSheetName(sheet.Name, names);
            var ws = wb.Worksheets.Add(name);
            for (var c = 0; c < sheet.Headers.Count; c++) ws.Cell(1, c + 1).SetValue(sheet.Headers[c]);
            if (sheet.Headers.Count > 0)
            {
                var header = ws.Range(1, 1, 1, sheet.Headers.Count);
                header.Style.Font.Bold = true;
                header.Style.Font.FontColor = XLColor.White;
                header.Style.Fill.BackgroundColor = XLColor.FromHtml("#1F3A5F");
            }

            for (var r = 0; r < sheet.Rows.Count; r++)
            {
                if ((r & 1023) == 0) ct.ThrowIfCancellationRequested();
                var row = sheet.Rows[r];
                for (var c = 0; c < row.Length; c++)
                {
                    var text = row[c];
                    if (string.IsNullOrEmpty(text)) continue;
                    var cell = ws.Cell(r + 2, c + 1);
                    if (sheet.NumericColumns.Contains(c) && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var num))
                        cell.SetValue((double)num);
                    else
                        cell.SetValue(text); // text cells: leading zeros, codes and certificate numbers preserved
                }
                if (sheet.Highlights.TryGetValue(r, out var hl) && hl != RowHighlight.None && sheet.Headers.Count > 0)
                    ws.Range(r + 2, 1, r + 2, Math.Max(1, sheet.Headers.Count)).Style.Fill.BackgroundColor = hl switch
                    {
                        RowHighlight.Success => XLColor.FromHtml("#E3F4E8"),
                        RowHighlight.Warning => XLColor.FromHtml("#FFF4D6"),
                        _ => XLColor.FromHtml("#FBE3E4")
                    };
            }

            if (sheet.Headers.Count > 0)
            {
                ws.SheetView.FreezeRows(1);
                if (sheet.Rows.Count > 0) ws.Range(1, 1, sheet.Rows.Count + 1, sheet.Headers.Count).SetAutoFilter();
                foreach (var c in sheet.NumericColumns) ws.Column(c + 1).Style.NumberFormat.Format = "#,##0.00##";
                ws.Columns(1, sheet.Headers.Count).AdjustToContents(1, Math.Min(sheet.Rows.Count + 1, 500));
                foreach (var col in ws.Columns(1, sheet.Headers.Count)) if (col.Width > 60) col.Width = 60;
            }
        }
        // Save through a stream: ClosedXML infers the format from the file name, and we write to a temp name first.
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        wb.SaveAs(fs);
    }

    private static string SafeSheetName(string? name, HashSet<string> used)
    {
        var n = new string((name ?? "Sheet").Where(ch => ch is not ('[' or ']' or ':' or '*' or '?' or '/' or '\\')).ToArray()).Trim();
        if (n.Length == 0) n = "Sheet";
        if (n.Length > 31) n = n[..31];
        var candidate = n;
        for (var i = 2; !used.Add(candidate); i++) candidate = n[..Math.Min(n.Length, 28)] + $" {i}";
        return candidate;
    }

    // ------------------------------------------------------------------ CSV

    private static TabularData ReadCsv(string path, CancellationToken ct)
    {
        string text;
        try { text = ReadText(path, new UTF8Encoding(false, throwOnInvalidBytes: true)); }
        catch (DecoderFallbackException) { text = ReadText(path, CodePagesEncodingProvider.Instance.GetEncoding(1252)!); } // Excel's plain "CSV" format
        var delimiter = DetectDelimiter(text);
        var records = ParseCsv(text, delimiter, ct);
        var table = new TabularData { Name = Path.GetFileNameWithoutExtension(path) };
        var start = records.FindIndex(r => r.Any(c => !string.IsNullOrWhiteSpace(c)));
        if (start < 0) return table;
        table.Headers = records[start].Select((h, i) => string.IsNullOrWhiteSpace(h) ? $"Column {i + 1}" : h.Trim()).ToList();
        foreach (var r in records.Skip(start + 1))
        {
            if (r.All(string.IsNullOrWhiteSpace)) continue;
            if (table.Rows.Count >= MaxRows) throw new InvalidOperationException($"The file has more than {MaxRows:N0} rows. Split it into smaller files.");
            var row = new string?[table.Headers.Count];
            for (var i = 0; i < row.Length && i < r.Count; i++) row[i] = string.IsNullOrEmpty(r[i]) ? null : r[i];
            table.Rows.Add(row);
        }
        return table;
    }

    private static string ReadText(string path, Encoding encoding)
    {
        using var reader = new StreamReader(path, encoding, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    internal static char DetectDelimiter(string text)
    {
        var firstLine = text.Split('\n', 2)[0];
        var candidates = new[] { ',', ';', '\t', '|' };
        return candidates.OrderByDescending(c => CountOutsideQuotes(firstLine, c)).First();
    }

    private static int CountOutsideQuotes(string line, char c)
    {
        var inQ = false;
        var n = 0;
        foreach (var ch in line)
        {
            if (ch == '"') inQ = !inQ;
            else if (ch == c && !inQ) n++;
        }
        return n;
    }

    internal static List<List<string>> ParseCsv(string text, char delimiter, CancellationToken ct = default)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else inQuotes = false;
                }
                else field.Append(ch);
                continue;
            }
            if (ch == '"' && field.Length == 0) inQuotes = true;
            else if (ch == delimiter) { row.Add(field.ToString()); field.Clear(); }
            else if (ch == '\r') { /* handled with \n */ }
            else if (ch == '\n') { row.Add(field.ToString()); field.Clear(); rows.Add(row); row = []; }
            else field.Append(ch);
        }
        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row); }
        return rows;
    }

    private static void WriteCsv(string path, TabularData sheet)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)); // BOM: Excel opens UTF-8 correctly
        w.Write(string.Join(",", sheet.Headers.Select(Escape)));
        w.Write("\r\n");
        foreach (var r in sheet.Rows)
        {
            w.Write(string.Join(",", Enumerable.Range(0, sheet.Headers.Count).Select(i => Escape(i < r.Length ? r[i] : null))));
            w.Write("\r\n");
        }
    }

    internal static string Escape(string? v)
    {
        if (string.IsNullOrEmpty(v)) return string.Empty;
        // Neutralise spreadsheet formula injection for text that starts with a formula character.
        if (v[0] is '=' or '+' or '@' or '-' or '\t' && v.Trim('-').Length > 0 && !decimal.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) v = "'" + v;
        return v.IndexOfAny([',', '"', '\n', '\r', ';']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    private static string Extension(string path) => Path.GetExtension(path).ToLowerInvariant();
}
