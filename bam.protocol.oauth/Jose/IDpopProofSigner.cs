namespace Bam.Protocol;

/// <summary>
/// Signs DPoP proofs (RFC 9449) with one key, wherever that key is held: <see cref="DpopProofSigner"/> holds it in
/// memory, and <see cref="DeviceKeyDpopProofSigner"/> signs through an <see cref="Bam.Encryption.DeviceKeys.IDeviceKeyStore"/>,
/// so the key can stay in a TPM, a Secure Enclave or an Android Keystore (bam.protocol#344).  The token client, the
/// token session and the HTTP handler take this interface, so either can sign for them.
/// </summary>
public interface IDpopProofSigner
{
    /// <summary>Gets the public key, as proofs carry it.</summary>
    Jwk Jwk { get; }

    /// <summary>Gets the key's RFC 7638 thumbprint: the <c>jkt</c> (and authorize's <c>dpop_jkt</c>) a provider binds to.</summary>
    string Thumbprint { get; }

    /// <summary>Makes a proof for one request.  The proof is the one <see cref="DpopProofSigner.Proof"/> describes.</summary>
    /// <param name="method">The request's method, such as <c>POST</c>.</param>
    /// <param name="uri">The request's absolute http or https URI; <c>htu</c> keeps only its scheme, host, port and path.</param>
    /// <param name="now">The time to stamp, written in whole seconds.</param>
    /// <param name="accessToken">The access token the request presents, for <c>ath</c>; null at the token endpoint.</param>
    /// <param name="nonce">The server's DPoP nonce, when it asked for one.</param>
    /// <param name="cancellationToken">Cancels the signature, including an operating-system prompt a key may show.</param>
    /// <returns>The compact JWS proof, for the request's <c>DPoP</c> header.</returns>
    /// <exception cref="ArgumentException"><paramref name="method"/> is empty or white space, or <paramref name="uri"/> isn't an
    /// absolute http or https URI.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">The key can't sign: it was refused, failed, or is
    /// gone.  An implementation reports every signing failure as this type or one derived from it (a device key's
    /// <see cref="Bam.Encryption.DeviceKeys.DeviceKeySigningException"/> is one), and the token client, the token session
    /// and the HTTP handler turn it into an <see cref="Bam.Protocol.Client.Oauth.OauthClientException"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    Task<string> ProofAsync(string method, Uri uri, DateTimeOffset now, string? accessToken = null, string? nonce = null, CancellationToken cancellationToken = default);
}
