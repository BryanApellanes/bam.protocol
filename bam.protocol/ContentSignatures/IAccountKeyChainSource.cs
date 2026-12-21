using Bam.Protocol.Accounts;

namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// Where a verifier gets an account's key chain. A verifier checks what comes back from genesis, so a source is trusted
/// only to find the envelopes, never to vouch for them. Moved here from socialkeyinfrastructure.io's library
/// (bam.protocol#124) so other hosts don't depend on that library; the contract is unchanged.
/// </summary>
public interface IAccountKeyChainSource
{
    /// <summary>Finds an account's key chain.</summary>
    /// <param name="accountId">The account id: 64 lowercase hex digits.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The chain's envelopes, genesis first, or null when the source has no chain for the account.</returns>
    Task<AccountKeyChain?> FindAsync(string accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Finds an account's key chain when the caller needs it to reach at least <paramref name="minimumHeadSeq"/>: the
    /// seq a certificate's <c>chainRef</c> names. The seq is a lower bound only: a chain that reaches it proves the
    /// signer's entry exists, not that it is the account's current state, since a later entry removing the device may
    /// exist only in the repository. A source that caches may answer from its cache when the cached chain reaches the seq,
    /// but must also bound the cache's age, past which it asks again whatever seq is asked for (bam.protocol#261;
    /// <see cref="Bam.Protocol.Accounts.HttpAccountChainSourceOptions.CacheFor"/>). The default ignores the seq and calls
    /// <see cref="FindAsync(string, CancellationToken)"/>.
    /// </summary>
    /// <param name="accountId">The account id: 64 lowercase hex digits.</param>
    /// <param name="minimumHeadSeq">The lowest head seq the caller can use.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The chain's envelopes, genesis first, or null when the source has no chain for the account.</returns>
    Task<AccountKeyChain?> FindAsync(string accountId, long minimumHeadSeq, CancellationToken cancellationToken) => FindAsync(accountId, cancellationToken);
}
