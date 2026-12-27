namespace Bam.Protocol.Claims;

/// <summary>
/// What a claimed name names. Organization handles and brand names share one claim store, so a name claimed as one
/// kind can't be claimed as the other (bam.protocol#356).
/// </summary>
public enum NameKind
{
    /// <summary>The name is an organization's handle.</summary>
    Organization,

    /// <summary>The name is a brand's handle.</summary>
    Brand,
}
