using System.Formats.Asn1;
using System.Numerics;
using System.Text;
using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// Added keys consent to join (bam.protocol#374, BAM-ACCOUNT-JOIN-1): <c>genesis</c>, <c>add-device</c> and
/// <c>reset-devices</c> carry a consent signed by both keys they list, and the verifier refuses an entry without it as
/// <see cref="AccountKeyRefusal.AddedKeyDidNotConsent"/>.
/// </summary>
[UnitTestMenu("AddedKeyConsent Should", Selector = "akjoin")]
public class AddedKeyConsentShould : UnitTestMenuContainer
{
    private static readonly BigInteger Order = BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);

    private static readonly string[] Ops = { "genesis", "add-device", "reset-devices" };

    private static readonly string[] Refusals = { "no consent", "the device key's signature only", "the request key's signature only", "another chain id", "another level", "another device key", "another request key", "another protection", "another nonce",
        "a device signature by another key", "a request signature by another key", "a device signature over another payload", "a request signature over another payload" };

    [UnitTest]
    public void RefuseAnEntryWhoseListedKeysDidNotBothConsent()
    {
        When.A<AddedKeyConsentShould>("verifies genesis, add-device and reset-devices with a consent that is missing, half signed or signed for something else",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone", DeviceKeyProtection.StrongBox);
                using TestDevice stranger = new TestDevice("Stranger");
                List<string> wrong = new List<string>();
                int checkedCases = 0;
                foreach (string op in Ops)
                {
                    foreach (string variant in Refusals)
                    {
                        string result = Verify(op, variant, laptop, phone, stranger);
                        checkedCases++;
                        string expectedSeq = op == "genesis" ? "0" : op == "add-device" ? "1" : "2";
                        if (result != "AddedKeyDidNotConsent@" + expectedSeq)
                        {
                            wrong.Add($"{op} with {variant}: {result}");
                        }
                    }
                }

                return new RefusalOutcome(checkedCases, wrong.ToArray());
            })
            .TheTest
            .ShouldPass<RefusalOutcome>((because, outcome) =>
            {
                because.ItsTrue($"every case ran ({outcome.Cases})", outcome.Cases == Ops.Length * Refusals.Length);
                because.ItsTrue($"each is refused as AddedKeyDidNotConsent at its own seq ({string.Join(" | ", outcome.Wrong)})", outcome.Wrong.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AcceptAValidConsent()
    {
        When.A<AddedKeyConsentShould>("verifies each op with both listed keys' consent, at dev and at test",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone", DeviceKeyProtection.StrongBox);
                using TestDevice stranger = new TestDevice("Stranger");
                AccountChainBuilder atTest = new AccountChainBuilder(laptop, ProcessModes.Test).Add(new AddDeviceOperation(phone.Key, phone.Consent(laptop.Fingerprint, ProcessModes.Test)), laptop);
                AccountKeyVerification verifiedAtTest = new AccountKeyChainVerifier(new AccountKeyChainOptions { ExpectedLevel = ProcessModes.Test }, new Bam.Encryption.DetachedSignatureVerifier()).Verify(atTest.Chain);
                return new AcceptOutcome(
                    Verify("genesis", "valid", laptop, phone, stranger),
                    Verify("add-device", "valid", laptop, phone, stranger),
                    Verify("reset-devices", "valid", laptop, phone, stranger),
                    Describe(verifiedAtTest),
                    Describe(AccountChainBuilder.Verifier().Verify(atTest.Chain)));
            })
            .TheTest
            .ShouldPass<AcceptOutcome>((because, outcome) =>
            {
                because.ItsTrue($"genesis with its key's consent verifies ({outcome.Genesis})", outcome.Genesis == "Verified");
                because.ItsTrue($"add-device with its keys' consent verifies ({outcome.AddDevice})", outcome.AddDevice == "Verified");
                because.ItsTrue($"reset-devices with its keys' consent passes the consent check and meets part C's refusal ({outcome.ResetDevices})", outcome.ResetDevices == "NotYetSupported@2");
                because.ItsTrue($"a test chain whose consents name test verifies at test ({outcome.TestChain})", outcome.TestChain == "Verified");
                because.ItsTrue($"and is refused at dev for its level, before its consent ({outcome.TestChainAtDev})", outcome.TestChainAtDev == "WrongLevel@0");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ListANonHumanJoinerAsSoftwareOnlyWhenItsConsentSaysSo()
    {
        When.A<AddedKeyConsentShould>("adds an agent whose consent and entry both say software, and one whose entry claims hardware over a software consent",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice agent = new TestDevice("Agent", DeviceKeyProtection.Software);
                AddedKeyConsent softwareConsent = agent.Consent(laptop.Fingerprint);
                string asSoftware = Describe(AccountChainBuilder.Verifier().Verify(new AccountChainBuilder(laptop).Add(new AddDeviceOperation(agent.Key, softwareConsent), laptop).Chain));
                string claimingHardware = Describe(AccountChainBuilder.Verifier().Verify(new AccountChainBuilder(laptop)
                    .Add(new AddDeviceOperation(agent.Key with { Protection = DeviceKeyProtection.Hardware }, softwareConsent), laptop).Chain));
                return new SoftwareJoinerOutcome(asSoftware, claimingHardware);
            })
            .TheTest
            .ShouldPass<SoftwareJoinerOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a joiner whose consent and entry both say software verifies ({outcome.AsSoftware})", outcome.AsSoftware == "Verified");
                because.ItsTrue($"an entry listing hardware over a software consent is refused ({outcome.ClaimingHardware})", outcome.ClaimingHardware == "AddedKeyDidNotConsent@1");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAConsentSignatureOutOfItsOneForm()
    {
        When.A<AddedKeyConsentShould>("verifies an add-device whose consent carries the high-S twin of each valid signature",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone");
                AddedKeyConsent valid = phone.Consent(laptop.Fingerprint);
                string deviceTwin = Describe(AccountChainBuilder.Verifier().Verify(new AccountChainBuilder(laptop).Add(new AddDeviceOperation(phone.Key, valid with { DeviceSignature = HighS(valid.DeviceSignature) }), laptop).Chain));
                string requestTwin = Describe(AccountChainBuilder.Verifier().Verify(new AccountChainBuilder(laptop).Add(new AddDeviceOperation(phone.Key, valid with { RequestSignature = HighS(valid.RequestSignature) }), laptop).Chain));
                AccountKeyCodecResult<AddedKeyConsent> canonicalized = AddedKeyConsent.FromSignatures(valid.Nonce, HighS(valid.DeviceSignature), HighS(valid.RequestSignature));
                bool fromSignaturesCanonicalizes = canonicalized.Succeeded && canonicalized.Value!.DeviceSignature.AsSpan().SequenceEqual(valid.DeviceSignature)
                    && canonicalized.Value.RequestSignature.AsSpan().SequenceEqual(valid.RequestSignature);
                bool refusesGarbage = !AddedKeyConsent.FromSignatures(valid.Nonce, new byte[] { 0x30, 0x00 }, valid.RequestSignature).Succeeded;
                return new FormOutcome(deviceTwin, requestTwin, fromSignaturesCanonicalizes, refusesGarbage);
            })
            .TheTest
            .ShouldPass<FormOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a high-S device signature is refused as non-canonical ({outcome.DeviceTwin})", outcome.DeviceTwin == "NonCanonicalSignature@1");
                because.ItsTrue($"and so is a high-S request signature ({outcome.RequestTwin})", outcome.RequestTwin == "NonCanonicalSignature@1");
                because.ItsTrue("FromSignatures puts both signatures in their one form", outcome.FromSignaturesCanonicalizes);
                because.ItsTrue("and refuses a signature that isn't strict DER", outcome.RefusesGarbage);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void CheckConsentBeforeWhoSignedTheEntry()
    {
        When.A<AddedKeyConsentShould>("verifies passkey-signed add-device and reset-devices with and without consent",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice tablet = new TestDevice("Tablet");
                using TestRecoveryPasskey passkey = new TestRecoveryPasskey();
                AccountKeyChainVerifier verifier = AccountChainBuilder.PasskeyVerifier(passkey);
                string Passkeyed(AccountKeyOperation operation, bool consent)
                    => Describe(verifier.Verify(new AccountChainBuilder(laptop).Add(passkey.AddRecovery(), laptop).AddPasskey(operation, passkey, consent: consent).Chain));
                return new SignerOrderOutcome(
                    Passkeyed(new AddDeviceOperation(tablet.Key, null), false),
                    Passkeyed(new AddDeviceOperation(tablet.Key, null), true),
                    Passkeyed(new ResetDevicesOperation(tablet.Key, 1, null), false),
                    Passkeyed(new ResetDevicesOperation(tablet.Key, 1, null), true));
            })
            .TheTest
            .ShouldPass<SignerOrderOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a passkey-signed add-device without consent is refused for it ({outcome.AddWithout})", outcome.AddWithout == "AddedKeyDidNotConsent@2");
                because.ItsTrue($"with consent it meets the delayed-entry refusal ({outcome.AddWith})", outcome.AddWith == "NotYetSupported@2");
                because.ItsTrue($"so does reset-devices without consent ({outcome.ResetWithout})", outcome.ResetWithout == "AddedKeyDidNotConsent@2");
                because.ItsTrue($"and with it ({outcome.ResetWith})", outcome.ResetWith == "NotYetSupported@2");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void WriteTheConsentAsThreeLinesAndThePayloadInItsOneSpelling()
    {
        When.A<AddedKeyConsentShould>("encodes entries with and without consent, and builds a payload",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone", DeviceKeyProtection.StrongBox);
                AddedKeyConsent consent = phone.Consent(laptop.Fingerprint);
                AccountKeySigner signer = AccountKeySigner.Device(laptop.Fingerprint);
                string prev = new string('a', 64);
                string withConsent = Encoding.UTF8.GetString(AccountKeyEntryCodec.Encode(new AccountKeyEntry(laptop.Fingerprint, 1, prev, new AddDeviceOperation(phone.Key, consent), signer)).Value!);
                string without = Encoding.UTF8.GetString(AccountKeyEntryCodec.Encode(new AccountKeyEntry(laptop.Fingerprint, 1, prev, new AddDeviceOperation(phone.Key, null), signer)).Value!);
                string expectedLines = "\nprotection:strongbox\nnonce:" + consent.Nonce + "\ndevicesig:" + Base64Url(consent.DeviceSignature) + "\nrequestsig:" + Base64Url(consent.RequestSignature) + "\nsigner:";
                AccountKeyCodecResult<AccountKeyEntry> decoded = AccountKeyEntryCodec.Decode(Encoding.UTF8.GetBytes(withConsent));
                AddedKeyConsent? read = (decoded.Value?.Operation as AddDeviceOperation)?.Consent;
                AccountKeyCodecResult<AccountKeyEntry> decodedWithout = AccountKeyEntryCodec.Decode(Encoding.UTF8.GetBytes(without));
                AccountKeyCodecResult<AccountKeyEntry> halfDecoded = AccountKeyEntryCodec.Decode(Encoding.UTF8.GetBytes(withConsent.Replace("\nrequestsig:" + Base64Url(consent.RequestSignature) + "\n", "\nrequestsig:\n", StringComparison.Ordinal)));

                string? shortNonce = AccountKeyEntryCodec.Encode(new AccountKeyEntry(laptop.Fingerprint, 1, prev, new AddDeviceOperation(phone.Key, consent with { Nonce = "short" }), signer)).Error;
                string? longSignature = AccountKeyEntryCodec.Encode(new AccountKeyEntry(laptop.Fingerprint, 1, prev, new AddDeviceOperation(phone.Key, consent with { DeviceSignature = new byte[73] }), signer)).Error;
                bool paddedSignatureRefused = !AccountKeyEntryCodec.Decode(Encoding.UTF8.GetBytes(withConsent.Replace("\ndevicesig:" + Base64Url(consent.DeviceSignature), "\ndevicesig:" + Convert.ToBase64String(consent.DeviceSignature), StringComparison.Ordinal))).Succeeded;
                bool missingLinesRefused = !AccountKeyEntryCodec.Decode(Encoding.UTF8.GetBytes(without.Replace("\nnonce:\ndevicesig:\nrequestsig:\n", "\n", StringComparison.Ordinal))).Succeeded;
                bool linesOutOfOrderRefused = !AccountKeyEntryCodec.Decode(Encoding.UTF8.GetBytes(without.Replace("\nnonce:\ndevicesig:\nrequestsig:\n", "\ndevicesig:\nnonce:\nrequestsig:\n", StringComparison.Ordinal))).Succeeded;

                const string nonce = "AAAAAAAAAAAAAAAAAAAAAA";
                string payload = Encoding.UTF8.GetString(AddedKeyConsent.Payload(ProcessModes.Test, laptop.Fingerprint, phone.Key, nonce).Value!);
                string expectedPayload = "BAM-ACCOUNT-JOIN-1\nlevel:test\nchain:" + laptop.Fingerprint + "\ndevice:" + Base64Url(phone.Key.DeviceSpki) + "\nrequest:" + Base64Url(phone.Key.RequestSpki) + "\nprotection:strongbox\nnonce:" + nonce;
                List<string?> payloadRefusals = new List<string?>
                {
                    AddedKeyConsent.Payload((ProcessModes)7, laptop.Fingerprint, phone.Key, nonce).Error,
                    AddedKeyConsent.Payload(ProcessModes.Dev, laptop.Fingerprint.ToUpperInvariant(), phone.Key, nonce).Error,
                    AddedKeyConsent.Payload(ProcessModes.Dev, laptop.Fingerprint, phone.Key with { RequestSpki = phone.Key.DeviceSpki }, nonce).Error,
                    AddedKeyConsent.Payload(ProcessModes.Dev, laptop.Fingerprint, phone.Key, "short").Error,
                    AddedKeyConsent.Payload(ProcessModes.Dev, laptop.Fingerprint, phone.Key with { Protection = (DeviceKeyProtection)42 }, nonce).Error,
                };
                return new CodecOutcome(
                    withConsent.Contains(expectedLines, StringComparison.Ordinal),
                    without.Contains("\nprotection:strongbox\nnonce:\ndevicesig:\nrequestsig:\nsigner:", StringComparison.Ordinal),
                    read is not null && read.Nonce == consent.Nonce && read.DeviceSignature.AsSpan().SequenceEqual(consent.DeviceSignature) && read.RequestSignature.AsSpan().SequenceEqual(consent.RequestSignature),
                    decodedWithout.Succeeded && (decodedWithout.Value!.Operation as AddDeviceOperation)?.Consent is null,
                    halfDecoded.Succeeded && (halfDecoded.Value!.Operation as AddDeviceOperation)?.Consent?.RequestSignature.Length == 0,
                    shortNonce,
                    longSignature,
                    paddedSignatureRefused,
                    missingLinesRefused,
                    linesOutOfOrderRefused,
                    payload == expectedPayload,
                    payloadRefusals.Count(error => error is not null),
                    AddedKeyConsent.NewNonce().Length == 22 && AddedKeyConsent.NewNonce() != AddedKeyConsent.NewNonce());
            })
            .TheTest
            .ShouldPass<CodecOutcome>((because, outcome) =>
            {
                because.ItsTrue("an entry writes its consent as nonce, devicesig and requestsig after its device fields", outcome.WritesThreeLines);
                because.ItsTrue("and a missing consent as the three lines with empty values", outcome.WritesEmptyLines);
                because.ItsTrue("a consent decodes to what was written", outcome.ReadsBack);
                because.ItsTrue("empty lines decode to no consent, so the verifier can refuse the entry for it", outcome.EmptyIsNone);
                because.ItsTrue("an empty signature decodes as missing, not as malformed", outcome.HalfDecodes);
                because.ItsTrue($"a nonce out of its form isn't encoded ({outcome.ShortNonce})", outcome.ShortNonce is not null);
                because.ItsTrue($"nor a signature longer than any DER P-256 signature ({outcome.LongSignature})", outcome.LongSignature is not null);
                because.ItsTrue("a signature in padded or standard base64 is malformed", outcome.PaddedSignatureRefused);
                because.ItsTrue("an entry without the three lines is malformed", outcome.MissingLinesRefused);
                because.ItsTrue("and so are the lines out of order", outcome.LinesOutOfOrderRefused);
                because.ItsTrue("the payload is BAM-ACCOUNT-JOIN-1 then level, chain, device, request, protection and nonce", outcome.PayloadSpelled);
                because.ItsTrue($"a payload with a value out of its form isn't built ({outcome.PayloadRefusals}/5)", outcome.PayloadRefusals == 5);
                because.ItsTrue("a fresh nonce is 16 random bytes in base64url", outcome.FreshNonce);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    /// <summary>
    /// Verifies a chain whose last entry is <paramref name="op"/> listing a device with the given consent: genesis listing
    /// <paramref name="laptop"/>; add-device listing <paramref name="phone"/> after it; or a device-signed reset-devices
    /// listing <paramref name="phone"/> after both.
    /// </summary>
    private static string Verify(string op, string variant, TestDevice laptop, TestDevice phone, TestDevice stranger)
    {
        string chainId = laptop.Fingerprint;
        if (op == "genesis")
        {
            AddedKeyConsent? consent = Variant(variant, laptop, chainId, stranger);
            AccountKeyEntry genesis = new AccountKeyEntry(chainId, 0, string.Empty, new GenesisOperation(laptop.Key, ProcessModes.Dev, consent), AccountKeySigner.Device(chainId));
            return Describe(AccountChainBuilder.Verifier().Verify(new AccountKeyChain(new[] { AccountChainBuilder.Envelope(genesis, laptop.DeviceKey) })));
        }

        AccountChainBuilder builder = new AccountChainBuilder(laptop);
        AddedKeyConsent? listed = Variant(variant, phone, chainId, stranger);
        if (op == "add-device")
        {
            return Describe(AccountChainBuilder.Verifier().Verify(builder.Add(new AddDeviceOperation(phone.Key, listed), laptop, consent: false).Chain));
        }

        using TestDevice tablet = new TestDevice("Tablet");
        builder.Add(new AddDeviceOperation(tablet.Key, null), laptop);
        return Describe(AccountChainBuilder.Verifier().Verify(builder.Add(new ResetDevicesOperation(phone.Key, 1, listed), laptop, consent: false).Chain));
    }

    /// <summary>The consent <paramref name="device"/> gives for a variant: valid, or missing, half signed or signed for
    /// something other than what the entry lists.</summary>
    private static AddedKeyConsent? Variant(string variant, TestDevice device, string chainId, TestDevice stranger)
    {
        AddedKeyConsent valid = device.Consent(chainId);
        return variant switch
        {
            "valid" => valid,
            "no consent" => null,
            "the device key's signature only" => valid with { RequestSignature = Array.Empty<byte>() },
            "the request key's signature only" => valid with { DeviceSignature = Array.Empty<byte>() },
            "another chain id" => device.Consent(stranger.Fingerprint),
            "another level" => device.Consent(chainId, ProcessModes.Test),
            "another device key" => SignedFor(device, device.Key with { DeviceSpki = stranger.Key.DeviceSpki }, chainId),
            "another request key" => SignedFor(device, device.Key with { RequestSpki = stranger.Key.RequestSpki }, chainId),
            "another protection" => SignedFor(device, device.Key with { Protection = device.Key.Protection == DeviceKeyProtection.Software ? DeviceKeyProtection.Hardware : DeviceKeyProtection.Software }, chainId),
            "another nonce" => valid with { Nonce = AddedKeyConsent.NewNonce() },
            "a device signature by another key" => valid with { DeviceSignature = SignedOver(stranger.DeviceKey, device.Key, chainId, valid.Nonce) },
            "a request signature by another key" => valid with { RequestSignature = SignedOver(stranger.RequestKey, device.Key, chainId, valid.Nonce) },
            "a device signature over another payload" => valid with { DeviceSignature = SignedOver(device.DeviceKey, device.Key, chainId, AddedKeyConsent.NewNonce()) },
            "a request signature over another payload" => valid with { RequestSignature = SignedOver(device.RequestKey, device.Key, chainId, AddedKeyConsent.NewNonce()) },
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "Not a variant."),
        };
    }

    /// <summary>A consent <paramref name="device"/>'s two keys sign over a payload naming <paramref name="signedFor"/>.</summary>
    private static AddedKeyConsent SignedFor(TestDevice device, AccountDeviceKey signedFor, string chainId)
    {
        string nonce = AddedKeyConsent.NewNonce();
        byte[] payload = AddedKeyConsent.Payload(ProcessModes.Dev, chainId, signedFor, nonce).Value!;
        return new AddedKeyConsent(nonce, AccountChainBuilder.SignLowS(device.DeviceKey, payload), AccountChainBuilder.SignLowS(device.RequestKey, payload));
    }

    /// <summary>One signature by <paramref name="key"/> over the payload for <paramref name="listed"/> in the chain, at dev, with
    /// <paramref name="nonce"/>: the right payload with another key, or the right key over another nonce's payload.</summary>
    private static byte[] SignedOver(System.Security.Cryptography.ECDsa key, AccountDeviceKey listed, string chainId, string nonce)
        => AccountChainBuilder.SignLowS(key, AddedKeyConsent.Payload(ProcessModes.Dev, chainId, listed, nonce).Value!);

    /// <summary>The high-S twin of a low-S DER signature: (r, n - s), which verifies just the same.</summary>
    private static byte[] HighS(byte[] der)
    {
        AsnReader sequence = new AsnReader(der, AsnEncodingRules.DER).ReadSequence();
        BigInteger r = sequence.ReadInteger();
        BigInteger s = sequence.ReadInteger();
        AsnWriter writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(r);
            writer.WriteInteger(Order - s);
        }

        return writer.Encode();
    }

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Describe(AccountKeyVerification verification) => verification is AccountKeyVerification.Refused refused ? $"{refused.Code}@{refused.Seq}" : "Verified";

    private sealed record RefusalOutcome(int Cases, string[] Wrong);

    private sealed record AcceptOutcome(string Genesis, string AddDevice, string ResetDevices, string TestChain, string TestChainAtDev);

    private sealed record SoftwareJoinerOutcome(string AsSoftware, string ClaimingHardware);

    private sealed record FormOutcome(string DeviceTwin, string RequestTwin, bool FromSignaturesCanonicalizes, bool RefusesGarbage);

    private sealed record SignerOrderOutcome(string AddWithout, string AddWith, string ResetWithout, string ResetWith);

    private sealed record CodecOutcome(bool WritesThreeLines, bool WritesEmptyLines, bool ReadsBack, bool EmptyIsNone, bool HalfDecodes, string? ShortNonce, string? LongSignature,
        bool PaddedSignatureRefused, bool MissingLinesRefused, bool LinesOutOfOrderRefused, bool PayloadSpelled, int PayloadRefusals, bool FreshNonce);
}
