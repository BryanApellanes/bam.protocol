namespace Bam.Protocol.Claims;

/// <summary>
/// Where a <see cref="NameClaim"/> is in its life (bam.protocol#356).
/// </summary>
/// <remarks>
/// <see cref="Claimed"/> is the zero value, so the identity service's API must require the field rather than let a
/// missing value read as owned.
/// </remarks>
public enum NameClaimState
{
    /// <summary>The name belongs to a tenant and order; the tenant may mark it live.</summary>
    Claimed,

    /// <summary>
    /// The name is kept for the tenant and order that held it while an onboarding undo runs; the row records the undo
    /// and its stage in <see cref="NameClaim.Undo"/>. Nobody else can claim it or mark it. It can be unheld before the
    /// undo starts removing, and reclaimed for the order it corrects or released once the undo has finished.
    /// </summary>
    Held,

    /// <summary>The name was given back and may be claimed again, by a new holder with a new TenantId.</summary>
    Released,

    /// <summary>
    /// The name may never be claimed again. No operation on <see cref="INameClaims"/> writes this state: retiring a
    /// name is the owner's action, to be added with bam.protocol#356.
    /// </summary>
    Retired,
}
