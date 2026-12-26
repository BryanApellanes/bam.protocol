using Bam.Encryption.DeviceKeys;

namespace Bam.Protocol.Accounts;

/// <summary>A device key that is current, with the seq of the entry that added it.</summary>
/// <param name="Key">The device key, its request key, name and protection.</param>
/// <param name="AddedSeq">The seq of its <c>genesis</c> or <c>add-device</c> entry.</param>
public sealed record AccountDeviceRecord(AccountDeviceKey Key, long AddedSeq);

/// <summary>A current recovery passkey.</summary>
/// <param name="RpTag">The tag of its domain.</param>
/// <param name="CredentialId">Its credential id.</param>
/// <param name="CoseKey">Its public key, as an encoded COSE_Key.</param>
/// <param name="AddedSeq">The seq of its <c>add-recovery</c> entry.</param>
public sealed record AccountRecoveryRecord(string RpTag, byte[] CredentialId, byte[] CoseKey, long AddedSeq);

/// <summary>A linked domain.</summary>
/// <param name="DomainTag">The tag of the domain.</param>
/// <param name="HandleTag">The tag of the person's handle there.</param>
/// <param name="Nonce">The link nonce the domain issued.</param>
/// <param name="LinkedSeq">The seq of the <c>link</c> entry.</param>
public sealed record AccountLinkRecord(string DomainTag, string HandleTag, string Nonce, long LinkedSeq);

/// <summary>Whether a key a fingerprint names is current, removed, or not in the chain at all.</summary>
public enum AccountKeyStatusKind
{
    /// <summary>The chain never listed the key.</summary>
    Unknown = 0,

    /// <summary>The key is current at the head.</summary>
    Current = 1,

    /// <summary>The key was removed; the latest removal state at the head says why.</summary>
    Removed = 2,
}

/// <summary>Which of a device's two keys a fingerprint names.</summary>
public enum AccountKeyRole
{
    /// <summary>Not a key in the chain.</summary>
    None = 0,

    /// <summary>A device key: it signs entries and profiles.</summary>
    Device = 1,

    /// <summary>A request key: it signs request proofs and issues process certificates, never entries (D7).</summary>
    Request = 2,
}

/// <summary>
/// A key's status at the chain's head (socialkeyinfrastructure.io#75, rule 5). For a removed key, the latest removal
/// state decides, so a <c>mark-compromised</c> overrides an earlier <c>retired</c>.
/// </summary>
/// <param name="Kind">Current, removed or unknown.</param>
/// <param name="Role">Device key or request key; <see cref="AccountKeyRole.None"/> when unknown.</param>
/// <param name="AddedSeq">The seq of the entry that listed the key, or -1 when unknown.</param>
/// <param name="Reason">Why it was removed, when removed.</param>
/// <param name="CompromisedSince">For a compromised key, the Unix time in seconds since which it may have been in
/// someone else's hands. Chain entries the key wrote stand until a later entry undoes them; what it signed outside the chain counts only with a trusted domain's <c>BAM-RECEIPT-1</c> timed before that, never by its own date.</param>
/// <param name="RemovedSeq">The seq of the entry that removed it, when removed. A later <c>mark-compromised</c> doesn't
/// change it.</param>
public sealed record AccountKeyStatus(AccountKeyStatusKind Kind, AccountKeyRole Role, long AddedSeq, AccountKeyRemovalReason? Reason, long? CompromisedSince, long? RemovedSeq)
{
    /// <summary>The status of a key the chain never listed.</summary>
    public static AccountKeyStatus Unknown { get; } = new AccountKeyStatus(AccountKeyStatusKind.Unknown, AccountKeyRole.None, -1, null, null, null);
}

/// <summary>
/// What a verified account key chain says at its head: the current device keys, recovery passkeys and linked domains,
/// and the status of every key it ever listed. Built by <see cref="AccountKeyChainVerifier"/> through
/// <see cref="AccountKeyFolder"/>; read-only to everyone else.
/// </summary>
public sealed class AccountKeyState
{
    private readonly Dictionary<string, KeyRecord> _keys = new Dictionary<string, KeyRecord>(StringComparer.Ordinal);
    private readonly Dictionary<string, AccountDeviceRecord> _devices = new Dictionary<string, AccountDeviceRecord>(StringComparer.Ordinal);
    private readonly Dictionary<string, AccountRecoveryRecord> _recoveries = new Dictionary<string, AccountRecoveryRecord>(StringComparer.Ordinal);
    private readonly Dictionary<string, AccountLinkRecord> _links = new Dictionary<string, AccountLinkRecord>(StringComparer.Ordinal);
    private readonly List<string> _hashes = new List<string>();
    private readonly Dictionary<long, AccountDeviceKey> _listed = new Dictionary<long, AccountDeviceKey>();

    internal AccountKeyState(string accountId, ProcessModes level)
    {
        AccountId = accountId;
        Level = level;
    }

    /// <summary>The account id: the genesis device key's fingerprint.</summary>
    public string AccountId { get; }

    /// <summary>The deployment level genesis names. No later entry changes it (bam.protocol#235).</summary>
    public ProcessModes Level { get; }

    /// <summary>The seq of the last entry.</summary>
    public long HeadSeq => _hashes.Count - 1;

    /// <summary>The hash of the last entry's envelope: what the next entry carries as <c>prev</c>.</summary>
    public string HeadHash => _hashes[^1];

    /// <summary>The current device keys, by device key fingerprint.</summary>
    public IReadOnlyDictionary<string, AccountDeviceRecord> Devices => _devices;

    /// <summary>The current recovery passkeys.</summary>
    public IReadOnlyCollection<AccountRecoveryRecord> Recoveries => _recoveries.Values;

    /// <summary>The linked domains, by domain tag.</summary>
    public IReadOnlyDictionary<string, AccountLinkRecord> Links => _links;

    /// <summary>
    /// The status of the key with this fingerprint at the head: a device key or request key that is current, one that
    /// was removed (and why), or a key the chain never listed.
    /// </summary>
    /// <param name="fingerprint">A key's fingerprint (<see cref="Bam.Encryption.DeviceKeys.CanonicalSpki.FingerprintOf"/>).</param>
    /// <returns>Its status; <see cref="AccountKeyStatus.Unknown"/> for a fingerprint the chain never listed.</returns>
    public AccountKeyStatus KeyStatusAt(string fingerprint)
    {
        if (fingerprint is null || !_keys.TryGetValue(fingerprint, out KeyRecord? record))
        {
            return AccountKeyStatus.Unknown;
        }

        return record.Removal is null
            ? new AccountKeyStatus(AccountKeyStatusKind.Current, record.Role, record.AddedSeq, null, null, null)
            : new AccountKeyStatus(AccountKeyStatusKind.Removed, record.Role, record.AddedSeq, record.Removal.Reason, record.Removal.CompromisedSince, record.Removal.RemovedSeq);
    }

    /// <summary>
    /// The device the genesis or add-device entry at <paramref name="seq"/> listed, its device key and request key,
    /// whether that device is still current or was removed since; null when the entry at that seq listed no device or
    /// the chain has no such entry. A process certificate's request key comes from here, the entry its
    /// <c>chainRef</c> names, never from the certificate (spec/content-signature.md; socialkeyinfrastructure.io#77).
    /// Whether the key is still current is <see cref="KeyStatusAt"/>'s question.
    /// </summary>
    /// <param name="seq">The seq of the entry.</param>
    /// <returns>The device that entry listed, or null.</returns>
    public AccountDeviceKey? DeviceListedAt(long seq) => _listed.TryGetValue(seq, out AccountDeviceKey? device) ? device : null;

    /// <summary>The hash of the envelope at a seq, or null when the chain has no such entry.</summary>
    /// <param name="seq">The seq.</param>
    /// <returns>Lowercase hex SHA-256 of that entry's envelope.</returns>
    public string? HashAt(long seq) => seq >= 0 && seq < _hashes.Count ? _hashes[(int)seq] : null;

    /// <summary>
    /// Checks a certificate's <c>chainRef</c> against this chain (socialkeyinfrastructure.io#75, rules 2 and 3): it
    /// names this account, the chain has an entry at its seq with its envelope hash, and that entry is the one that
    /// listed <paramref name="keyFingerprint"/> in <paramref name="role"/>. A device certificate's reference names the
    /// entry that added its device key; a process certificate's names the same entry, which lists the request key
    /// beside the device key. Whether the key is still current is <see cref="KeyStatusAt"/>'s question, not this one's.
    /// </summary>
    /// <param name="reference">The reference, from <c>AccountChainRefCodec.FromCertificate</c> (in bam.protocol).</param>
    /// <param name="keyFingerprint">The fingerprint of the key the certificate speaks for: the device key for a device
    /// certificate, the issuing request key for a process certificate.</param>
    /// <param name="role">Which of the device's keys that is.</param>
    /// <returns>How the reference resolved.</returns>
    public AccountChainRefResolution ResolveChainRef(AccountChainRef reference, string keyFingerprint, AccountKeyRole role)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (!string.Equals(reference.AccountId, AccountId, StringComparison.Ordinal))
        {
            return AccountChainRefResolution.WrongAccount;
        }
        string? hash = HashAt(reference.Seq);
        if (hash is null)
        {
            return AccountChainRefResolution.NoSuchEntry;
        }
        if (!string.Equals(hash, reference.EnvelopeHash, StringComparison.Ordinal))
        {
            return AccountChainRefResolution.HashMismatch;
        }
        AccountKeyStatus status = KeyStatusAt(keyFingerprint);
        return status.Kind != AccountKeyStatusKind.Unknown && status.Role == role && status.AddedSeq == reference.Seq
            ? AccountChainRefResolution.Resolved
            : AccountChainRefResolution.KeyNotListedThere;
    }

    internal bool IsKnownKey(string fingerprint) => _keys.ContainsKey(fingerprint);

    internal AccountKeyRole RoleOf(string fingerprint) => _keys.TryGetValue(fingerprint, out KeyRecord? record) ? record.Role : AccountKeyRole.None;

    /// <summary>The protection of the device a key belongs to, current or removed, or null for a key never listed.</summary>
    internal DeviceKeyProtection? ProtectionOf(string fingerprint) => _keys.TryGetValue(fingerprint, out KeyRecord? record) ? record.Protection : null;

    internal AccountKeyStatus StatusOf(string fingerprint) => KeyStatusAt(fingerprint);

    internal bool HasRecovery(string rpTag, byte[] credentialId) => _recoveries.ContainsKey(RecoveryKey(rpTag, credentialId));

    internal void Recorded(string hash) => _hashes.Add(hash);

    internal void AddDevice(AccountDeviceKey device, long seq)
    {
        _devices[device.DeviceFingerprint] = new AccountDeviceRecord(device, seq);
        _listed[seq] = device;
        _keys[device.DeviceFingerprint] = new KeyRecord(AccountKeyRole.Device, seq, device.DeviceFingerprint, device.Protection);
        _keys[device.RequestFingerprint] = new KeyRecord(AccountKeyRole.Request, seq, device.DeviceFingerprint, device.Protection);
    }

    internal void RemoveDevice(string deviceFingerprint, AccountKeyRemovalReason reason, long? compromisedSince, long seq)
    {
        AccountDeviceRecord device = _devices[deviceFingerprint];
        _devices.Remove(deviceFingerprint);
        Removal removal = new Removal(reason, compromisedSince, seq);
        _keys[deviceFingerprint].Removal = removal;
        _keys[device.Key.RequestFingerprint].Removal = removal;
    }

    internal void MarkCompromised(string deviceFingerprint, long since)
    {
        foreach (KeyRecord record in _keys.Values.Where(record => record.DeviceFingerprint == deviceFingerprint))
        {
            record.Removal = new Removal(AccountKeyRemovalReason.Compromised, since, record.Removal!.RemovedSeq);
        }
    }

    internal void AddRecovery(AccountRecoveryRecord recovery) => _recoveries[RecoveryKey(recovery.RpTag, recovery.CredentialId)] = recovery;

    internal void RemoveRecovery(string rpTag, byte[] credentialId) => _recoveries.Remove(RecoveryKey(rpTag, credentialId));

    internal void Link(AccountLinkRecord link) => _links[link.DomainTag] = link;

    internal void Unlink(string domainTag) => _links.Remove(domainTag);

    private static string RecoveryKey(string rpTag, byte[] credentialId) => rpTag + ":" + AccountKeyText.Base64Url(credentialId);

    private sealed record Removal(AccountKeyRemovalReason Reason, long? CompromisedSince, long RemovedSeq);

    private sealed class KeyRecord
    {
        public KeyRecord(AccountKeyRole role, long addedSeq, string deviceFingerprint, DeviceKeyProtection protection)
        {
            Role = role;
            AddedSeq = addedSeq;
            DeviceFingerprint = deviceFingerprint;
            Protection = protection;
        }

        public DeviceKeyProtection Protection { get; }

        public AccountKeyRole Role { get; }

        public long AddedSeq { get; }

        public string DeviceFingerprint { get; }

        public Removal? Removal { get; set; }
    }
}
