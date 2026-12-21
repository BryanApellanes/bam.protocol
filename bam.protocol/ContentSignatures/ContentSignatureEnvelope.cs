using System.Buffers.Binary;
using System.Text;

namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// A content signature's envelope (spec/content-signature.md, "Envelope"): the payload, the process key's signature
/// over it, the process and device certificates, and any receipts a domain added after signing. The signature covers
/// the payload alone, so adding a receipt changes nothing the signer signed.
/// </summary>
/// <param name="Payload">The payload's bytes (<see cref="ContentSignaturePayloadCodec"/>).</param>
/// <param name="Signature">The process key's DER ECDSA signature over <paramref name="Payload"/>, strict and low-S.</param>
/// <param name="ProcessCertificate">The process certificate, DER. Only ever checked as a process certificate.</param>
/// <param name="DeviceCertificate">The device certificate, DER. Only ever checked as a device certificate.</param>
/// <param name="Receipts">Zero to eight <c>BAM-RECEIPT-1</c> receipt envelopes (bam.protocol#103).</param>
public sealed record ContentSignatureEnvelope(byte[] Payload, byte[] Signature, byte[] ProcessCertificate, byte[] DeviceCertificate, IReadOnlyList<byte[]> Receipts);

/// <summary>
/// Writes and reads <see cref="ContentSignatureEnvelope"/>s: <c>"BAMCSE1"</c>, a kind byte (1, a process key), then
/// each part as a 4-byte big-endian length and its bytes.
/// </summary>
public static class ContentSignatureEnvelopeCodec
{
    /// <summary>The envelope's first seven bytes.</summary>
    public const string Magic = "BAMCSE1";

    /// <summary>The one kind version 1 defines: signed by a process key.</summary>
    public const byte ProcessKeyKind = 1;

    /// <summary>The largest part, receipts included.</summary>
    public const int MaximumPartBytes = 65536;

    /// <summary>The most receipts an envelope carries.</summary>
    public const int MaximumReceipts = 8;

    /// <summary>The largest envelope; a longer one is refused before anything in it is read.</summary>
    public const int MaximumEnvelopeBytes = 262144;

    private const int RequiredParts = 4;

    private static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes(Magic);

    /// <summary>Writes an envelope.</summary>
    /// <param name="envelope">The envelope.</param>
    /// <returns>Its bytes.</returns>
    /// <exception cref="ArgumentException">A part is empty or too large, there are too many receipts, or the whole is too
    /// large.</exception>
    public static byte[] Encode(ContentSignatureEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(envelope.Receipts);
        List<byte[]> parts = new List<byte[]> { envelope.Payload, envelope.Signature, envelope.ProcessCertificate, envelope.DeviceCertificate };
        parts.AddRange(envelope.Receipts);
        if (envelope.Receipts.Count > MaximumReceipts)
        {
            throw new ArgumentException($"An envelope carries at most {MaximumReceipts} receipts.", nameof(envelope));
        }

        foreach (byte[] part in parts)
        {
            if (part is null || part.Length is 0 or > MaximumPartBytes)
            {
                throw new ArgumentException($"Every part is 1 to {MaximumPartBytes} bytes.", nameof(envelope));
            }
        }

        using MemoryStream stream = new MemoryStream();
        stream.Write(MagicBytes);
        stream.WriteByte(ProcessKeyKind);
        Span<byte> length = stackalloc byte[4];
        foreach (byte[] part in parts)
        {
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)part.Length);
            stream.Write(length);
            stream.Write(part);
        }

        if (stream.Length > MaximumEnvelopeBytes)
        {
            throw new ArgumentException($"An envelope is at most {MaximumEnvelopeBytes} bytes.", nameof(envelope));
        }

        return stream.ToArray();
    }

    /// <summary>Reads an envelope. Never throws for bad bytes.</summary>
    /// <param name="encoded">The bytes.</param>
    /// <returns>The envelope, or <see cref="ContentSignatureRefusal.EnvelopeTooLarge"/> or
    /// <see cref="ContentSignatureRefusal.MalformedEnvelope"/>.</returns>
    public static ContentSignatureCodecResult<ContentSignatureEnvelope> Decode(byte[] encoded)
    {
        ArgumentNullException.ThrowIfNull(encoded);
        if (encoded.Length > MaximumEnvelopeBytes)
        {
            return ContentSignatureCodecResult<ContentSignatureEnvelope>.Failure(ContentSignatureRefusal.EnvelopeTooLarge, $"The envelope is larger than {MaximumEnvelopeBytes} bytes.");
        }

        if (encoded.Length < MagicBytes.Length + 1 || !encoded.AsSpan(0, MagicBytes.Length).SequenceEqual(MagicBytes))
        {
            return Malformed($"The envelope doesn't start with {Magic}.");
        }

        if (encoded[MagicBytes.Length] != ProcessKeyKind)
        {
            return Malformed($"Kind {encoded[MagicBytes.Length]} is not one version 1 defines.");
        }

        List<byte[]> parts = new List<byte[]>();
        int position = MagicBytes.Length + 1;
        while (position < encoded.Length)
        {
            if (parts.Count == RequiredParts + MaximumReceipts)
            {
                return Malformed($"An envelope has at most {RequiredParts + MaximumReceipts} parts.");
            }

            if (encoded.Length - position < 4)
            {
                return Malformed("Bytes after the last part.");
            }

            uint declared = BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(position, 4));
            position += 4;
            if (declared is 0 or > MaximumPartBytes)
            {
                return Malformed($"Part {parts.Count + 1} declares {declared} bytes; every part is 1 to {MaximumPartBytes}.");
            }

            if (declared > encoded.Length - position)
            {
                return Malformed($"Part {parts.Count + 1} is cut short.");
            }

            parts.Add(encoded.AsSpan(position, (int)declared).ToArray());
            position += (int)declared;
        }

        if (parts.Count < RequiredParts)
        {
            return Malformed($"An envelope has the payload, the signature and two certificates; this one has {parts.Count} parts.");
        }

        return ContentSignatureCodecResult<ContentSignatureEnvelope>.Success(new ContentSignatureEnvelope(parts[0], parts[1], parts[2], parts[3], parts.Skip(RequiredParts).ToArray()));
    }

    private static ContentSignatureCodecResult<ContentSignatureEnvelope> Malformed(string error) => ContentSignatureCodecResult<ContentSignatureEnvelope>.Failure(ContentSignatureRefusal.MalformedEnvelope, error);
}
