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
/// The element itself is read strictly: exactly one DER element, nothing after it, every constructed element inside it
/// DER as well, and no constructed strings (DER encodes every string primitively). Its depth counts, the outermost
/// element being level 1.
/// </para>
/// <para>
/// The content of every <c>OCTET STRING</c> and <c>BIT STRING</c> is scanned too, because certificate extensions carry
/// their values that way and BouncyCastle decodes some of them eagerly, with rules that accept BER. That scan is
/// lenient on purpose and counts the depth reached, continuing from the string's own depth:
/// </para>
/// <list type="bullet">
/// <item>It reads headers at least as far as a BER parser does: indefinite lengths, long-form lengths that aren't
/// minimal, and tag numbers of any length. A definite length that runs past the data is read as running to its end.</item>
/// <item>It stops only where a BER parser must also stop before descending: a header cut off by the end of the data, the
/// reserved length byte <c>0xFF</c>, or an indefinite length on a primitive element. Long-form lengths of any number of
/// octets are read, leading zeros included, and a value too large for the data runs to its end. Depth reached before that point
/// counts. Reading further than a parser would only counts more, which is safe; stopping sooner is not.</item>
/// <item>The segments of a constructed string are joined and the result scanned once, as one string, because a parser
/// decodes the joined octets, and nesting can continue across a segment boundary. The segments' own nesting counts.</item>
/// <item>A constructed tagged element whose children are all <c>OCTET STRING</c>s, or all <c>BIT STRING</c>s, is also
/// scanned as their joined octets, because a parser reading it as an implicitly tagged string joins them.</item>
/// <item>Strings inside strings are scanned the same way. Every walk keeps its own stack, and the bytes queued for
/// scanning are bounded at <see cref="ScanBudgetMultiple"/> times the input plus <see cref="ScanBudgetFloor"/>, so
/// scanning content more than once can't compound; past the bound the input is refused.</item>
/// </list>
/// <para>
/// What is not scanned: the content of a <em>primitive</em> tagged element (<c>[n] IMPLICIT OCTET STRING</c> in its DER
/// form, <c>80 L ...</c>). Certificates carry text and addresses that way (GeneralName's DNS names, URIs, IP addresses),
/// and reading those bytes as nesting would refuse real certificates. A consumer that reads an implicitly tagged primitive
/// string and then parses its octets as ASN.1 must screen those octets with <see cref="IsWithin"/> itself.
/// </para>
/// <para>
/// The stop conditions mirror BouncyCastle 2.6.2's <c>Asn1InputStream</c> (<c>ReadTagNumber</c>, <c>ReadLength</c>).
/// When the BouncyCastle.Cryptography package is upgraded, re-check them against its source and run
/// <c>DerNestingShould.NeverPassWhatOverflowsBouncyCastle</c>.
/// </para>
/// </remarks>
public static class DerNesting
{
    /// <summary>A depth no certificate needs: certificates nest only a few levels deep, extension values included.</summary>
    public const int DefaultMaximumDepth = 32;

    /// <summary>How many times the input's length may be queued for scanning, in all, before the input is refused.</summary>
    public const int ScanBudgetMultiple = 64;

    /// <summary>Bytes added to the scan budget, so short inputs aren't refused for it.</summary>
    public const int ScanBudgetFloor = 4096;

    /// <summary>
    /// Gets whether <paramref name="der"/> is exactly one DER element, with nothing after it, nested at most
    /// <paramref name="maximumDepth"/> levels deep, including what its <c>OCTET STRING</c>s and <c>BIT STRING</c>s carry.
    /// The content of primitive tagged elements is not scanned; see the remarks on <see cref="DerNesting"/>.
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

        Scans carried = new Scans(((long)ScanBudgetMultiple * der.Length) + ScanBudgetFloor);
        if (!StrictWithin(der, maximumDepth, carried))
        {
            return false;
        }

        while (carried.Count > 0)
        {
            if (!LenientWithin(carried.Next(), maximumDepth, carried))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Walks the DER structure strictly, queuing every string's content for the lenient scan.</summary>
    private static bool StrictWithin(ReadOnlyMemory<byte> der, int maximumDepth, Scans carried)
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
                    if (tag.TagClass == TagClass.Universal && !IsConstructedUniversal(tag.TagValue))
                    {
                        // A constructed string, which DER forbids; a parser would decode its joined segments.
                        return false;
                    }
                    if (tag.TagClass != TagClass.Universal && !AddTaggedString(contents.Span, 0, contents.Length, depth, carried))
                    {
                        return false;
                    }
                    pending.Push(new Level(contents, depth));
                }
                else if (tag.TagClass == TagClass.Universal && tag.TagValue == (int)UniversalTagNumber.OctetString)
                {
                    if (!carried.TryAdd(contents, depth))
                    {
                        return false;
                    }
                }
                else if (tag.TagClass == TagClass.Universal && tag.TagValue == (int)UniversalTagNumber.BitString && contents.Length > 1)
                {
                    if (!carried.TryAdd(contents.Slice(1), depth))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    /// <summary>The universal types DER encodes constructed: SEQUENCE, SET, EXTERNAL, EMBEDDED PDV, CHARACTER STRING.</summary>
    private static bool IsConstructedUniversal(int tagValue) =>
        tagValue == (int)UniversalTagNumber.Sequence
        || tagValue == (int)UniversalTagNumber.Set
        || tagValue == (int)UniversalTagNumber.External
        || tagValue == (int)UniversalTagNumber.Embedded
        || tagValue == (int)UniversalTagNumber.UnrestrictedCharacterString;

    /// <summary>
    /// Scans carried content as a BER parser would descend it, counting depth from the carrying string's. Returns false
    /// only when the depth goes past the maximum.
    /// </summary>
    private static bool LenientWithin(Carried scan, int maximumDepth, Scans carried)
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

            if (!TryReadHeader(data, ref position, out Header header))
            {
                return true;
            }

            int depth = scan.Depth + open.Count + 1;
            if (depth > maximumDepth)
            {
                return false;
            }

            if (header.Constructed && header.UniversalString)
            {
                // The string's segments are read once, as the parser reads them, and the scan goes on after it.
                Joined joined = JoinedSegments(data, position, header.Length, header.BitString, Segments.Any);
                if (depth + joined.Depth > maximumDepth)
                {
                    return false;
                }
                if (joined.Octets.Length > 0 && !carried.TryAdd(joined.Octets, depth))
                {
                    return false;
                }
                if (!joined.Complete)
                {
                    return true;
                }
                position = joined.End;
                continue;
            }

            if (header.Constructed)
            {
                if (!header.Universal && !AddTaggedString(data, position, header.Length, depth, carried))
                {
                    return false;
                }
                open.Push(header.Length < 0 ? -1 : position + (int)Math.Min(header.Length, data.Length - position));
                continue;
            }

            if (header.Length < 0)
            {
                // An indefinite length on a primitive element: a parser refuses it before going further.
                return true;
            }

            int length = (int)Math.Min(header.Length, data.Length - position);
            if (header.UniversalString)
            {
                ReadOnlyMemory<byte> content = scan.Contents.Slice(position, length);
                if (header.BitString)
                {
                    content = content.Length > 1 ? content.Slice(1) : ReadOnlyMemory<byte>.Empty;
                }
                if (content.Length > 0 && !carried.TryAdd(content, depth))
                {
                    return false;
                }
            }

            position += length;
        }
    }

    /// <summary>
    /// Joins the primitive segments of the constructed string whose contents start at <paramref name="start"/>, the
    /// way a parser builds its octets, and measures how deep its segments nest below it. Reading stops where the
    /// headers stop; what was joined by then is returned, and the result is not complete.
    /// </summary>
    private static Joined JoinedSegments(ReadOnlySpan<byte> data, int start, long length, bool bitString, Segments only)
    {
        List<byte> octets = new List<byte>();
        Stack<int> open = new Stack<int>();
        open.Push(length < 0 ? -1 : start + (int)Math.Min(length, data.Length - start));
        int position = start;
        int deepest = 0;
        while (open.Count > 0)
        {
            if (open.Peek() >= 0 && position >= open.Peek())
            {
                open.Pop();
                continue;
            }

            if (position >= data.Length)
            {
                // An indefinite length the data ends inside; a parser stops there too.
                return new Joined(octets.ToArray(), deepest, position, false, true);
            }

            if (open.Peek() < 0 && position + 1 < data.Length && data[position] == 0 && data[position + 1] == 0)
            {
                open.Pop();
                position += 2;
                continue;
            }

            int level = open.Count;
            if (!TryReadHeader(data, ref position, out Header header))
            {
                return new Joined(octets.ToArray(), deepest, position, false, true);
            }

            deepest = Math.Max(deepest, level);
            if ((only == Segments.OctetStrings && (!header.UniversalString || header.BitString))
                || (only == Segments.BitStrings && !header.BitString))
            {
                return new Joined(ReadOnlyMemory<byte>.Empty, deepest, position, false, false);
            }

            if (header.Constructed)
            {
                open.Push(header.Length < 0 ? -1 : position + (int)Math.Min(header.Length, data.Length - position));
                continue;
            }

            if (header.Length < 0)
            {
                return new Joined(octets.ToArray(), deepest, position, false, true);
            }

            int segment = (int)Math.Min(header.Length, data.Length - position);
            int skip = bitString && segment > 0 ? 1 : 0;
            for (int index = position + skip; index < position + segment; index++)
            {
                octets.Add(data[index]);
            }
            position += segment;
        }

        return new Joined(octets.ToArray(), deepest, position, true, true);
    }

    /// <summary>
    /// Reads one BER tag and length header, accepting at least what a BER parser accepts; a length of -1 is indefinite.
    /// Fails only when the header is cut off, or its length byte is the reserved <c>0xFF</c>.
    /// </summary>
    private static bool TryReadHeader(ReadOnlySpan<byte> data, ref int position, out Header header)
    {
        header = default;
        byte first = data[position++];
        bool constructed = (first & 0x20) != 0;
        int tagNumber = first & 0x1F;
        if (tagNumber == 0x1F)
        {
            // A high tag number, of any length; it names no universal type this scan treats specially.
            tagNumber = -1;
            while (true)
            {
                if (position >= data.Length)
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
        bool bitString = universal && tagNumber == (int)UniversalTagNumber.BitString;
        bool universalString = bitString || (universal && tagNumber == (int)UniversalTagNumber.OctetString);

        if (position >= data.Length)
        {
            return false;
        }

        byte lengthByte = data[position++];
        long length;
        if (lengthByte == 0x80)
        {
            length = -1;
        }
        else if (lengthByte < 0x80)
        {
            length = lengthByte;
        }
        else
        {
            int count = lengthByte & 0x7F;
            if (lengthByte == 0xFF || position + count > data.Length)
            {
                return false;
            }

            // Any number of octets, as BouncyCastle reads them; a value past what any data holds saturates, and the
            // callers read it as running to the end of the data.
            length = 0;
            for (int index = 0; index < count; index++)
            {
                length = length > int.MaxValue ? length : (length << 8) | data[position];
                position++;
            }
        }

        header = new Header(constructed, universal, universalString, bitString, length);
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

    private readonly record struct Joined(ReadOnlyMemory<byte> Octets, int Depth, int End, bool Complete, bool IsString);

    /// <summary>
    /// Queues the joined octets of a constructed tagged element whose children are all <c>OCTET STRING</c>s, or all
    /// <c>BIT STRING</c>s (each segment's pad byte dropped): a parser reading it as an implicitly tagged string joins
    /// them, and nesting can continue across the joins. Its children are still scanned one by one as well, since a parser
    /// reading the tag explicitly sees them that way.
    /// </summary>
    private static bool AddTaggedString(ReadOnlySpan<byte> data, int start, long length, int depth, Scans carried)
    {
        Joined octets = JoinedSegments(data, start, length, false, Segments.OctetStrings);
        if (octets.IsString)
        {
            return octets.Octets.Length == 0 || carried.TryAdd(octets.Octets, depth);
        }

        Joined bits = JoinedSegments(data, start, length, true, Segments.BitStrings);
        return !bits.IsString || bits.Octets.Length == 0 || carried.TryAdd(bits.Octets, depth);
    }

    /// <summary>Which segments a join accepts; any other child means the element isn't a string of that kind.</summary>
    private enum Segments
    {
        Any,
        OctetStrings,
        BitStrings,
    }

    /// <summary>
    /// The string contents waiting to be scanned, and a bound on how many bytes may be queued in all: content can be
    /// scanned more than once (as one string and as its segments), and the bound keeps that from compounding.
    /// </summary>
    private sealed class Scans
    {
        private readonly Queue<Carried> _pending = new Queue<Carried>();
        private long _remaining;

        public Scans(long budget)
        {
            _remaining = budget;
        }

        public int Count => _pending.Count;

        public Carried Next() => _pending.Dequeue();

        /// <summary>Queues content for scanning; false, so the input is refused, once the budget is spent.</summary>
        public bool TryAdd(ReadOnlyMemory<byte> contents, int depth)
        {
            _remaining -= contents.Length;
            if (_remaining < 0)
            {
                return false;
            }
            _pending.Enqueue(new Carried(contents, depth));
            return true;
        }
    }

    private readonly record struct Header(bool Constructed, bool Universal, bool UniversalString, bool BitString, long Length);
}
