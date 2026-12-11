using System.Globalization;
using System.Text.Json.Nodes;

namespace DiamondApiManager.MockServer;

/// <summary>Deterministic fake inventory (same data on every run).</summary>
public static class MockInventory
{
    private static readonly string[] ShapeCodes = ["RD", "PR", "OV", "EM", "CU", "PS"];
    private static readonly string[] ShapeNames = ["Round", "Princess", "Oval", "Emerald", "Cushion", "Pear"];
    private static readonly string[] Colors = ["D", "E", "F", "G", "H", "I", "J", "K"];
    private static readonly string[] Clarities = ["FL", "IF", "VVS1", "VVS2", "VS1", "VS2", "SI1", "SI2"];
    private static readonly string[] GradeCodes = ["EX", "VG", "G"];
    private static readonly string[] GradeNames = ["Excellent", "Very Good", "Good"];
    private static readonly string[] FluorCodes = ["NON", "FNT", "MED", "STG"];
    private static readonly string[] FluorNames = ["None", "Faint", "Medium", "Strong"];
    private static readonly string[] Labs = ["GIA", "IGI", "HRD"];
    private static readonly string[] Statuses = ["Available", "Available", "Available", "On Hold"];

    public static IReadOnlyList<JsonObject> CompanyA(int count)
    {
        var rnd = new Random(42);
        var list = new List<JsonObject>(count);
        for (var i = 0; i < count; i++)
        {
            var carat = Math.Round(0.30m + (decimal)rnd.NextDouble() * 4.2m, 2);
            var len = Math.Round(4.2m + carat * 1.6m, 2);
            list.Add(new JsonObject
            {
                ["stock_no"] = $"A{1001 + i}",
                ["carat"] = carat,
                ["shape"] = ShapeCodes[rnd.Next(ShapeCodes.Length)],
                ["color"] = Colors[rnd.Next(Colors.Length)],
                ["clarity"] = Clarities[rnd.Next(Clarities.Length)],
                ["cut"] = GradeCodes[rnd.Next(GradeCodes.Length)],
                ["polish"] = GradeCodes[rnd.Next(GradeCodes.Length)],
                ["symmetry"] = GradeCodes[rnd.Next(GradeCodes.Length)],
                ["fluorescence"] = FluorCodes[rnd.Next(FluorCodes.Length)],
                ["lab"] = Labs[rnd.Next(Labs.Length)],
                ["certificate_no"] = (2_100_000_000L + rnd.Next(0, 99_999_999)).ToString(CultureInfo.InvariantCulture),
                ["measurements"] = new JsonObject
                {
                    ["length"] = len,
                    ["width"] = Math.Round(len * (0.98m + (decimal)rnd.NextDouble() * 0.03m), 2),
                    ["depth"] = Math.Round(len * 0.61m, 2)
                },
                ["table"] = Math.Round(54m + (decimal)rnd.NextDouble() * 8m, 1),
                ["depth_pct"] = Math.Round(59m + (decimal)rnd.NextDouble() * 5m, 1),
                ["price"] = Math.Round(900m + carat * carat * (1800m + (decimal)rnd.NextDouble() * 2500m), 2),
                ["currency"] = "USD",
                ["status"] = Statuses[rnd.Next(Statuses.Length)]
            });
        }
        return list;
    }

    public static IReadOnlyList<JsonObject> CompanyB(int count)
    {
        var rnd = new Random(7);
        var list = new List<JsonObject>(count);
        for (var i = 0; i < count; i++)
        {
            var carat = Math.Round(0.25m + (decimal)rnd.NextDouble() * 3.5m, 2);
            var len = Math.Round(4.0m + carat * 1.7m, 2);
            var price = Math.Round(800m + carat * carat * (1500m + (decimal)rnd.NextDouble() * 2200m), 2);
            var shape = rnd.Next(ShapeNames.Length);
            list.Add(new JsonObject
            {
                ["diamond_code"] = $"SD-{i + 1:D4}",
                ["weight"] = carat.ToString("0.00", CultureInfo.InvariantCulture),
                ["specs"] = new JsonObject
                {
                    ["shape"] = ShapeNames[shape],
                    ["colour"] = Colors[rnd.Next(Colors.Length)],
                    ["purity"] = Clarities[rnd.Next(Clarities.Length)],
                    ["cut_grade"] = GradeNames[rnd.Next(GradeNames.Length)],
                    ["pol"] = GradeCodes[rnd.Next(GradeCodes.Length)],
                    ["sym"] = GradeCodes[rnd.Next(GradeCodes.Length)],
                    ["fluo"] = FluorNames[rnd.Next(FluorNames.Length)]
                },
                ["certificate"] = new JsonObject
                {
                    ["lab"] = Labs[rnd.Next(Labs.Length)],
                    ["number"] = "LG" + rnd.Next(100_000_000, 999_999_999).ToString(CultureInfo.InvariantCulture)
                },
                ["dims"] = string.Create(CultureInfo.InvariantCulture, $"{len:0.00}x{len * 0.99m:0.00}x{len * 0.62m:0.00}"),
                ["table_pct"] = Math.Round(55m + (decimal)rnd.NextDouble() * 6m, 0).ToString(CultureInfo.InvariantCulture),
                ["depth_pct"] = Math.Round(60m + (decimal)rnd.NextDouble() * 3m, 1).ToString(CultureInfo.InvariantCulture),
                ["asking_price"] = new JsonObject
                {
                    ["amount"] = price.ToString("#,##0.00", CultureInfo.InvariantCulture),
                    ["currency"] = "USD"
                },
                ["available"] = rnd.Next(5) != 0
            });
        }
        return list;
    }
}
