using Bam.Encryption;
using Bam.Encryption.DeviceKeys;

namespace Bam.Protocol.Accounts;

/// <summary>
/// The operations an account key chain entry can carry (spec/account-key-chain.md). Each has its own fields, in a
/// fixed order, and its own rule for who may sign it.
/// </summary>
public enum AccountKeyOp
{
    /// <summary><c>genesis</c>: the first entry. It lists the first device key, which signs it.</summary>
    Genesis = 1,

    /// <summary><c>add-device</c>: lists another device key and its request key.</summary>
    AddDevice = 2,

    /// <summary><c>remove-device</c>: removes a device key and its request key, retired or compromised since a time.</summary>
    RemoveDevice = 3,

    /// <summary><c>add-recovery</c>: lists a recovery passkey, its domain named only by tag.</summary>
    AddRecovery = 4,

    /// <summary><c>remove-recovery</c>: removes a recovery passkey.</summary>
    RemoveRecovery = 5,

    /// <summary><c>link</c>: links a domain, named only by tag.</summary>
    Link = 6,

    /// <summary><c>unlink</c>: unlinks a domain.</summary>
    Unlink = 7,

    /// <summary><c>mark-compromised</c>: marks a key removed as retired, or compromised later, as compromised since an
    /// earlier time. It only ever makes a removal stricter.</summary>
    MarkCompromised = 8,

    /// <summary><c>reset-devices</c>: a home-domain recovery passkey replaces every device key after a cancelled
    /// recovery. Encoded here; verified by the passkey rules (bam.protocol#103, part C).</summary>
    ResetDevices = 9,

    /// <summary><c>settle</c>: a recovery passkey settles a fork by naming the seq the branches split at and the envelope
    /// hash of the entry it discards there (D4, bam.protocol#252).</summary>
    Settle = 10,
}

/// <summary>
/// Why a device key was removed (threeheadz-tracker#45 D11). Chain entries the key wrote stand either way; the reason
/// sets the time before which what it signed outside the chain can still count, and only with a receipt.
/// </summary>
public enum AccountKeyRemovalReason
{
    /// <summary>Taken out of use. Chain entries it wrote stand; what it signed outside the chain counts only with a
    /// trusted domain's <c>BAM-RECEIPT-1</c> timed before the domain accepted the removing entry, never by its own
    /// date.</summary>
    Retired = 1,

    /// <summary>Possibly in someone else's hands since a stated time. Chain entries it wrote stand until a later entry undoes them; what it signed outside the chain counts only with a trusted domain's <c>BAM-RECEIPT-1</c> timed before that, never by its own date.</summary>
    Compromised = 2,
}

/// <summary>
/// A device key as an entry lists it: the device key, the request key that signs its everyday requests (D7), a name
/// for people, and the protection its store reported. Both keys are canonical P-256 SubjectPublicKeyInfo.
/// </summary>
/// <param name="DeviceSpki">The device key, canonical DER SubjectPublicKeyInfo.</param>
/// <param name="RequestSpki">The request key, canonical DER SubjectPublicKeyInfo.</param>
/// <param name="Name">A name for people, 1 to 64 characters.</param>
/// <param name="Protection">The protection the device's store reported for the device key.</param>
public sealed record AccountDeviceKey(byte[] DeviceSpki, byte[] RequestSpki, string Name, DeviceKeyProtection Protection)
{
    /// <summary>The device key's fingerprint (<see cref="CanonicalSpki.FingerprintOf"/>).</summary>
    public string DeviceFingerprint => AccountKeyText.Fingerprint(DeviceSpki);

    /// <summary>The request key's fingerprint.</summary>
    public string RequestFingerprint => AccountKeyText.Fingerprint(RequestSpki);
}

/// <summary>
/// An entry's operation and its fields. One subtype per <see cref="AccountKeyOp"/>.
/// </summary>
public abstract record AccountKeyOperation
{
    /// <summary>The operation.</summary>
    public abstract AccountKeyOp Op { get; }
}

/// <summary><c>genesis</c>: the account's first device key and the chain's deployment level. The account id is the
/// key's fingerprint.</summary>
/// <param name="Device">The device key.</param>
/// <param name="Level">The level the chain belongs to (<c>dev</c>, <c>test</c> or <c>prod</c>; bam.protocol#235). Only
/// genesis carries it; every later entry inherits it through the hash links, and nothing changes it.</param>
/// <param name="Consent">The listed device key's and request key's consent to join this chain at this level
/// (bam.protocol#374), or null for none, which a verifier refuses as <see cref="AccountKeyRefusal.AddedKeyDidNotConsent"/>.</param>
public sealed record GenesisOperation(AccountDeviceKey Device, ProcessModes Level, AddedKeyConsent? Consent) : AccountKeyOperation
{
    /// <inheritdoc />
    public override AccountKeyOp Op => AccountKeyOp.Genesis;
}

/// <summary><c>add-device</c>: another device key.</summary>
/// <param name="Device">The device key.</param>
/// <param name="Consent">The listed device key's and request key's consent to join this chain at its level
/// (bam.protocol#374), or null for none, which a verifier refuses as <see cref="AccountKeyRefusal.AddedKeyDidNotConsent"/>.</param>
public sealed record AddDeviceOperation(AccountDeviceKey Device, AddedKeyConsent? Consent) : AccountKeyOperation
{
    /// <inheritdoc />
    public override AccountKeyOp Op => AccountKeyOp.AddDevice;
}

/// <summary><c>remove-device</c>: removes the device key with this fingerprint, and its request key.</summary>
/// <param name="Fingerprint">The device key's fingerprint.</param>
/// <param name="Reason">Why it was removed.</param>
/// <param name="CompromisedSince">For <see cref="AccountKeyRemovalReason.Compromised"/>, the Unix time in seconds since
/// which it may have been in someone else's hands; null for <see cref="AccountKeyRemovalReason.Retired"/>. Chain entries the key wrote stand until a later entry undoes them; what it signed outside the chain counts only with a trusted domain's <c>BAM-RECEIPT-1</c> timed before that, never by its own date.</param>
public sealed record RemoveDeviceOperation(string Fingerprint, AccountKeyRemovalReason Reason, long? CompromisedSince) : AccountKeyOperation
{
    /// <inheritdoc />
    public override AccountKeyOp Op => AccountKeyOp.RemoveDevice;
}

/// <summary><c>add-recovery</c>: a recovery passkey. Its domain appears only as a tag (D6).</summary>
/// <param name="RpTag">HMAC-SHA256(salt, RP id), lowercase hex.</param>
/// <param name="CredentialId">The passkey's credential id.</param>
/// <param name="CoseKey">The passkey's public key, as an encoded COSE_Key.</param>
public sealed record AddRecoveryOperation(string RpTag, byte[] CredentialId, byte[] CoseKey) : AccountKeyOperation
{
    /// <inheritdoc />
    public override AccountKeyOp Op => AccountKeyOp.AddRecovery;
}

/// <summary><c>remove-recovery</c>: removes a recovery passkey.</summary>
/// <param name="RpTag">The tag its <c>add-recovery</c> carried.</param>
/// <param name="CredentialId">Its credential id.</param>
public sealed record RemoveRecoveryOperation(string RpTag, byte[] CredentialId) : AccountKeyOperation
{
    /// <inheritdoc />
    public override AccountKeyOp Op => AccountKeyOp.RemoveRecovery;
}

/// <summary><c>link</c>: links a domain. The domain and the person's handle there appear only as tags (D6).</summary>
/// <param name="DomainTag">HMAC-SHA256(salt, domain), lowercase hex.</param>
/// <param name="HandleTag">HMAC-SHA256(salt, handle), lowercase hex.</param>
/// <param name="Nonce">The domain's single-use link nonce.</param>
public sealed record LinkOperation(string DomainTag, string HandleTag, string Nonce) : AccountKeyOperation
{
    /// <inheritdoc />
    public override AccountKeyOp Op => AccountKeyOp.Link;
}

/// <summary><c>unlink</c>: unlinks a domain.</summary>
/// <param name="DomainTag">The tag its <c>link</c> carried.</param>
public sealed record UnlinkOperation(string DomainTag) : AccountKeyOperation
{
    /// <inheritdoc />
    public override AccountKeyOp Op => AccountKeyOp.Unlink;
}

/// <summary><c>mark-compromised</c>: a removed device key may have been in someone else's hands since this time.</summary>
/// <param name="Fingerprint">The removed device key's fingerprint.</param>
/// <param name="Since">Unix time in seconds.</param>
public sealed record MarkCompromisedOperation(string Fingerprint, long Since) : AccountKeyOperation
{
    /// <inheritdoc />
    public override AccountKeyOp Op => AccountKeyOp.MarkCompromised;
}

/// <summary><c>reset-devices</c>: replaces every device key with this one, naming the cancelled recovery.</summary>
/// <param name="Device">The device key that replaces the others.</param>
/// <param name="CancelledSeq">The seq of the cancelled recovery <c>add-device</c>.</param>
/// <param name="Consent">The listed device key's and request key's consent to join this chain at its level
/// (bam.protocol#374), or null for none, which a verifier refuses as <see cref="AccountKeyRefusal.AddedKeyDidNotConsent"/>.</param>
public sealed record ResetDevicesOperation(AccountDeviceKey Device, long CancelledSeq, AddedKeyConsent? Consent) : AccountKeyOperation
{
    /// <inheritdoc />
    public override AccountKeyOp Op => AccountKeyOp.ResetDevices;
}

/// <summary><c>settle</c>: settles a fork in favour of the branch that carries this entry (D4, bam.protocol#252). It
/// changes no keys; <see cref="AccountKeyChainPush"/> reads it when a pushed chain forks from the accepted one.</summary>
/// <param name="ForkSeq">The seq at which the two branches first differ. At least 1, and before this entry's seq.</param>
/// <param name="DiscardedHash">The envelope hash, in lowercase hex, of the losing branch's entry at <paramref name="ForkSeq"/>.</param>
public sealed record SettleOperation(long ForkSeq, string DiscardedHash) : AccountKeyOperation
{
    /// <inheritdoc />
    public override AccountKeyOp Op => AccountKeyOp.Settle;
}

/// <summary>
/// Who signed an entry: a device key, by fingerprint, or a recovery passkey, by RP id and credential id.
/// </summary>
public sealed record AccountKeySigner
{
    private AccountKeySigner(string? deviceFingerprint, string? rpId, byte[]? credentialId)
    {
        DeviceFingerprint = deviceFingerprint;
        RpId = rpId;
        CredentialId = credentialId;
    }

    /// <summary>The signing device key's fingerprint, or null for a passkey.</summary>
    public string? DeviceFingerprint { get; }

    /// <summary>The passkey's RP id, or null for a device key.</summary>
    public string? RpId { get; }

    /// <summary>The passkey's credential id, or null for a device key.</summary>
    public byte[]? CredentialId { get; }

    /// <summary>Whether a passkey signed the entry.</summary>
    public bool IsPasskey => RpId is not null;

    /// <summary>A device key signer.</summary>
    /// <param name="fingerprint">The device key's fingerprint.</param>
    /// <returns>The signer.</returns>
    public static AccountKeySigner Device(string fingerprint) => new AccountKeySigner(fingerprint, null, null);

    /// <summary>A passkey signer.</summary>
    /// <param name="rpId">The passkey's RP id.</param>
    /// <param name="credentialId">Its credential id.</param>
    /// <returns>The signer.</returns>
    public static AccountKeySigner Passkey(string rpId, byte[] credentialId) => new AccountKeySigner(null, rpId, credentialId);

    /// <summary>The signer as the <c>signer:</c> line writes it.</summary>
    /// <returns>A fingerprint, or <c>passkey:&lt;rpId&gt;:&lt;credential id, base64url&gt;</c>.</returns>
    public override string ToString() => IsPasskey ? $"passkey:{RpId}:{AccountKeyText.Base64Url(CredentialId!)}" : DeviceFingerprint!;
}

/// <summary>
/// One account key chain entry: what a device key or passkey signs.
/// </summary>
/// <param name="AccountId">The genesis device key's fingerprint.</param>
/// <param name="Seq">0 for genesis, then one more each entry.</param>
/// <param name="Prev">Lowercase hex SHA-256 of the previous entry's envelope; empty at seq 0.</param>
/// <param name="Operation">The operation and its fields.</param>
/// <param name="Signer">Who signs it.</param>
public sealed record AccountKeyEntry(string AccountId, long Seq, string Prev, AccountKeyOperation Operation, AccountKeySigner Signer);
