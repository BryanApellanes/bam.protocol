namespace Bam.Protocol.Claims;

/// <summary>
/// A sign that a claimed name is live somewhere outside the claim store. Marks decide what may still be undone:
/// <see cref="INameClaims.ReleaseAsync"/> needs a claim with no marks, and <see cref="INameClaims.HoldAsync"/> a claim
/// with no mark but <see cref="Published"/>. Which marks a caller may write depends on the calling service
/// (bam.protocol#356): the identity service writes <see cref="Published"/> and <see cref="Member"/>, the platform
/// writes <see cref="Published"/> and <see cref="Billed"/>.
/// </summary>
public enum NameMark
{
    /// <summary>The name is published, for example a certificate was approved for it.</summary>
    Published,

    /// <summary>The name has been billed.</summary>
    Billed,

    /// <summary>A member accepted an invitation under the name; the mark carries the acceptance id.</summary>
    Member,
}
