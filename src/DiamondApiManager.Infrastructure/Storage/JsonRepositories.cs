using System.Text.Json;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Common;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Companies;
using Microsoft.Extensions.Logging;

namespace DiamondApiManager.Infrastructure.Storage;

/// <summary>One JSON file per company in Data\Companies. Mappings are stored inside the company file.</summary>
public sealed class JsonCompanyRepository(IAppPaths paths, ILogger<JsonCompanyRepository> logger) : ICompanyRepository
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private Dictionary<Guid, Company>? _cache;
    private readonly List<string> _recovery = [];

    public IReadOnlyList<string> RecoveryMessages => _recovery;

    public async Task<IReadOnlyList<Company>> GetAllAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return Load().Values.OrderByDescending(c => c.IsFavorite).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(c => JsonDefaults.DeepClone(c)).ToList();
        }
        finally { _lock.Release(); }
    }

    public async Task<Company?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try { return Load().TryGetValue(id, out var c) ? JsonDefaults.DeepClone(c) : null; }
        finally { _lock.Release(); }
    }

    public async Task SaveAsync(Company company, CancellationToken ct = default)
    {
        var errors = company.Validate();
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = Load();
            if (all.Values.Any(c => c.Id != company.Id && string.Equals(c.Code, company.Code, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Another company already uses the code '{company.Code}'.");
            company.UpdatedAt = DateTimeOffset.Now;
            var copy = JsonDefaults.DeepClone(company);
            await Task.Run(() => AtomicFile.WriteJson(FileFor(company.Id), copy), ct).ConfigureAwait(false);
            all[company.Id] = copy;
            logger.LogInformation("Saved company {Code} ({Id})", company.Code, company.Id);
        }
        finally { _lock.Release(); }
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = FileFor(id);
            if (File.Exists(path))
            {
                // Keep a recoverable copy rather than destroying the configuration outright.
                var deletedDir = Path.Combine(paths.CompaniesDir, "Deleted");
                Directory.CreateDirectory(deletedDir);
                File.Move(path, Path.Combine(deletedDir, $"{id:N}-{DateTime.Now:yyyyMMddHHmmss}.json"), overwrite: true);
            }
            if (File.Exists(path + ".bak")) File.Delete(path + ".bak");
            Load().Remove(id);
            logger.LogInformation("Deleted company {Id}", id);
        }
        finally { _lock.Release(); }
    }

    public void Reload()
    {
        _lock.Wait();
        try { _cache = null; }
        finally { _lock.Release(); }
    }

    private Dictionary<Guid, Company> Load()
    {
        if (_cache is not null) return _cache;
        Directory.CreateDirectory(paths.CompaniesDir);
        var result = new Dictionary<Guid, Company>();
        var files = Directory.GetFiles(paths.CompaniesDir, "*.json")
            .Concat(Directory.GetFiles(paths.CompaniesDir, "*.json.bak")
                .Where(b => !File.Exists(b[..^4]))) // orphaned backups (main file lost)
            .ToList();
        foreach (var file in files)
        {
            var main = file.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
            var company = AtomicFile.ReadJson<Company>(main, out var recovered);
            if (recovered is not null)
            {
                _recovery.Add(recovered);
                logger.LogWarning("Company file recovery: {Message}", recovered);
            }
            if (company is null) continue;
            result[company.Id] = company;
        }
        _cache = result;
        return result;
    }

    private string FileFor(Guid id) => Path.Combine(paths.CompaniesDir, $"{id:N}.json");
}

public sealed class JsonSettingsStore(IAppPaths paths, ILogger<JsonSettingsStore> logger) : ISettingsStore
{
    private AppSettings? _current;
    private readonly object _gate = new();
    private string FilePath => Path.Combine(paths.SettingsDir, "settings.json");

    public AppSettings Current
    {
        get
        {
            lock (_gate)
            {
                if (_current is not null) return _current;
                _current = AtomicFile.ReadJson<AppSettings>(FilePath, out var recovered) ?? new AppSettings();
                if (recovered is not null) logger.LogWarning("Settings recovery: {Message}", recovered);
                return _current;
            }
        }
    }

    public Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (settings.HistoryRetentionDays is < 7 or > 3650) settings.HistoryRetentionDays = 180;
            AtomicFile.WriteJson(FilePath, settings);
            _current = settings;
        }
        return Task.CompletedTask;
    }

    public void Reload()
    {
        lock (_gate) _current = null;
    }
}

/// <summary>History as monthly JSON-lines files: append-only, easy to read and export.</summary>
public sealed class JsonlHistoryStore(IAppPaths paths, ILogger<JsonlHistoryStore> logger) : IApiHistoryStore
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    public event EventHandler<ApiHistoryEntry>? EntryAdded;

    public async Task AddAsync(ApiHistoryEntry entry, CancellationToken ct = default)
    {
        var line = JsonSerializer.Serialize(entry, JsonDefaults.Compact) + Environment.NewLine;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(paths.HistoryDir);
            await File.AppendAllTextAsync(FileFor(entry.Timestamp), line, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            logger.LogError(ex, "Could not write history entry");
        }
        finally { _lock.Release(); }
        EntryAdded?.Invoke(this, entry);
    }

    public async Task<IReadOnlyList<ApiHistoryEntry>> QueryAsync(HistoryQuery q, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                if (!Directory.Exists(paths.HistoryDir)) return (IReadOnlyList<ApiHistoryEntry>)[];
                var files = Directory.GetFiles(paths.HistoryDir, "api-history-*.jsonl").OrderByDescending(f => f).ToList();
                var result = new List<ApiHistoryEntry>();
                foreach (var file in files)
                {
                    if (q.From is not null && MonthOf(file) is { } month && month.AddMonths(1) <= q.From.Value.LocalDateTime) continue;
                    if (q.To is not null && MonthOf(file) is { } m2 && m2 > q.To.Value.LocalDateTime) continue;
                    var entries = new List<ApiHistoryEntry>();
                    foreach (var line in File.ReadLines(file))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        ApiHistoryEntry? e;
                        try { e = JsonSerializer.Deserialize<ApiHistoryEntry>(line, JsonDefaults.Compact); }
                        catch (JsonException) { continue; } // tolerate a torn last line
                        if (e is not null && Matches(e, q)) entries.Add(e);
                    }
                    result.AddRange(entries.AsEnumerable().Reverse());
                    if (result.Count >= q.Max) break;
                }
                return result.OrderByDescending(e => e.Timestamp).Take(q.Max).ToList();
            }, ct).ConfigureAwait(false);
        }
        finally { _lock.Release(); }
    }

    public async Task<int> PruneAsync(int retentionDays, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(paths.HistoryDir)) return 0;
            var cutoff = DateTime.Now.AddDays(-retentionDays);
            var removed = 0;
            foreach (var f in Directory.GetFiles(paths.HistoryDir, "api-history-*.jsonl"))
                if (MonthOf(f) is { } m && m.AddMonths(1) < cutoff) { File.Delete(f); removed++; }
            return removed;
        }
        finally { _lock.Release(); }
    }

    private static bool Matches(ApiHistoryEntry e, HistoryQuery q)
    {
        if (q.CompanyId is not null && e.CompanyId != q.CompanyId) return false;
        if (q.Category is not null && e.Category != q.Category) return false;
        if (q.Status is not null && e.Status != q.Status) return false;
        if (q.From is not null && e.Timestamp < q.From) return false;
        if (q.To is not null && e.Timestamp > q.To) return false;
        if (!string.IsNullOrWhiteSpace(q.DiamondCode) &&
            !e.DiamondCodes.Any(c => c.Contains(q.DiamondCode.Trim(), StringComparison.OrdinalIgnoreCase))) return false;
        if (!string.IsNullOrWhiteSpace(q.Text))
        {
            var t = q.Text.Trim();
            if (!((e.Message?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false)
                  || (e.Url?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false)
                  || (e.CompanyName?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false))) return false;
        }
        return true;
    }

    private string FileFor(DateTimeOffset ts) => Path.Combine(paths.HistoryDir, $"api-history-{ts.LocalDateTime:yyyyMM}.jsonl");

    private static DateTime? MonthOf(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file); // api-history-yyyyMM
        var part = name.Length >= 6 ? name[^6..] : "";
        return DateTime.TryParseExact(part, "yyyyMM", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var d) ? d : null;
    }
}

/// <summary>Remembers which record versions each company accepted, to prevent duplicate uploads.</summary>
public sealed class JsonUploadLedger(IAppPaths paths) : IUploadLedger
{
    private sealed class Entry
    {
        public string Hash { get; set; } = string.Empty;
        public DateTimeOffset At { get; set; }
    }

    private readonly SemaphoreSlim _lock = new(1, 1);
    private Dictionary<string, Entry>? _cache;
    private string FilePath => Path.Combine(paths.HistoryDir, "upload-ledger.json");

    public async Task<DateTimeOffset?> FindAcceptedAsync(Guid companyId, string key, string payloadHash, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return Load().TryGetValue(K(companyId, key), out var e) && e.Hash == payloadHash ? e.At : null;
        }
        finally { _lock.Release(); }
    }

    public async Task RecordAcceptedAsync(Guid companyId, IEnumerable<(string Key, string PayloadHash)> records, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = Load();
            foreach (var (key, hash) in records) all[K(companyId, key)] = new Entry { Hash = hash, At = DateTimeOffset.Now };
            AtomicFile.WriteJson(FilePath, all);
        }
        finally { _lock.Release(); }
    }

    private Dictionary<string, Entry> Load() =>
        _cache ??= AtomicFile.ReadJson<Dictionary<string, Entry>>(FilePath, out _) ?? new Dictionary<string, Entry>();

    private static string K(Guid companyId, string key) => $"{companyId:N}|{key.Trim().ToUpperInvariant()}";
}

public sealed class JsonUploadSessionStore(IAppPaths paths) : IUploadSessionStore
{
    public Task SaveAsync(UploadSession session, CancellationToken ct = default)
    {
        Directory.CreateDirectory(paths.UploadsDir);
        AtomicFile.WriteJson(Path.Combine(paths.UploadsDir, $"{session.StartedAt.LocalDateTime:yyyyMMdd-HHmmss}-{session.Id:N}.json"), session);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<UploadSession>> ListAsync(int max = 200, CancellationToken ct = default) => Task.Run(() =>
    {
        if (!Directory.Exists(paths.UploadsDir)) return (IReadOnlyList<UploadSession>)[];
        var list = new List<UploadSession>();
        foreach (var f in Directory.GetFiles(paths.UploadsDir, "*.json").OrderByDescending(f => f).Take(max))
        {
            var s = AtomicFile.ReadJson<UploadSession>(f, out _);
            if (s is not null) list.Add(s);
        }
        return (IReadOnlyList<UploadSession>)list;
    }, ct);
}
