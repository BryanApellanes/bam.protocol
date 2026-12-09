using System.Text;
using Bam.Protocol.Accounts;

namespace Bam.Protocol.ContentSignatures;

/// <summary>What <see cref="ContentSignatureInline.Read"/> found at the end of a text.</summary>
public enum ContentSignatureInlineKind
{
    /// <summary>The text has no inline signature: its last line doesn't start with the prefix.</summary>
    None = 0,

    /// <summary>The last line is an inline signature, decoded.</summary>
    Signed = 1,

    /// <summary>The last line starts with the prefix but what follows isn't strict base64url.</summary>
    Malformed = 2,
}

/// <summary>
/// The text left to hash and the envelope found, for a text that may carry an inline signature.
/// </summary>
/// <param name="Kind">What was found.</param>
/// <param name="Content">The bytes to hash: the text without its signature line when <see cref="ContentSignatureInlineKind.Signed"/>,
/// otherwise the whole text.</param>
/// <param name="Envelope">The decoded envelope bytes when signed, otherwise empty. Not yet decoded as an envelope.</param>
public sealed record ContentSignatureInlineRead(ContentSignatureInlineKind Kind, byte[] Content, byte[] Envelope);

/// <summary>
/// The inline form for text (spec/content-signature.md, "Carrying it"): the post, a line feed, then
/// <c>bam-signature:</c> and the envelope in base64url without padding. Only the text after the last line feed is
/// looked at.
/// </summary>
public static class ContentSignatureInline
{
    /// <summary>The prefix of the signature line, exactly, lowercase.</summary>
    public const string Prefix = "bam-signature:";

    private static readonly byte[] PrefixBytes = Encoding.ASCII.GetBytes(Prefix);

    /// <summary>Reads a text's inline signature, if it has one. Works on the bytes, so text that isn't UTF-8 is read
    /// the same way.</summary>
    /// <param name="text">The text's exact bytes.</param>
    /// <returns>What was found.</returns>
    public static ContentSignatureInlineRead Read(byte[] text)
    {
        ArgumentNullException.ThrowIfNull(text);
        int lastLineFeed = Array.LastIndexOf(text, (byte)'\n');
        int start = lastLineFeed + 1;
        if (lastLineFeed < 0 || !text.AsSpan(start).StartsWith(PrefixBytes))
        {
            return new ContentSignatureInlineRead(ContentSignatureInlineKind.None, text, Array.Empty<byte>());
        }

        byte[] content = text.AsSpan(0, lastLineFeed).ToArray();
        int end = text.Length;
        while (end > start + PrefixBytes.Length && text[end - 1] is (byte)' ' or (byte)'\t' or (byte)'\r')
        {
            end--;
        }

        ReadOnlySpan<byte> encoded = text.AsSpan(start + PrefixBytes.Length, end - start - PrefixBytes.Length);
        foreach (byte b in encoded)
        {
            if (b >= 0x80)
            {
                return new ContentSignatureInlineRead(ContentSignatureInlineKind.Malformed, content, Array.Empty<byte>());
            }
        }

        // Strict: only the base64url alphabet, no padding, and a final character with its unused bits zero.
        if (!AccountKeyText.TryBase64Url(Encoding.ASCII.GetString(encoded), out byte[] envelope))
        {
            return new ContentSignatureInlineRead(ContentSignatureInlineKind.Malformed, content, Array.Empty<byte>());
        }

        return new ContentSignatureInlineRead(ContentSignatureInlineKind.Signed, content, envelope);
    }

    /// <summary>
    /// Appends an inline signature to a text: the text, a line feed, the prefix and the envelope in base64url.
    /// </summary>
    /// <param name="text">The text, as it is signed and posted.</param>
    /// <param name="envelope">The envelope's bytes.</param>
    /// <returns>The text to post.</returns>
    /// <exception cref="ArgumentException">The text's own last line starts with <see cref="Prefix"/>, so a reader
    /// would take it for the signature: sign it detached instead.</exception>
    public static byte[] Append(byte[] text, byte[] envelope)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(envelope);
        // The text's own last line (the whole text when it has no line feed) must not start with the prefix.
        int lastLine = Array.LastIndexOf(text, (byte)'\n') + 1;
        if (text.AsSpan(lastLine).StartsWith(Encoding.ASCII.GetBytes(Prefix)))
        {
            throw new ArgumentException($"The text's last line starts with {Prefix}; sign it with the detached form.", nameof(text));
        }

        byte[] line = Encoding.ASCII.GetBytes("\n" + Prefix + AccountKeyText.Base64Url(envelope));
        byte[] signed = new byte[text.Length + line.Length];
        text.CopyTo(signed, 0);
        line.CopyTo(signed, text.Length);
        return signed;
    }
}
