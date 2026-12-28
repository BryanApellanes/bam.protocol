namespace Bam.Protocol.Claims;

/// <summary>
/// Why an <see cref="INameClaims"/> call was refused (bam.protocol#356).
/// </summary>
public enum NameClaimRefusal
{
    /// <summary>The name isn't a valid name; input with capitals is refused here, never folded to lowercase.</summary>
    InvalidName,

    /// <summary>The name is reserved: levels, www, api, admin, mail names, existing subdomains, catalog handles, or a
    /// name reserved for an order that the caller may not claim.</summary>
    Reserved,

    /// <summary>The name is retired and may never be claimed again: <see cref="INameClaims.ClaimAsync"/> on a retired
    /// handle and, once the caller is allowed to make the call, every write on a row in
    /// <see cref="NameClaimState.Retired"/>, whatever tenant, order or undo it names, before any other condition of the
    /// row is checked. A caller that isn't allowed gets <see cref="CallerNotAllowed"/> instead.</summary>
    Retired,

    /// <summary>An existing organization already holds the name.</summary>
    HeldByOrganization,

    /// <summary>The name is claimed by a different tenant, order or kind. A repeat of the same claim (same tenant,
    /// order and kind, on a row still <see cref="NameClaimState.Claimed"/>) isn't refused: it gives
    /// <see cref="NameClaimResult.Applied"/> with the current row.</summary>
    AlreadyClaimed,

    /// <summary>The name is held and can't be claimed or marked.</summary>
    Held,

    /// <summary>The operation needs a held claim and this one isn't held.</summary>
    NotHeld,

    /// <summary>The name has no claim to act on: there is no row, or its claim was released. Given by
    /// <see cref="INameClaims.MarkLiveAsync"/>, <see cref="INameClaims.RemoveMemberMarkAsync"/>,
    /// <see cref="INameClaims.HoldAsync"/>, <see cref="INameClaims.UnholdAsync"/>,
    /// <see cref="INameClaims.BeginUndoRemovalAsync"/>, <see cref="INameClaims.FinishUndoAsync"/>,
    /// <see cref="INameClaims.ReclaimAsync"/> and <see cref="INameClaims.ReleaseAsync"/>.</summary>
    NotClaimed,

    /// <summary>The claim belongs to another tenant.</summary>
    NotOwner,

    /// <summary>The claim belongs to this tenant but another order, or isn't held for the order being corrected.</summary>
    WrongOrder,

    /// <summary>The claim is held by a different onboarding undo than the one named.</summary>
    WrongUndo,

    /// <summary>The TenantId is malformed (<see cref="TenantIds.IsValid"/> is false for it: not a lowercase
    /// 26-character ULID), or is already used by another holder, past or present, of this name or any other: including
    /// the holder of this name before it was released or reclaimed. The only sharing allowed is between an
    /// organization and its own brands. The store that implements <see cref="INameClaims"/> applies
    /// <see cref="TenantIds.IsValid"/>.</summary>
    InvalidTenantId,

    /// <summary>The claim has marks that the operation doesn't allow.</summary>
    HasMarks,

    /// <summary>The onboarding undo holding the name is unfinished: between <see cref="INameClaims.HoldAsync"/> and
    /// <see cref="INameClaims.FinishUndoAsync"/>, reclaim and release are refused.</summary>
    UndoUnfinished,

    /// <summary>The onboarding undo holding the name has begun removing (or has finished), so the name can no longer
    /// be unheld.</summary>
    UndoRemovalStarted,

    /// <summary>The onboarding undo holding the name hasn't begun removing (it is at
    /// <see cref="NameUndoStage.Holding"/>), so it can't be finished: <see cref="INameClaims.BeginUndoRemovalAsync"/>
    /// comes first, even for an undo with nothing to remove.</summary>
    UndoRemovalNotStarted,

    /// <summary>The acceptance isn't recorded as refused, so its <see cref="NameMark.Member"/> mark can't be removed.
    /// A signed acceptance's mark is never removed.</summary>
    AcceptanceNotRefused,

    /// <summary>The calling service may not perform the operation: it has no pinned key, or the operation is for the
    /// identity service (or its onboarding) only.</summary>
    CallerNotAllowed,

    /// <summary>The calling service may not write this mark, or the mark can't be written as asked: a
    /// <see cref="NameMark.Member"/> mark without an acceptance id, or for an acceptance recorded as refused.</summary>
    MarkNotAllowed,

    /// <summary>
    /// The identity service that owns the claim store couldn't be reached, or its reply was lost. The outcome is
    /// unknown: a write may have landed. Repeat the same call, whose repeat outcome each method documents, or read the
    /// row with <see cref="INameClaims.OwnerAsync"/>.
    /// </summary>
    Unreachable,
}
