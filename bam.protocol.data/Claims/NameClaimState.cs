namespace Bam.Protocol.Claims;

/// <summary>
/// Where a <see cref="NameClaim"/> is in its life (bam.protocol#356).
/// </summary>
public enum NameClaimState
{
    /// <summary>The name belongs to a tenant and order; the tenant may mark it live.</summary>
    Claimed,

    /// <summary>
    /// The name is kept for the tenant and order that held it, typically while an onboarding undo runs. Nobody else
    /// can claim it; it can be unheld, reclaimed for the order it corrects, or released.
    /// </summary>
    Held,

    /// <summary>The name was given back and may be claimed again.</summary>
    Released,

    /// <summary>The name may never be claimed again.</summary>
    Retired,
}
