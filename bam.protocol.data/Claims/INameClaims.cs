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
/// <para>Each calling service proves itself with its own pinned key. A caller with no pinned key gets
/// <see cref="NameClaimRefusal.CallerNotAllowed"/> with a null <see cref="NameClaimResult.Refused.Current"/> from every
/// write, and <see cref="NameOwnerResult.Refused"/> with <see cref="NameClaimRefusal.CallerNotAllowed"/> from
/// <see cref="OwnerAsync"/>. Which marks a caller may write depends on the calling service
/// (<see cref="NameClaimRefusal.MarkNotAllowed"/>). <see cref="RemoveMemberMarkAsync"/> is for the identity service
/// only, and <see cref="HoldAsync"/>, <see cref="UnholdAsync"/>, <see cref="BeginUndoRemovalAsync"/>,
/// <see cref="FinishUndoAsync"/>, <see cref="ReclaimAsync"/> and <see cref="ReleaseAsync"/> for the identity service's
/// onboarding only (<see cref="NameClaimRefusal.CallerNotAllowed"/>).</para>
/// <para>When the identity service can't be reached, or its reply is lost, a call gives
/// <see cref="NameClaimRefusal.Unreachable"/> and never throws for that. The outcome of a write is then unknown: it may
/// have landed. The caller repeats the same call or reads the row; every write documents what its repeat gives, and a
/// repeat whose row already is what the call asks for gives <see cref="NameClaimResult.Applied"/> with the current
/// row.</para>
/// <para>A TenantId is refused with <see cref="NameClaimRefusal.InvalidTenantId"/> when it is malformed (when
/// <see cref="TenantIds.IsValid"/> is false for it: not a lowercase 26-character ULID) or is already used by another
/// holder, past or present, of this name or any other. The only sharing allowed is between an organization and its own
/// brands, which are claimed with the organization's TenantId. This is an interface, so the store that implements it
/// applies <see cref="TenantIds.IsValid"/>; onboarding makes new TenantIds with <see cref="TenantIds.New"/>.</para>
/// <para>Once the caller is allowed to make the call, every write on a row in <see cref="NameClaimState.Retired"/>
/// gives <see cref="NameClaimRefusal.Retired"/>, whatever tenant, order or undo it names, before any other condition
/// of the row is checked. A caller that isn't allowed gets <see cref="NameClaimRefusal.CallerNotAllowed"/> with a null
/// <see cref="NameClaimResult.Refused.Current"/> first, so a retired row tells it nothing.</para>
/// </remarks>
public interface INameClaims
{
    /// <summary>
    /// Claims a free name for a tenant and order in one atomic insert, before the organization or brand exists.
    /// Refused for an invalid, reserved or retired name (<see cref="NameClaimRefusal.InvalidName"/>,
    /// <see cref="NameClaimRefusal.Reserved"/>, <see cref="NameClaimRefusal.Retired"/>), a name an existing
    /// organization holds (<see cref="NameClaimRefusal.HeldByOrganization"/>), a name claimed by a different tenant or
    /// order or kind (<see cref="NameClaimRefusal.AlreadyClaimed"/>), a held name (<see cref="NameClaimRefusal.Held"/>,
    /// even for the tenant and order that hold it), and an invalid TenantId
    /// (<see cref="NameClaimRefusal.InvalidTenantId"/>): malformed (<see cref="TenantIds.IsValid"/>), or already used
    /// by another holder, past or present, including the holder of this name before it was released. A brand is
    /// claimed with its organization's TenantId, which is allowed.
    /// </summary>
    /// <remarks>Repeat: on a row still <see cref="NameClaimState.Claimed"/> by the same tenant, order and kind, gives
    /// <see cref="NameClaimResult.Applied"/> with the current row. A claim on a released row is never a repeat: the
    /// earlier holder's TenantId gets <see cref="NameClaimRefusal.InvalidTenantId"/>. Whether an organization may take
    /// back its own released brand is open on bam.protocol#356.</remarks>
    /// <param name="name">The name, lowercase only.</param>
    /// <param name="kind">What the name names.</param>
    /// <param name="tenantId">The holder's TenantId: a new one for an organization, the organization's for a
    /// brand.</param>
    /// <param name="orderKey">The order claiming it.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The claimed row, or why not.</returns>
    Task<NameClaimResult> ClaimAsync(string name, NameKind kind, string tenantId, string orderKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the row for a name, whatever its state. Never null: <see cref="NameOwnerResult.Found"/> with the row,
    /// <see cref="NameOwnerResult.NoClaim"/> when there is no row, or <see cref="NameOwnerResult.Refused"/> with
    /// <see cref="NameClaimRefusal.Unreachable"/>, <see cref="NameClaimRefusal.CallerNotAllowed"/>, or
    /// <see cref="NameClaimRefusal.InvalidName"/> for a name with capitals.
    /// <see cref="NameOwnerResult.NoClaim"/> doesn't mean the name is free: reserved names, retired handles and older
    /// organizations may have no row.
    /// </summary>
    /// <param name="name">The name, lowercase only.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The row, no row, or why there is no answer.</returns>
    Task<NameOwnerResult> OwnerAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a live mark to a claim the tenant holds. Refused for a name with no claim or a released one
    /// (<see cref="NameClaimRefusal.NotClaimed"/>), a claim of another tenant (<see cref="NameClaimRefusal.NotOwner"/>)
    /// and a held claim (<see cref="NameClaimRefusal.Held"/>). Which marks a caller may write depends on the calling
    /// service, and <see cref="NameMark.Member"/> requires <paramref name="acceptanceId"/> for an acceptance not
    /// recorded as refused (<see cref="NameClaimRefusal.MarkNotAllowed"/>).
    /// </summary>
    /// <remarks>Repeat: on a row still <see cref="NameClaimState.Claimed"/> by the tenant that already carries the
    /// mark, gives <see cref="NameClaimResult.Applied"/> with the current row and adds no second entry:
    /// <see cref="NameMark.Published"/> and <see cref="NameMark.Billed"/> are written once, and
    /// <see cref="NameMark.Member"/> once per acceptance. A held row is refused with <see cref="NameClaimRefusal.Held"/>
    /// even when it already carries the mark.</remarks>
    /// <param name="name">The name.</param>
    /// <param name="tenantId">The tenant that must own the claim.</param>
    /// <param name="mark">The mark.</param>
    /// <param name="acceptanceId">The acceptance, required for <see cref="NameMark.Member"/> and null otherwise.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The row with the mark, or why not.</returns>
    Task<NameClaimResult> MarkLiveAsync(string name, string tenantId, NameMark mark, string? acceptanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the <see cref="NameMark.Member"/> mark of one refused acceptance, and only that mark. For the identity
    /// service only (<see cref="NameClaimRefusal.CallerNotAllowed"/>), and only for an acceptance recorded as refused
    /// (<see cref="NameClaimRefusal.AcceptanceNotRefused"/>); a signed acceptance's mark is never removed. Refused for a
    /// name with no claim or a released one (<see cref="NameClaimRefusal.NotClaimed"/>) and a claim of another tenant
    /// (<see cref="NameClaimRefusal.NotOwner"/>).
    /// </summary>
    /// <remarks>Repeat: when the mark is already gone, gives <see cref="NameClaimResult.Applied"/> with the current
    /// row.</remarks>
    /// <param name="name">The name.</param>
    /// <param name="tenantId">The tenant that must own the claim.</param>
    /// <param name="acceptanceId">The refused acceptance whose mark goes.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The row without the mark, or why not.</returns>
    Task<NameClaimResult> RemoveMemberMarkAsync(string name, string tenantId, string acceptanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Holds a claim for an onboarding undo: only while it belongs to that tenant and order, with no mark but
    /// <see cref="NameMark.Published"/>. The held row records <paramref name="undoId"/> at stage
    /// <see cref="NameUndoStage.Holding"/>, with <see cref="NameClaimUndo.HeldUtc"/> set to now. Refused with <see cref="NameClaimRefusal.NotClaimed"/>,
    /// <see cref="NameClaimRefusal.NotOwner"/>, <see cref="NameClaimRefusal.WrongOrder"/>,
    /// <see cref="NameClaimRefusal.HasMarks"/>, or <see cref="NameClaimRefusal.WrongUndo"/> when it is already held by
    /// a different undo. For the identity service's onboarding only.
    /// </summary>
    /// <remarks>Repeat: on a row already held by the same tenant, order and undo, gives
    /// <see cref="NameClaimResult.Applied"/> with the current row, whatever the undo's stage, and leaves
    /// <see cref="NameClaimUndo.HeldUtc"/> alone.</remarks>
    /// <param name="name">The name.</param>
    /// <param name="tenantId">The tenant that must own the claim.</param>
    /// <param name="orderKey">The order that must own the claim.</param>
    /// <param name="undoId">The onboarding undo that holds it: the ledger's undo record id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The held row, or why not.</returns>
    Task<NameClaimResult> HoldAsync(string name, string tenantId, string orderKey, string undoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unholds a claim: only when the name is <see cref="NameClaimState.Held"/> by that same tenant and order;
    /// otherwise <see cref="NameClaimRefusal.NotClaimed"/>, <see cref="NameClaimRefusal.NotHeld"/>,
    /// <see cref="NameClaimRefusal.NotOwner"/> or <see cref="NameClaimRefusal.WrongOrder"/>. The store refuses it with
    /// <see cref="NameClaimRefusal.UndoRemovalStarted"/> once <see cref="BeginUndoRemovalAsync"/> has applied for the
    /// holding undo; the onboarding run also checks its ledger. It returns to <see cref="NameClaimState.Claimed"/> with
    /// <see cref="NameClaim.TenantId"/>, <see cref="NameClaim.OrderKey"/> and every mark unchanged, and the undo
    /// cleared. A caller that gets <see cref="NameClaimRefusal.UndoRemovalStarted"/> after a crash should treat the
    /// undo's removal as started and continue the undo, not stop. For the identity service's onboarding only.
    /// </summary>
    /// <remarks>Repeat: on a name already <see cref="NameClaimState.Claimed"/> by the same tenant and order, gives
    /// <see cref="NameClaimResult.Applied"/> with the current row, so a rerun after a crash can finish a refused
    /// undo.</remarks>
    /// <param name="name">The name.</param>
    /// <param name="tenantId">The tenant that holds it.</param>
    /// <param name="orderKey">The order that holds it.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The claimed row, or why not.</returns>
    Task<NameClaimResult> UnholdAsync(string name, string tenantId, string orderKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the undo holding the name is about to make its first ledgered removal, moving it to
    /// <see cref="NameUndoStage.Removing"/>. From then on the name can't be unheld. The onboarding run calls it for
    /// every name the undo holds (the organization's and each brand's) before its first ledgered removal, and calls it
    /// even when the undo has nothing to remove. Refused with <see cref="NameClaimRefusal.NotClaimed"/>,
    /// <see cref="NameClaimRefusal.NotHeld"/> or <see cref="NameClaimRefusal.WrongUndo"/>. For the identity service's
    /// onboarding only.
    /// </summary>
    /// <remarks>Repeat: on a row whose undo is already <see cref="NameUndoStage.Removing"/> or
    /// <see cref="NameUndoStage.Finished"/>, gives <see cref="NameClaimResult.Applied"/> with the current row.</remarks>
    /// <param name="name">The name.</param>
    /// <param name="undoId">The undo that holds it.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The row at <see cref="NameUndoStage.Removing"/>, or why not.</returns>
    Task<NameClaimResult> BeginUndoRemovalAsync(string name, string undoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the undo holding the name has finished, moving it from <see cref="NameUndoStage.Removing"/> to
    /// <see cref="NameUndoStage.Finished"/>. The name stays held; from then on it may be reclaimed for the order it
    /// corrects or released. Refused with <see cref="NameClaimRefusal.UndoRemovalNotStarted"/> while the undo is still
    /// at <see cref="NameUndoStage.Holding"/>, so no name becomes reclaimable without the store recording that removal
    /// began; and with <see cref="NameClaimRefusal.NotClaimed"/>, <see cref="NameClaimRefusal.NotHeld"/> or
    /// <see cref="NameClaimRefusal.WrongUndo"/>. For the identity service's onboarding only.
    /// </summary>
    /// <remarks>Repeat: on a row whose undo is already <see cref="NameUndoStage.Finished"/>, gives
    /// <see cref="NameClaimResult.Applied"/> with the current row.</remarks>
    /// <param name="name">The name.</param>
    /// <param name="undoId">The undo that holds it.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The row at <see cref="NameUndoStage.Finished"/>, or why not.</returns>
    Task<NameClaimResult> FinishUndoAsync(string name, string undoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reclaims a held name for a new order: only while it is held for the order it corrects
    /// (<see cref="NameClaimRefusal.NotClaimed"/>, <see cref="NameClaimRefusal.NotHeld"/>,
    /// <see cref="NameClaimRefusal.WrongOrder"/> otherwise), and refused with
    /// <see cref="NameClaimRefusal.UndoUnfinished"/> between <see cref="HoldAsync"/> and <see cref="FinishUndoAsync"/>.
    /// The new holder gets a new TenantId (<see cref="NameClaimRefusal.InvalidTenantId"/> for a malformed one by
    /// <see cref="TenantIds.IsValid"/> or one used by an earlier holder, the old one included). The row returns to
    /// <see cref="NameClaimState.Claimed"/> and keeps its <see cref="NameMark.Published"/> mark, so a name that is
    /// already public can't later be released. For the identity service's onboarding only.
    /// </summary>
    /// <remarks>Repeat: on a row already claimed by the same new tenant and order, gives
    /// <see cref="NameClaimResult.Applied"/> with the current row.</remarks>
    /// <param name="name">The name.</param>
    /// <param name="correctsOrderKey">The order the claim is held for, which the new order corrects.</param>
    /// <param name="newTenantId">The new holder's TenantId; never the old one.</param>
    /// <param name="newOrderKey">The new order.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The reclaimed row, or why not.</returns>
    Task<NameClaimResult> ReclaimAsync(string name, string correctsOrderKey, string newTenantId, string newOrderKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases a claim so the name can be claimed again, by a new holder: only for that tenant and order, with no
    /// marks at all (<see cref="NameClaimRefusal.NotClaimed"/>, <see cref="NameClaimRefusal.NotOwner"/>,
    /// <see cref="NameClaimRefusal.WrongOrder"/>, <see cref="NameClaimRefusal.HasMarks"/> otherwise). Refused with
    /// <see cref="NameClaimRefusal.UndoUnfinished"/> between <see cref="HoldAsync"/> and <see cref="FinishUndoAsync"/>.
    /// For the identity service's onboarding only.
    /// </summary>
    /// <remarks>Repeat: on a row already <see cref="NameClaimState.Released"/> by the same tenant and order, gives
    /// <see cref="NameClaimResult.Applied"/> with the current row.</remarks>
    /// <param name="name">The name.</param>
    /// <param name="tenantId">The tenant that must own the claim.</param>
    /// <param name="orderKey">The order that must own the claim.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The released row, or why not.</returns>
    Task<NameClaimResult> ReleaseAsync(string name, string tenantId, string orderKey, CancellationToken cancellationToken = default);
}
