using DiamondApiManager.Application.Abstractions;

namespace DiamondApiManager.Infrastructure.Storage;

/// <summary>
/// %LOCALAPPDATA%\DiamondApiManager\Data\… by default. The environment variable
/// DIAMONDAPIMANAGER_DATA overrides the root (used by automated tests to isolate data).
/// </summary>
public sealed class AppPaths : IAppPaths
{
    public const string DataRootVariable = "DIAMONDAPIMANAGER_DATA";

    public AppPaths(string? dataRoot = null)
    {
        DataRoot = dataRoot
                   ?? NullIfEmpty(Environment.GetEnvironmentVariable(DataRootVariable))
                   ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiamondApiManager", "Data");
    }

    public string DataRoot { get; }
    public string CompaniesDir => Path.Combine(DataRoot, "Companies");
    public string SettingsDir => Path.Combine(DataRoot, "Settings");
    public string HistoryDir => Path.Combine(DataRoot, "History");
    public string UploadsDir => Path.Combine(HistoryDir, "Uploads");
    public string LogsDir => Path.Combine(DataRoot, "Logs");
    public string TemplatesDir => Path.Combine(DataRoot, "Templates");
    public string ExportsDir => Path.Combine(DataRoot, "Exports");
    public string BackupsDir => Path.Combine(DataRoot, "Backups");

    public void EnsureCreated()
    {
        foreach (var d in new[] { DataRoot, CompaniesDir, SettingsDir, HistoryDir, UploadsDir, LogsDir, TemplatesDir, ExportsDir, BackupsDir })
            Directory.CreateDirectory(d);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
