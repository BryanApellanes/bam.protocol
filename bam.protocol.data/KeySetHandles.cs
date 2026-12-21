namespace Bam.Protocol.Data;

/// <summary>
/// The format a key set handle must have to be registered (bam.protocol#158): an ASCII letter or digit, then up to 63
/// more ASCII letters, digits, dots, underscores or hyphens. That is <see cref="Pattern"/>.
/// </summary>
/// <remarks>
/// Handles are compared and stored as text, and some database collations fold Unicode lookalikes or width variants,
/// so a handle with non-ASCII characters could match a different handle a host reserves (lumberjack.live's
/// <c>owner:</c> tenants, for example). Restricting registration to this ASCII set makes reserved prefixes that
/// contain any other character, such as <c>:</c>, impossible to register, so admission checks no longer depend on
/// collation. The check is a character loop, not a regular expression, so it has no backtracking or timeout to tune.
/// </remarks>
public static class KeySetHandles
{
    /// <summary>
    /// The pattern a registrable handle matches, as a regular expression, for documentation and for clients that
    /// validate before sending.
    /// </summary>
    public const string Pattern = "^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$";

    /// <summary>
    /// The longest registrable handle, in characters.
    /// </summary>
    public const int MaxLength = 64;

    /// <summary>
    /// Gets whether <paramref name="handle"/> matches <see cref="Pattern"/>.
    /// </summary>
    /// <param name="handle">The handle to check.</param>
    /// <returns>True if the handle can be registered.</returns>
    public static bool IsValid(string? handle)
    {
        if (string.IsNullOrEmpty(handle) || handle.Length > MaxLength || !IsAsciiLetterOrDigit(handle[0]))
        {
            return false;
        }
        for (int index = 1; index < handle.Length; index++)
        {
            char character = handle[index];
            if (!IsAsciiLetterOrDigit(character) && character != '.' && character != '_' && character != '-')
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Throws <see cref="InvalidKeySetHandleException"/> unless <paramref name="handle"/> matches <see cref="Pattern"/>.
    /// </summary>
    /// <param name="handle">The handle to check.</param>
    /// <exception cref="InvalidKeySetHandleException">The handle doesn't match <see cref="Pattern"/>.</exception>
    public static void ThrowIfInvalid(string handle)
    {
        if (!IsValid(handle))
        {
            throw new InvalidKeySetHandleException(handle);
        }
    }

    /// <summary>
    /// Gets whether two handles are case variants of each other: equal ignoring ASCII case, but not equal (bam.protocol#169).
    /// Registration refuses a handle that is a case variant of a registered one, so a database that compares text without
    /// case can't fold two actors into one row. Handles are still stored as typed and looked up exactly.
    /// </summary>
    /// <param name="first">One handle.</param>
    /// <param name="second">The other handle.</param>
    /// <returns>True if the handles differ only by case.</returns>
    public static bool AreCaseVariants(string? first, string? second)
    {
        return first != null && second != null
            && !string.Equals(first, second, StringComparison.Ordinal)
            && string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAsciiLetterOrDigit(char character) => char.IsAsciiLetterOrDigit(character);
}
