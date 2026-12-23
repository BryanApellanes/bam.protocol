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
    /// Records every key a key-set row holds as retired, except keys another handle's active row still holds. Keys
    /// already retired are skipped, so a retried deletion writes nothing twice.
    /// </summary>
    /// <remarks>
    /// A legacy store can hold one key under two handles, and <see cref="PublicKeySetAudit"/> archives the later row
    /// for exactly that reason. Retiring such a key would blocklist it for the handle that still uses it
    /// (bam.protocol#316 review). It stays protected without the retirement: while its holder keeps it, registration
    /// refuses it under any other handle as a key-material conflict, and the holder's own deletion retires it. That
    /// holds while the holder's row stays active; if the audit later archives it, the key is only in the archive and
    /// nothing refuses it (bam.protocol#317). Revoked rows pass <see cref="NoneHeld"/>: their keys are retired
    /// whoever else holds them, so a deletion never lifts a revocation.
    /// </remarks>
    /// <param name="repository">The store the key sets live in.</param>
    /// <param name="row">The row about to be deleted.</param>
    /// <param name="retiredUtc">When the keys were retired.</param>
    /// <param name="heldElsewhere">Identities held by other handles' active rows, from <see cref="HeldByOtherHandles"/>.</param>
    /// <returns>How many keys were newly retired.</returns>
    internal static int Retire(ObjectDataRepository repository, PublicKeySetData row, DateTime retiredUtc, IReadOnlySet<string> heldElsewhere)
    {
        HashSet<string> alreadyRetired = RetiredIdentities(repository);
        int retired = 0;
        foreach (string identity in KeyMaterialIdentity.RowIdentities(row))
        {
            if (heldElsewhere.Contains(identity) || !alreadyRetired.Add(identity))
            {
                continue;
            }

            repository.Create(new RetiredKeyData { Fingerprint = identity, RetiredUtc = retiredUtc });
            retired++;
        }

        return retired;
    }

    /// <summary>
    /// An empty holder set, for rows whose keys are retired whoever else holds them.
    /// </summary>
    internal static readonly IReadOnlySet<string> NoneHeld = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// The key identities that active rows of handles other than <paramref name="keySetHandle"/> hold. A full scan, so
    /// a stale search index can't hide a holder.
    /// </summary>
    /// <param name="repository">The store the key sets live in.</param>
    /// <param name="keySetHandle">The handle being deleted.</param>
    /// <returns>The identities no deletion of this handle may retire.</returns>
    internal static IReadOnlySet<string> HeldByOtherHandles(ObjectDataRepository repository, string keySetHandle)
    {
        return new HashSet<string>(
            repository.RetrieveAll<PublicKeySetData>()
                .Where(keySet => keySet.RevokedUtc == null && keySet.KeySetHandle != keySetHandle)
                .SelectMany(KeyMaterialIdentity.RowIdentities),
            StringComparer.Ordinal);
    }

    /// <summary>
    /// True when any key the candidate presents has been retired.
    /// </summary>
    /// <param name="repository">The store the key sets live in.</param>
    /// <param name="candidate">The key set being registered or rotated to.</param>
    /// <returns>Whether the candidate carries a retired key.</returns>
    internal static bool AnyRetired(ObjectDataRepository repository, PublicKeySetData candidate)
    {
        HashSet<string> retired = RetiredIdentities(repository);
        return KeyMaterialIdentity.CandidateIdentities(candidate).Any(retired.Contains);
    }

    /// <summary>
    /// Reads every retired identity in one full scan, not through the search index, so a stale index can't hide a
    /// retired key. One scan per admission or deletion; the table grows by one or two rows per deleted account.
    /// </summary>
    private static HashSet<string> RetiredIdentities(ObjectDataRepository repository)
    {
        return new HashSet<string>(repository.RetrieveAll<RetiredKeyData>().Select(retired => retired.Fingerprint), StringComparer.Ordinal);
    }
}
