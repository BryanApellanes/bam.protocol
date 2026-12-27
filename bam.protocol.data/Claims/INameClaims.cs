namespace Bam.Protocol.Claims;

/// <summary>
/// The claim store for organization and brand names, owned by the identity service and served to other processes by
/// its API (bam.protocol#356). One row per name; organizations and brands share it.
/// </summary>
/// <remarks>
/// <para>Every write is one conditional write. <see cref="NameClaimResult.Applied"/> returns the row after the change;
/// <see cref="NameClaimResult.Refused"/> gives the reason and the current row, if any.</para>
/// <para>Names are lowercase only: a name with capitals is refused with <see cref="NameClaimRefusal.InvalidName"/>, not
/// folded.</para>
/// <para>Each calling service proves itself with its own pinned key. Which marks a caller may write depends on the
/// calling service (<see cref="NameClaimRefusal.MarkNotAllowed"/>). <see cref="HoldAsync"/>, <see cref="UnholdAsync"/>,
/// <see cref="ReclaimAsync"/> and <see cref="ReleaseAsync"/> are for the identity service's onboarding only
/// (<see cref="NameClaimRefusal.CallerNotAllowed"/>).</para>
/// <para>When the identity service can't be reached, every write gives
/// <see cref="NameClaimRefusal.Unreachable"/>; it never throws for that.</para>
/// </remarks>
public interface INameClaims
{
    /// <summary>
    /// Claims a free name for a tenant and order in one atomic insert, before the organization or brand exists.
    /// Refused for an invalid, reserved or retired name, a name an existing organization holds, and a name already
    /// claimed or held.
    /// </summary>
    /// <param name="name">The name, lowercase only.</param>
    /// <param name="kind">What the name names.</param>
    /// <param name="tenantId">The new owner's TenantId.</param>
    /// <param name="orderKey">The order claiming it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The claimed row, or why not.</returns>
    Task<NameClaimResult> ClaimAsync(string name, NameKind kind, string tenantId, string orderKey, CancellationToken ct);

    /// <summary>
    /// Gets the row for a name, whatever its state.
    /// </summary>
    /// <param name="name">The name, lowercase only.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The row, or null when the name has never been claimed.</returns>
    Task<NameClaim?> OwnerAsync(string name, CancellationToken ct);

    /// <summary>
    /// Adds a live mark to a claim the tenant holds. Refused for a tenant the claim doesn't belong to, and for a held
    /// or released claim. Which marks a caller may write depends on the calling service
    /// (<see cref="NameClaimRefusal.MarkNotAllowed"/>); <see cref="NameMark.Member"/> requires
    /// <paramref name="acceptanceId"/>.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="tenantId">The tenant that must own the claim.</param>
    /// <param name="mark">The mark.</param>
    /// <param name="acceptanceId">The acceptance, required for <see cref="NameMark.Member"/>.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The row with the mark, or why not.</returns>
    Task<NameClaimResult> MarkLiveAsync(string name, string tenantId, NameMark mark, string? acceptanceId, CancellationToken ct);

    /// <summary>
    /// Removes the <see cref="NameMark.Member"/> mark of one refused acceptance, and only that mark.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="tenantId">The tenant that must own the claim.</param>
    /// <param name="acceptanceId">The refused acceptance whose mark goes.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The row without the mark, or why not.</returns>
    Task<NameClaimResult> RemoveMemberMarkAsync(string name, string tenantId, string acceptanceId, CancellationToken ct);

    /// <summary>
    /// Holds a claim: only while it belongs to that tenant and order, with no mark but
    /// <see cref="NameMark.Published"/>. For the identity service's onboarding only.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="tenantId">The tenant that must own the claim.</param>
    /// <param name="orderKey">The order that must own the claim.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The held row, or why not.</returns>
    Task<NameClaimResult> HoldAsync(string name, string tenantId, string orderKey, CancellationToken ct);

    /// <summary>
    /// Unholds a claim: only when the name is <see cref="NameClaimState.Held"/> by that same tenant and order;
    /// otherwise <see cref="NameClaimRefusal.NotHeld"/>, <see cref="NameClaimRefusal.NotOwner"/> or
    /// <see cref="NameClaimRefusal.WrongOrder"/>. It returns to <see cref="NameClaimState.Claimed"/> with
    /// <see cref="NameClaim.TenantId"/>, <see cref="NameClaim.OrderKey"/> and every mark unchanged. It's idempotent:
    /// on a name already <see cref="NameClaimState.Claimed"/> by the same tenant and order it returns
    /// <see cref="NameClaimResult.Applied"/> with the current row, so a rerun after a crash can finish a refused undo.
    /// Callers must not unhold after an undo has removed anything; the onboarding run checks this in its ledger.
    /// For the identity service's onboarding only.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="tenantId">The tenant that holds it.</param>
    /// <param name="orderKey">The order that holds it.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The claimed row, or why not.</returns>
    Task<NameClaimResult> UnholdAsync(string name, string tenantId, string orderKey, CancellationToken ct);

    /// <summary>
    /// Reclaims a held name for a new order: only while it is held for the order it corrects, and the new holder gets a
    /// new TenantId. Refused with <see cref="NameClaimRefusal.UndoUnfinished"/> while an undo is unfinished. For the
    /// identity service's onboarding only.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="correctsOrderKey">The order the claim is held for, which the new order corrects.</param>
    /// <param name="newTenantId">The new holder's TenantId; never the old one.</param>
    /// <param name="newOrderKey">The new order.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The reclaimed row, or why not.</returns>
    Task<NameClaimResult> ReclaimAsync(string name, string correctsOrderKey, string newTenantId, string newOrderKey, CancellationToken ct);

    /// <summary>
    /// Releases a claim so the name can be claimed again: only for that tenant and order, with no marks at all.
    /// Refused with <see cref="NameClaimRefusal.UndoUnfinished"/> while an undo is unfinished. For the identity
    /// service's onboarding only.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="tenantId">The tenant that must own the claim.</param>
    /// <param name="orderKey">The order that must own the claim.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The released row, or why not.</returns>
    Task<NameClaimResult> ReleaseAsync(string name, string tenantId, string orderKey, CancellationToken ct);
}
