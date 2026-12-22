using System.Text;
using System.Text.Json;
using DiamondApiManager.Application.Common;

namespace DiamondApiManager.Infrastructure.Storage;

/// <summary>
/// Crash-safe file writes: data goes to a temp file which is flushed to disk and then swapped in,
/// keeping the previous version as <c>.bak</c>. Reads fall back to the <c>.bak</c> when the main file is corrupt.
/// A file that is only locked (antivirus, a sync tool, a second window) is retried and then reported; it is never
/// treated as damaged, because the .bak is older.
/// </summary>
public static class AtomicFile
{
    private static readonly int[] RetryDelaysMs = [50, 100, 200, 400, 800];

    /// <summary>Runs a file operation, retrying for about 1.5 seconds while the file is in use.</summary>
    internal static T WhenUnlocked<T>(string path, Func<T> operation)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return operation(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == RetryDelaysMs.Length) throw new FileInUseException(path, ex);
                Thread.Sleep(RetryDelaysMs[attempt]);
            }
        }
    }

    internal static void WhenUnlocked(string path, Action operation) =>
        WhenUnlocked(path, () => { operation(); return true; });

    public static void WriteAllText(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        WhenUnlocked(path, () => WriteOnce(path, content));
    }

    private static void WriteOnce(string path, string content)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536)) // one Flush(true) below makes it durable
        using (var writer = new StreamWriter(fs, new UTF8Encoding(false)))
        {
            writer.Write(content);
            writer.Flush();
            fs.Flush(true);
        }

        if (File.Exists(path))
        {
            var bak = path + ".bak";
            try
            {
                File.Replace(tmp, path, bak, ignoreMetadataErrors: true);
            }
            catch (PlatformNotSupportedException)
            {
                File.Copy(path, bak, overwrite: true);
                File.Move(tmp, path, overwrite: true);
            }
        }
        else
        {
            File.Move(tmp, path, overwrite: true);
        }
    }

    public static void WriteJson<T>(string path, T value) =>
        WriteAllText(path, JsonSerializer.Serialize(value, JsonDefaults.Options));

    /// <summary>
    /// Reads JSON. If the file is unreadable, it is renamed to *.corrupt-{timestamp} and the .bak copy is used.
    /// Returns default when neither exists. <paramref name="recovered"/> describes any recovery performed.
    /// </summary>
    public static T? ReadJson<T>(string path, out string? recovered)
    {
        recovered = null;
        if (File.Exists(path))
        {
            var text = WhenUnlocked(path, () => File.ReadAllText(path));
            try
            {
                var value = JsonSerializer.Deserialize<T>(text, JsonDefaults.Options);
                if (value is not null) return value;
                throw new JsonException("File was empty.");
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
            {
                var corrupt = $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Move(path, corrupt, overwrite: true); } catch (IOException) { /* keep going */ }
                recovered = $"'{Path.GetFileName(path)}' was damaged and has been set aside as '{Path.GetFileName(corrupt)}'.";
            }
        }

        var bak = path + ".bak";
        if (!File.Exists(bak)) return default;
        var bakText = WhenUnlocked(bak, () => File.ReadAllText(bak));
        try
        {
            var value = JsonSerializer.Deserialize<T>(bakText, JsonDefaults.Options);
            if (value is not null)
            {
                if (recovered is not null)
                {
                    recovered += " The previous saved version was restored.";
                    WriteJson(path, value);
                }
                return value;
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            recovered = (recovered ?? "") + " The backup copy was also unreadable.";
        }
        return default;
    }
}
