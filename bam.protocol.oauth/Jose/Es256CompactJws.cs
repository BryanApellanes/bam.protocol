using System.Text;
using System.Text.Json;
using Bam.Protocol.Accounts;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Bam.Protocol;

/// <summary>
/// Signs, parses and verifies compact ES256 JWS (RFC 7515, RFC 7518 §3.4): ECDSA over P-256 with SHA-256. Shared by
/// <c>BamJwtToken</c> (DER signatures), DPoP proofs and OIDC tokens (raw signatures), so there's one JWS implementation
/// (bam.protocol#315).
/// </summary>
public static class Es256CompactJws
{
    /// <summary>
    /// The JWS <c>alg</c> value this class signs and accepts.
    /// </summary>
    public const string Algorithm = "ES256";

    /// <summary>
    /// The longest JWS <see cref="TryParse"/> reads; anything longer is refused before it's decoded.
    /// </summary>
    public const int MaxLength = 16 * 1024;

    /// <summary>
    /// Signs a header and claims set as a compact JWS. The header is written as given, so the caller sets <c>alg</c>
    /// (to <see cref="Algorithm"/>) and <c>typ</c>; members are serialized in the dictionary's order.
    /// </summary>
    /// <param name="header">The protected header members.</param>
    /// <param name="claims">The payload members.</param>
    /// <param name="privateKey">A P-256 private key.</param>
    /// <param name="encoding">How to write the signature; JWS requires <see cref="EcdsaSignatureEncoding.Raw"/>.</param>
    /// <returns>The compact JWS.</returns>
    public static string Sign(IReadOnlyDictionary<string, object> header, IReadOnlyDictionary<string, object> claims, AsymmetricKeyParameter privateKey, EcdsaSignatureEncoding encoding = EcdsaSignatureEncoding.Raw)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(claims);
        ArgumentNullException.ThrowIfNull(privateKey);
        if (!privateKey.IsPrivate || !IsP256(privateKey))
        {
            throw new ArgumentException("ES256 needs a P-256 private key.", nameof(privateKey));
        }

        string signingInput = SigningInput(header, claims);
        byte[] input = Encoding.ASCII.GetBytes(signingInput);
        ISigner signer = SignerUtilities.GetSigner(SignerName(encoding));
        signer.Init(true, privateKey);
        signer.BlockUpdate(input, 0, input.Length);
        return Compact(signingInput, signer.GenerateSignature());
    }

    /// <summary>
    /// Gets the text a JWS signature covers: the base64url header, a dot and the base64url payload, each serialized in
    /// the dictionary's order.  A signer that holds its key elsewhere (a device key, bam.protocol#344) signs these bytes.
    /// </summary>
    /// <param name="header">The protected header members.</param>
    /// <param name="claims">The payload members.</param>
    /// <returns>The signing input.</returns>
    internal static string SigningInput(IReadOnlyDictionary<string, object> header, IReadOnlyDictionary<string, object> claims)
    {
        string encodedHeader = AccountKeyText.Base64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(header)));
        string encodedPayload = AccountKeyText.Base64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(claims)));
        return $"{encodedHeader}.{encodedPayload}";
    }

    /// <summary>
    /// Joins a signing input and its signature into a compact JWS.
    /// </summary>
    /// <param name="signingInput">The text from <see cref="SigningInput"/>.</param>
    /// <param name="signature">The signature bytes.</param>
    /// <returns>The compact JWS.</returns>
    internal static string Compact(string signingInput, byte[] signature)
    {
        return $"{signingInput}.{AccountKeyText.Base64Url(signature)}";
    }

    /// <summary>
    /// Splits and decodes a compact JWS without verifying it. Refuses anything that isn't exactly three base64url parts
    /// (no padding, no other alphabet) whose header and payload are JSON objects, anything longer than
    /// <see cref="MaxLength"/>, and JSON with a member name or string value that doesn't decode to valid UTF-16, such as
    /// an unpaired <c>\ud800</c> escape. Reading such a string would throw, turning a refusal into an error
    /// (bam.protocol#318 review). It also refuses a header with a <c>crit</c> member: RFC 7515 §4.1.11 makes a JWS
    /// invalid when it lists an extension the recipient doesn't support, and this class supports none, so honoring
    /// <c>crit</c> means refusing it (an extension such as RFC 7797's <c>b64</c> would change what the signature covers).
    /// </summary>
    /// <param name="jws">The compact JWS.</param>
    /// <param name="parsed">The parts, when the JWS is well formed.</param>
    /// <returns>Whether it's well formed.</returns>
    public static bool TryParse(string? jws, out CompactJws? parsed)
    {
        parsed = null;
        if (string.IsNullOrEmpty(jws) || jws.Length > MaxLength)
        {
            return false;
        }

        string[] parts = jws.Split('.');
        if (parts.Length != 3
            || !AccountKeyText.TryBase64Url(parts[0], out byte[] headerBytes)
            || !AccountKeyText.TryBase64Url(parts[1], out byte[] payloadBytes)
            || !AccountKeyText.TryBase64Url(parts[2], out byte[] signature)
            || !TryObject(headerBytes, out JsonElement header)
            || !TryObject(payloadBytes, out JsonElement payload)
            || header.TryGetProperty("crit", out JsonElement _))
        {
            return false;
        }

        parsed = new CompactJws(parts[0], parts[1], signature, header, payload);
        return true;
    }

    /// <summary>
    /// Verifies a parsed JWS's signature with a P-256 public key. It checks the header's <c>alg</c> is
    /// <see cref="Algorithm"/>, so a token can't name another algorithm and still pass.
    /// </summary>
    /// <param name="jws">The parsed JWS.</param>
    /// <param name="publicKey">The P-256 public key.</param>
    /// <param name="encoding">How the signature is written.</param>
    /// <returns>Whether the signature is valid; false for any other key or a malformed signature.</returns>
    public static bool Verify(CompactJws jws, AsymmetricKeyParameter publicKey, EcdsaSignatureEncoding encoding = EcdsaSignatureEncoding.Raw)
    {
        ArgumentNullException.ThrowIfNull(jws);
        if (publicKey is null || publicKey.IsPrivate || !IsP256(publicKey) || jws.HeaderString("alg") != Algorithm)
        {
            return false;
        }

        if (encoding == EcdsaSignatureEncoding.Raw && jws.Signature.Length != 64)
        {
            return false;
        }

        try
        {
            byte[] input = Encoding.ASCII.GetBytes(jws.SigningInput);
            ISigner signer = SignerUtilities.GetSigner(SignerName(encoding));
            signer.Init(false, publicKey);
            signer.BlockUpdate(input, 0, input.Length);
            return signer.VerifySignature(jws.Signature);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Parses and verifies a compact JWS in one step.
    /// </summary>
    /// <param name="jws">The compact JWS.</param>
    /// <param name="publicKey">The P-256 public key.</param>
    /// <param name="encoding">How the signature is written.</param>
    /// <returns>Whether it's well formed and its signature is valid.</returns>
    public static bool Verify(string? jws, AsymmetricKeyParameter publicKey, EcdsaSignatureEncoding encoding = EcdsaSignatureEncoding.Raw)
    {
        return TryParse(jws, out CompactJws? parsed) && Verify(parsed!, publicKey, encoding);
    }

    /// <summary>
    /// Whether a key is on P-256, by its domain rather than its name, so a key with explicit parameters counts.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <returns>True for a P-256 key.</returns>
    internal static bool IsP256(AsymmetricKeyParameter key)
    {
        return key is ECKeyParameters ec
            && ec.Parameters.Curve.Equals(Jwk.P256.Curve)
            && ec.Parameters.G.Equals(Jwk.P256.G)
            && ec.Parameters.N.Equals(Jwk.P256.N);
    }

    private static string SignerName(EcdsaSignatureEncoding encoding)
    {
        return encoding == EcdsaSignatureEncoding.Der ? "SHA-256withECDSA" : "SHA-256withPLAIN-ECDSA";
    }

    private static bool TryObject(byte[] utf8, out JsonElement element)
    {
        element = default;
        try
        {
            using JsonDocument document = JsonDocument.Parse(utf8);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!Decodes(document.RootElement))
            {
                return false;
            }

            element = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when every member name and string value under <paramref name="element"/> decodes. <see cref="JsonDocument"/>
    /// limits nesting to 64 levels, so the recursion is bounded.
    /// </summary>
    internal static bool Decodes(JsonElement element)
    {
        try
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        _ = property.Name;
                        if (!Decodes(property.Value))
                        {
                            return false;
                        }
                    }

                    return true;
                case JsonValueKind.Array:
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        if (!Decodes(item))
                        {
                            return false;
                        }
                    }

                    return true;
                case JsonValueKind.String:
                    _ = element.GetString();
                    return true;
                default:
                    return true;
            }
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
