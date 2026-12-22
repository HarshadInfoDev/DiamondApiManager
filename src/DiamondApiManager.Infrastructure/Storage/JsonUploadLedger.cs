using System.Text.Json.Serialization;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Upload;
using Microsoft.Extensions.Logging;

namespace DiamondApiManager.Infrastructure.Storage;

/// <summary>
/// The ledger in Data\History\upload-ledger.json. Files written by version 1.0.0 (accepted records only) load unchanged.
/// Every change is made under a lock file, on freshly read data, so two running windows cannot overwrite each other.
/// </summary>
public sealed class JsonUploadLedger(IAppPaths paths, ILogger<JsonUploadLedger>? logger = null) : IUploadLedger
{
    internal const string FileName = "upload-ledger.json";

    private sealed class Entry
    {
        /// <summary>Hash of the data accepted last; empty when nothing was accepted yet.</summary>
        public string Hash { get; set; } = string.Empty;
        public DateTimeOffset At { get; set; }
        /// <summary>Hash → time of data that was sent without a clear answer.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, DateTimeOffset>? Unconfirmed { get; set; }
    }

    private readonly SemaphoreSlim _lock = new(1, 1);
    private Dictionary<string, Entry>? _cache;
    private (DateTime, long) _cacheStamp;
    private string FilePath => Path.Combine(paths.HistoryDir, FileName);

    public Task<DateTimeOffset?> FindAcceptedAsync(Guid companyId, string key, string payloadHash, CancellationToken ct = default) =>
        ReadAsync(all => Accepted(all, K(companyId, key), payloadHash), ct);

    public Task<DateTimeOffset?> FindUnconfirmedAsync(Guid companyId, string key, string payloadHash, CancellationToken ct = default) =>
        ReadAsync(all => Unconfirmed(all, K(companyId, key), payloadHash) ?? NewerDoubt(all, K(companyId, key), payloadHash), ct);

    public Task<IReadOnlyList<LedgerClaim>> ClaimAsync(Guid companyId, IReadOnlyList<LedgerClaimRequest> records, CancellationToken ct = default) =>
        ChangeAsync<IReadOnlyList<LedgerClaim>>(all =>
        {
            var now = DateTimeOffset.Now;
            return records.Select(r =>
            {
                var key = K(companyId, r.Key);
                if (!r.AllowAccepted && Accepted(all, key, r.PayloadHash) is { } accepted) return new LedgerClaim(LedgerClaimResult.AlreadyAccepted, accepted);
                var earlier = Unconfirmed(all, key, r.PayloadHash);
                if (!r.AllowUnconfirmed && (earlier ?? NewerDoubt(all, key, r.PayloadHash)) is { } doubt) return new LedgerClaim(LedgerClaimResult.AlreadySentUnconfirmed, doubt);
                if (!all.TryGetValue(key, out var e)) all[key] = e = new Entry();
                (e.Unconfirmed ??= [])[r.PayloadHash] = now;
                return new LedgerClaim(earlier is null ? LedgerClaimResult.Claimed : LedgerClaimResult.ClaimedAgain, earlier);
            }).ToList();
        }, ct);

    public Task RecordAcceptedAsync(Guid companyId, IEnumerable<(string Key, string PayloadHash)> records, CancellationToken ct = default) =>
        ChangeAsync(all =>
        {
            foreach (var (key, hash) in records)
            {
                if (!all.TryGetValue(K(companyId, key), out var e)) all[K(companyId, key)] = e = new Entry();
                e.Hash = hash;
                e.At = DateTimeOffset.Now;
                Forget(e, hash);
            }
            return true;
        }, ct);

    public Task ReleaseAsync(Guid companyId, IEnumerable<(string Key, string PayloadHash)> records, CancellationToken ct = default) =>
        ChangeAsync(all =>
        {
            foreach (var (key, hash) in records)
            {
                if (!all.TryGetValue(K(companyId, key), out var e)) continue;
                Forget(e, hash);
                if (e.Hash.Length == 0 && e.Unconfirmed is null) all.Remove(K(companyId, key));
            }
            return true;
        }, ct);

    /// <summary>
    /// Adds what this computer knows to a ledger from a backup. Restoring old files does not undo uploads at the company,
    /// so newer entries must survive a restore.
    /// </summary>
    internal static void MergeInto(string restoredFile, string currentFile)
    {
        var current = AtomicFile.ReadJson<Dictionary<string, Entry>>(currentFile, out _);
        if (current is null) return;
        var merged = AtomicFile.ReadJson<Dictionary<string, Entry>>(restoredFile, out _) ?? [];
        foreach (var (key, mine) in current)
        {
            if (!merged.TryGetValue(key, out var e)) { merged[key] = mine; continue; }
            if (mine.Hash.Length > 0 && (e.Hash.Length == 0 || mine.At >= e.At)) (e.Hash, e.At) = (mine.Hash, mine.At);
            foreach (var (hash, at) in mine.Unconfirmed ?? []) (e.Unconfirmed ??= [])[hash] = at;
            Forget(e, e.Hash);
        }
        AtomicFile.WriteJson(restoredFile, merged);
    }

    /// <summary>Held while the ledger is changed or replaced. Works between processes.</summary>
    internal static FileStream AcquireFileLock(IAppPaths paths)
    {
        Directory.CreateDirectory(paths.HistoryDir);
        var file = Path.Combine(paths.HistoryDir, "upload-ledger.lock");
        var giveUp = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow > giveUp) throw new FileInUseException(file, ex);
                Thread.Sleep(15);
            }
        }
    }

    private static DateTimeOffset? Accepted(Dictionary<string, Entry> all, string key, string hash) =>
        all.TryGetValue(key, out var e) && e.Hash == hash && NewerDoubt(all, key, hash) is null ? e.At : null;

    /// <summary>
    /// When other data for the same diamond was sent after this data was accepted and never confirmed, returns the time:
    /// the company may have either version. The next accepted upload settles it.
    /// </summary>
    private static DateTimeOffset? NewerDoubt(Dictionary<string, Entry> all, string key, string hash)
    {
        if (!all.TryGetValue(key, out var e) || e.Hash != hash || e.Unconfirmed is null) return null;
        var later = e.Unconfirmed.Where(u => u.Key != hash && u.Value > e.At).Select(u => u.Value).ToList();
        return later.Count > 0 ? later.Max() : null;
    }

    private static DateTimeOffset? Unconfirmed(Dictionary<string, Entry> all, string key, string hash) =>
        all.TryGetValue(key, out var e) && e.Unconfirmed is not null && e.Unconfirmed.TryGetValue(hash, out var at) ? at : null;

    private static void Forget(Entry e, string hash)
    {
        e.Unconfirmed?.Remove(hash);
        if (e.Unconfirmed is { Count: 0 }) e.Unconfirmed = null;
    }

    private async Task<T> ReadAsync<T>(Func<Dictionary<string, Entry>, T> read, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try { return read(Load()); }
        finally { _lock.Release(); }
    }

    private async Task<T> ChangeAsync<T>(Func<Dictionary<string, Entry>, T> change, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var fileLock = AcquireFileLock(paths);
            var all = Load();
            try
            {
                var result = change(all);
                AtomicFile.WriteJson(FilePath, all);
                _cacheStamp = Stamp();
                return result;
            }
            catch
            {
                _cache = null; // the change is not on disk, so do not remember it either
                throw;
            }
        }
        finally { _lock.Release(); }
    }

    private Dictionary<string, Entry> Load()
    {
        // Read again when the file was changed by another window or replaced by a restore.
        if (_cache is not null && Stamp() == _cacheStamp) return _cache;
        var stamp = Stamp();
        _cache = AtomicFile.ReadJson<Dictionary<string, Entry>>(FilePath, out var recovered) ?? [];
        if (recovered is not null) logger?.LogWarning("Upload ledger recovery: {Message}", recovered);
        _cacheStamp = recovered is null ? stamp : Stamp();
        return _cache;
    }

    private (DateTime, long) Stamp()
    {
        var f = new FileInfo(FilePath);
        return f.Exists ? (f.LastWriteTimeUtc, f.Length) : default;
    }

    private static string K(Guid companyId, string key) => $"{companyId:N}|{key.Trim().ToUpperInvariant()}";
}
