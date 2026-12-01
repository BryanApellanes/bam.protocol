using Bam.Protocol.Data;
using Bam.Protocol.Profile;
using Bam.UserAccounts;

namespace Bam.Protocol.AspNetCore;

/// <summary>
/// An <see cref="IAccountConfirmation"/> that records every successful confirmation in a <see cref="ConfirmedActorStore"/>,
/// pinned to the ECC key the handle's key set holds at that moment, so <see cref="ConfirmedActorAdmission"/> can admit it.
/// </summary>
/// <remarks>
/// <see cref="IAccountConfirmation"/> itself records nothing that can be asked later. This decorates the configured flow
/// without changing it: challenges and verification are the inner flow's, and only its <c>Confirmed</c> results are recorded.
/// A confirmed handle whose key set has no ECC key is not recorded, since there would be no key to admit it with.
/// </remarks>
public sealed class RecordingAccountConfirmation : IAccountConfirmation
{
    private readonly IAccountConfirmation _inner;
    private readonly IPublicKeySetResolver _keySets;
    private readonly ConfirmedActorStore _store;
    private readonly TimeProvider _clock;

    /// <summary>Creates the decorator.</summary>
    /// <param name="inner">The confirmation flow to record.</param>
    /// <param name="keySets">Resolves the confirmed handle's current key set.</param>
    /// <param name="store">Where confirmations are recorded.</param>
    /// <param name="clock">The clock for confirmation times; defaults to the system clock.</param>
    public RecordingAccountConfirmation(IAccountConfirmation inner, IPublicKeySetResolver keySets, ConfirmedActorStore store, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(keySets);
        ArgumentNullException.ThrowIfNull(store);
        _inner = inner;
        _keySets = keySets;
        _store = store;
        _clock = clock ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public ConfirmationChallenge CreateChallenge(string personHandle)
    {
        return _inner.CreateChallenge(personHandle);
    }

    /// <inheritdoc />
    public ConfirmationResult VerifySignedChallenge(string personHandle, byte[] signedChallenge)
    {
        ConfirmationResult result = _inner.VerifySignedChallenge(personHandle, signedChallenge);
        if (result.Confirmed)
        {
            string? fingerprint = PublicKeyFingerprint.Of(_keySets.ResolveByHandle(personHandle)?.PublicEccKey);
            if (fingerprint is not null)
            {
                _store.Record(personHandle, fingerprint, _clock.GetUtcNow().UtcDateTime);
            }
        }

        return result;
    }
}
