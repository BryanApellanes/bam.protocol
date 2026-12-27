namespace Bam.Protocol.Claims;

/// <summary>
/// What an <see cref="INameClaims"/> write gives back. Each write is one conditional statement, and a refusal never
/// throws (bam.protocol#356).
/// </summary>
public abstract record NameClaimResult
{
    /// <summary>Whether the write applied.</summary>
    public abstract bool IsApplied { get; }

    /// <summary>
    /// The write applied, or the row already was what the call asked for (a repeat).
    /// </summary>
    /// <param name="Claim">The row after the change.</param>
    public sealed record Applied(NameClaim Claim) : NameClaimResult
    {
        /// <inheritdoc />
        public override bool IsApplied => true;
    }

    /// <summary>
    /// The write was refused. Nothing changed, except for <see cref="NameClaimRefusal.Unreachable"/>, whose outcome is
    /// unknown: repeat the same call or read the row.
    /// </summary>
    /// <param name="Reason">Why.</param>
    /// <param name="Current">The current row for the name, if there is one. Always null for
    /// <see cref="NameClaimRefusal.CallerNotAllowed"/> and <see cref="NameClaimRefusal.Unreachable"/>.</param>
    public sealed record Refused(NameClaimRefusal Reason, NameClaim? Current) : NameClaimResult
    {
        /// <inheritdoc />
        public override bool IsApplied => false;
    }
}
