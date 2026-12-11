using System.Text;
using System.Text.Json;
using DiamondApiManager.Application.Common;

namespace DiamondApiManager.Infrastructure.Storage;

/// <summary>
/// Crash-safe file writes: data goes to a temp file which is flushed to disk and then swapped in,
/// keeping the previous version as <c>.bak</c>. Reads fall back to the <c>.bak</c> when the main file is corrupt.
/// </summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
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
            try
            {
                var value = JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonDefaults.Options);
                if (value is not null) return value;
                throw new JsonException("File was empty.");
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException or ArgumentException or InvalidOperationException)
            {
                var corrupt = $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Move(path, corrupt, overwrite: true); } catch (IOException) { /* keep going */ }
                recovered = $"'{Path.GetFileName(path)}' was damaged and has been set aside as '{Path.GetFileName(corrupt)}'.";
            }
        }

        var bak = path + ".bak";
        if (!File.Exists(bak)) return default;
        try
        {
            var value = JsonSerializer.Deserialize<T>(File.ReadAllText(bak), JsonDefaults.Options);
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
        catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException)
        {
            recovered = (recovered ?? "") + " The backup copy was also unreadable.";
        }
        return default;
    }
}
