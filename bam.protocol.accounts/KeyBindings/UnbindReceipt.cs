using System.Text;
using Bam.Encryption;
using Bam.Encryption.DeviceKeys;
using Org.BouncyCastle.Security;

namespace Bam.Protocol.Accounts;

/// <summary>
/// A publisher's signed acceptance of an unbind (<c>BAM-KEYBIND-RECEIPT-1</c>, bam.protocol#338). It names the account,
/// level, unbind, publisher, the publisher key's fingerprint and the publisher's chain head when it accepted. Receipts are
/// served with the log and survive a later chain settle, so an unbind whose signer existed only on a discarded branch is
/// still honoured. A receipt can only take access away: the worst a dishonest publisher can do with one is revoke a key.
/// </summary>
/// <param name="AccountId">The account id.</param>
/// <param name="Level">The level.</param>
/// <param name="UnbindHash">The unbind's name.</param>
/// <param name="Publisher">The publisher's host name, such as <c>dev.whoiam.is</c>.</param>
/// <param name="PublisherKeyFingerprint">The fingerprint of the host key that signed this receipt.</param>
/// <param name="PublisherHead">The publisher's chain head hash when it accepted the unbind.</param>
/// <param name="Signature">The host key's strict, low-S DER signature over <see cref="Payload"/>.</param>
public sealed record UnbindReceipt(string AccountId, ProcessModes Level, string UnbindHash, string Publisher, string PublisherKeyFingerprint, string PublisherHead, byte[] Signature)
{
    /// <summary>
    /// The bytes the publisher signs: <c>BAM-KEYBIND-RECEIPT-1</c>, then account, level, unbind, publisher, publisherkey
    /// and head as <c>key:value</c> lines joined by <c>\n</c>. The tag is reserved in bam.encryption, so this type builds
    /// it, never <see cref="TaggedPayload.Build"/>.
    /// </summary>
    /// <returns>The payload, or why the receipt's fields can't be one.</returns>
    public AccountKeyCodecResult<byte[]> Payload()
    {
        if (AccountId is null || !AccountKeyText.IsHex64(AccountId) || UnbindHash is null || !AccountKeyText.IsHex64(UnbindHash)
            || PublisherKeyFingerprint is null || !AccountKeyText.IsHex64(PublisherKeyFingerprint) || PublisherHead is null || !AccountKeyText.IsHex64(PublisherHead))
        {
            return AccountKeyCodecResult<byte[]>.Failure("account, unbind, publisherkey and head are lowercase hex SHA-256 values.");
        }

        if (Publisher is null || !AccountKeyText.IsRpId(Publisher) || !AccountKeyEntryCodec.IsLevel(Level))
        {
            return AccountKeyCodecResult<byte[]>.Failure("publisher is a lowercase host name and level is dev, test or prod.");
        }

        string text = string.Join('\n', TaggedPayload.KeyBindReceipt, "account:" + AccountId, "level:" + AccountKeyEntryCodec.LevelName(Level), "unbind:" + UnbindHash,
            "publisher:" + Publisher, "publisherkey:" + PublisherKeyFingerprint, "head:" + PublisherHead);
        return AccountKeyCodecResult<byte[]>.Success(Encoding.UTF8.GetBytes(text));
    }
}

/// <summary>The host keys a reader trusts for each publisher's receipts, current and next.</summary>
public interface IUnbindReceiptKeys
{
    /// <summary>The canonical SPKIs of the host keys that may sign this publisher's receipts.</summary>
    /// <param name="publisher">The publisher's host name.</param>
    /// <returns>Its keys; empty for a publisher the reader doesn't know.</returns>
    IReadOnlyList<byte[]> KeysFor(string publisher);
}

/// <summary>Trusts no publisher's key: every receipt is unverified, which still honours its unbind, with a warning.</summary>
public sealed class NoUnbindReceiptKeys : IUnbindReceiptKeys
{
    /// <summary>The one instance.</summary>
    public static NoUnbindReceiptKeys Instance { get; } = new NoUnbindReceiptKeys();

    private NoUnbindReceiptKeys()
    {
    }

    /// <inheritdoc />
    public IReadOnlyList<byte[]> KeysFor(string publisher) => Array.Empty<byte[]>();
}

/// <summary>Checks a receipt against the reader's trusted publisher keys.</summary>
public static class UnbindReceiptCheck
{
    /// <summary>
    /// Whether a receipt verifies: its payload builds, its signature is strict low-S DER, and it verifies against a trusted
    /// key of its publisher whose fingerprint is the one it names.
    /// </summary>
    /// <param name="receipt">The receipt.</param>
    /// <param name="keys">The trusted publisher keys.</param>
    /// <param name="signatures">Verifies the signature.</param>
    /// <returns>True when it verifies.</returns>
    public static bool Verifies(UnbindReceipt receipt, IUnbindReceiptKeys keys, IDetachedSignatureVerifier signatures)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(signatures);
        AccountKeyCodecResult<byte[]> payload = receipt.Payload();
        if (!payload.Succeeded || receipt.Signature is null || !AccountKeyDerSignature.IsCanonical(receipt.Signature))
        {
            return false;
        }

        foreach (byte[] spki in keys.KeysFor(receipt.Publisher))
        {
            if (!AccountKeyText.IsCanonicalSpki(spki) || AccountKeyText.Fingerprint(spki) != receipt.PublisherKeyFingerprint)
            {
                continue;
            }

            IPublicKey key = new EccPublicKey(PublicKeyFactory.CreateKey(spki));
            if (signatures.Verify(payload.Value!, receipt.Signature, key, AccountKeyChainVerifier.DeviceKeyAlgorithm).Success)
            {
                return true;
            }
        }

        return false;
    }
}
