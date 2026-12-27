namespace Bam.Protocol;

/// <summary>
/// The time limits <see cref="DpopProofVerifier"/> applies.
/// </summary>
public sealed record DpopProofOptions
{
    /// <summary>
    /// Gets how old a proof's <c>iat</c> may be. Sixty seconds by default (design threeheadz-tracker#84).
    /// </summary>
    public TimeSpan MaxAge { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets how far in the future a proof's <c>iat</c> may be, for a client whose clock runs ahead. Five seconds by
    /// default.
    /// </summary>
    public TimeSpan FutureSkew { get; init; } = TimeSpan.FromSeconds(5);
}
