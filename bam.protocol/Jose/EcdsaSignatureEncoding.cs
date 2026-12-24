namespace Bam.Protocol;

/// <summary>
/// How an ES256 signature's two integers are written into a JWS.
/// </summary>
public enum EcdsaSignatureEncoding
{
    /// <summary>
    /// The 64-byte r‖s that JWS ES256 requires (RFC 7518 §3.4). WebCrypto, DPoP clients and OIDC libraries use it.
    /// </summary>
    Raw = 0,

    /// <summary>
    /// A DER <c>SEQUENCE { r, s }</c>. <c>BamJwtToken</c> has always signed this way, so its tokens and verifiers keep it.
    /// </summary>
    Der = 1,
}
