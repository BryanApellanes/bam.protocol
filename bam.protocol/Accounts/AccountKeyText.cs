using System.Security.Cryptography;
using Bam.Encryption;
using Bam.Encryption.DeviceKeys;

namespace Bam.Protocol.Accounts;

/// <summary>
/// The text forms an account key chain entry uses, each with exactly one spelling per value, so a parsed entry
/// re-encodes to the bytes it came from.
/// </summary>
internal static class AccountKeyText
{
    private const string Base64UrlAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    /// <summary>Lowercase hex SHA-256 of a public key already in canonical form.</summary>
    public static string Fingerprint(byte[] canonicalSpki) => Convert.ToHexStringLower(SHA256.HashData(canonicalSpki));

    /// <summary>Lowercase hex SHA-256.</summary>
    public static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>Base64url without padding.</summary>
    public static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// Decodes base64url without padding, refusing any other spelling: padding, the standard alphabet, whitespace, or
    /// unused bits that aren't zero (which would let two texts name the same bytes).
    /// </summary>
    public static bool TryBase64Url(string text, out byte[] data)
    {
        data = Array.Empty<byte>();
        if (text.Length == 0 || text.Length % 4 == 1 || text.Any(c => Base64UrlAlphabet.IndexOf(c) < 0))
        {
            return false;
        }

        string padded = text.Replace('-', '+').Replace('_', '/') + new string('=', (4 - text.Length % 4) % 4);
        try
        {
            data = Convert.FromBase64String(padded);
        }
        catch (FormatException)
        {
            return false;
        }

        return Base64Url(data) == text;
    }

    /// <summary>64 lowercase hex characters: a fingerprint, a SHA-256 or an HMAC-SHA256 tag.</summary>
    public static bool IsHex64(string text) => text.Length == 64 && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>A non-negative decimal with no sign, no leading zero and no other character, within <see cref="long"/>.</summary>
    public static bool TryDecimal(string text, out long value)
    {
        value = 0;
        if (text.Length == 0 || text.Length > 19 || (text.Length > 1 && text[0] == '0') || !text.All(char.IsAsciiDigit))
        {
            return false;
        }

        return long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    /// <summary>A decimal as <see cref="TryDecimal"/> reads it.</summary>
    public static string Decimal(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// A P-256 public key in the one form entries carry: the canonical DER SubjectPublicKeyInfo. Other encodings of the
    /// same key are refused rather than rewritten, so the fingerprint is always over the bytes signed.
    /// </summary>
    public static bool IsCanonicalSpki(byte[] spki)
    {
        DeviceKeyResult<byte[]> canonical = CanonicalSpki.Canonicalize(spki);
        return canonical.Succeeded && canonical.Value!.AsSpan().SequenceEqual(spki);
    }

    /// <summary>An RP id: a lowercase DNS name, 1 to 253 characters of a-z, 0-9, '.' and '-'.</summary>
    public static bool IsRpId(string text) => text.Length is > 0 and <= 253 && text.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-');

    /// <summary>A link nonce: 16 to 128 characters of the base64url alphabet.</summary>
    public static bool IsNonce(string text) => text.Length is >= 16 and <= 128 && text.All(c => Base64UrlAlphabet.IndexOf(c) >= 0);
}
