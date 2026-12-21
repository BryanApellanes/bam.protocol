using System.Collections.Concurrent;
using Bam.Data.Repositories;

namespace Bam.Protocol.AspNetCore;

/// <summary>
/// Remembers which handles confirmed possession of their keys, and with which ECC key.
/// </summary>
/// <remarks>
/// Rows persist in the host's <see cref="IRepository"/>. They are all read once at construction, then kept in memory, so
/// the admission check on every request reads no storage, and an unadmitted caller can't make it read any. That fits
/// one host instance per store, which is what <see cref="PersistentActorStoresRegistration"/> composes: a second instance
/// over the same store wouldn't see the other's new confirmations until it restarted. A later confirmation of the same
/// handle replaces the earlier one, so a handle that rotated its key confirms again to be admitted with the new one.
/// <para>
/// <see cref="Record"/> finds the handle's earlier rows with a repository query, which reads every stored confirmation,
/// under the lock; each confirmation costs time in proportion to the confirmed handles. That is fine at current scale.
/// Keep a handle-to-row map if confirmation volume grows.
/// </para>
/// </remarks>
public sealed class ConfirmedActorStore
{
    private readonly IRepository _repository;
    private readonly ConcurrentDictionary<string, string> _fingerprints = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
    private readonly object _sync = new object();

    /// <summary>Creates the store over <paramref name="repository"/> and loads the confirmations already there.</summary>
    /// <param name="repository">Where confirmation rows persist.</param>
    public ConfirmedActorStore(IRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
        _repository.AddType<ConfirmedActorData>();
        foreach (ConfirmedActorData row in _repository.RetrieveAll<ConfirmedActorData>().OrderBy(row => row.ConfirmedUtc))
        {
            if (!string.IsNullOrEmpty(row.Handle) && !string.IsNullOrEmpty(row.EccKeyFingerprint))
            {
                _fingerprints[row.Handle] = row.EccKeyFingerprint;
            }
        }
    }

    /// <summary>Records that <paramref name="handle"/> confirmed while holding the ECC key <paramref name="eccKeyFingerprint"/>.</summary>
    /// <param name="handle">The confirmed handle.</param>
    /// <param name="eccKeyFingerprint">The canonical fingerprint of its ECC key.</param>
    /// <param name="confirmedUtc">When the confirmation succeeded.</param>
    public void Record(string handle, string eccKeyFingerprint, DateTime confirmedUtc)
    {
        ArgumentException.ThrowIfNullOrEmpty(handle);
        ArgumentException.ThrowIfNullOrEmpty(eccKeyFingerprint);
        string fingerprint = eccKeyFingerprint.ToLowerInvariant();
        lock (_sync)
        {
            Dictionary<string, object> byHandle = new Dictionary<string, object> { { nameof(ConfirmedActorData.Handle), handle } };
            foreach (ConfirmedActorData earlier in _repository.Query<ConfirmedActorData>(byHandle).ToList())
            {
                _repository.Delete(earlier);
            }

            _repository.Create(new ConfirmedActorData { Handle = handle, EccKeyFingerprint = fingerprint, ConfirmedUtc = confirmedUtc });
            _fingerprints[handle] = fingerprint;
        }
    }

    /// <summary>Gets whether <paramref name="handle"/> confirmed while holding the key <paramref name="eccKeyFingerprint"/>.</summary>
    /// <param name="handle">The handle.</param>
    /// <param name="eccKeyFingerprint">The fingerprint of the key it presents, or null when unknown.</param>
    /// <returns>True only for a confirmed handle presenting the key it confirmed with.</returns>
    public bool IsConfirmed(string handle, string? eccKeyFingerprint)
    {
        return eccKeyFingerprint is not null
            && _fingerprints.TryGetValue(handle, out string? confirmed)
            && string.Equals(confirmed, eccKeyFingerprint.ToLowerInvariant(), StringComparison.Ordinal);
    }
}
