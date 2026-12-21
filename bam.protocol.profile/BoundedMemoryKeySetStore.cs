using Bam.Protocol.Data;
using Bam.Protocol.Data.Profile;

namespace Bam.Protocol.Profile;

/// <summary>
/// An in-memory key-set store for hosts whose actors live for one visit, such as a public demo
/// (bam.protocol#119). It implements both <see cref="IPublicKeySetResolver"/> and <see cref="IPublicKeySetRegistrar"/>,
/// so one instance backs registration and resolution.
/// <para>
/// It is single-process and keeps nothing across a restart. Every key set expires a fixed
/// <see cref="BoundedMemoryKeySetStoreOptions.KeySetLifetime"/> after it is registered, and the store holds at most
/// <see cref="BoundedMemoryKeySetStoreOptions.Capacity"/> live key sets. A handle or key longer than
/// <see cref="BoundedMemoryKeySetStoreOptions.MaxHandleLength"/> or <see cref="BoundedMemoryKeySetStoreOptions.MaxKeyLength"/>
/// is refused before it is parsed. So memory stays bounded whatever callers do.
/// </para>
/// <para>
/// Registration validates key material exactly as <see cref="PublicKeySetRegistrar"/> does (at least one key,
/// each parseable and of its slot's kind; an ECC-only key set is accepted). First registration wins over live key
/// sets, and key material maps to one live handle by canonical identity. An expired or removed key set is dropped
/// rather than kept as a tombstone: it never resolves again, and its handle and material are free to register
/// again. That is the difference from the persistent store, which blocklists revoked material. This store has no
/// revocation, so nothing is blocklisted.
/// </para>
/// <para>
/// Rotation isn't offered. A key set lives for one visit, so a visitor registers a new handle instead;
/// <see cref="Rotate"/> refuses with <see cref="InvalidKeySetRotationException"/>.
/// </para>
/// <para>
/// Safe from several threads: one lock covers every read and write. Key sets are copied in and out, so a caller
/// can't change a stored key set through an object it holds. No stored key is parsed while the lock is held: the store
/// indexes each key set's canonical key identities when it registers, and answers uniqueness and key-material lookups
/// from that index. The persistent store recomputes identity from each stored row because a row on disk can drift;
/// this store owns its copies, so the identities it computed at registration stay true.
/// </para>
/// </summary>
public sealed class BoundedMemoryKeySetStore : IPublicKeySetResolver, IPublicKeySetRegistrar
{
    private readonly object _lock = new object();
    private readonly Dictionary<string, StoredKeySet> _byHandle = new Dictionary<string, StoredKeySet>(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _handleByIdentity = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private ulong _nextId;

    /// <summary>
    /// Creates a store with the given bounds.
    /// </summary>
    /// <param name="options">The capacity and key-set lifetime; defaults when null.</param>
    /// <param name="timeProvider">The clock that measures lifetimes; <see cref="TimeProvider.System"/> when null.</param>
    /// <exception cref="ArgumentOutOfRangeException">The capacity or either length limit is below 1, or the lifetime is not positive.</exception>
    public BoundedMemoryKeySetStore(BoundedMemoryKeySetStoreOptions? options = null, TimeProvider? timeProvider = null)
    {
        Options = options ?? new BoundedMemoryKeySetStoreOptions();
        if (Options.Capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), Options.Capacity, "Capacity must be at least 1.");
        }
        if (Options.KeySetLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), Options.KeySetLifetime, "KeySetLifetime must be positive.");
        }
        if (Options.MaxHandleLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), Options.MaxHandleLength, "MaxHandleLength must be at least 1.");
        }
        if (Options.MaxKeyLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), Options.MaxKeyLength, "MaxKeyLength must be at least 1.");
        }
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Gets the bounds in force.</summary>
    public BoundedMemoryKeySetStoreOptions Options { get; }

    /// <summary>Gets how many live key sets the store holds now.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                SweepExpired(_time.GetUtcNow());
                return _byHandle.Count;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// A full store refuses every registration with <see cref="KeySetCapacityExceededException"/> before it looks at the
    /// handle or the key, so a full store doesn't tell a taken handle from a free one.
    /// </remarks>
    /// <exception cref="KeySetCapacityExceededException">The store already holds <see cref="BoundedMemoryKeySetStoreOptions.Capacity"/> live key sets.</exception>
    /// <exception cref="InvalidPublicKeySetException">The handle or a key is longer than the options allow, or the key material is refused.</exception>
    public PublicKeySetData Register(PublicKeySetData publicKeySetData)
    {
        ArgumentNullException.ThrowIfNull(publicKeySetData);
        string handle = publicKeySetData.KeySetHandle;
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new ArgumentException("A key set handle is required.", nameof(publicKeySetData));
        }
        // Lengths first, so oversized text is neither parsed nor stored.
        if (handle.Length > Options.MaxHandleLength)
        {
            throw new InvalidPublicKeySetException(TruncatedHandle(handle),
                $"A key set handle may be at most {Options.MaxHandleLength} characters.", null);
        }
        if ((publicKeySetData.PublicRsaKey?.Length ?? 0) > Options.MaxKeyLength || (publicKeySetData.PublicEccKey?.Length ?? 0) > Options.MaxKeyLength)
        {
            throw new InvalidPublicKeySetException(handle,
                $"Each public key may be at most {Options.MaxKeyLength} characters.", null);
        }
        KeySetHandles.ThrowIfInvalid(handle);
        if (string.IsNullOrEmpty(publicKeySetData.PublicRsaKey) && string.IsNullOrEmpty(publicKeySetData.PublicEccKey))
        {
            throw new InvalidPublicKeySetException(handle,
                $"A key set for handle '{handle}' must contain at least one public key (RSA or ECC).", null);
        }

        ValueTuple<string, Exception>? unparseable = PublicKeySetRegistrar.FindUnparseableKey(publicKeySetData);
        if (unparseable != null)
        {
            throw new InvalidPublicKeySetException(handle,
                $"The {unparseable.Value.Item1} public key presented for handle '{handle}' is not a parseable public key.",
                unparseable.Value.Item2);
        }

        string? mistypedSlot = PublicKeySetRegistrar.FindMistypedSlot(publicKeySetData);
        if (mistypedSlot != null)
        {
            throw new InvalidPublicKeySetException(handle,
                $"The {mistypedSlot} slot of the key set presented for handle '{handle}' does not hold {PublicKeySetRegistrar.DescribeExpectedKey(mistypedSlot)}.", null);
        }

        PublicKeySetData candidate = Copy(publicKeySetData);
        candidate.PublicRsaKey ??= string.Empty;
        candidate.PublicEccKey ??= string.Empty;
        PublicKeySetRegistrar.NormalizeServerControlledFields(candidate);
        candidate.LastRotatedUtc = null;
        IReadOnlyList<string> identities = KeyMaterialIdentity.CandidateIdentities(candidate);

        lock (_lock)
        {
            DateTimeOffset now = _time.GetUtcNow();
            SweepExpired(now);
            if (_byHandle.Count >= Options.Capacity)
            {
                // Not logged: a flood would write one line per refusal. The host sees the 429s.
                throw new KeySetCapacityExceededException(handle, Options.Capacity, EarliestExpiry() - now);
            }

            if (_byHandle.ContainsKey(handle) || _byHandle.Keys.Any(registered => KeySetHandles.AreCaseVariants(handle, registered)))
            {
                // A case variant of a registered handle is refused like the handle itself (bam.protocol#169).
                throw new PublicKeySetConflictException(handle);
            }

            foreach (string identity in identities)
            {
                if (_handleByIdentity.TryGetValue(identity, out string? owner))
                {
                    throw new PublicKeySetKeyMaterialConflictException(handle, owner);
                }
            }

            candidate.Created = now.UtcDateTime;
            candidate.Id = ++_nextId;
            _byHandle[handle] = new StoredKeySet(candidate, ExpiryFrom(now), identities);
            foreach (string identity in identities)
            {
                _handleByIdentity[identity] = handle;
            }
            return Copy(candidate);
        }
    }

    /// <summary>
    /// Refuses: this store doesn't rotate key sets (see the type's remarks).
    /// </summary>
    /// <param name="newKeySet">The key set to rotate to.</param>
    /// <param name="rotationSignature">The rotation proof.</param>
    /// <returns>Never returns.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="newKeySet"/> is null.</exception>
    /// <exception cref="InvalidKeySetRotationException">Always.</exception>
    public PublicKeySetData Rotate(PublicKeySetData newKeySet, byte[] rotationSignature)
    {
        ArgumentNullException.ThrowIfNull(newKeySet);
        throw new InvalidKeySetRotationException(newKeySet.KeySetHandle ?? string.Empty,
            "The in-memory key-set store doesn't rotate key sets; register a new handle instead.");
    }

    /// <inheritdoc />
    public PublicKeySetData? Resolve(string keySetHandle)
    {
        return ResolveByHandle(keySetHandle);
    }

    /// <inheritdoc />
    public PublicKeySetData? ResolveByHandle(string keySetHandle)
    {
        if (string.IsNullOrEmpty(keySetHandle))
        {
            return null;
        }
        lock (_lock)
        {
            SweepExpired(_time.GetUtcNow());
            return _byHandle.TryGetValue(keySetHandle, out StoredKeySet? stored) ? Copy(stored.KeySet) : null;
        }
    }

    /// <inheritdoc />
    public PublicKeySetData? ResolveByKeyMaterial(string publicKeyPem)
    {
        if (string.IsNullOrEmpty(publicKeyPem))
        {
            return null;
        }
        IReadOnlyList<string> identities = KeyMaterialIdentity.CandidateIdentities(new PublicKeySetData { KeySetHandle = string.Empty, PublicRsaKey = publicKeyPem, PublicEccKey = string.Empty });
        lock (_lock)
        {
            SweepExpired(_time.GetUtcNow());
            foreach (string identity in identities)
            {
                if (_handleByIdentity.TryGetValue(identity, out string? owner))
                {
                    return Copy(_byHandle[owner].KeySet);
                }
            }
            return null;
        }
    }

    /// <inheritdoc />
    public IEnumerable<PublicKeySetData> FindKeyMaterialClaims(PublicKeySetData candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        IReadOnlyList<string> identities = KeyMaterialIdentity.CandidateIdentities(candidate);
        List<PublicKeySetData> claims = new List<PublicKeySetData>();
        lock (_lock)
        {
            SweepExpired(_time.GetUtcNow());
            HashSet<string> owners = new HashSet<string>(StringComparer.Ordinal);
            foreach (string identity in identities)
            {
                if (_handleByIdentity.TryGetValue(identity, out string? owner)
                    && !string.Equals(owner, candidate.KeySetHandle, StringComparison.Ordinal)
                    && owners.Add(owner))
                {
                    claims.Add(Copy(_byHandle[owner].KeySet));
                }
            }
        }
        return claims.OrderBy(claim => claim.Created).ThenBy(claim => claim.Id).ToList();
    }

    /// <summary>
    /// Removes a handle's key set at once, before it expires. It never resolves again, and the handle and its
    /// key material are free to register again.
    /// </summary>
    /// <param name="keySetHandle">The handle to remove.</param>
    /// <returns>True when a live key set was removed; false when there was none.</returns>
    public bool Remove(string keySetHandle)
    {
        if (string.IsNullOrEmpty(keySetHandle))
        {
            return false;
        }
        lock (_lock)
        {
            SweepExpired(_time.GetUtcNow());
            return RemoveEntry(keySetHandle);
        }
    }

    /// <summary>Drops every key set whose lifetime has passed. Call only while holding the lock.</summary>
    private void SweepExpired(DateTimeOffset now)
    {
        List<string>? expired = null;
        foreach (KeyValuePair<string, StoredKeySet> entry in _byHandle)
        {
            if (now >= entry.Value.ExpiresUtc)
            {
                (expired ??= new List<string>()).Add(entry.Key);
            }
        }
        if (expired == null)
        {
            return;
        }
        foreach (string handle in expired)
        {
            RemoveEntry(handle);
        }
    }

    /// <summary>Removes a key set and its identities from the index. Call only while holding the lock.</summary>
    private bool RemoveEntry(string handle)
    {
        if (!_byHandle.Remove(handle, out StoredKeySet? stored))
        {
            return false;
        }
        foreach (string identity in stored.Identities)
        {
            _handleByIdentity.Remove(identity);
        }
        return true;
    }

    /// <summary>The earliest expiry among live key sets. Call only while holding the lock, with the store non-empty.</summary>
    private DateTimeOffset EarliestExpiry()
    {
        DateTimeOffset earliest = DateTimeOffset.MaxValue;
        foreach (StoredKeySet stored in _byHandle.Values)
        {
            if (stored.ExpiresUtc < earliest)
            {
                earliest = stored.ExpiresUtc;
            }
        }
        return earliest;
    }

    /// <summary>When a key set registered at <paramref name="now"/> expires; a lifetime the clock can't add never expires.</summary>
    private DateTimeOffset ExpiryFrom(DateTimeOffset now)
    {
        return Options.KeySetLifetime >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + Options.KeySetLifetime;
    }

    private static string TruncatedHandle(string handle)
    {
        return handle.Length <= 64 ? handle : handle.Substring(0, 64) + "...";
    }

    private static PublicKeySetData Copy(PublicKeySetData source)
    {
        return new PublicKeySetData
        {
            KeySetHandle = source.KeySetHandle,
            PublicRsaKey = source.PublicRsaKey,
            PublicEccKey = source.PublicEccKey,
            PublicRsaKeyFingerprint = source.PublicRsaKeyFingerprint,
            PublicEccKeyFingerprint = source.PublicEccKeyFingerprint,
            RevokedUtc = source.RevokedUtc,
            RevokedBy = source.RevokedBy,
            LastRotatedUtc = source.LastRotatedUtc,
            AuthorizedSuccessorFingerprint = source.AuthorizedSuccessorFingerprint,
            Created = source.Created,
            Uuid = source.Uuid,
            Cuid = source.Cuid,
            Id = source.Id,
        };
    }

    private sealed record StoredKeySet(PublicKeySetData KeySet, DateTimeOffset ExpiresUtc, IReadOnlyList<string> Identities);
}
