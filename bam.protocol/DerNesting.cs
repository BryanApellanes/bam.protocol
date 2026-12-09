using System.Formats.Asn1;

namespace Bam.Protocol;

/// <summary>
/// Checks how deeply DER is nested without recursing, so bytes can be screened before they reach a recursive parser
/// (bam.protocol#191). BouncyCastle's <c>X509CertificateParser</c> and <c>Asn1InputStream</c> recurse once per
/// constructed level; thousands of nested levels overflow the stack, and a stack overflow can't be caught, so the
/// process dies.
/// </summary>
/// <remarks>
/// <para>
/// The element itself is read strictly: exactly one DER element, nothing after it, and every constructed element inside
/// it DER as well. Its depth counts, the outermost element being level 1.
/// </para>
/// <para>
/// The content of every <c>OCTET STRING</c> and <c>BIT STRING</c> is scanned too, because certificate extensions carry
/// their values that way and BouncyCastle decodes some of them eagerly, with rules that accept BER. That scan is
/// lenient on purpose: it reads tag and length headers the way a BER parser descends (indefinite lengths, long-form
/// lengths that aren't minimal) and counts the depth reached, continuing from the string's own depth. Content that
/// stops reading as headers ends its own scan only, since a parser stops there too, but depth reached before that point
/// counts. Strings inside strings are scanned the same way. Every walk keeps its own stack.
/// </para>
/// </remarks>
public static class DerNesting
{
    /// <summary>A depth no certificate needs: real ones nest under 12 levels, encapsulated extension values included.</summary>
    public const int DefaultMaximumDepth = 32;

    /// <summary>
    /// Gets whether <paramref name="der"/> is exactly one DER element, with nothing after it, nested at most
    /// <paramref name="maximumDepth"/> levels deep, including what its <c>OCTET STRING</c>s and <c>BIT STRING</c>s carry.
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

        Queue<Carried> carried = new Queue<Carried>();
        if (!StrictWithin(der, maximumDepth, carried))
        {
            return false;
        }

        while (carried.Count > 0)
        {
            if (!LenientWithin(carried.Dequeue(), maximumDepth, carried))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Walks the DER structure strictly, queuing every string's content for the lenient scan.</summary>
    private static bool StrictWithin(ReadOnlyMemory<byte> der, int maximumDepth, Queue<Carried> carried)
    {
        Stack<Level> pending = new Stack<Level>();
        pending.Push(new Level(der, 0));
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
                    return false;
                }

                int depth = level.Depth + 1;
                if (depth > maximumDepth)
                {
                    return false;
                }

                AsnDecoder.ReadEncodedValue(encoded.Span, AsnEncodingRules.DER, out int contentOffset, out int contentLength, out _);
                ReadOnlyMemory<byte> contents = encoded.Slice(contentOffset, contentLength);
                if (tag.IsConstructed)
                {
                    pending.Push(new Level(contents, depth));
                }
                else if (tag.TagClass == TagClass.Universal && tag.TagValue == (int)UniversalTagNumber.OctetString)
                {
                    carried.Enqueue(new Carried(contents, depth));
                }
                else if (tag.TagClass == TagClass.Universal && tag.TagValue == (int)UniversalTagNumber.BitString && contents.Length > 1)
                {
                    carried.Enqueue(new Carried(contents.Slice(1), depth));
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Scans carried content as a BER parser would descend it, counting depth from the carrying string's. Returns false
    /// only when the depth goes past the maximum; anything that stops reading as headers ends this scan.
    /// </summary>
    private static bool LenientWithin(Carried scan, int maximumDepth, Queue<Carried> carried)
    {
        ReadOnlySpan<byte> data = scan.Contents.Span;
        // The end of each open constructed element: an offset for a definite length, -1 for an indefinite one.
        Stack<int> open = new Stack<int>();
        int position = 0;
        while (true)
        {
            while (open.Count > 0 && open.Peek() >= 0 && position >= open.Peek())
            {
                open.Pop();
            }

            if (position >= data.Length)
            {
                return true;
            }

            if (open.Count > 0 && open.Peek() < 0 && position + 1 < data.Length && data[position] == 0 && data[position + 1] == 0)
            {
                open.Pop();
                position += 2;
                continue;
            }

            if (!TryReadHeader(data, ref position, out bool constructed, out bool universalString, out bool bitString, out long length))
            {
                return true;
            }

            int depth = scan.Depth + open.Count + 1;
            if (depth > maximumDepth)
            {
                return false;
            }

            if (constructed)
            {
                if (length < 0)
                {
                    open.Push(-1);
                }
                else if (length <= data.Length - position)
                {
                    open.Push(position + (int)length);
                }
                else
                {
                    return true;
                }
                continue;
            }

            if (length < 0 || length > data.Length - position)
            {
                return true;
            }

            if (universalString)
            {
                ReadOnlyMemory<byte> content = scan.Contents.Slice(position, (int)length);
                if (bitString)
                {
                    content = content.Length > 1 ? content.Slice(1) : ReadOnlyMemory<byte>.Empty;
                }
                if (content.Length > 0)
                {
                    carried.Enqueue(new Carried(content, depth));
                }
            }

            position += (int)length;
        }
    }

    /// <summary>Reads one BER tag and length header; a length of -1 is indefinite.</summary>
    private static bool TryReadHeader(ReadOnlySpan<byte> data, ref int position, out bool constructed, out bool universalString, out bool bitString, out long length)
    {
        constructed = false;
        universalString = false;
        bitString = false;
        length = 0;

        byte first = data[position++];
        constructed = (first & 0x20) != 0;
        int tagNumber = first & 0x1F;
        if (tagNumber == 0x1F)
        {
            int tagBytes = 0;
            while (true)
            {
                if (position >= data.Length || ++tagBytes > 4)
                {
                    return false;
                }
                if ((data[position++] & 0x80) == 0)
                {
                    break;
                }
            }
        }

        bool universal = (first & 0xC0) == 0;
        universalString = universal && (tagNumber == (int)UniversalTagNumber.OctetString || tagNumber == (int)UniversalTagNumber.BitString);
        bitString = universal && tagNumber == (int)UniversalTagNumber.BitString;

        if (position >= data.Length)
        {
            return false;
        }

        byte lengthByte = data[position++];
        if (lengthByte == 0x80)
        {
            length = -1;
            return true;
        }

        if (lengthByte < 0x80)
        {
            length = lengthByte;
            return true;
        }

        int count = lengthByte & 0x7F;
        if (count > 4 || position + count > data.Length)
        {
            return false;
        }

        for (int index = 0; index < count; index++)
        {
            length = (length << 8) | data[position++];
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

    private readonly record struct Level(ReadOnlyMemory<byte> Contents, int Depth);

    private readonly record struct Carried(ReadOnlyMemory<byte> Contents, int Depth);
}
