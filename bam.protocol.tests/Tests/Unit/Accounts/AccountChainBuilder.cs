using System.Security.Cryptography;
using System.Text;
using Bam.Encryption;
using Bam.Encryption.Cose;
using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Accounts;
using Org.BouncyCastle.Security;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// A device in the tests: a P-256 device key and request key, made fresh each time.
/// </summary>
internal sealed class TestDevice : IDisposable
{
    public TestDevice(string name, DeviceKeyProtection protection = DeviceKeyProtection.Hardware)
    {
        DeviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        RequestKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Key = new AccountDeviceKey(Canonical(DeviceKey), Canonical(RequestKey), name, protection);
    }

    public ECDsa DeviceKey { get; }

    public ECDsa RequestKey { get; }

    public AccountDeviceKey Key { get; }

    public string Fingerprint => Key.DeviceFingerprint;

    public string RequestFingerprint => Key.RequestFingerprint;

    public void Dispose()
    {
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
        Add(new GenesisOperation(genesis.Key, level), genesis.DeviceKey, genesis.Fingerprint);
    }

    private AccountChainBuilder(string accountId, IEnumerable<byte[]> envelopes)
    {
        AccountId = accountId;
        _envelopes.AddRange(envelopes);
    }

    public string AccountId { get; }

    /// <summary>A new builder holding this chain's first <paramref name="length"/> envelopes, to write another branch from there.</summary>
    public AccountChainBuilder Fork(int length) => new AccountChainBuilder(AccountId, _envelopes.Take(length));

    public AccountKeyChain Chain => new AccountKeyChain(_envelopes);

    public IReadOnlyList<byte[]> Envelopes => _envelopes;

    public AccountChainBuilder Add(AccountKeyOperation operation, TestDevice signer, long? seq = null, string? prev = null, string? account = null) => Add(operation, signer.DeviceKey, signer.Fingerprint, seq, prev, account);

    public AccountChainBuilder Add(AccountKeyOperation operation, ECDsa signingKey, string signerFingerprint, long? seq = null, string? prev = null, string? account = null)
    {
        AccountKeyEntry entry = new AccountKeyEntry(account ?? AccountId, seq ?? _envelopes.Count, prev ?? Chain.NextPrev, operation, AccountKeySigner.Device(signerFingerprint));
        _envelopes.Add(Envelope(entry, signingKey));
        return this;
    }

    public AccountChainBuilder AddEnvelope(byte[] envelope)
    {
        _envelopes.Add(envelope);
        return this;
    }

    public AccountChainBuilder AddPasskey(AccountKeyOperation operation, TestRecoveryPasskey passkey, string? origin = null, byte flags = 0x05, byte[]? afterHeader = null)
    {
        _envelopes.Add(passkey.Envelope(Next(operation, passkey.Signer), origin, flags, afterHeader));
        return this;
    }

    public AccountKeyEntry Next(AccountKeyOperation operation, AccountKeySigner signer) => new AccountKeyEntry(AccountId, _envelopes.Count, Chain.NextPrev, operation, signer);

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
