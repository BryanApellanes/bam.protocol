namespace Bam.Protocol;

/// <summary>
/// A DPoP proof (RFC 9449) that passed <see cref="DpopProofVerifier"/>.
/// </summary>
/// <param name="Jwk">The public key the proof carries and was signed with.</param>
/// <param name="Jkt">The key's RFC 7638 thumbprint: what an access token's <c>cnf.jkt</c> must equal.</param>
/// <param name="Htm">The HTTP method the proof is for.</param>
/// <param name="Htu">The URI the proof is for, as it was written.</param>
/// <param name="Iat">When the client made the proof.</param>
/// <param name="Jti">The proof's one-time id.</param>
/// <param name="Ath">The access-token hash the proof carries, or null.</param>
public sealed record DpopProof(Jwk Jwk, string Jkt, string Htm, string Htu, DateTimeOffset Iat, string Jti, string? Ath);
