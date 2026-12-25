using System.Security.Cryptography;
using Bam.Encryption;
using Bam.Protocol.Accounts;

namespace Bam.Protocol;

/// <summary>
/// The client half of DPoP (RFC 9449; bam.protocol#320): a P-256 key pair and the proofs it signs, so a relying party,
/// the <c>bam</c> CLI or an agent can bind the tokens a provider issues to a key it holds.  Its proofs are the ones
/// <see cref="DpopProofVerifier"/> accepts: <c>typ: dpop+jwt</c>, ES256, the public key in the header, and
/// <c>htm</c>, <c>htu</c>, a whole-second <c>iat</c> and a fresh <c>jti</c>, plus <c>ath</c> when an access token is
/// presented and <c>nonce</c> when the server asked for one.
/// <para>
/// Keep one signer per sign-in, since its thumbprint (<see cref="Thumbprint"/>) is what the provider binds codes and
/// tokens to.  <see cref="ToPkcs8"/> and <see cref="FromPkcs8"/> carry the private key between requests; whoever stores
/// it must keep it secret (sealed, never in the browser).
/// </para>
/// </summary>
public sealed class DpopProofSigner : IDisposable
{
    /// <summary>The longest encoded key <see cref="FromPkcs8"/> reads, well above a P-256 PKCS#8 key (about 190 characters).</summary>
    public const int MaxEncodedKeyLength = 512;

    private readonly ECDsa _key;

    private DpopProofSigner(ECDsa key)
    {
        _key = key;
        Jwk = Jwk.FromPem(key.ExportSubjectPublicKeyInfoPem());
    }

    /// <summary>The public key, as proofs carry it.</summary>
    public Jwk Jwk { get; }

    /// <summary>The key's RFC 7638 thumbprint: the <c>jkt</c> (and authorize's <c>dpop_jkt</c>) a provider binds to.</summary>
    public string Thumbprint => Jwk.Thumbprint();

    /// <summary>Makes a new key.</summary>
    /// <returns>The signer.</returns>
    public static DpopProofSigner Create()
    {
        return new DpopProofSigner(ECDsa.Create(ECCurve.NamedCurves.nistP256));
    }

    /// <summary>Reads a key written by <see cref="ToPkcs8"/>.</summary>
    /// <param name="encoded">The base64url PKCS#8 private key.</param>
    /// <returns>The signer, or null when it isn't a P-256 private key.</returns>
    public static DpopProofSigner? FromPkcs8(string? encoded)
    {
        if (string.IsNullOrEmpty(encoded) || encoded.Length > MaxEncodedKeyLength || !AccountKeyText.TryBase64Url(encoded, out byte[] bytes))
        {
            return null;
        }

        ECDsa key = ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(bytes, out int read);
            if (read != bytes.Length || key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            {
                key.Dispose();
                return null;
            }

            return new DpopProofSigner(key);
        }
        catch (CryptographicException)
        {
            key.Dispose();
            return null;
        }
    }

    /// <summary>Writes the private key, for keeping between requests.  Treat it as a secret.</summary>
    /// <returns>The base64url PKCS#8 private key.</returns>
    public string ToPkcs8()
    {
        return AccountKeyText.Base64Url(_key.ExportPkcs8PrivateKey());
    }

    /// <summary>Makes a proof for one request.</summary>
    /// <param name="method">The request's method, such as <c>POST</c>.</param>
    /// <param name="uri">The request's URI; its query and fragment are left out, as RFC 9449 section 4.2 asks.</param>
    /// <param name="now">The time to stamp; it's written in whole seconds, since a provider may refuse a fractional <c>iat</c>.</param>
    /// <param name="accessToken">The access token the request presents, for <c>ath</c>; null at the token endpoint.</param>
    /// <param name="nonce">The server's DPoP nonce, when it asked for one (<c>use_dpop_nonce</c> and the <c>DPoP-Nonce</c> header).</param>
    /// <returns>The compact JWS proof, for the request's <c>DPoP</c> header.</returns>
    public string Proof(string method, Uri uri, DateTimeOffset now, string? accessToken = null, string? nonce = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri)
        {
            throw new ArgumentException("A DPoP proof needs the request's absolute URI.", nameof(uri));
        }

        Dictionary<string, object> jwk = new Dictionary<string, object>();
        foreach (KeyValuePair<string, string> member in Jwk.ToMembers())
        {
            jwk[member.Key] = member.Value;
        }

        Dictionary<string, object> header = new Dictionary<string, object> { ["typ"] = DpopProofVerifier.ProofType, ["alg"] = Es256CompactJws.Algorithm, ["jwk"] = jwk };
        Dictionary<string, object> claims = new Dictionary<string, object>
        {
            ["htm"] = method,
            ["htu"] = uri.GetLeftPart(UriPartial.Path),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["jti"] = AccountKeyText.Base64Url(RandomNumberGenerator.GetBytes(16)),
        };
        if (accessToken is not null)
        {
            claims["ath"] = DpopProofVerifier.AccessTokenHash(accessToken);
        }

        if (nonce is not null)
        {
            claims["nonce"] = nonce;
        }

        return Es256CompactJws.Sign(header, claims, _key.ExportPkcs8PrivateKeyPem().PemToKey());
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _key.Dispose();
    }
}
