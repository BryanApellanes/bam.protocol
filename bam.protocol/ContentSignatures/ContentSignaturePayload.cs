using System.Security.Cryptography;
using System.Text;
using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Accounts;

namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// What a process key signs for one piece of content (spec/content-signature.md, "Payload"): the account, the media
/// type, the content's length and SHA-256, and when the signer says it signed.
/// </summary>
/// <param name="AccountId">The account id: 64 lowercase hex digits.</param>
/// <param name="Type">The media type: lowercase <c>type/subtype</c>, no parameters.</param>
/// <param name="Length">The content's length in bytes.</param>
/// <param name="Sha256">SHA-256 of the content: 64 lowercase hex digits.</param>
/// <param name="Signed">When the signer says it signed, in Unix seconds. Only asserted by the signer.</param>
public sealed record ContentSignaturePayload(string AccountId, string Type, long Length, string Sha256, long Signed)
{
    /// <summary>The payload for some content's bytes.</summary>
    /// <param name="accountId">The account id.</param>
    /// <param name="type">The media type.</param>
    /// <param name="content">The content's exact bytes.</param>
    /// <param name="signed">When the signer signs.</param>
    /// <returns>The payload.</returns>
    public static ContentSignaturePayload For(string accountId, string type, byte[] content, DateTimeOffset signed)
    {
        ArgumentNullException.ThrowIfNull(content);
        return new ContentSignaturePayload(accountId, type, content.LongLength, Convert.ToHexStringLower(SHA256.HashData(content)), signed.ToUnixTimeSeconds());
    }

    /// <summary>The signing time as a date.</summary>
    public DateTimeOffset SignedAt => DateTimeOffset.FromUnixTimeSeconds(Signed);
}

/// <summary>
/// Writes a <see cref="ContentSignaturePayload"/> as the bytes a process key signs, and reads them back strictly: a
/// payload is accepted only if writing what was read gives back the same bytes, so each payload has one encoding.
/// </summary>
public static class ContentSignaturePayloadCodec
{
    /// <summary>The largest length or signing time a payload carries: 2^53 - 1, the largest integer every port reads
    /// exactly.</summary>
    public const long MaximumInteger = (1L << 53) - 1;

    private static readonly string[] FieldNames = { "account", "type", "length", "sha256", "signed" };

    private const string TypePunctuation = "!#$&-^_.+";

    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Writes a payload.</summary>
    /// <param name="payload">The payload.</param>
    /// <returns>Its bytes.</returns>
    /// <exception cref="ArgumentException">A field is outside its rule.</exception>
    public static byte[] Encode(ContentSignaturePayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        string? problem = Problem(payload);
        if (problem is not null)
        {
            throw new ArgumentException(problem, nameof(payload));
        }

        return Write(payload);
    }

    /// <summary>Reads a payload.</summary>
    /// <param name="encoded">The bytes.</param>
    /// <returns>The payload, or <see cref="ContentSignatureRefusal.MalformedPayload"/>.</returns>
    public static ContentSignatureCodecResult<ContentSignaturePayload> Decode(byte[] encoded)
    {
        ArgumentNullException.ThrowIfNull(encoded);
        string text;
        try
        {
            text = StrictUtf8.GetString(encoded);
        }
        catch (DecoderFallbackException)
        {
            return Malformed("The payload is not UTF-8.");
        }

        string[] lines = text.Split('\n');
        if (lines.Length != FieldNames.Length + 1 || lines[0] != TaggedPayload.Content)
        {
            return Malformed($"A payload is the tag {TaggedPayload.Content} and five fields, one per line.");
        }

        string[] values = new string[FieldNames.Length];
        for (int index = 0; index < FieldNames.Length; index++)
        {
            string prefix = FieldNames[index] + ":";
            if (!lines[index + 1].StartsWith(prefix, StringComparison.Ordinal))
            {
                return Malformed($"Line {index + 2} must be the {FieldNames[index]} field.");
            }

            values[index] = lines[index + 1][prefix.Length..];
        }

        if (!AccountKeyText.TryDecimal(values[2], out long length) || !AccountKeyText.TryDecimal(values[4], out long signed))
        {
            return Malformed("length and signed are decimal integers with no sign and no leading zero.");
        }

        ContentSignaturePayload payload = new ContentSignaturePayload(values[0], values[1], length, values[3], signed);
        string? problem = Problem(payload);
        if (problem is not null)
        {
            return Malformed(problem);
        }

        // Every rule above is about characters, so this only catches a reading that isn't the one encoding.
        if (!Write(payload).AsSpan().SequenceEqual(encoded))
        {
            return Malformed("The payload is not the one encoding of its fields.");
        }

        return ContentSignatureCodecResult<ContentSignaturePayload>.Success(payload);
    }

    /// <summary>
    /// Whether a media type meets the payload's rule: lowercase <c>type/subtype</c>, 3 to 127 bytes, exactly one
    /// <c>/</c>, each side starting with a letter or digit, and otherwise only letters, digits and <c>!#$&amp;-^_.+</c>.
    /// </summary>
    /// <param name="type">The media type.</param>
    /// <returns>True when it meets the rule.</returns>
    public static bool IsMediaType(string type)
    {
        if (type is null || type.Length is < 3 or > 127)
        {
            return false;
        }

        int slash = type.IndexOf('/');
        if (slash <= 0 || slash != type.LastIndexOf('/') || slash == type.Length - 1)
        {
            return false;
        }

        if (!IsLowerAlphanumeric(type[0]) || !IsLowerAlphanumeric(type[slash + 1]))
        {
            return false;
        }

        return type.All(c => c == '/' || IsLowerAlphanumeric(c) || TypePunctuation.IndexOf(c) >= 0);
    }

    private static string? Problem(ContentSignaturePayload payload)
    {
        if (payload.AccountId is null || !AccountKeyText.IsHex64(payload.AccountId))
        {
            return "account is 64 lowercase hex digits.";
        }

        if (!IsMediaType(payload.Type))
        {
            return "type is a lowercase media type with no parameters (spec/content-signature.md, \"Payload\").";
        }

        if (payload.Length is < 0 or > MaximumInteger)
        {
            return "length is 0 to 2^53 - 1.";
        }

        if (payload.Sha256 is null || !AccountKeyText.IsHex64(payload.Sha256))
        {
            return "sha256 is 64 lowercase hex digits.";
        }

        if (payload.Signed is < 0 or > MaximumInteger)
        {
            return "signed is 0 to 2^53 - 1 Unix seconds.";
        }

        return null;
    }

    private static byte[] Write(ContentSignaturePayload payload)
    {
        string text = string.Join('\n', TaggedPayload.Content,
            "account:" + payload.AccountId,
            "type:" + payload.Type,
            "length:" + AccountKeyText.Decimal(payload.Length),
            "sha256:" + payload.Sha256,
            "signed:" + AccountKeyText.Decimal(payload.Signed));
        return Encoding.UTF8.GetBytes(text);
    }

    private static bool IsLowerAlphanumeric(char c) => c is >= 'a' and <= 'z' or >= '0' and <= '9';

    private static ContentSignatureCodecResult<ContentSignaturePayload> Malformed(string error) => ContentSignatureCodecResult<ContentSignaturePayload>.Failure(ContentSignatureRefusal.MalformedPayload, error);
}
