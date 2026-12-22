using DiamondApiManager.Application.Abstractions;

namespace DiamondApiManager.Infrastructure.Security;

/// <summary>
/// Knows every credential that must not be shown or stored: the saved ones, plus those made while the app runs
/// (OAuth access tokens, the encoded user name and password). The latter are kept in memory only.
/// </summary>
public sealed class SecretMasker(ISecretStore secrets) : ISecretMasker
{
    private const int MaxRemembered = 200;
    private readonly object _gate = new();
    private readonly List<string> _remembered = [];
    private IReadOnlyCollection<string> _saved = [];

    /// <summary>All values to mask.</summary>
    public IReadOnlyList<string> Values
    {
        get
        {
            lock (_gate)
            {
                try { _saved = secrets.KnownValues; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* file in use: the last known values */ }
                return [.. _saved, .. _remembered];
            }
        }
    }

    /// <summary>Adds a credential that is not in the secret store. Old tokens stay known, because companies also quote expired ones.</summary>
    public void Remember(string value)
    {
        lock (_gate)
        {
            _remembered.Remove(value);
            _remembered.Add(value);
            if (_remembered.Count > MaxRemembered) _remembered.RemoveAt(0);
        }
    }

    public string? Mask(string? text) => string.IsNullOrEmpty(text) ? text : Sanitizer.MaskValues(text, Values);

    public ISecretMasker Snapshot() => new Fixed(Values);

    private sealed class Fixed(IReadOnlyList<string> values) : ISecretMasker
    {
        public string? Mask(string? text) => string.IsNullOrEmpty(text) ? text : Sanitizer.MaskValues(text, values);
        public ISecretMasker Snapshot() => this;
    }
}
