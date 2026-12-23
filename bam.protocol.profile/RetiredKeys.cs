using Bam.Data.Objects;
using Bam.Protocol.Data.Keys;
using Bam.Protocol.Data.Profile;

namespace Bam.Protocol.Profile;

/// <summary>
/// Reads and writes <see cref="RetiredKeyData"/>: the keys of deleted key sets, which the registrar refuses under any
/// handle (bam.useraccounts#41). Identities come from <see cref="KeyMaterialIdentity"/>, the same definition the
/// revocation blocklist uses, so a re-encoded key can't slip past.
/// </summary>
internal static class RetiredKeys
{
    /// <summary>
    /// Records every key a key-set row holds as retired. Keys already retired are skipped, so a retried deletion writes
    /// nothing twice.
    /// </summary>
    /// <param name="repository">The store the key sets live in.</param>
    /// <param name="row">The row about to be deleted.</param>
    /// <param name="retiredUtc">When the keys were retired.</param>
    /// <returns>How many keys were newly retired.</returns>
    internal static int Retire(ObjectDataRepository repository, PublicKeySetData row, DateTime retiredUtc)
    {
        int retired = 0;
        foreach (string identity in KeyMaterialIdentity.RowIdentities(row))
        {
            if (IsRetired(repository, identity))
            {
                continue;
            }

            repository.Create(new RetiredKeyData { Fingerprint = identity, RetiredUtc = retiredUtc });
            retired++;
        }

        return retired;
    }

    /// <summary>
    /// True when any key the candidate presents has been retired.
    /// </summary>
    /// <param name="repository">The store the key sets live in.</param>
    /// <param name="candidate">The key set being registered or rotated to.</param>
    /// <returns>Whether the candidate carries a retired key.</returns>
    internal static bool AnyRetired(ObjectDataRepository repository, PublicKeySetData candidate)
    {
        return KeyMaterialIdentity.CandidateIdentities(candidate).Any(identity => IsRetired(repository, identity));
    }

    /// <summary>
    /// Asks the search index first, then confirms a miss with a full scan, as the registrar's other blocklist checks
    /// do: the index of a store written before an index rebuild can miss rows, and a missed retired key would let it
    /// back in. The scan covers retired keys only, which grow by one or two per deleted account.
    /// </summary>
    private static bool IsRetired(ObjectDataRepository repository, string identity)
    {
        return repository.Query<RetiredKeyData>(retired => retired.Fingerprint == identity).Any()
            || repository.RetrieveAll<RetiredKeyData>().Any(retired => retired.Fingerprint == identity);
    }
}
