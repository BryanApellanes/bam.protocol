using System.Security.Cryptography;

namespace Bam.Protocol.Data.Profile;

/// <summary>
/// Makes and recognizes account ids, the opaque id stored as <see cref="PersonData.AccountId"/> (bam.protocol#355). An id
/// is <see cref="Prefix"/> followed by 32 lowercase hex characters, 128 random bits, 37 characters in all. The form is
/// chosen so that an id:
/// <list type="bullet">
/// <item>fits the access directory's member rules (lowercase letters, digits, <c>.</c>, <c>_</c> and <c>-</c>, starting
/// with a letter or digit, up to 64 characters), so <c>account:&lt;id&gt;</c> parses;</item>
/// <item>is refused as a handle by the default sign-up rule, which allows no <c>_</c> and at most 32 characters;</item>
/// <item>is never 64 hex characters, the form of a key chain id or a key fingerprint;</item>
/// <item>is never a plain 32-hex GUID, a form sign-up accepts as a handle.</item>
/// </list>
/// </summary>
public static class AccountIds
{
    /// <summary>The text every account id starts with. Its <c>_</c> keeps the id out of the default sign-up handle rule.</summary>
    public const string Prefix = "acct_";

    /// <summary>The length of an account id, in characters.</summary>
    public const int Length = 37;

    private const int RandomBytes = 16;

    /// <summary>
    /// Makes a new account id from 128 bits of a cryptographic random number generator. The id isn't checked against
    /// stored ids; the profile repository does that before it assigns one.
    /// </summary>
    /// <returns>A new account id.</returns>
    public static string New()
    {
        return Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(RandomBytes));
    }

    /// <summary>
    /// Whether a value has the form of an account id: <see cref="Prefix"/> followed by exactly 32 lowercase hex
    /// characters. Person and agent registration refuse a handle in this form, so a handle and an account id can never be
    /// the same text.
    /// </summary>
    /// <param name="text">The value to check.</param>
    /// <returns>True when the value has the account id form.</returns>
    public static bool IsAccountId(string? text)
    {
        if (text is null || text.Length != Length || !text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }
        for (int i = Prefix.Length; i < text.Length; i++)
        {
            char c = text[i];
            if (!(c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            {
                return false;
            }
        }
        return true;
    }
}
