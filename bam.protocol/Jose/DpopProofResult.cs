namespace Bam.Protocol;

/// <summary>
/// The outcome of <see cref="DpopProofVerifier.VerifyAsync"/>.
/// </summary>
/// <param name="Status">Why the proof was accepted or refused.</param>
/// <param name="Proof">The proof, when <paramref name="Status"/> is <see cref="DpopProofStatus.Valid"/>.</param>
public sealed record DpopProofResult(DpopProofStatus Status, DpopProof? Proof)
{
    /// <summary>
    /// Gets whether the proof was accepted.
    /// </summary>
    public bool IsValid => Status == DpopProofStatus.Valid && Proof is not null;

    /// <summary>
    /// A refusal.
    /// </summary>
    /// <param name="status">Why.</param>
    /// <returns>The result.</returns>
    public static DpopProofResult Refused(DpopProofStatus status) => new DpopProofResult(status, null);
}
