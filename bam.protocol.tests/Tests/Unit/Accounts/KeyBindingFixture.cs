using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Bam.Encryption;
using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Accounts;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// A stand-in possession proof for the binding log tests: the proof is SHA-256 over the statement and the key's blob.
/// The real SSHSIG adapter (<c>SshPossessionProof</c>) comes with bam.ssh#34; the log only sees
/// <see cref="IPossessionProofVerifier"/>.
/// </summary>
internal sealed class FakeSshProof : IPossessionProofVerifier
{
    public KeyBindingKind Kind => KeyBindingKind.Ssh;

    public static byte[] Sign(byte[] publicKey, string statement) => SHA256.HashData(Encoding.UTF8.GetBytes(statement).Concat(publicKey).ToArray());

    public bool Verify(byte[] publicKey, string statement, byte[] proof) => proof.AsSpan().SequenceEqual(Sign(publicKey, statement));
}

/// <summary>
/// One account for the binding log tests: a laptop's genesis, then a phone and a tablet (Hardware) and a bot (Software)
/// added by the laptop. It writes signed bind, re-sign and unbind entries the way the app would.
/// </summary>
internal sealed class KeyBindingFamily : IDisposable
{
    private int _nonce;

    public KeyBindingFamily(ProcessModes level = ProcessModes.Dev)
    {
        Level = level;
        Laptop = new TestDevice("laptop");
        Phone = new TestDevice("phone");
        Tablet = new TestDevice("tablet");
        Bot = new TestDevice("bot", DeviceKeyProtection.Software);
        Chain = new AccountChainBuilder(Laptop, level)
            .Add(new AddDeviceOperation(Phone.Key, null), Laptop)
            .Add(new AddDeviceOperation(Tablet.Key, null), Laptop)
            .Add(new AddDeviceOperation(Bot.Key, null), Laptop);
    }

    public ProcessModes Level { get; }

    public TestDevice Laptop { get; }

    public TestDevice Phone { get; }

    public TestDevice Tablet { get; }

    public TestDevice Bot { get; }

    public AccountChainBuilder Chain { get; }

    public string AccountId => Chain.AccountId;

    public static byte[] SshKey(string name) => SHA256.HashData(Encoding.UTF8.GetBytes("ssh-ed25519 " + name));

    public KeyBindingLog Log(KeyBindingLimits? limits = null, IUnbindReceiptKeys? receiptKeys = null)
        => new KeyBindingLog(new DetachedSignatureVerifier(), new PossessionProofVerifiers(new FakeSshProof()), limits, receiptKeys);

    public AccountKeyState State() => State(Chain);

    public AccountKeyState State(AccountChainBuilder chain)
    {
        AccountKeyVerification verification = AccountChainBuilder.Verifier(new AccountKeyChainOptions { ExpectedLevel = Level }).Verify(chain.Chain);
        return verification is AccountKeyVerification.Verified verified ? verified.State : throw new InvalidOperationException("The test chain doesn't verify.");
    }

    public void Retire(TestDevice device) => Chain.Add(new RemoveDeviceOperation(device.Fingerprint, AccountKeyRemovalReason.Retired, null), Laptop);

    public void Compromise(TestDevice device) => Chain.Add(new RemoveDeviceOperation(device.Fingerprint, AccountKeyRemovalReason.Compromised, 1764633600), Laptop);

    public void MarkCompromised(TestDevice device) => Chain.Add(new MarkCompromisedOperation(device.Fingerprint, 1764633600), Laptop);

    public string NextNonce() => "nonce-" + (++_nonce).ToString("D12", System.Globalization.CultureInfo.InvariantCulture);

    public KeyBindingEntry BindEntry(TestDevice device, byte[] key, IReadOnlyList<string>? acknowledges = null, string? nonce = null, string? proofDevice = null)
    {
        string fingerprint = KeyBindingEntry.FingerprintOf(key);
        string entryNonce = nonce ?? NextNonce();
        string statement = KeyBindingEntry.PossessionStatement(KeyBindingKind.Ssh, Level, AccountId, fingerprint, proofDevice ?? device.Fingerprint, entryNonce);
        return new KeyBindingEntry(AccountId, Level, KeyBindingOp.Bind, KeyBindingKind.Ssh, key, fingerprint, "work laptop", device.Fingerprint, device.Key.DeviceSpki,
            FakeSshProof.Sign(key, statement), entryNonce, null, Sorted(acknowledges));
    }

    public byte[] Bind(TestDevice device, byte[] key, IReadOnlyList<string>? acknowledges = null, string? nonce = null) => Sign(BindEntry(device, key, acknowledges, nonce), device);

    public byte[] Resign(TestDevice device, byte[] target, IReadOnlyList<string>? acknowledges = null)
    {
        KeyBindingEntry old = Open(target).Entry;
        KeyBindingEntry resigned = old with
        {
            Device = device.Fingerprint,
            DeviceKey = device.Key.DeviceSpki,
            Nonce = NextNonce(),
            Replaces = Open(target).Hash,
            Acknowledges = acknowledges is null ? old.Acknowledges : Sorted(acknowledges),
        };
        return Sign(resigned, device);
    }

    public byte[] Unbind(TestDevice device, byte[] key)
    {
        string fingerprint = KeyBindingEntry.FingerprintOf(key);
        KeyBindingEntry entry = new KeyBindingEntry(AccountId, Level, KeyBindingOp.Unbind, KeyBindingKind.Ssh, Array.Empty<byte>(), fingerprint, string.Empty, device.Fingerprint,
            device.Key.DeviceSpki, Array.Empty<byte>(), NextNonce(), null, Array.Empty<string>());
        return Sign(entry, device);
    }

    public static byte[] Sign(KeyBindingEntry entry, TestDevice device)
    {
        AccountKeyCodecResult<byte[]> payload = KeyBindingEntryCodec.Encode(entry);
        byte[] bytes = payload.Value ?? throw new InvalidOperationException(payload.Error);
        byte[] signature = AccountKeyDerSignature.Canonicalize(device.DeviceKey.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        return AccountKeyEnvelopeCodec.Encode(AccountKeyEnvelope.Der(bytes, signature)).Value!;
    }

    public static SignedKeyBindingEntry Open(byte[] envelope) => KeyBindingEntryCodec.Open(envelope, new DetachedSignatureVerifier()).Value!;

    public static string Hash(byte[] envelope) => Open(envelope).Hash;

    /// <summary>The same envelope with its signature's S replaced by n - S: it still verifies, but isn't the one DER form.</summary>
    public static byte[] HighS(byte[] envelope)
    {
        AccountKeyEnvelope decoded = AccountKeyEnvelopeCodec.Decode(envelope).Value!;
        byte[] der = decoded.Signature;
        int rLength = der[3];
        int sStart = 4 + rLength + 2;
        BigInteger order = BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
        BigInteger s = new BigInteger(der.AsSpan(sStart, der[sStart - 1]), isUnsigned: true, isBigEndian: true);
        byte[] high = (order - s).ToByteArray(isUnsigned: true, isBigEndian: true);
        if ((high[0] & 0x80) != 0)
        {
            high = new byte[] { 0x00 }.Concat(high).ToArray();
        }

        byte[] r = der.AsSpan(2, 2 + rLength).ToArray();
        byte[] body = r.Concat(new byte[] { 0x02, (byte)high.Length }).Concat(high).ToArray();
        byte[] signature = new byte[] { 0x30, (byte)body.Length }.Concat(body).ToArray();
        return AccountKeyEnvelopeCodec.Encode(AccountKeyEnvelope.Der(decoded.Payload, signature)).Value!;
    }

    public void Dispose()
    {
        Laptop.Dispose();
        Phone.Dispose();
        Tablet.Dispose();
        Bot.Dispose();
    }

    private static IReadOnlyList<string> Sorted(IReadOnlyList<string>? hashes) => (hashes ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).OrderBy(hash => hash, StringComparer.Ordinal).ToArray();
}

/// <summary>A publisher's host key for receipts, with a fixed list of trusted keys per publisher.</summary>
internal sealed class TestPublisher : IUnbindReceiptKeys, IDisposable
{
    private readonly List<byte[]> _trusted = new List<byte[]>();

    public TestPublisher(string host = "dev.whoiam.is")
    {
        Host = host;
        Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _trusted.Add(Spki(Key));
    }

    public string Host { get; }

    public ECDsa Key { get; private set; }

    /// <summary>Rotates the host key: the new key is trusted alongside the old, as <c>next</c> becomes <c>current</c>.</summary>
    public void Rotate(bool forgetOld)
    {
        if (forgetOld)
        {
            _trusted.Clear();
        }

        Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _trusted.Add(Spki(Key));
    }

    public UnbindReceipt Receipt(KeyBindingFamily family, byte[] unbind, ECDsa? signWith = null)
    {
        ECDsa key = signWith ?? Key;
        UnbindReceipt unsigned = new UnbindReceipt(family.AccountId, family.Level, KeyBindingFamily.Hash(unbind), Host, Convert.ToHexStringLower(SHA256.HashData(Spki(key))), family.Chain.Chain.NextPrev, Array.Empty<byte>());
        byte[] payload = unsigned.Payload().Value!;
        return unsigned with { Signature = AccountKeyDerSignature.Canonicalize(key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) };
    }

    public IReadOnlyList<byte[]> KeysFor(string publisher) => publisher == Host ? _trusted : Array.Empty<byte[]>();

    public void Dispose() => Key.Dispose();

    private static byte[] Spki(ECDsa key) => CanonicalSpki.Canonicalize(key.ExportSubjectPublicKeyInfo()).Value!;
}
