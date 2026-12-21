using System.Numerics;
using System.Security.Cryptography;

namespace Bam.Protocol.Sealed;

/// <summary>
/// The one encoding a public key has on the sealed-frames wire (spec/sealed-frames.md, Encodings): base64url of the
/// named-curve, uncompressed P-256 SubjectPublicKeyInfo, 91 bytes. Any other encoding is refused, so both sides
/// put the same text in the transcript.
/// </summary>
public static class SealedPublicKey
{
    /// <summary>The length of the SubjectPublicKeyInfo.</summary>
    public const int Length = 91;

    private static readonly byte[] Prefix = Convert.FromHexString("3059301306072a8648ce3d020106082a8648ce3d030107034200");

    // P-256's field prime and curve coefficient b (a is -3), SEC 2 section 2.4.2.
    private static readonly BigInteger FieldPrime = Unsigned("ffffffff00000001000000000000000000000000ffffffffffffffffffffffff");
    private static readonly BigInteger CurveB = Unsigned("5ac635d8aa3a93e7b3ebbd55769886bc651d06b0cc53b0f63bce3c3e27d2604b");

    /// <summary>Encodes a SubjectPublicKeyInfo for the wire, after checking it is in the accepted form.</summary>
    /// <param name="spki">The DER SubjectPublicKeyInfo.</param>
    /// <returns>Base64url text without padding.</returns>
    /// <exception cref="ArgumentException">The key is not a named-curve, uncompressed P-256 key.</exception>
    public static string Encode(byte[] spki)
    {
        ArgumentNullException.ThrowIfNull(spki);
        if (!IsAccepted(spki))
        {
            throw new ArgumentException("Only a named-curve, uncompressed P-256 SubjectPublicKeyInfo goes on this wire.", nameof(spki));
        }

        return Base64UrlEncoder.Default.Encode(spki);
    }

    /// <summary>Decodes a key from the wire, refusing anything but the accepted form.</summary>
    /// <param name="text">The base64url text.</param>
    /// <param name="spki">The SubjectPublicKeyInfo, when accepted.</param>
    /// <returns>True when the text is the accepted encoding of a point on P-256.</returns>
    public static bool TryDecode(string? text, out byte[] spki)
    {
        spki = [];
        if (string.IsNullOrEmpty(text) || text.Contains('=', StringComparison.Ordinal))
        {
            return false;
        }

        byte[] decoded;
        try
        {
            decoded = Base64UrlEncoder.Default.Decode(text);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!IsAccepted(decoded) || !string.Equals(Base64UrlEncoder.Default.Encode(decoded), text, StringComparison.Ordinal))
        {
            return false;
        }

        spki = decoded;
        return true;
    }

    /// <summary>True when the SubjectPublicKeyInfo is the accepted form: named-curve, uncompressed, on P-256.</summary>
    internal static bool IsAccepted(byte[] spki)
    {
        if (spki.Length != Length || !spki.AsSpan(0, Prefix.Length).SequenceEqual(Prefix) || spki[Prefix.Length] != 0x04)
        {
            return false;
        }

        // Checked here rather than left to the platform: an off-curve point makes Windows CNG throw an exception that
        // isn't a CryptographicException, and the answer must not depend on the operating system.
        if (!IsOnCurve(spki.AsSpan(Prefix.Length + 1, 32), spki.AsSpan(Prefix.Length + 33, 32)))
        {
            return false;
        }

        try
        {
            using ECDsa key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out int read);
            return read == spki.Length;
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    /// <summary>True when (x, y) is a point on P-256: both below the field prime, and y^2 = x^3 - 3x + b.</summary>
    private static bool IsOnCurve(ReadOnlySpan<byte> xBytes, ReadOnlySpan<byte> yBytes)
    {
        BigInteger x = new BigInteger(xBytes, isUnsigned: true, isBigEndian: true);
        BigInteger y = new BigInteger(yBytes, isUnsigned: true, isBigEndian: true);
        if (x >= FieldPrime || y >= FieldPrime)
        {
            return false;
        }

        BigInteger left = BigInteger.ModPow(y, 2, FieldPrime);
        BigInteger right = ((BigInteger.ModPow(x, 3, FieldPrime) - (3 * x) + CurveB) % FieldPrime + FieldPrime) % FieldPrime;
        return left == right;
    }

    private static BigInteger Unsigned(string hex)
    {
        return new BigInteger(Convert.FromHexString(hex), isUnsigned: true, isBigEndian: true);
    }
}
