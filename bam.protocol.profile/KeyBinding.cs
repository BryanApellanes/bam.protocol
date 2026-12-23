namespace Bam.Protocol.Profile;

/// <summary>
/// One key's two names (bam.protocol#315, design threeheadz-tracker#84 A3): <see cref="Jkt"/>, its RFC 7638 thumbprint,
/// which standard DPoP resource servers check as <c>cnf.jkt</c>; and <see cref="Kfp"/>, bam's canonical DER-SPKI
/// fingerprint, which bam hosts check. Built from the one key, so the two can't disagree.
/// </summary>
/// <param name="Jkt">The RFC 7638 thumbprint.</param>
/// <param name="Kfp">The <see cref="PublicKeyFingerprint.Of"/> fingerprint.</param>
public sealed record KeyBinding(string Jkt, string Kfp)
{
    /// <summary>
    /// Gets the binding of a JWK.
    /// </summary>
    /// <param name="jwk">The key.</param>
    /// <returns>The binding.</returns>
    public static KeyBinding Of(Jwk jwk)
    {
        ArgumentNullException.ThrowIfNull(jwk);
        string kfp = PublicKeyFingerprint.Of(jwk.ToPem()) ?? throw new ArgumentException("The key has no fingerprint.", nameof(jwk));
        return new KeyBinding(jwk.Thumbprint(), kfp);
    }

    /// <summary>
    /// Gets the binding of a P-256 public key given as PEM.
    /// </summary>
    /// <param name="publicKeyPem">The public key PEM.</param>
    /// <returns>The binding.</returns>
    public static KeyBinding Of(string publicKeyPem)
    {
        return Of(Jwk.FromPem(publicKeyPem));
    }
}
