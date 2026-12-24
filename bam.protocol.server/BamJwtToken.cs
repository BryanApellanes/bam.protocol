using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto;

namespace Bam.Protocol.Server;

/// <summary>
/// Represents a BAM JWT token for session-based authentication using ECDSA signatures.
/// </summary>
public class BamJwtToken
{
    /// <summary>
    /// The claim name carrying <see cref="KeyFingerprint"/>: the canonical fingerprint of the actor's
    /// registered ECC public key a server-issued token is bound to (design threeheadz-tracker#30).
    /// Optional and absent by default, so tokens without a binding decode exactly as before.
    /// </summary>
    public const string KeyFingerprintClaim = "kfp";

    /// <summary>
    /// Initializes a new instance of the <see cref="BamJwtToken"/> class.
    /// </summary>
    /// <param name="sessionId">The session identifier.</param>
    /// <param name="actorHandle">The actor handle (subject).</param>
    /// <param name="issuer">The token issuer.</param>
    /// <param name="expiry">The token lifetime. Defaults to one hour.</param>
    public BamJwtToken(string sessionId, string actorHandle, string issuer, TimeSpan? expiry = null)
    {
        SessionId = sessionId;
        ActorHandle = actorHandle;
        Issuer = issuer;
        IssuedAt = DateTimeOffset.UtcNow;
        Expiry = IssuedAt + (expiry ?? TimeSpan.FromHours(1));
    }

    /// <summary>
    /// Gets or sets the session identifier.
    /// </summary>
    public string SessionId { get; set; }

    /// <summary>
    /// Gets or sets the actor handle (subject claim).
    /// </summary>
    public string ActorHandle { get; set; }

    /// <summary>
    /// Gets or sets the token issuer.
    /// </summary>
    public string Issuer { get; set; }

    /// <summary>
    /// Gets or sets the time at which the token was issued.
    /// </summary>
    public DateTimeOffset IssuedAt { get; set; }

    /// <summary>
    /// Gets or sets the token expiration time.
    /// </summary>
    public DateTimeOffset Expiry { get; set; }

    /// <summary>
    /// Gets or sets the canonical fingerprint of the registered ECC public key this token is bound
    /// to (the <c>kfp</c> claim), or null for a token with no key binding. Set by server-side
    /// issuance; verifiers compare it against the subject's ACTIVE key set so rotation or revocation
    /// invalidates the token.
    /// </summary>
    public string? KeyFingerprint { get; set; }

    /// <summary>
    /// Gets or sets the audience the token is meant for (the <c>aud</c> claim), or null for none. A host that
    /// sets <c>ActorAuthenticationOptions.ClientTokenAudience</c> accepts a client-signed token only when this
    /// equals it. Only the single-string form of <c>aud</c> is read; RFC 7519's array form decodes as null, so a host
    /// that requires an audience refuses it (fail closed).
    /// </summary>
    public string? Audience { get; set; }

    /// <summary>
    /// Encodes this token as a signed JWT string using the specified private key. The header is
    /// <c>{"alg":"ES256","typ":"JWT"}</c> and the signature is DER-encoded ECDSA, as before bam.protocol#315.
    /// </summary>
    /// <param name="privateKey">The ECDSA private key to sign the token with. It must be P-256: ES256 names that curve,
    /// and since bam.protocol#315 another curve is refused rather than signed with.</param>
    /// <returns>The encoded JWT string.</returns>
    /// <exception cref="ArgumentException"><paramref name="privateKey"/> isn't a P-256 private key.</exception>
    public string Encode(AsymmetricKeyParameter privateKey)
    {
        Dictionary<string, object> header = new Dictionary<string, object>
        {
            ["alg"] = Es256CompactJws.Algorithm,
            ["typ"] = "JWT",
        };

        Dictionary<string, object> claims = new Dictionary<string, object>
        {
            ["sub"] = ActorHandle,
            ["sid"] = SessionId,
            ["iss"] = Issuer,
            ["iat"] = IssuedAt.ToUnixTimeSeconds(),
            ["exp"] = Expiry.ToUnixTimeSeconds(),
        };
        if (!string.IsNullOrEmpty(KeyFingerprint))
        {
            claims[KeyFingerprintClaim] = KeyFingerprint;
        }

        if (!string.IsNullOrEmpty(Audience))
        {
            claims["aud"] = Audience;
        }

        // DER signatures, as BamJwtToken has always written them; JWS ES256 proper is raw (bam.protocol#315).
        return Es256CompactJws.Sign(header, claims, privateKey, EcdsaSignatureEncoding.Der);
    }

    /// <summary>
    /// Decodes a JWT string into a <see cref="BamJwtToken"/> without verifying the signature.
    /// </summary>
    /// <param name="token">The JWT string to decode.</param>
    /// <returns>The decoded token.</returns>
    public static BamJwtToken Decode(string token)
    {
        string[] parts = token.Split('.');
        if (parts.Length != 3)
        {
            throw new ArgumentException("Invalid JWT token format.");
        }

        string payloadJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));
        using JsonDocument doc = JsonDocument.Parse(payloadJson);
        JsonElement root = doc.RootElement;

        string sub = root.GetProperty("sub").GetString() ?? string.Empty;
        string sid = root.GetProperty("sid").GetString() ?? string.Empty;
        string iss = root.GetProperty("iss").GetString() ?? string.Empty;
        long iat = root.GetProperty("iat").GetInt64();
        long exp = root.GetProperty("exp").GetInt64();
        string? keyFingerprint = root.TryGetProperty(KeyFingerprintClaim, out JsonElement fingerprintElement)
            ? fingerprintElement.GetString()
            : null;

        string? audience = root.TryGetProperty("aud", out JsonElement audienceElement) && audienceElement.ValueKind == JsonValueKind.String
            ? audienceElement.GetString()
            : null;

        return new BamJwtToken(sid, sub, iss)
        {
            IssuedAt = DateTimeOffset.FromUnixTimeSeconds(iat),
            Expiry = DateTimeOffset.FromUnixTimeSeconds(exp),
            KeyFingerprint = keyFingerprint,
            Audience = audience,
        };
    }

    /// <summary>
    /// Verifies the signature of a JWT string using the specified public key. Since bam.protocol#315 the header must name
    /// <c>alg</c> <c>ES256</c> exactly and the key must be P-256; a token with no <c>alg</c>, another value (<c>es256</c>
    /// included), or another curve is refused, where earlier versions ignored the header. The C# client, bam.js and bam.py
    /// all write <c>{"alg":"ES256","typ":"JWT"}</c> (spec/actor-auth.md).
    /// </summary>
    /// <param name="token">The JWT string to verify.</param>
    /// <param name="publicKey">The ECDSA public key to verify the signature against.</param>
    /// <returns>True if the signature is valid; otherwise false, never an exception.</returns>
    public static bool Verify(string token, AsymmetricKeyParameter publicKey)
    {
        return Es256CompactJws.Verify(token, publicKey, EcdsaSignatureEncoding.Der);
    }

    private static byte[] Base64UrlDecode(string input)
    {
        string base64 = input.Replace('-', '+').Replace('_', '/');
        switch (base64.Length % 4)
        {
            case 2: base64 += "=="; break;
            case 3: base64 += "="; break;
        }
        return Convert.FromBase64String(base64);
    }
}
