using System.Security.Cryptography;
using Bam.Encryption;
using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Accounts;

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
internal sealed class AccountChainBuilder
{
    private readonly List<byte[]> _envelopes = new List<byte[]>();

    public AccountChainBuilder(TestDevice genesis, ProcessModes level = ProcessModes.Dev)
    {
        AccountId = genesis.Fingerprint;
        Add(new GenesisOperation(genesis.Key, level), genesis.DeviceKey, genesis.Fingerprint);
    }

    public string AccountId { get; }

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

    public AccountKeyEntry Next(AccountKeyOperation operation, AccountKeySigner signer) => new AccountKeyEntry(AccountId, _envelopes.Count, Chain.NextPrev, operation, signer);

    public static byte[] Envelope(AccountKeyEntry entry, ECDsa signingKey)
    {
        byte[] payload = AccountKeyEntryCodec.Encode(entry).Value ?? throw new InvalidOperationException(AccountKeyEntryCodec.Encode(entry).Error);
        byte[] signature = AccountKeyDerSignature.Canonicalize(signingKey.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        return AccountKeyEnvelopeCodec.Encode(AccountKeyEnvelope.Der(payload, signature)).Value!;
    }

    public static AccountKeyChainVerifier Verifier(AccountKeyChainOptions? options = null) => new AccountKeyChainVerifier(options ?? new AccountKeyChainOptions { ExpectedLevel = ProcessModes.Dev }, new DetachedSignatureVerifier());

    public static string Tag(string label) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(label)));
}
