using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace DiamondApiManager.Infrastructure.Security;

/// <summary>Encrypts/decrypts bytes for the current Windows user.</summary>
public interface IDataProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

/// <summary>Windows DPAPI (CurrentUser scope) with application-specific entropy.</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiProtector : IDataProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DiamondApiManager/secrets/v1");
    public byte[] Protect(byte[] data) => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
}

/// <summary>
/// Secrets in Data\Settings\secrets.dat. Each value is individually encrypted; the file holds only ciphertext.
/// A copy of the file taken to another Windows account or computer cannot be decrypted.
/// </summary>
public sealed class DpapiSecretStore : ISecretStore
{
    private readonly IAppPaths _paths;
    private readonly IDataProtector _protector;
    private readonly ILogger<DpapiSecretStore> _logger;
    private readonly object _gate = new();
    private Dictionary<string, string>? _plain;

    public DpapiSecretStore(IAppPaths paths, IDataProtector protector, ILogger<DpapiSecretStore> logger)
    {
        _paths = paths;
        _protector = protector;
        _logger = logger;
    }

    private string FilePath => Path.Combine(_paths.SettingsDir, "secrets.dat");

    public string? Get(string key)
    {
        lock (_gate) return Load().TryGetValue(key, out var v) ? v : null;
    }

    public bool Has(string key) => !string.IsNullOrEmpty(Get(key));

    public void Set(string key, string? value)
    {
        lock (_gate)
        {
            var all = Load();
            if (string.IsNullOrEmpty(value)) all.Remove(key);
            else all[key] = value;
            Persist(all);
        }
    }

    public void RemoveAllForCompany(Guid companyId)
    {
        lock (_gate)
        {
            var all = Load();
            foreach (var k in all.Keys.Where(k => k.StartsWith($"{companyId:N}:", StringComparison.OrdinalIgnoreCase)).ToList())
                all.Remove(k);
            Persist(all);
        }
    }

    public IReadOnlyCollection<string> KnownValues
    {
        get { lock (_gate) return Load().Values.Where(v => v.Length >= 4).Distinct().ToList(); }
    }

    public IReadOnlyDictionary<string, string> ExportAll()
    {
        lock (_gate) return new Dictionary<string, string>(Load());
    }

    public void ImportAll(IReadOnlyDictionary<string, string> secrets, bool replace)
    {
        lock (_gate)
        {
            var all = replace ? new Dictionary<string, string>() : Load();
            foreach (var (k, v) in secrets) all[k] = v;
            _plain = all;
            Persist(all);
        }
    }

    public void Reload()
    {
        lock (_gate) _plain = null;
    }

    private Dictionary<string, string> Load()
    {
        if (_plain is not null) return _plain;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var stored = AtomicFile.ReadJson<Dictionary<string, string>>(FilePath, out var recovered);
        if (recovered is not null) _logger.LogWarning("Secret store recovery: {Message}", recovered);
        foreach (var (k, cipher) in stored ?? [])
        {
            try
            {
                result[k] = Encoding.UTF8.GetString(_protector.Unprotect(Convert.FromBase64String(cipher)));
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                // Typically: the file was copied from another Windows user/computer. The credential must be re-entered.
                _logger.LogWarning("A stored credential ({Key}) could not be decrypted on this Windows account and was skipped.", MaskKey(k));
            }
        }
        _plain = result;
        return result;
    }

    private void Persist(Dictionary<string, string> all)
    {
        var encrypted = all.ToDictionary(kv => kv.Key, kv => Convert.ToBase64String(_protector.Protect(Encoding.UTF8.GetBytes(kv.Value))));
        AtomicFile.WriteJson(FilePath, encrypted);
    }

    private static string MaskKey(string key)
    {
        var parts = key.Split(':');
        return parts.Length == 3 ? $"{parts[0][..Math.Min(8, parts[0].Length)]}…:{parts[1]}:{parts[2]}" : "…";
    }
}

/// <summary>Password-based AES-256-GCM, used only for secrets inside backups/exports the user chose to protect.</summary>
public static class PasswordCrypto
{
    private const int Iterations = 600_000;
    private const string Prefix = "DAMENC1";

    public static string Encrypt(string plaintext, string password)
    {
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("A password is required.", nameof(password));
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, plain, cipher, tag);
        CryptographicOperations.ZeroMemory(key);
        return string.Join(".", Prefix, Convert.ToBase64String(salt), Convert.ToBase64String(nonce), Convert.ToBase64String(tag), Convert.ToBase64String(cipher));
    }

    /// <summary>Throws <see cref="CryptographicException"/> when the password is wrong or the data was altered.</summary>
    public static string Decrypt(string encoded, string password)
    {
        var parts = encoded.Split('.');
        if (parts.Length != 5 || parts[0] != Prefix) throw new CryptographicException("Unrecognised encrypted data.");
        var salt = Convert.FromBase64String(parts[1]);
        var nonce = Convert.FromBase64String(parts[2]);
        var tag = Convert.FromBase64String(parts[3]);
        var cipher = Convert.FromBase64String(parts[4]);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new CryptographicException("The password is incorrect, or the file has been modified.");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
        return Encoding.UTF8.GetString(plain);
    }
}
