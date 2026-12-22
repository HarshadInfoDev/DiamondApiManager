using System.Text.Json;
using DiamondApiManager.Application.Common;

namespace DiamondApiManager.Infrastructure.Storage;

/// <summary>
/// Replaces several data files as one unit. New files are prepared in Data\.restore\new, replaced ones are kept in
/// Data\.restore\old, and a journal lists the affected files. Until <see cref="Commit"/> everything can be put back,
/// also after a crash (see <see cref="RecoverInterrupted"/>, called at every start).
/// </summary>
internal sealed class RestoreTransaction : IDisposable
{
    private sealed record Step(string File, bool Existed);

    private readonly string _root;
    private readonly FileStream _lock;
    private string Folder => Path.Combine(_root, ".restore");
    private string JournalPath => Path.Combine(Folder, "journal.json");
    private string New(string file) => Path.Combine(Folder, "new", file);
    private string Old(string file) => Path.Combine(Folder, "old", file);
    private string Live(string file) => Path.Combine(_root, file);

    private RestoreTransaction(string dataRoot)
    {
        _root = Path.GetFullPath(dataRoot);
        Directory.CreateDirectory(Folder);
        var lockFile = Path.Combine(Folder, "restore.lock");
        _lock = AtomicFile.WhenUnlocked(lockFile, () => new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
    }

    public static RestoreTransaction Begin(string dataRoot)
    {
        var t = new RestoreTransaction(dataRoot);
        try { t.RollBack(); }
        catch { t.Dispose(); throw; }
        return t;
    }

    /// <summary>Undoes a restore that was cut off by a crash or power failure. Returns true when something was put back.</summary>
    public static bool RecoverInterrupted(string dataRoot)
    {
        if (!File.Exists(Path.Combine(dataRoot, ".restore", "journal.json"))) return false;
        using var t = new RestoreTransaction(dataRoot);
        return t.RollBack();
    }

    /// <summary>Where to put the new version of a file (path relative to the data folder).</summary>
    public string Stage(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(New(file))!);
        return New(file);
    }

    /// <summary>Moves the current versions of <paramref name="files"/> away and the prepared ones (where present) in.</summary>
    public void Apply(IEnumerable<string> files)
    {
        var steps = files.Distinct(StringComparer.OrdinalIgnoreCase).Select(f => new Step(f, File.Exists(Live(f)))).ToList();
        AtomicFile.WriteAllText(JournalPath, JsonSerializer.Serialize(steps, JsonDefaults.Options));
        foreach (var s in steps)
        {
            if (s.Existed) Move(Live(s.File), Old(s.File));
            if (File.Exists(New(s.File))) Move(New(s.File), Live(s.File));
        }
    }

    public void Commit()
    {
        AtomicFile.WhenUnlocked(JournalPath, () => File.Delete(JournalPath)); // from here on the new data counts
        Clean();
    }

    /// <summary>Puts every file back. Safe to repeat.</summary>
    public bool RollBack()
    {
        var undone = false;
        if (File.Exists(JournalPath))
        {
            var steps = JsonSerializer.Deserialize<List<Step>>(AtomicFile.WhenUnlocked(JournalPath, () => File.ReadAllText(JournalPath)), JsonDefaults.Options) ?? [];
            foreach (var s in Enumerable.Reverse(steps))
            {
                if (File.Exists(Old(s.File))) Move(Old(s.File), Live(s.File));
                else if (!s.Existed && !File.Exists(New(s.File)) && File.Exists(Live(s.File)))
                    AtomicFile.WhenUnlocked(Live(s.File), () => File.Delete(Live(s.File)));
            }
            AtomicFile.WhenUnlocked(JournalPath, () => File.Delete(JournalPath));
            undone = true;
        }
        Clean();
        return undone;
    }

    private static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        AtomicFile.WhenUnlocked(to, () => File.Move(from, to, overwrite: true));
    }

    private void Clean()
    {
        foreach (var dir in new[] { Path.Combine(Folder, "new"), Path.Combine(Folder, "old") })
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* leftovers without a journal are ignored */ }
    }

    public void Dispose() => _lock.Dispose();
}
