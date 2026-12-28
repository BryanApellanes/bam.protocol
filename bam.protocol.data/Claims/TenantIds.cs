using System.Security.Cryptography;

namespace Bam.Protocol.Claims;

/// <summary>
/// The one rule for tenant ids (bam.protocol#356): a lowercase 26-character ULID in Crockford base32. Onboarding makes
/// them with <see cref="New"/>, and every store that takes a TenantId, starting with the <see cref="INameClaims"/> store,
/// checks them with <see cref="IsValid"/>.
/// </summary>
/// <remarks>
/// The first 48 bits are the Unix time in milliseconds and the other 80 bits are cryptographically random, so ids made
/// later sort after ids made earlier (to the millisecond) and can't be guessed. The alphabet is Crockford's base32 in
/// lowercase, <c>0123456789abcdefghjkmnpqrstvwxyz</c>, which leaves out i, l, o and u. Ids are never folded: an
/// uppercase id isn't valid.
/// </remarks>
public static class TenantIds
{
    /// <summary>The number of characters in a tenant id.</summary>
    public const int Length = 26;

    /// <summary>The characters a tenant id is written in: Crockford base32, lowercase.</summary>
    public const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    private const int TimeBytes = 6;

    private const int RandomBytes = 10;

    /// <summary>
    /// Makes a new tenant id: 48 bits of the current Unix time in milliseconds, then 80 bits from
    /// <see cref="RandomNumberGenerator"/>, written as 26 lowercase Crockford base32 characters.
    /// </summary>
    /// <returns>A new id; <see cref="IsValid"/> is true for it.</returns>
    public static string New()
    {
        Span<byte> bytes = stackalloc byte[TimeBytes + RandomBytes];
        long milliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = TimeBytes - 1; i >= 0; i--)
        {
            bytes[i] = (byte)(milliseconds & 0xff);
            milliseconds >>= 8;
        }

        RandomNumberGenerator.Fill(bytes.Slice(TimeBytes));
        return Encode(bytes);
    }

    /// <summary>
    /// Whether <paramref name="value"/> is a well-formed tenant id: exactly 26 characters, every one from
    /// <see cref="Alphabet"/> (lowercase; never i, l, o or u), and a first character from 0 to 7 so the value fits in
    /// 128 bits. It says nothing about whether the id is in use or was used before; that is the store's to decide.
    /// </summary>
    /// <param name="value">The id to check.</param>
    /// <returns>True only for a well-formed id; false for null, empty, any other length, or any other character.</returns>
    public static bool IsValid(string? value)
    {
        if (value is null || value.Length != Length)
        {
            return false;
        }

        if (value[0] < '0' || value[0] > '7')
        {
            return false;
        }

        foreach (char c in value)
        {
            if (Alphabet.IndexOf(c) < 0)
            {
                return false;
            }
        }

        return true;
    }

    // 128 bits written five bits at a time from the top; the first character takes the top three bits only, which
    // is why it is never above 7.
    private static string Encode(ReadOnlySpan<byte> bytes)
    {
        UInt128 value = UInt128.Zero;
        foreach (byte b in bytes)
        {
            value = (value << 8) | b;
        }

        Span<char> chars = stackalloc char[Length];
        for (int i = Length - 1; i >= 0; i--)
        {
            chars[i] = Alphabet[(int)(value & 0x1f)];
            value >>= 5;
        }

        return new string(chars);
    }
}
