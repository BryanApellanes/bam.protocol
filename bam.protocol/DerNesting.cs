using System.Formats.Asn1;

namespace Bam.Protocol;

/// <summary>
/// Checks how deeply DER is nested without recursing, so bytes can be screened before they reach a recursive parser
/// (bam.protocol#191). BouncyCastle's <c>X509CertificateParser</c> and <c>Asn1InputStream</c> recurse once per
/// constructed level; tens of thousands of nested <c>SEQUENCE</c>s overflow the stack, and a stack overflow can't be
/// caught, so the process dies.
/// </summary>
/// <remarks>
/// The walk keeps its own stack. It counts constructed elements, and it also looks inside an <c>OCTET STRING</c> or a
/// <c>BIT STRING</c> whose content is itself DER, since certificate extensions carry their values that way and parsers
/// decode some of them eagerly. Content that doesn't read as DER is left alone: a parser that tries it fails with an
/// ordinary exception, not a crash.
/// </remarks>
public static class DerNesting
{
    /// <summary>A depth no certificate needs: real ones nest under 12 levels, encapsulated extension values included.</summary>
    public const int DefaultMaximumDepth = 32;

    /// <summary>
    /// Gets whether <paramref name="der"/> is exactly one DER element, with nothing after it, nested at most
    /// <paramref name="maximumDepth"/> levels deep.
    /// </summary>
    /// <param name="der">The bytes to check.</param>
    /// <param name="maximumDepth">The deepest nesting allowed; the outermost element is level 1.</param>
    /// <returns>True if the bytes are one well-formed DER element within the depth.</returns>
    public static bool IsWithin(ReadOnlyMemory<byte> der, int maximumDepth = DefaultMaximumDepth)
    {
        if (maximumDepth < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumDepth), maximumDepth, "The maximum depth is at least 1.");
        }

        if (!TryReadOne(der, out int consumed) || consumed != der.Length)
        {
            return false;
        }

        Stack<Level> pending = new Stack<Level>();
        pending.Push(new Level(der, 0, false));
        while (pending.Count > 0)
        {
            Level level = pending.Pop();
            AsnReader reader = new AsnReader(level.Contents, AsnEncodingRules.DER);
            while (reader.HasData)
            {
                Asn1Tag tag;
                ReadOnlyMemory<byte> encoded;
                try
                {
                    tag = reader.PeekTag();
                    encoded = reader.ReadEncodedValue();
                }
                catch (AsnContentException)
                {
                    if (level.Encapsulated)
                    {
                        break;
                    }
                    return false;
                }

                int depth = level.Depth + 1;
                if (depth > maximumDepth)
                {
                    return false;
                }

                ReadOnlyMemory<byte> contents = ContentsOf(encoded);
                if (tag.IsConstructed)
                {
                    pending.Push(new Level(contents, depth, false));
                }
                else if (IsEncapsulating(tag) && LooksLikeDer(tag, contents, out ReadOnlyMemory<byte> inner))
                {
                    pending.Push(new Level(inner, depth, true));
                }
            }
        }

        return true;
    }

    private static bool TryReadOne(ReadOnlyMemory<byte> der, out int consumed)
    {
        try
        {
            AsnDecoder.ReadEncodedValue(der.Span, AsnEncodingRules.DER, out _, out _, out consumed);
            return true;
        }
        catch (AsnContentException)
        {
            consumed = 0;
            return false;
        }
    }

    private static ReadOnlyMemory<byte> ContentsOf(ReadOnlyMemory<byte> encoded)
    {
        AsnDecoder.ReadEncodedValue(encoded.Span, AsnEncodingRules.DER, out int contentOffset, out int contentLength, out _);
        return encoded.Slice(contentOffset, contentLength);
    }

    private static bool IsEncapsulating(Asn1Tag tag)
    {
        return tag.TagClass == TagClass.Universal
            && (tag.TagValue == (int)UniversalTagNumber.OctetString || tag.TagValue == (int)UniversalTagNumber.BitString);
    }

    private static bool LooksLikeDer(Asn1Tag tag, ReadOnlyMemory<byte> contents, out ReadOnlyMemory<byte> inner)
    {
        // A BIT STRING's first content byte counts its unused bits; DER is only ever carried with none unused.
        inner = tag.TagValue == (int)UniversalTagNumber.BitString
            ? (contents.Length > 0 && contents.Span[0] == 0 ? contents.Slice(1) : ReadOnlyMemory<byte>.Empty)
            : contents;
        return inner.Length > 0 && TryReadOne(inner, out _);
    }

    private readonly record struct Level(ReadOnlyMemory<byte> Contents, int Depth, bool Encapsulated);
}
