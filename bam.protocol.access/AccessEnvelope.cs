using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Accounts;

namespace Bam.Protocol.Access;

/// <summary>A signed statement as it's stored and sent: the payload, the signer's signature over it, and the signer's public key.</summary>
/// <param name="Payload">The statement's payload (<see cref="AccessStatementCodec"/>).</param>
/// <param name="Signature">The signer's strict DER ECDSA signature over the payload with SHA-256, with a low S.</param>
/// <param name="SignerSpki">The signer's P-256 public key as canonical DER SubjectPublicKeyInfo; its fingerprint is the payload's <c>signer</c>.</param>
public sealed record AccessEnvelope(byte[] Payload, byte[] Signature, byte[] SignerSpki);

/// <summary>
/// Reads and writes <see cref="AccessEnvelope"/>s (spec/access-directory.md): the 7 ASCII bytes <c>BAMACS1</c>, then three
/// parts, each a 4-byte big-endian length and that many bytes. An envelope has exactly one encoding, so it has exactly one hash.
/// </summary>
public static class AccessEnvelopeCodec
{
    /// <summary>The bytes every envelope starts with.</summary>
    public static readonly byte[] Magic = Encoding.ASCII.GetBytes("BAMACS1");

    /// <summary>The most bytes a part has.</summary>
    public const int MaximumPartBytes = 65536;

    /// <summary>The most bytes an envelope has.</summary>
    public const int MaximumEnvelopeBytes = 3 * (4 + MaximumPartBytes) + 7;

    /// <summary>Encodes an envelope.</summary>
    /// <param name="envelope">The envelope.</param>
    /// <returns>Its bytes.</returns>
    /// <exception cref="ArgumentException">A part is empty or too long.</exception>
    public static byte[] Encode(AccessEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        byte[][] parts = { envelope.Payload, envelope.Signature, envelope.SignerSpki };
        if (parts.Any(part => part is null || part.Length < 1 || part.Length > MaximumPartBytes))
        {
            throw new ArgumentException($"Each part is 1 to {MaximumPartBytes} bytes.", nameof(envelope));
        }
        using MemoryStream stream = new MemoryStream();
        stream.Write(Magic);
        Span<byte> length = stackalloc byte[4];
        foreach (byte[] part in parts)
        {
            BinaryPrimitives.WriteInt32BigEndian(length, part.Length);
            stream.Write(length);
            stream.Write(part);
        }
        return stream.ToArray();
    }

    /// <summary>Decodes an envelope, refusing the wrong magic, a part cut short or out of range, or bytes after the last part.</summary>
    /// <param name="bytes">The envelope's bytes.</param>
    /// <returns>The envelope, or why the bytes aren't one.</returns>
    public static AccessCodecResult<AccessEnvelope> Decode(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length > MaximumEnvelopeBytes || bytes.Length < Magic.Length || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            return AccessCodecResult<AccessEnvelope>.Failure("The envelope doesn't start with BAMACS1, or is too long.");
        }
        int at = Magic.Length;
        byte[][] parts = new byte[3][];
        for (int i = 0; i < parts.Length; i++)
        {
            if (bytes.Length - at < 4)
            {
                return AccessCodecResult<AccessEnvelope>.Failure("The envelope is cut short.");
            }
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at, 4));
            at += 4;
            if (length < 1 || length > MaximumPartBytes || bytes.Length - at < length)
            {
                return AccessCodecResult<AccessEnvelope>.Failure($"A part is empty, longer than {MaximumPartBytes} bytes, or cut short.");
            }
            parts[i] = bytes.AsSpan(at, length).ToArray();
            at += length;
        }
        if (at != bytes.Length)
        {
            return AccessCodecResult<AccessEnvelope>.Failure("There are bytes after the last part.");
        }
        return AccessCodecResult<AccessEnvelope>.Success(new AccessEnvelope(parts[0], parts[1], parts[2]));
    }

    /// <summary>The hash the next statement's <c>prev</c> names: the lowercase hex SHA-256 of the whole envelope.</summary>
    /// <param name="encoded">The envelope's bytes.</param>
    /// <returns>The hash.</returns>
    public static string Hash(byte[] encoded) => AccessText.Sha256Hex(encoded);
}

/// <summary>Signs statements with an ECDSA P-256 key, such as the owner's dedicated access key (design Q9).</summary>
public static class AccessStatementSigner
{
    /// <summary>The fingerprint of a key: the SHA-256 of its canonical SubjectPublicKeyInfo, as <c>PublicKeyFingerprint</c> computes it.</summary>
    /// <param name="key">A P-256 key.</param>
    /// <returns>The fingerprint.</returns>
    /// <exception cref="ArgumentException">The key isn't P-256.</exception>
    public static string FingerprintOf(ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return AccessText.Sha256Hex(CanonicalSpkiOf(key));
    }

    /// <summary>Signs a statement and returns its envelope's bytes.</summary>
    /// <param name="statement">The statement; its <c>Signer</c> must be <paramref name="key"/>'s fingerprint.</param>
    /// <param name="key">The signer's P-256 private key.</param>
    /// <returns>The encoded envelope.</returns>
    /// <exception cref="ArgumentException">The statement can't be encoded, or names another signer.</exception>
    public static byte[] Sign(AccessStatement statement, ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(key);
        byte[] spki = CanonicalSpkiOf(key);
        if (AccessText.Sha256Hex(spki) != statement.Signer)
        {
            throw new ArgumentException("The statement's signer isn't this key's fingerprint.", nameof(statement));
        }
        AccessCodecResult<byte[]> payload = AccessStatementCodec.Encode(statement);
        if (!payload.Succeeded)
        {
            throw new ArgumentException(payload.Error, nameof(statement));
        }
        byte[] signature = AccountKeyDerSignature.Canonicalize(key.SignData(payload.Value!, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        return AccessEnvelopeCodec.Encode(new AccessEnvelope(payload.Value!, signature, spki));
    }

    private static byte[] CanonicalSpkiOf(ECDsa key)
    {
        DeviceKeyResult<byte[]> canonical = CanonicalSpki.Canonicalize(key.ExportSubjectPublicKeyInfo());
        return canonical.Succeeded ? canonical.Value! : throw new ArgumentException("The key isn't a P-256 key: " + canonical.Error?.Message, nameof(key));
    }
}
