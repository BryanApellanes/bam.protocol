namespace Bam.Protocol.AspNetCore;

/// <summary>
/// An <see cref="IActorAdmission"/> that admits exactly the actors that confirmed possession of their keys, and only with
/// the ECC key they held when they confirmed.
/// </summary>
/// <remarks>
/// This is open enrollment gated on proof of possession: anyone may register a key set, and a registration becomes access
/// once <c>/actor/confirm</c> succeeds for it (recorded by <see cref="RecordingAccountConfirmation"/>). A null fingerprint
/// is refused, as the <see cref="IActorAdmission"/> contract requires of an admission bound to a key. A rotated key holds
/// no access until the handle confirms again.
/// </remarks>
public sealed class ConfirmedActorAdmission : IActorAdmission
{
    private readonly ConfirmedActorStore _store;

    /// <summary>Creates the admission over <paramref name="store"/>.</summary>
    /// <param name="store">The recorded confirmations.</param>
    public ConfirmedActorAdmission(ConfirmedActorStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <inheritdoc />
    public bool IsAdmitted(IActor actor, string? keyFingerprint)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return _store.IsConfirmed(actor.Handle, keyFingerprint);
    }
}
