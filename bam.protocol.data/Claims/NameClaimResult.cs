namespace Bam.Protocol.Claims;

/// <summary>
/// What an <see cref="INameClaims"/> write gives back. Each write is one conditional statement: it either applied or
/// it didn't, and a refusal never throws (bam.protocol#356).
/// </summary>
public abstract record NameClaimResult
{
    /// <summary>Whether the write applied.</summary>
    public abstract bool IsApplied { get; }

    /// <summary>
    /// The write applied.
    /// </summary>
    /// <param name="Claim">The row after the change.</param>
    public sealed record Applied(NameClaim Claim) : NameClaimResult
    {
        /// <inheritdoc />
        public override bool IsApplied => true;
    }

    /// <summary>
    /// The write was refused and nothing changed.
    /// </summary>
    /// <param name="Reason">Why.</param>
    /// <param name="Current">The current row for the name, if there is one.</param>
    public sealed record Refused(NameClaimRefusal Reason, NameClaim? Current) : NameClaimResult
    {
        /// <inheritdoc />
        public override bool IsApplied => false;
    }
}
