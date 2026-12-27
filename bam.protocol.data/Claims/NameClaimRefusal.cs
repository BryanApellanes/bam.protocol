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

    /// <summary>The name is a retired handle and may never be claimed again.</summary>
    Retired,

    /// <summary>An existing organization already holds the name.</summary>
    HeldByOrganization,

    /// <summary>The name is claimed by a different tenant or order. A repeat of the same claim by the same tenant and
    /// order isn't refused: it gives <see cref="NameClaimResult.Applied"/> with the current row.</summary>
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

    /// <summary>The TenantId is malformed (not a lowercase 26-character ULID), or was used by an earlier holder of
    /// this name or of a different name. An organization's brands share its TenantId; that is the same holder, so it
    /// isn't refused.</summary>
    InvalidTenantId,

    /// <summary>The claim has marks that the operation doesn't allow.</summary>
    HasMarks,

    /// <summary>The onboarding undo holding the name is unfinished: between <see cref="INameClaims.HoldAsync"/> and
    /// <see cref="INameClaims.FinishUndoAsync"/>, reclaim and release are refused.</summary>
    UndoUnfinished,

    /// <summary>The onboarding undo holding the name has begun removing (or has finished), so the name can no longer
    /// be unheld.</summary>
    UndoRemovalStarted,

    /// <summary>The acceptance isn't recorded as refused, so its <see cref="NameMark.Member"/> mark can't be removed.
    /// A signed acceptance's mark is never removed.</summary>
    AcceptanceNotRefused,

    /// <summary>The calling service may not perform the operation: it has no pinned key, or the operation is for the
    /// identity service (or its onboarding) only.</summary>
    CallerNotAllowed,

    /// <summary>The calling service may not write this mark, or a mark was asked for without what it needs (a
    /// <see cref="NameMark.Member"/> mark without an acceptance id).</summary>
    MarkNotAllowed,

    /// <summary>
    /// The identity service that owns the claim store couldn't be reached, or its reply was lost. The outcome is
    /// unknown: a write may have landed. Repeat the same call, whose repeat outcome each method documents, or read the
    /// row with <see cref="INameClaims.OwnerAsync"/>.
    /// </summary>
    Unreachable,
}
