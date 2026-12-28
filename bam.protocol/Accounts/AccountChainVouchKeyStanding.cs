using Bam.Protocol.ContentSignatures;

namespace Bam.Protocol.Accounts;

/// <summary>
/// The <see cref="IVouchKeyStanding"/> a host uses: it finds each side's chain through an
/// <see cref="IAccountKeyChainSource"/> and decides whether that side's device key counts by the key's evaluated
/// standing, not by whether the key is current at the head of a bare chain. It holds to every requirement listed on
/// <see cref="IVouchKeyStanding"/>.
/// <para>
/// Not built yet. The evaluated standing comes from <c>IAccountKeyChainSource.FindEvaluatedAsync</c>, which
/// bam.protocol#124 adds; this type is implemented with it. The rule for a key removed after it signed is
/// bam.protocol#335. In short, with each receipt trusted and matched to the statement's payload: a retired key's vouch
/// counts only with a receipt from before the key stopped; a compromised key's vouch counts only with a receipt from
/// before its compromised-since time, and also before its stop when its standing gives one. Marking a retired key
/// compromised never widens what counts, and a check that can't tell which came first answers
/// <see cref="VouchKeyStanding.CannotTell"/>. The statement's time is the signers' claim and never stands in for a receipt.
/// Until then <see cref="StandingOfAsync"/> throws, so no vouch is accepted through this type.
/// </para>
/// <para>
/// The implementation must also hold to these:
/// <list type="bullet">
/// <item>A key that has only been requested, added to the chain but not finished, doesn't count.</item>
/// <item>Subject to the request-only mark, still pending: a device key marked request-only never counts for a vouch,
/// because a vouch is content signed as the person.</item>
/// <item>A key whose chain's genesis names another level than the statement's doesn't count.</item>
/// <item>It fails closed. When it can't answer (the chain is unknown, or the repository can't be reached), it says
/// <see cref="VouchKeyStanding.CannotTell"/> and the vouch is refused; it never defaults to counting.</item>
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
    /// The standing of <paramref name="deviceSpki"/> as the key that signed <paramref name="statement"/> for
    /// <paramref name="party"/>, by its evaluated standing in that side's chain. Implemented with bam.protocol#124
    /// (evaluated standing) and bam.protocol#335 (keys removed after signing).
    /// </summary>
    /// <param name="statement">The vouch.</param>
    /// <param name="party">The side being checked.</param>
    /// <param name="deviceSpki">That side's device key's canonical SubjectPublicKeyInfo.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>Whether the key counts, doesn't, or the check can't tell.</returns>
    /// <exception cref="NotImplementedException">Always, until bam.protocol#124 lands.</exception>
    public Task<VouchKeyStanding> StandingOfAsync(VouchStatement statement, VouchParty party, byte[] deviceSpki, CancellationToken cancellationToken)
    {
        throw new NotImplementedException("A key's evaluated standing comes from IAccountKeyChainSource.FindEvaluatedAsync (bam.protocol#124).");
    }
}
