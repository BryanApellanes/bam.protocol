using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Bam.Encryption;
using Bam.Encryption.Cose;
using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Accounts;
using Org.BouncyCastle.Security;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// A device in the tests: a P-256 device key and request key, made fresh each time. Every live test device's keys are
/// findable by fingerprint (<see cref="PrivateKeyOf"/>), so <see cref="AccountChainBuilder"/> can sign the consent of an
/// entry that lists them (bam.protocol#374) without each test doing it.
/// </summary>
internal sealed class TestDevice : IDisposable
{
    private static readonly ConcurrentDictionary<string, ECDsa> Live = new ConcurrentDictionary<string, ECDsa>(StringComparer.Ordinal);

    public TestDevice(string name, DeviceKeyProtection protection = DeviceKeyProtection.Hardware)
    {
        DeviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        RequestKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Key = new AccountDeviceKey(Canonical(DeviceKey), Canonical(RequestKey), name, protection);
        Live[Key.DeviceFingerprint] = DeviceKey;
        Live[Key.RequestFingerprint] = RequestKey;
    }

    /// <summary>The private key of a live test device's device or request key, by its fingerprint; null for any other.</summary>
    public static ECDsa? PrivateKeyOf(string fingerprint) => Live.TryGetValue(fingerprint, out ECDsa? key) ? key : null;

    /// <summary>This device's consent to join <paramref name="chainId"/> at <paramref name="level"/>, as it lists itself.</summary>
    public AddedKeyConsent Consent(string chainId, ProcessModes level = ProcessModes.Dev, string? nonce = null) => AccountChainBuilder.ConsentFor(Key, chainId, level, nonce)!;

    public ECDsa DeviceKey { get; }

    public ECDsa RequestKey { get; }

    public AccountDeviceKey Key { get; }

    public string Fingerprint => Key.DeviceFingerprint;

    public string RequestFingerprint => Key.RequestFingerprint;

    public void Dispose()
    {
        Live.TryRemove(Key.DeviceFingerprint, out ECDsa? _);
        Live.TryRemove(Key.RequestFingerprint, out ECDsa? _);
        DeviceKey.Dispose();
        RequestKey.Dispose();
    }

    private static byte[] Canonical(ECDsa key) => CanonicalSpki.Canonicalize(key.ExportSubjectPublicKeyInfo()).Value!;
}

/// <summary>
/// Builds account key chains for the tests: each entry encoded, signed with DER ECDSA and enveloped, with seq and prev
/// filled in from the chain so far unless a test overrides them.
/// </summary>
/// <summary>
/// A recovery passkey for tests (bam.protocol#251): an ES256 key, a credential id and the salt of its recovery tag. It
/// writes WebAuthn envelopes the way a browser and the app would, and can be told to get one part wrong.
/// </summary>
internal sealed class TestRecoveryPasskey : IDisposable
{
    public TestRecoveryPasskey(string rpId = "whoiam.is", string origin = "https://dev.whoiam.is", byte[]? credentialId = null, byte[]? salt = null)
    {
        Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        RpId = rpId;
        Origin = origin;
        CredentialId = credentialId ?? RandomNumberGenerator.GetBytes(16);
        Salt = salt ?? RandomNumberGenerator.GetBytes(16);
        RpTag = Convert.ToHexStringLower(HMACSHA256.HashData(Salt, Encoding.ASCII.GetBytes(rpId)));
        EccPublicKey publicKey = new EccPublicKey(PublicKeyFactory.CreateKey(Key.ExportSubjectPublicKeyInfo()));
        CoseKey = CborWriter.Encode(Bam.Encryption.Cose.CoseKey.FromEcc(publicKey, CoseAlgorithm.ES256).ToCbor());
    }

    public ECDsa Key { get; }

    public string RpId { get; }

    public string Origin { get; }

    public byte[] CredentialId { get; }

    public byte[] Salt { get; }

    public string RpTag { get; }

    public byte[] CoseKey { get; }

    public AccountKeySigner Signer => AccountKeySigner.Passkey(RpId, CredentialId);

    public AddRecoveryOperation AddRecovery() => new AddRecoveryOperation(RpTag, CredentialId, CoseKey);

    public RemoveRecoveryOperation RemoveRecovery() => new RemoveRecoveryOperation(RpTag, CredentialId);

    /// <summary>A WebAuthn envelope for the entry: UP and UV set, the payload's challenge, and a low-S signature.</summary>
    public byte[] Envelope(AccountKeyEntry entry, string? origin = null, byte flags = 0x05, byte[]? afterHeader = null)
    {
        byte[] payload = AccountKeyEntryCodec.Encode(entry).Value ?? throw new InvalidOperationException(AccountKeyEntryCodec.Encode(entry).Error);
        byte[] clientData = Encoding.UTF8.GetBytes("{\"type\":\"webauthn.get\",\"challenge\":\"" + TaggedPayload.ChallengeFor(payload) + "\",\"origin\":\"" + (origin ?? Origin) + "\",\"crossOrigin\":false}");
        byte[] authenticatorData = SHA256.HashData(Encoding.ASCII.GetBytes(RpId)).Concat(new byte[] { flags, 0, 0, 0, 0 }).Concat(afterHeader ?? Array.Empty<byte>()).ToArray();
        byte[] signed = authenticatorData.Concat(SHA256.HashData(clientData)).ToArray();
        byte[] signature = AccountKeyDerSignature.Canonicalize(Key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        return AccountKeyEnvelopeCodec.Encode(AccountKeyEnvelope.WebAuthn(payload, authenticatorData, clientData, signature, RpId, Salt)).Value!;
    }

    public void Dispose() => Key.Dispose();
}

internal sealed class AccountChainBuilder
{
    private readonly List<byte[]> _envelopes = new List<byte[]>();

    public AccountChainBuilder(TestDevice genesis, ProcessModes level = ProcessModes.Dev)
    {
        AccountId = genesis.Fingerprint;
        Level = level;
        Add(new GenesisOperation(genesis.Key, level, null), genesis.DeviceKey, genesis.Fingerprint);
    }

    private AccountChainBuilder(string accountId, ProcessModes level, IEnumerable<byte[]> envelopes)
    {
        AccountId = accountId;
        Level = level;
        _envelopes.AddRange(envelopes);
    }

    public string AccountId { get; }

    /// <summary>The level genesis names; the level the consent of every later entry names.</summary>
    public ProcessModes Level { get; }

    /// <summary>A new builder holding this chain's first <paramref name="length"/> envelopes, to write another branch from there.</summary>
    public AccountChainBuilder Fork(int length) => new AccountChainBuilder(AccountId, Level, _envelopes.Take(length));

    public AccountKeyChain Chain => new AccountKeyChain(_envelopes);

    public IReadOnlyList<byte[]> Envelopes => _envelopes;

    /// <summary>Appends an entry signed by <paramref name="signer"/>. An entry that lists a device without consent gets
    /// one signed by the listed keys (when they belong to a live <see cref="TestDevice"/>), unless <paramref name="consent"/>
    /// is false.</summary>
    public AccountChainBuilder Add(AccountKeyOperation operation, TestDevice signer, long? seq = null, string? prev = null, string? account = null, bool consent = true) => Add(operation, signer.DeviceKey, signer.Fingerprint, seq, prev, account, consent);

    public AccountChainBuilder Add(AccountKeyOperation operation, ECDsa signingKey, string signerFingerprint, long? seq = null, string? prev = null, string? account = null, bool consent = true)
    {
        string accountId = account ?? AccountId;
        AccountKeyOperation consented = consent ? Consented(operation, accountId, operation is GenesisOperation genesis ? genesis.Level : Level) : operation;
        AccountKeyEntry entry = new AccountKeyEntry(accountId, seq ?? _envelopes.Count, prev ?? Chain.NextPrev, consented, AccountKeySigner.Device(signerFingerprint));
        _envelopes.Add(Envelope(entry, signingKey));
        return this;
    }

    /// <summary>
    /// The operation with the listed keys' consent filled in, when it lists a device, carries no consent, and both listed
    /// keys belong to live test devices; otherwise the operation as it was.
    /// </summary>
    public static AccountKeyOperation Consented(AccountKeyOperation operation, string chainId, ProcessModes level) => operation switch
    {
        GenesisOperation { Consent: null } genesis when ConsentFor(genesis.Device, chainId, level) is AddedKeyConsent made => genesis with { Consent = made },
        AddDeviceOperation { Consent: null } add when ConsentFor(add.Device, chainId, level) is AddedKeyConsent made => add with { Consent = made },
        ResetDevicesOperation { Consent: null } reset when ConsentFor(reset.Device, chainId, level) is AddedKeyConsent made => reset with { Consent = made },
        _ => operation,
    };

    /// <summary>The consent the listed keys sign for <paramref name="chainId"/> at <paramref name="level"/>, or null when
    /// either key isn't a live test device's or a value is out of its form.</summary>
    public static AddedKeyConsent? ConsentFor(AccountDeviceKey listed, string chainId, ProcessModes level, string? nonce = null)
    {
        ECDsa? deviceKey = TestDevice.PrivateKeyOf(listed.DeviceFingerprint);
        ECDsa? requestKey = TestDevice.PrivateKeyOf(listed.RequestFingerprint);
        string chosen = nonce ?? AddedKeyConsent.NewNonce();
        AccountKeyCodecResult<byte[]> payload = AddedKeyConsent.Payload(level, chainId, listed, chosen);
        if (deviceKey is null || requestKey is null || !payload.Succeeded)
        {
            return null;
        }

        return new AddedKeyConsent(chosen, SignLowS(deviceKey, payload.Value!), SignLowS(requestKey, payload.Value!));
    }

    /// <summary>A low-S strict DER ECDSA P-256 signature over SHA-256 of <paramref name="data"/>.</summary>
    public static byte[] SignLowS(ECDsa key, byte[] data) => AccountKeyDerSignature.Canonicalize(key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

    public AccountChainBuilder AddEnvelope(byte[] envelope)
    {
        _envelopes.Add(envelope);
        return this;
    }

    public AccountChainBuilder AddPasskey(AccountKeyOperation operation, TestRecoveryPasskey passkey, string? origin = null, byte flags = 0x05, byte[]? afterHeader = null, bool consent = true)
    {
        _envelopes.Add(passkey.Envelope(Next(operation, passkey.Signer, consent), origin, flags, afterHeader));
        return this;
    }

    /// <summary>The next entry, with the listed keys' consent filled in as <see cref="Add(AccountKeyOperation, TestDevice, long?, string?, string?, bool)"/> does, unless <paramref name="consent"/> is false.</summary>
    public AccountKeyEntry Next(AccountKeyOperation operation, AccountKeySigner signer, bool consent = true)
        => new AccountKeyEntry(AccountId, _envelopes.Count, Chain.NextPrev, consent ? Consented(operation, AccountId, Level) : operation, signer);

    public static byte[] Envelope(AccountKeyEntry entry, ECDsa signingKey)
    {
        byte[] payload = AccountKeyEntryCodec.Encode(entry).Value ?? throw new InvalidOperationException(AccountKeyEntryCodec.Encode(entry).Error);
        byte[] signature = AccountKeyDerSignature.Canonicalize(signingKey.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        return AccountKeyEnvelopeCodec.Encode(AccountKeyEnvelope.Der(payload, signature)).Value!;
    }

    public static AccountKeyChainVerifier Verifier(AccountKeyChainOptions? options = null) => new AccountKeyChainVerifier(options ?? new AccountKeyChainOptions { ExpectedLevel = ProcessModes.Dev }, new DetachedSignatureVerifier());

    public static AccountKeyChainVerifier PasskeyVerifier(params TestRecoveryPasskey[] passkeys)
        => new AccountKeyChainVerifier(new AccountKeyChainOptions { ExpectedLevel = ProcessModes.Dev }, new DetachedSignatureVerifier(),
            RelyingPartyPolicy.For(ProcessModes.Dev, passkeys.GroupBy(passkey => passkey.RpId).Select(group => new RelyingPartyEntry(group.Key, group.Select(passkey => passkey.Origin).Distinct().ToArray()))));

    public static string Tag(string label) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(label)));
}
