using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bam.Encryption;
using Bam.Protocol.Accounts;
using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC;
using ECPoint = Org.BouncyCastle.Math.EC.ECPoint;

namespace Bam.Protocol;

/// <summary>
/// An EC P-256 public key as a JWK (RFC 7517, RFC 7518 §6.2): the form DPoP proofs and JWKS documents carry
/// (bam.protocol#315). <see cref="TryParse"/>, <see cref="FromPem"/> and <see cref="FromKey"/> are the checked ways in: they
/// refuse a private member, another curve, or a point that isn't on the curve. The record's constructor, <c>with</c> and
/// JSON deserialization don't check, and <see cref="Thumbprint"/> hashes whatever members it holds, so build a key from
/// untrusted input only through those three.
/// </summary>
/// <param name="Kty">Always <c>EC</c>.</param>
/// <param name="Crv">Always <c>P-256</c>.</param>
/// <param name="X">The x coordinate, 32 bytes, base64url without padding.</param>
/// <param name="Y">The y coordinate, 32 bytes, base64url without padding.</param>
public sealed record Jwk(string Kty, string Crv, string X, string Y)
{
    /// <summary>
    /// The <c>kty</c> of every <see cref="Jwk"/>.
    /// </summary>
    public const string EllipticCurve = "EC";

    /// <summary>
    /// The <c>crv</c> of every <see cref="Jwk"/>.
    /// </summary>
    public const string CurveP256 = "P-256";

    private const int CoordinateLength = 32;

    /// <summary>
    /// Gets the P-256 domain parameters.
    /// </summary>
    internal static X9ECParameters P256 { get; } = ECNamedCurveTable.GetByName("P-256");

    /// <summary>
    /// Builds the JWK of a P-256 public key given as PEM, including one written with explicit curve parameters.
    /// </summary>
    /// <param name="publicKeyPem">The public key PEM.</param>
    /// <returns>The JWK.</returns>
    /// <exception cref="ArgumentException">When the PEM isn't a P-256 public key.</exception>
    public static Jwk FromPem(string publicKeyPem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPem);
        AsymmetricKeyParameter key;
        try
        {
            key = publicKeyPem.PemToKey();
        }
        catch (Exception ex)
        {
            throw new ArgumentException("The PEM isn't a public key.", nameof(publicKeyPem), ex);
        }

        return FromKey(key);
    }

    /// <summary>
    /// Builds the JWK of a P-256 public key.
    /// </summary>
    /// <param name="publicKey">The public key.</param>
    /// <returns>The JWK.</returns>
    /// <exception cref="ArgumentException">When the key isn't a P-256 public key.</exception>
    public static Jwk FromKey(AsymmetricKeyParameter publicKey)
    {
        if (publicKey is not ECPublicKeyParameters ec || !Es256CompactJws.IsP256(ec))
        {
            throw new ArgumentException("The key isn't a P-256 public key.", nameof(publicKey));
        }

        ECPoint point = ec.Q.Normalize();
        return new Jwk(EllipticCurve, CurveP256,
            AccountKeyText.Base64Url(point.AffineXCoord.ToBigInteger().ToByteArrayUnsigned().PadLeft(CoordinateLength)),
            AccountKeyText.Base64Url(point.AffineYCoord.ToBigInteger().ToByteArrayUnsigned().PadLeft(CoordinateLength)));
    }

    /// <summary>
    /// Reads a JWK from JSON. Members other than <c>kty</c>, <c>crv</c>, <c>x</c> and <c>y</c> are ignored, as RFC 7517
    /// allows, except a private member: a JWK carrying <c>d</c> is refused, because a proof must never ship its key.
    /// </summary>
    /// <param name="element">The JWK object.</param>
    /// <param name="jwk">The key, when it's a valid P-256 public JWK.</param>
    /// <returns>Whether it is.</returns>
    public static bool TryParse(JsonElement element, out Jwk? jwk)
    {
        jwk = null;
        // Refuse names or strings that don't decode before reading any member: TryGetProperty itself can throw on an
        // undecodable member name (bam.protocol#318 review).
        if (element.ValueKind != JsonValueKind.Object
            || !Es256CompactJws.Decodes(element)
            || element.TryGetProperty("d", out JsonElement _)
            || StringOf(element, "kty") != EllipticCurve
            || StringOf(element, "crv") != CurveP256
            || StringOf(element, "x") is not string x
            || StringOf(element, "y") is not string y)
        {
            return false;
        }

        Jwk candidate = new Jwk(EllipticCurve, CurveP256, x, y);
        if (!candidate.TryToKey(out ECPublicKeyParameters? _))
        {
            return false;
        }

        jwk = candidate;
        return true;
    }

    /// <summary>
    /// Gets the RFC 7638 thumbprint: base64url SHA-256 of <c>{"crv","kty","x","y"}</c> in that order with no whitespace.
    /// DPoP calls it <c>jkt</c>; a JWKS uses it as <c>kid</c>.
    /// </summary>
    /// <returns>The thumbprint.</returns>
    public string Thumbprint()
    {
        // The members are fixed strings and base64url, so they need no JSON escaping.
        string canonical = $"{{\"crv\":\"{Crv}\",\"kty\":\"{Kty}\",\"x\":\"{X}\",\"y\":\"{Y}\"}}";
        return AccountKeyText.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    /// <summary>
    /// Gets the key's public members, for a JWKS entry; the caller adds <c>kid</c>, <c>use</c> and <c>alg</c>.
    /// </summary>
    /// <returns>The <c>kty</c>, <c>crv</c>, <c>x</c> and <c>y</c> members.</returns>
    public Dictionary<string, string> ToMembers()
    {
        return new Dictionary<string, string> { ["kty"] = Kty, ["crv"] = Crv, ["x"] = X, ["y"] = Y };
    }

    /// <summary>
    /// Gets the key as a BouncyCastle public key on the named P-256 curve.
    /// </summary>
    /// <returns>The public key.</returns>
    /// <exception cref="InvalidOperationException">When the coordinates aren't a point on P-256.</exception>
    public ECPublicKeyParameters ToPublicKey()
    {
        return TryToKey(out ECPublicKeyParameters? key) ? key! : throw new InvalidOperationException("The JWK isn't a point on P-256.");
    }

    /// <summary>
    /// Gets the key as SubjectPublicKeyInfo PEM.
    /// </summary>
    /// <returns>The PEM.</returns>
    public string ToPem()
    {
        return ToPublicKey().ObjectToPem();
    }

    private bool TryToKey(out ECPublicKeyParameters? key)
    {
        key = null;
        if (Kty != EllipticCurve || Crv != CurveP256
            || !AccountKeyText.TryBase64Url(X, out byte[] x) || x.Length != CoordinateLength
            || !AccountKeyText.TryBase64Url(Y, out byte[] y) || y.Length != CoordinateLength)
        {
            return false;
        }

        try
        {
            ECPoint point = P256.Curve.ValidatePoint(new BigInteger(1, x), new BigInteger(1, y));
            if (point.IsInfinity || !point.IsValid())
            {
                return false;
            }

            key = new ECPublicKeyParameters("EC", point, new ECNamedDomainParameters(SecObjectIdentifiers.SecP256r1, P256));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string? StringOf(JsonElement element, string name)
    {
        // A string that doesn't decode (an unpaired surrogate escape) reads as missing, so TryParse refuses the key
        // rather than throwing (bam.protocol#318 review).
        try
        {
            return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// Left-pads byte arrays.
/// </summary>
internal static class JwkByteExtensions
{
    /// <summary>
    /// Left-pads a big-endian unsigned integer with zeros to a fixed length.
    /// </summary>
    /// <param name="bytes">The integer's bytes.</param>
    /// <param name="length">The length to pad to.</param>
    /// <returns>The padded bytes.</returns>
    public static byte[] PadLeft(this byte[] bytes, int length)
    {
        if (bytes.Length >= length)
        {
            return bytes;
        }

        byte[] padded = new byte[length];
        Buffer.BlockCopy(bytes, 0, padded, length - bytes.Length, bytes.Length);
        return padded;
    }
}
