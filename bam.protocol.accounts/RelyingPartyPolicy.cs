namespace Bam.Protocol.Accounts;

/// <summary>
/// Which WebAuthn relying parties belong to one deployment level, and which origins each allows. A verifier checks a
/// passkey-signed entry's RP id and its clientDataJSON origin against it (spec/account-key-chain.md, "WebAuthn").
/// A host builds one per level, from the same table its passkey sign-in uses.
/// </summary>
public interface IRelyingPartyPolicy
{
    /// <summary>The level the policy is for, or null for <see cref="RelyingPartyPolicy.None"/>, which allows nothing.</summary>
    ProcessModes? Level { get; }

    /// <summary>Whether a passkey with this RP id may sign entries at this level.</summary>
    /// <param name="rpId">The RP id, a lowercase DNS name.</param>
    bool AllowsRpId(string rpId);

    /// <summary>Whether an assertion for this RP id may come from this origin.</summary>
    /// <param name="rpId">The RP id.</param>
    /// <param name="origin">The clientDataJSON origin, compared exactly.</param>
    bool AllowsOrigin(string rpId, string origin);
}

/// <summary>One relying party in a <see cref="RelyingPartyPolicy"/>: its RP id and the origins its assertions may come from.</summary>
/// <param name="RpId">The RP id, a lowercase DNS name.</param>
/// <param name="Origins">The exact origins allowed, such as <c>https://dev.whoiam.is</c> or an <c>android:apk-key-hash:</c> origin.</param>
public sealed record RelyingPartyEntry(string RpId, IReadOnlyList<string> Origins);

/// <summary>A fixed-table <see cref="IRelyingPartyPolicy"/>.</summary>
public sealed class RelyingPartyPolicy : IRelyingPartyPolicy
{
    private readonly Dictionary<string, HashSet<string>> _origins;

    private RelyingPartyPolicy(ProcessModes? level, Dictionary<string, HashSet<string>> origins)
    {
        Level = level;
        _origins = origins;
    }

    /// <summary>A policy that allows no RP id, so every passkey-signed entry is refused as <see cref="AccountKeyRefusal.RpIdNotAllowed"/>.</summary>
    public static RelyingPartyPolicy None { get; } = new RelyingPartyPolicy(null, new Dictionary<string, HashSet<string>>(StringComparer.Ordinal));

    /// <inheritdoc />
    public ProcessModes? Level { get; }

    /// <summary>A policy for one level from a table of relying parties.</summary>
    /// <param name="level">The level: dev, test or prod.</param>
    /// <param name="entries">The relying parties. Each RP id appears once and has at least one origin.</param>
    /// <returns>The policy.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The level isn't dev, test or prod.</exception>
    /// <exception cref="ArgumentException">An RP id isn't a lowercase DNS name, appears twice, or has no origin, or an origin is blank.</exception>
    public static RelyingPartyPolicy For(ProcessModes level, IEnumerable<RelyingPartyEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (!AccountKeyEntryCodec.IsLevel(level))
        {
            throw new ArgumentOutOfRangeException(nameof(level), level, "Must be dev, test or prod.");
        }

        Dictionary<string, HashSet<string>> origins = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (RelyingPartyEntry entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry, nameof(entries));
            if (entry.RpId is null || !AccountKeyText.IsRpId(entry.RpId))
            {
                throw new ArgumentException("Every RP id must be a lowercase DNS name.", nameof(entries));
            }

            if (entry.Origins is null || entry.Origins.Count == 0 || entry.Origins.Any(string.IsNullOrWhiteSpace))
            {
                throw new ArgumentException($"{entry.RpId} must have at least one origin, and no blank one.", nameof(entries));
            }

            if (!origins.TryAdd(entry.RpId, new HashSet<string>(entry.Origins, StringComparer.Ordinal)))
            {
                throw new ArgumentException($"{entry.RpId} appears twice.", nameof(entries));
            }
        }

        return new RelyingPartyPolicy(level, origins);
    }

    /// <inheritdoc />
    public bool AllowsRpId(string rpId) => rpId is not null && _origins.ContainsKey(rpId);

    /// <inheritdoc />
    public bool AllowsOrigin(string rpId, string origin)
        => rpId is not null && origin is not null && _origins.TryGetValue(rpId, out HashSet<string>? allowed) && allowed.Contains(origin);
}
