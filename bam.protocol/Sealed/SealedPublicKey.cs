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

    private static bool IsAccepted(byte[] spki)
    {
        if (spki.Length != Length || !spki.AsSpan(0, Prefix.Length).SequenceEqual(Prefix) || spki[Prefix.Length] != 0x04)
        {
            return false;
        }

        try
        {
            // Throws when the point is not on the curve.
            using ECDsa key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out int read);
            return read == spki.Length;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
