using Bam.Protocol.ContentSignatures;

namespace Bam.Protocol.Accounts;

/// <summary>
/// The <see cref="IVouchKeyStanding"/> a host uses: it finds each chain through an <see cref="IAccountKeyChainSource"/>
/// and decides whether a device key counts by that key's evaluated standing at the vouch's time, not by whether the key
/// is current at the head of a bare chain.
/// <para>
/// Not built yet. The evaluated standing comes from <c>IAccountKeyChainSource.FindEvaluatedAsync</c>, which
/// bam.protocol#124 adds; this type is implemented with it. The rule for a key removed after it signed (a retired or
/// compromised key's vouch counts only with a trusted receipt from before the key stopped) is bam.protocol#335.
/// Until then <see cref="CountsAsync"/> throws, so no vouch is accepted through this type.
/// </para>
/// <para>
/// The implementation must also hold to these:
/// <list type="bullet">
/// <item>A key that has only been requested, added to the chain but not finished, doesn't count.</item>
/// <item>Subject to the request-only mark, still pending: a device key marked request-only never counts for a vouch,
/// because a vouch is content signed as the person.</item>
/// <item>It fails closed. When it can't answer (the chain is unknown, or the repository can't be reached), the key
/// doesn't count; it never defaults to counting.</item>
/// </list>
/// </para>
/// </summary>
public sealed class AccountChainVouchKeyStanding : IVouchKeyStanding
{
    /// <summary>Where the chains come from.</summary>
    internal IAccountKeyChainSource Chains { get; }

    /// <summary>
    /// A standing check over a chain source.
    /// </summary>
    /// <param name="chains">Where the chains come from.</param>
    public AccountChainVouchKeyStanding(IAccountKeyChainSource chains)
    {
        Chains = chains ?? throw new ArgumentNullException(nameof(chains));
    }

    /// <summary>
    /// Whether <paramref name="deviceSpki"/> is a device key of <paramref name="chainId"/> that counts, by its evaluated
    /// standing, at <paramref name="time"/>. Implemented with bam.protocol#124 (evaluated standing) and
    /// bam.protocol#335 (keys removed after signing).
    /// </summary>
    /// <param name="level">The level of the chain.</param>
    /// <param name="chainId">The chain id.</param>
    /// <param name="deviceSpki">The device key's canonical SubjectPublicKeyInfo.</param>
    /// <param name="time">The vouch's time, as a Unix time in seconds.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>True when the key counts.</returns>
    /// <exception cref="NotImplementedException">Always, until bam.protocol#124 lands.</exception>
    public Task<bool> CountsAsync(ProcessModes level, string chainId, byte[] deviceSpki, long time, CancellationToken cancellationToken)
    {
        throw new NotImplementedException("A key's evaluated standing comes from IAccountKeyChainSource.FindEvaluatedAsync (bam.protocol#124).");
    }
}
