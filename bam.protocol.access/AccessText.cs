using System.Globalization;
using System.Security.Cryptography;

namespace Bam.Protocol.Access;

/// <summary>The spellings the access directory's payloads use; each value has exactly one.</summary>
internal static class AccessText
{
    /// <summary>The lowercase hex SHA-256 of some bytes.</summary>
    public static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>Whether a value is 64 lowercase hex characters, the form of a fingerprint or hash.</summary>
    public static bool IsHex64(string text) => text.Length == 64 && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>A number in decimal, with no sign and no leading zero.</summary>
    public static string Decimal(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads a number written by <see cref="Decimal"/>, refusing any other spelling.</summary>
    public static bool TryDecimal(string text, out long value)
    {
        value = 0;
        if (text.Length == 0 || text.Length > 18 || !text.All(char.IsAsciiDigit) || (text.Length > 1 && text[0] == '0'))
        {
            return false;
        }
        value = long.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>
    /// Whether a name is one or more segments of a lowercase letter or digit followed by up to 63 of <c>a-z</c>,
    /// <c>0-9</c>, <c>.</c>, <c>_</c> and <c>-</c>, joined by <c>/</c>.
    /// </summary>
    public static bool IsSegmented(string text, int maxSegments)
    {
        string[] segments = text.Split('/');
        return segments.Length >= 1 && segments.Length <= maxSegments && segments.All(IsHandle);
    }

    /// <summary>Whether a value is a handle: a lowercase letter or digit, then up to 63 of <c>a-z</c>, <c>0-9</c>, <c>.</c>, <c>_</c> and <c>-</c>.</summary>
    public static bool IsHandle(string text)
    {
        if (text.Length < 1 || text.Length > 64 || !IsLowerAlnum(text[0]))
        {
            return false;
        }
        return text.All(c => IsLowerAlnum(c) || c is '.' or '_' or '-');
    }

    private static bool IsLowerAlnum(char c) => c is >= 'a' and <= 'z' or >= '0' and <= '9';
}
