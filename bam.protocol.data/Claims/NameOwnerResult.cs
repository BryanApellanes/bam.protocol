namespace Bam.Protocol.Claims;

/// <summary>
/// What <see cref="INameClaims.OwnerAsync"/> gives back. It is never null and never throws for an outage or a refused
/// caller (bam.protocol#356).
/// </summary>
public abstract record NameOwnerResult
{
    /// <summary>Whether the name has a row.</summary>
    public abstract bool IsFound { get; }

    /// <summary>
    /// The name has a row, in whatever state.
    /// </summary>
    /// <param name="Claim">The row.</param>
    public sealed record Found(NameClaim Claim) : NameOwnerResult
    {
        /// <inheritdoc />
        public override bool IsFound => true;
    }

    /// <summary>
    /// The name has no row. That doesn't mean the name is free: reserved names, retired handles and organizations
    /// older than the claim store may have no row. Only <see cref="INameClaims.ClaimAsync"/> decides.
    /// </summary>
    public sealed record NoClaim : NameOwnerResult
    {
        /// <inheritdoc />
        public override bool IsFound => false;
    }

    /// <summary>
    /// No answer was given.
    /// </summary>
    /// <param name="Reason"><see cref="NameClaimRefusal.Unreachable"/> when the identity service couldn't be reached,
    /// <see cref="NameClaimRefusal.CallerNotAllowed"/> for a caller with no pinned key, or
    /// <see cref="NameClaimRefusal.InvalidName"/> for a name with capitals.</param>
    public sealed record Refused(NameClaimRefusal Reason) : NameOwnerResult
    {
        /// <inheritdoc />
        public override bool IsFound => false;
    }
}
