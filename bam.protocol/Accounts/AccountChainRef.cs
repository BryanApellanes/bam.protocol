using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography.X509Certificates;
using Bam.Protocol.Profile;

namespace Bam.Protocol.Accounts;

/// <summary>
/// Where in an account key chain a certificate's key was listed (threeheadz-tracker#45, "SKIP certificates";
/// socialkeyinfrastructure.io#75, rules 2 and 3): the account id, the seq of the <c>genesis</c> or <c>add-device</c>
/// entry that listed the key, and the SHA-256 of that entry's envelope.
/// </summary>
/// <param name="AccountId">The account id: 64 lowercase hex digits.</param>
/// <param name="Seq">The seq of the entry that listed the key.</param>
/// <param name="EnvelopeHash">That entry's envelope hash: 64 lowercase hex digits, as <see cref="AccountKeyState.HashAt"/> gives it.</param>
public sealed record AccountChainRef(string AccountId, long Seq, string EnvelopeHash);

/// <summary>How <see cref="AccountKeyState.ResolveChainRef"/> found a <see cref="AccountChainRef"/>.</summary>
public enum AccountChainRefResolution
{
    /// <summary>The entry exists, its envelope hash matches, and it is the entry that listed the key.</summary>
    Resolved = 0,

    /// <summary>The reference names another account.</summary>
    WrongAccount = 1,

    /// <summary>The chain has no entry at that seq.</summary>
    NoSuchEntry = 2,

    /// <summary>The entry at that seq has another envelope hash.</summary>
    HashMismatch = 3,

    /// <summary>The chain never listed the key, or listed it at another seq.</summary>
    KeyNotListedThere = 4,
}

/// <summary>
/// The <c>chainRef</c> X.509 extension: a critical extension under <see cref="Oid"/> whose value is the DER of
/// <c>SEQUENCE { accountId OCTET STRING (32), seq INTEGER, envelopeHash OCTET STRING (32) }</c>
/// (spec/account-key-chain.md, "chainRef"). Decoding is strict DER: one encoding per value, nothing after it.
/// </summary>
public static class AccountChainRefCodec
{
    /// <summary>The arc under the Three Headz PEN that holds bam certificate extensions (spec/oids.md).</summary>
    public const ulong CertificateExtensionsArc = 1;

    /// <summary>chainRef's arc under <see cref="CertificateExtensionsArc"/>.</summary>
    public const ulong ChainRefArc = 1;

    /// <summary>
    /// The extension's OID: arcs <see cref="CertificateExtensionsArc"/>.<see cref="ChainRefArc"/> under the Three Headz private enterprise number, from
    /// <see cref="ThreeHeadzPenOidProvider"/>. Every arc fits in 64 bits, so Windows' certificate API can carry it
    /// (a 2.25 UUID arc can't: bam.protocol#103).
    /// </summary>
    public static readonly string Oid = new ThreeHeadzPenOidProvider().GetIdentifier(CertificateExtensionsArc, ChainRefArc);

    /// <summary>The largest seq a reference may carry: 2^53 - 1, as for every decimal in the chain.</summary>
    public const long MaximumSeq = (1L << 53) - 1;

    private const int HashLength = 32;

    /// <summary>
    /// Encodes the extension's value.
    /// </summary>
    /// <param name="reference">The reference.</param>
    /// <returns>The DER bytes, or why the reference can't be encoded.</returns>
    public static AccountKeyCodecResult<byte[]> Encode(AccountChainRef reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        byte[]? account = HexOf(reference.AccountId);
        byte[]? hash = HexOf(reference.EnvelopeHash);
        if (account is null)
        {
            return AccountKeyCodecResult<byte[]>.Failure("The account id is not 64 lowercase hex digits.");
        }
        if (hash is null)
        {
            return AccountKeyCodecResult<byte[]>.Failure("The envelope hash is not 64 lowercase hex digits.");
        }
        if (reference.Seq < 0 || reference.Seq > MaximumSeq)
        {
            return AccountKeyCodecResult<byte[]>.Failure($"The seq is not between 0 and {MaximumSeq}.");
        }
        AsnWriter writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteOctetString(account);
            writer.WriteInteger(reference.Seq);
            writer.WriteOctetString(hash);
        }
        return AccountKeyCodecResult<byte[]>.Success(writer.Encode());
    }

    /// <summary>
    /// Decodes the extension's value. Never throws for bad input.
    /// </summary>
    /// <param name="value">The DER bytes.</param>
    /// <returns>The reference, or why the bytes aren't one.</returns>
    public static AccountKeyCodecResult<AccountChainRef> Decode(ReadOnlyMemory<byte> value)
    {
        try
        {
            AsnReader outer = new AsnReader(value, AsnEncodingRules.DER);
            AsnReader sequence = outer.ReadSequence();
            if (outer.HasData)
            {
                return AccountKeyCodecResult<AccountChainRef>.Failure("There are bytes after the chainRef sequence.");
            }
            byte[] account = sequence.ReadOctetString();
            BigInteger seq = sequence.ReadInteger();
            byte[] hash = sequence.ReadOctetString();
            if (sequence.HasData)
            {
                return AccountKeyCodecResult<AccountChainRef>.Failure("The chainRef sequence has more than three fields.");
            }
            if (account.Length != HashLength || hash.Length != HashLength)
            {
                return AccountKeyCodecResult<AccountChainRef>.Failure("The account id and the envelope hash must each be 32 bytes.");
            }
            if (seq < 0 || seq > MaximumSeq)
            {
                return AccountKeyCodecResult<AccountChainRef>.Failure($"The seq is not between 0 and {MaximumSeq}.");
            }
            return AccountKeyCodecResult<AccountChainRef>.Success(new AccountChainRef(Hex(account), (long)seq, Hex(hash)));
        }
        catch (AsnContentException ex)
        {
            return AccountKeyCodecResult<AccountChainRef>.Failure($"The chainRef is not DER: {ex.Message}");
        }
    }

    /// <summary>
    /// The critical extension to put on a certificate.
    /// </summary>
    /// <param name="reference">The reference.</param>
    /// <returns>The extension.</returns>
    /// <exception cref="ArgumentException">The reference can't be encoded.</exception>
    public static X509Extension ToExtension(AccountChainRef reference)
    {
        AccountKeyCodecResult<byte[]> encoded = Encode(reference);
        if (!encoded.Succeeded)
        {
            throw new ArgumentException(encoded.Error, nameof(reference));
        }
        return new X509Extension(Oid, encoded.Value!, true);
    }

    /// <summary>
    /// Reads the reference from a certificate: exactly one <c>chainRef</c> extension, marked critical.
    /// </summary>
    /// <param name="certificate">The certificate.</param>
    /// <returns>The reference, or why the certificate doesn't carry one.</returns>
    public static AccountKeyCodecResult<AccountChainRef> FromCertificate(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        List<X509Extension> found = certificate.Extensions.Cast<X509Extension>().Where(extension => extension.Oid?.Value == Oid).ToList();
        if (found.Count == 0)
        {
            return AccountKeyCodecResult<AccountChainRef>.Failure("The certificate has no chainRef extension.");
        }
        if (found.Count > 1)
        {
            return AccountKeyCodecResult<AccountChainRef>.Failure("The certificate has more than one chainRef extension.");
        }
        if (!found[0].Critical)
        {
            return AccountKeyCodecResult<AccountChainRef>.Failure("The chainRef extension is not marked critical.");
        }
        return Decode(found[0].RawData);
    }

    private static byte[]? HexOf(string? value)
    {
        if (value is null || value.Length != HashLength * 2 || !value.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
        {
            return null;
        }
        return Convert.FromHexString(value);
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
