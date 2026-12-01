using System.Buffers.Binary;
using System.Text;

namespace Bam.Protocol.Accounts;

/// <summary>
/// How an entry's signature is carried.
/// </summary>
public enum AccountKeySignatureKind : byte
{
    /// <summary>A device key's DER ECDSA signature over the payload.</summary>
    Der = 1,

    /// <summary>A recovery passkey's WebAuthn assertion, whose challenge commits to the payload, with the RP id and the
    /// salt of its recovery tag (threeheadz-tracker#45, Linking).</summary>
    WebAuthn = 2,
}

/// <summary>
/// An entry as it's stored and sent: its payload and its signature. The next entry's <c>prev</c> is the SHA-256 of
/// the encoded envelope (<see cref="AccountKeyEnvelopeCodec.Hash"/>), so a swapped signature breaks the chain too.
/// </summary>
public sealed class AccountKeyEnvelope
{
    private AccountKeyEnvelope(AccountKeySignatureKind kind, byte[] payload, byte[] signature, byte[]? authenticatorData, byte[]? clientDataJson, string? rpId, byte[]? salt)
    {
        Kind = kind;
        Payload = payload;
        Signature = signature;
        AuthenticatorData = authenticatorData;
        ClientDataJson = clientDataJson;
        RpId = rpId;
        Salt = salt;
    }

    /// <summary>How the signature is carried.</summary>
    public AccountKeySignatureKind Kind { get; }

    /// <summary>The entry's payload (<see cref="AccountKeyEntryCodec"/>).</summary>
    public byte[] Payload { get; }

    /// <summary>The DER ECDSA signature: over the payload for <see cref="AccountKeySignatureKind.Der"/>, over
    /// <c>authenticatorData || SHA-256(clientDataJSON)</c> for <see cref="AccountKeySignatureKind.WebAuthn"/>.</summary>
    public byte[] Signature { get; }

    /// <summary>The assertion's authenticatorData; WebAuthn only.</summary>
    public byte[]? AuthenticatorData { get; }

    /// <summary>The assertion's clientDataJSON; WebAuthn only.</summary>
    public byte[]? ClientDataJson { get; }

    /// <summary>The passkey's RP id; WebAuthn only.</summary>
    public string? RpId { get; }

    /// <summary>The 16-byte salt of the passkey's recovery tag; WebAuthn only.</summary>
    public byte[]? Salt { get; }

    /// <summary>An envelope signed by a device key.</summary>
    /// <param name="payload">The entry's payload.</param>
    /// <param name="signature">The DER ECDSA signature over it.</param>
    /// <returns>The envelope.</returns>
    public static AccountKeyEnvelope Der(byte[] payload, byte[] signature)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(signature);
        return new AccountKeyEnvelope(AccountKeySignatureKind.Der, payload, signature, null, null, null, null);
    }

    /// <summary>An envelope signed by a recovery passkey.</summary>
    /// <param name="payload">The entry's payload.</param>
    /// <param name="authenticatorData">The assertion's authenticatorData.</param>
    /// <param name="clientDataJson">The assertion's clientDataJSON.</param>
    /// <param name="signature">The assertion's signature.</param>
    /// <param name="rpId">The passkey's RP id.</param>
    /// <param name="salt">The 16-byte salt of its recovery tag.</param>
    /// <returns>The envelope.</returns>
    public static AccountKeyEnvelope WebAuthn(byte[] payload, byte[] authenticatorData, byte[] clientDataJson, byte[] signature, string rpId, byte[] salt)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(authenticatorData);
        ArgumentNullException.ThrowIfNull(clientDataJson);
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(rpId);
        ArgumentNullException.ThrowIfNull(salt);
        return new AccountKeyEnvelope(AccountKeySignatureKind.WebAuthn, payload, signature, authenticatorData, clientDataJson, rpId, salt);
    }
}

/// <summary>
/// Encodes and decodes <see cref="AccountKeyEnvelope"/>s (spec/account-key-chain.md, Envelope): ASCII <c>BAMAKE1</c>, one
/// byte of <see cref="AccountKeySignatureKind"/>, then each part as a 4-byte big-endian length and its bytes. DER has two
/// parts (payload, signature); WebAuthn has six (payload, authenticatorData, clientDataJSON, signature, RP id in UTF-8,
/// salt).
/// </summary>
public static class AccountKeyEnvelopeCodec
{
    /// <summary>The most bytes one part may have.</summary>
    public const int MaximumPartBytes = 64 * 1024;

    /// <summary>The most bytes an encoded envelope may have.</summary>
    public const int MaximumEnvelopeBytes = 256 * 1024;

    /// <summary>The bytes of a recovery tag's salt.</summary>
    public const int SaltBytes = 16;

    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("BAMAKE1");
    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

    /// <summary>
    /// Encodes an envelope.
    /// </summary>
    /// <param name="envelope">The envelope.</param>
    /// <returns>Its bytes, or why it can't be encoded: an empty part, a part or the whole over its limit, an RP id that
    /// isn't one, or a salt that isn't 16 bytes.</returns>
    public static AccountKeyCodecResult<byte[]> Encode(AccountKeyEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        List<byte[]> parts = new List<byte[]> { envelope.Payload };
        if (envelope.Kind == AccountKeySignatureKind.WebAuthn)
        {
            if (!AccountKeyText.IsRpId(envelope.RpId!))
            {
                return AccountKeyCodecResult<byte[]>.Failure("The RP id must be a lowercase DNS name.");
            }

            if (envelope.Salt!.Length != SaltBytes)
            {
                return AccountKeyCodecResult<byte[]>.Failure($"The salt must be {SaltBytes} bytes.");
            }

            parts.Add(envelope.AuthenticatorData!);
            parts.Add(envelope.ClientDataJson!);
            parts.Add(envelope.Signature);
            parts.Add(Encoding.ASCII.GetBytes(envelope.RpId!));
            parts.Add(envelope.Salt);
        }
        else
        {
            parts.Add(envelope.Signature);
        }

        if (parts.Any(part => part.Length is 0 or > MaximumPartBytes))
        {
            return AccountKeyCodecResult<byte[]>.Failure($"Every part must be 1 to {MaximumPartBytes} bytes.");
        }

        int length = Magic.Length + 1 + parts.Sum(part => 4 + part.Length);
        if (length > MaximumEnvelopeBytes)
        {
            return AccountKeyCodecResult<byte[]>.Failure($"The envelope would be {length} bytes; at most {MaximumEnvelopeBytes} are allowed.");
        }

        byte[] encoded = new byte[length];
        Magic.CopyTo(encoded, 0);
        encoded[Magic.Length] = (byte)envelope.Kind;
        int offset = Magic.Length + 1;
        foreach (byte[] part in parts)
        {
            BinaryPrimitives.WriteInt32BigEndian(encoded.AsSpan(offset, 4), part.Length);
            part.CopyTo(encoded, offset + 4);
            offset += 4 + part.Length;
        }

        return AccountKeyCodecResult<byte[]>.Success(encoded);
    }

    /// <summary>
    /// Decodes an envelope.
    /// </summary>
    /// <param name="encoded">The envelope's bytes.</param>
    /// <returns>The envelope, or why the bytes aren't one: the wrong magic, an unknown kind, a part that is empty, over
    /// its limit or cut short, the wrong number of parts, trailing bytes, or a bad RP id or salt.</returns>
    public static AccountKeyCodecResult<AccountKeyEnvelope> Decode(byte[] encoded)
    {
        ArgumentNullException.ThrowIfNull(encoded);
        if (encoded.Length > MaximumEnvelopeBytes)
        {
            return AccountKeyCodecResult<AccountKeyEnvelope>.Failure($"The envelope is {encoded.Length} bytes; at most {MaximumEnvelopeBytes} are allowed.");
        }

        if (encoded.Length < Magic.Length + 1 || !encoded.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            return AccountKeyCodecResult<AccountKeyEnvelope>.Failure("The envelope doesn't start with BAMAKE1.");
        }

        byte kind = encoded[Magic.Length];
        int partCount = kind switch
        {
            (byte)AccountKeySignatureKind.Der => 2,
            (byte)AccountKeySignatureKind.WebAuthn => 6,
            _ => 0,
        };
        if (partCount == 0)
        {
            return AccountKeyCodecResult<AccountKeyEnvelope>.Failure($"{kind} is not a signature kind.");
        }

        List<byte[]> parts = new List<byte[]>();
        int offset = Magic.Length + 1;
        for (int index = 0; index < partCount; index++)
        {
            if (encoded.Length - offset < 4)
            {
                return AccountKeyCodecResult<AccountKeyEnvelope>.Failure($"The envelope ends before part {index + 1}'s length.");
            }

            int length = BinaryPrimitives.ReadInt32BigEndian(encoded.AsSpan(offset, 4));
            if (length is <= 0 or > MaximumPartBytes)
            {
                return AccountKeyCodecResult<AccountKeyEnvelope>.Failure($"Part {index + 1} must be 1 to {MaximumPartBytes} bytes.");
            }

            if (encoded.Length - offset - 4 < length)
            {
                return AccountKeyCodecResult<AccountKeyEnvelope>.Failure($"The envelope ends inside part {index + 1}.");
            }

            parts.Add(encoded.AsSpan(offset + 4, length).ToArray());
            offset += 4 + length;
        }

        if (offset != encoded.Length)
        {
            return AccountKeyCodecResult<AccountKeyEnvelope>.Failure("The envelope has bytes after its last part.");
        }

        if (kind == (byte)AccountKeySignatureKind.Der)
        {
            return AccountKeyCodecResult<AccountKeyEnvelope>.Success(AccountKeyEnvelope.Der(parts[0], parts[1]));
        }

        string rpId;
        try
        {
            rpId = StrictUtf8.GetString(parts[4]);
        }
        catch (DecoderFallbackException)
        {
            return AccountKeyCodecResult<AccountKeyEnvelope>.Failure("The RP id is not UTF-8.");
        }

        if (!AccountKeyText.IsRpId(rpId))
        {
            return AccountKeyCodecResult<AccountKeyEnvelope>.Failure("The RP id must be a lowercase DNS name.");
        }

        if (parts[5].Length != SaltBytes)
        {
            return AccountKeyCodecResult<AccountKeyEnvelope>.Failure($"The salt must be {SaltBytes} bytes.");
        }

        return AccountKeyCodecResult<AccountKeyEnvelope>.Success(AccountKeyEnvelope.WebAuthn(parts[0], parts[1], parts[2], parts[3], rpId, parts[5]));
    }

    /// <summary>
    /// The value the next entry carries as <c>prev</c>: lowercase hex SHA-256 of the whole encoded envelope.
    /// </summary>
    /// <param name="encoded">The envelope's bytes.</param>
    /// <returns>The hash.</returns>
    public static string Hash(byte[] encoded)
    {
        ArgumentNullException.ThrowIfNull(encoded);
        return AccountKeyText.Sha256Hex(encoded);
    }
}
