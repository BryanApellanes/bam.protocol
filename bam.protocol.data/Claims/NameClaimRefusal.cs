namespace Bam.Protocol.Claims;

/// <summary>
/// Why an <see cref="INameClaims"/> write was refused (bam.protocol#356).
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

    /// <summary>Another tenant or order has already claimed the name.</summary>
    AlreadyClaimed,

    /// <summary>The name is held and can't be claimed or marked.</summary>
    Held,

    /// <summary>The operation needs a held claim and this one isn't held.</summary>
    NotHeld,

    /// <summary>The claim belongs to another tenant.</summary>
    NotOwner,

    /// <summary>The claim belongs to this tenant but another order, or isn't held for the order being corrected.</summary>
    WrongOrder,

    /// <summary>The claim has marks that the operation doesn't allow.</summary>
    HasMarks,

    /// <summary>An undo is unfinished; reclaim and release wait until it ends.</summary>
    UndoUnfinished,

    /// <summary>The calling service may not perform the operation; hold, unhold, reclaim and release are for the
    /// identity service's onboarding only.</summary>
    CallerNotAllowed,

    /// <summary>The calling service may not write this mark, or a mark was asked for without what it needs (a
    /// <see cref="NameMark.Member"/> mark without an acceptance id).</summary>
    MarkNotAllowed,

    /// <summary>The identity service that owns the claim store couldn't be reached.</summary>
    Unreachable,
}
