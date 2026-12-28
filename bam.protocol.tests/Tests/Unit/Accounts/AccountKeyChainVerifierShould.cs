using System.Text;
using System.Security.Cryptography;
using Bam.Encryption;
using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// The account key chain's codecs and its device-signed rules (bam.protocol#103 part B), on chains built in C#.
/// </summary>
[UnitTestMenu("AccountKeyChainVerifier Should", Selector = "akcr")]
public class AccountKeyChainVerifierShould : UnitTestMenuContainer
{
    private static readonly string DomainTag = AccountChainBuilder.Tag("domain");
    private static readonly string HandleTag = AccountChainBuilder.Tag("handle");
    private const string Nonce = "link-nonce-0000000001";

    [UnitTest]
    public void RoundTripEveryOperationThroughTheEntryCodec()
    {
        When.A<AccountKeyChainVerifierShould>("encodes and decodes an entry of every operation, signed by a device and by a passkey",
            () => this,
            _ =>
            {
                using TestDevice device = new TestDevice("Laptop");
                using TestDevice other = new TestDevice("Phone", DeviceKeyProtection.StrongBox);
                byte[] credential = RandomNumberGenerator.GetBytes(16);
                byte[] coseKey = CoseKeyFor(other.DeviceKey);
                List<AccountKeyOperation> operations = new List<AccountKeyOperation>
                {
                    new AddDeviceOperation(other.Key, null),
                    new RemoveDeviceOperation(other.Fingerprint, AccountKeyRemovalReason.Retired, null),
                    new RemoveDeviceOperation(other.Fingerprint, AccountKeyRemovalReason.Compromised, 1764460800),
                    new AddRecoveryOperation(DomainTag, credential, coseKey),
                    new RemoveRecoveryOperation(DomainTag, credential),
                    new LinkOperation(DomainTag, HandleTag, Nonce),
                    new UnlinkOperation(DomainTag),
                    new MarkCompromisedOperation(other.Fingerprint, 1764460800),
                    new ResetDevicesOperation(other.Key, 3, null),
                };
                int roundTripped = 0;
                foreach (AccountKeyOperation operation in operations)
                {
                    foreach (AccountKeySigner signer in new[] { AccountKeySigner.Device(device.Fingerprint), AccountKeySigner.Passkey("whoiam.is", credential) })
                    {
                        AccountKeyEntry entry = new AccountKeyEntry(device.Fingerprint, 4, new string('a', 64), operation, signer);
                        byte[] payload = AccountKeyEntryCodec.Encode(entry).Value!;
                        AccountKeyCodecResult<AccountKeyEntry> decoded = AccountKeyEntryCodec.Decode(payload);
                        bool same = decoded.Succeeded && AccountKeyEntryCodec.Encode(decoded.Value!).Value!.AsSpan().SequenceEqual(payload)
                            && decoded.Value!.Operation.Op == operation.Op && decoded.Value.Signer.ToString() == signer.ToString();
                        roundTripped += same ? 1 : 0;
                    }
                }

                AccountKeyEntry genesis = new AccountKeyEntry(device.Fingerprint, 0, string.Empty, new GenesisOperation(device.Key, ProcessModes.Dev, null), AccountKeySigner.Device(device.Fingerprint));
                bool genesisRoundTrips = AccountKeyEntryCodec.Decode(AccountKeyEntryCodec.Encode(genesis).Value!).Succeeded;
                return new RoundTripOutcome(operations.Count * 2, roundTripped, genesisRoundTrips);
            })
            .TheTest
            .ShouldPass<RoundTripOutcome>((because, outcome) =>
            {
                because.ItsTrue($"every operation round-trips with both kinds of signer ({outcome.RoundTripped}/{outcome.Expected})", outcome.RoundTripped == outcome.Expected);
                because.ItsTrue("and so does genesis", outcome.Genesis);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseToEncodeFieldsOutOfTheirForm()
    {
        When.A<AccountKeyChainVerifierShould>("encodes entries with a long name, a non-canonical key, a repeated key, genesis out of place and a bad nonce",
            () => this,
            _ =>
            {
                using TestDevice device = new TestDevice("Laptop");
                AccountKeySigner signer = AccountKeySigner.Device(device.Fingerprint);
                string prev = new string('a', 64);
                byte[] compressed = device.DeviceKey.ExportSubjectPublicKeyInfo();
                compressed = CompressedFormOf(compressed);
                List<string?> errors = new List<string?>
                {
                    Encode(new AccountKeyEntry(device.Fingerprint, 1, prev, new AddDeviceOperation(device.Key with { Name = new string('n', 65) }, null), signer)),
                    Encode(new AccountKeyEntry(device.Fingerprint, 1, prev, new AddDeviceOperation(device.Key with { Name = " padded" }, null), signer)),
                    Encode(new AccountKeyEntry(device.Fingerprint, 1, prev, new AddDeviceOperation(device.Key with { DeviceSpki = compressed }, null), signer)),
                    Encode(new AccountKeyEntry(device.Fingerprint, 1, prev, new AddDeviceOperation(device.Key with { RequestSpki = device.Key.DeviceSpki }, null), signer)),
                    Encode(new AccountKeyEntry(device.Fingerprint, 1, prev, new GenesisOperation(device.Key, ProcessModes.Dev, null), signer)),
                    Encode(new AccountKeyEntry(device.Fingerprint, 0, string.Empty, new UnlinkOperation(DomainTag), signer)),
                    Encode(new AccountKeyEntry(device.Fingerprint, 1, prev, new LinkOperation(DomainTag, HandleTag, "short"), signer)),
                    Encode(new AccountKeyEntry(device.Fingerprint, 1, prev, new RemoveDeviceOperation(device.Fingerprint, AccountKeyRemovalReason.Retired, 5), signer)),
                    Encode(new AccountKeyEntry(device.Fingerprint, 1, prev, new AddRecoveryOperation(DomainTag, new byte[] { 1 }, new byte[] { 0xa0 }), signer)),
                    Encode(new AccountKeyEntry(device.Fingerprint.ToUpperInvariant(), 1, prev, new UnlinkOperation(DomainTag), signer)),
                };
                return new RefusedEncodingOutcome(errors.Count, errors.Count(e => e is not null), string.Join(" | ", errors.Select(e => e ?? "(encoded)")));
            })
            .TheTest
            .ShouldPass<RefusedEncodingOutcome>((because, outcome) =>
            {
                because.ItsTrue($"every one is refused, with a reason ({outcome.Errors})", outcome.Refused == outcome.Attempted);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void GiveTheDeviceEachEntryListedEvenAfterItIsRemoved()
    {
        When.A<AccountKeyChainVerifierShould>("folds a chain whose genesis device is removed, then asks which device each seq listed",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone", DeviceKeyProtection.StrongBox);
                AccountChainBuilder builder = new AccountChainBuilder(laptop)
                    .Add(new AddDeviceOperation(phone.Key, null), laptop)
                    .Add(new RemoveDeviceOperation(laptop.Fingerprint, AccountKeyRemovalReason.Compromised, 1764460800), phone);
                AccountKeyState? state = (AccountChainBuilder.Verifier().Verify(builder.Chain) as AccountKeyVerification.Verified)?.State;
                AccountDeviceKey? genesis = state?.DeviceListedAt(0);
                AccountDeviceKey? added = state?.DeviceListedAt(1);
                return new ListedOutcome(state is not null,
                    genesis?.DeviceFingerprint == laptop.Fingerprint && genesis?.RequestFingerprint == laptop.RequestFingerprint,
                    state?.KeyStatusAt(laptop.RequestFingerprint).Kind ?? AccountKeyStatusKind.Unknown,
                    added?.DeviceFingerprint == phone.Fingerprint && added?.RequestFingerprint == phone.RequestFingerprint,
                    state?.DeviceListedAt(2) is null, state?.DeviceListedAt(3) is null && state?.DeviceListedAt(-1) is null);
            })
            .TheTest
            .ShouldPass<ListedOutcome>((because, outcome) =>
            {
                because.ItsTrue("the chain verifies", outcome.Verified);
                because.ItsTrue("seq 0 gives the genesis device's device and request keys", outcome.GenesisIsLaptop);
                because.ItsTrue($"even though that device is removed now ({outcome.LaptopRequestStatus})", outcome.LaptopRequestStatus == AccountKeyStatusKind.Removed);
                because.ItsTrue("seq 1 gives the device its add-device entry listed", outcome.AddedIsPhone);
                because.ItsTrue("a removal entry lists no device", outcome.RemovalListsNone);
                because.ItsTrue("and a seq past the head, or before genesis, gives none", outcome.OutOfRangeGivesNone);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void FoldADeviceSignedChainIntoItsState()
    {
        When.A<AccountKeyChainVerifierShould>("builds a chain that adds, links, retires, marks compromised and removes, then verifies it",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone", DeviceKeyProtection.StrongBox);
                using TestDevice browser = new TestDevice("Browser", DeviceKeyProtection.Software);
                byte[] credential = RandomNumberGenerator.GetBytes(16);
                AccountChainBuilder builder = new AccountChainBuilder(laptop)
                    .Add(new AddDeviceOperation(phone.Key, null), laptop)
                    .Add(new AddDeviceOperation(browser.Key, null), phone)
                    .Add(new AddRecoveryOperation(DomainTag, credential, CoseKeyFor(phone.DeviceKey)), phone)
                    .Add(new LinkOperation(DomainTag, HandleTag, Nonce), browser)
                    .Add(new RemoveDeviceOperation(laptop.Fingerprint, AccountKeyRemovalReason.Retired, null), phone)
                    .Add(new MarkCompromisedOperation(laptop.Fingerprint, 1764460800), phone)
                    .Add(new MarkCompromisedOperation(laptop.Fingerprint, 1764400000), phone)
                    .Add(new RemoveDeviceOperation(browser.Fingerprint, AccountKeyRemovalReason.Compromised, 1764547200), phone);
                AccountKeyVerification verification = AccountChainBuilder.Verifier().Verify(builder.Chain);
                AccountKeyState? state = (verification as AccountKeyVerification.Verified)?.State;
                return new FoldOutcome(verification.ToString(), state?.AccountId == laptop.Fingerprint, state?.HeadSeq ?? -1,
                    state?.Devices.Keys.SingleOrDefault() == phone.Fingerprint && state?.Devices.Count == 1,
                    state?.Recoveries.Count ?? 0, state?.Links.Count ?? 0,
                    state?.KeyStatusAt(laptop.Fingerprint) ?? AccountKeyStatus.Unknown,
                    state?.KeyStatusAt(laptop.RequestFingerprint) ?? AccountKeyStatus.Unknown,
                    state?.KeyStatusAt(browser.Fingerprint) ?? AccountKeyStatus.Unknown,
                    state?.KeyStatusAt(phone.RequestFingerprint) ?? AccountKeyStatus.Unknown,
                    state?.KeyStatusAt(new string('0', 64)) ?? AccountKeyStatus.Unknown,
                    state?.HashAt(8) == AccountKeyEnvelopeCodec.Hash(builder.Envelopes[8]) && state?.HashAt(9) is null);
            })
            .TheTest
            .ShouldPass<FoldOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the chain verifies ({outcome.Verification})", outcome.Verification.StartsWith("Verified", StringComparison.Ordinal));
                because.ItsTrue("the account id is the genesis key's fingerprint", outcome.AccountIsGenesis);
                because.ItsTrue($"the head is the last entry ({outcome.HeadSeq})", outcome.HeadSeq == 8);
                because.ItsTrue("only the phone is current", outcome.OnlyPhone);
                because.ItsTrue("the StrongBox phone added the recovery passkey and the Software browser the link", outcome.Recoveries == 1 && outcome.Links == 1);
                because.ItsTrue($"the laptop is removed, compromised since the earlier mark, at the retiring seq ({outcome.Laptop})",
                    outcome.Laptop is { Kind: AccountKeyStatusKind.Removed, Role: AccountKeyRole.Device, Reason: AccountKeyRemovalReason.Compromised, CompromisedSince: 1764400000, RemovedSeq: 5, AddedSeq: 0 });
                because.ItsTrue($"its request key follows it ({outcome.LaptopRequest})",
                    outcome.LaptopRequest is { Kind: AccountKeyStatusKind.Removed, Role: AccountKeyRole.Request, CompromisedSince: 1764400000 });
                because.ItsTrue($"the browser is removed as compromised ({outcome.Browser})",
                    outcome.Browser is { Kind: AccountKeyStatusKind.Removed, Reason: AccountKeyRemovalReason.Compromised, CompromisedSince: 1764547200, RemovedSeq: 8, AddedSeq: 2 });
                because.ItsTrue($"the phone's request key is current ({outcome.PhoneRequest})", outcome.PhoneRequest is { Kind: AccountKeyStatusKind.Current, Role: AccountKeyRole.Request, AddedSeq: 1 });
                because.ItsTrue("a key never listed is unknown", outcome.Never.Kind == AccountKeyStatusKind.Unknown);
                because.ItsTrue("HashAt gives each envelope's hash, and null past the head", outcome.HashesKept);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void HoldAChainToTheLevelItsGenesisNames()
    {
        When.A<AccountKeyChainVerifierShould>("verifies a test chain at each level, and chains whose level is missing, unknown or written outside genesis",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone", DeviceKeyProtection.StrongBox);
                AccountChainBuilder test = new AccountChainBuilder(laptop, ProcessModes.Test).Add(new AddDeviceOperation(phone.Key, null), laptop);
                AccountKeyVerification atTest = VerifierAt(ProcessModes.Test).Verify(test.Chain);
                ProcessModes? stateLevel = atTest is AccountKeyVerification.Verified verified ? verified.State.Level : null;

                string genesisText = Text(test.Envelopes[0]);
                string addText = Text(test.Envelopes[1]);
                string resetText = Text(AccountChainBuilder.Envelope(new AccountKeyEntry(laptop.Fingerprint, 2, new string('a', 64),
                    new ResetDevicesOperation(phone.Key, 1, null), AccountKeySigner.Passkey("whoiam.is", new byte[] { 1, 2, 3 })), laptop.DeviceKey));

                AccountKeyEntry badLevel = new AccountKeyEntry(laptop.Fingerprint, 0, string.Empty, new GenesisOperation(laptop.Key, (ProcessModes)7, null), AccountKeySigner.Device(laptop.Fingerprint));
                return new LevelOutcome(
                    Describe(atTest),
                    stateLevel,
                    Describe(VerifierAt(ProcessModes.Dev).Verify(test.Chain)),
                    Describe(VerifierAt(ProcessModes.Prod).Verify(test.Chain)),
                    Describe(VerifierAt(ProcessModes.Prod).Verify(new AccountChainBuilder(laptop, ProcessModes.Prod).Chain)),
                    Describe(VerifierAt(ProcessModes.Test).Verify(new AccountKeyChain(new[] { Signed(genesisText.Replace("\nlevel:test\n", "\n"), laptop) }))),
                    Describe(VerifierAt(ProcessModes.Test).Verify(new AccountKeyChain(new[] { Signed(genesisText.Replace("\nlevel:test\n", "\nlevel:staging\n"), laptop) }))),
                    Describe(VerifierAt(ProcessModes.Test).Verify(new AccountKeyChain(new[] { Signed(genesisText.Replace("\nlevel:test\n", "\nlevel:Test\n"), laptop) }))),
                    Describe(VerifierAt(ProcessModes.Test).Verify(new AccountKeyChain(new[] { test.Envelopes[0], Signed(addText.Replace("\nprotection:strongbox\n", "\nprotection:strongbox\nlevel:prod\n"), laptop) }))),
                    AccountKeyEntryCodec.Decode(Encoding.UTF8.GetBytes(resetText.Replace("\nprotection:strongbox\n", "\nprotection:strongbox\nlevel:prod\n"))).Succeeded,
                    genesisText.Contains("\nprotection:hardware\nlevel:test\nnonce:", StringComparison.Ordinal),
                    Encode(badLevel),
                    Throws(() => VerifierAt((ProcessModes)7)),
                    new[] { "staging", "Dev", "", " dev" }.All(name => AccountKeyEntryCodec.LevelFromName(name) is null));
            })
            .TheTest
            .ShouldPass<LevelOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a test chain verifies where test chains are expected ({outcome.AtItsOwnLevel})", outcome.AtItsOwnLevel == "Verified");
                because.ItsTrue($"and its state names its level ({outcome.StateLevel})", outcome.StateLevel == ProcessModes.Test);
                because.ItsTrue($"it is refused at genesis where dev chains are expected ({outcome.AtDev})", outcome.AtDev == "WrongLevel@0");
                because.ItsTrue($"and where prod chains are expected ({outcome.AtProd})", outcome.AtProd == "WrongLevel@0");
                because.ItsTrue($"a prod chain verifies on prod ({outcome.ProdAtProd})", outcome.ProdAtProd == "Verified");
                because.ItsTrue($"genesis without a level is malformed ({outcome.Missing})", outcome.Missing == "MalformedEntry@0");
                because.ItsTrue($"an unknown level is malformed ({outcome.Unknown})", outcome.Unknown == "MalformedEntry@0");
                because.ItsTrue($"a level in another spelling is malformed ({outcome.OtherSpelling})", outcome.OtherSpelling == "MalformedEntry@0");
                because.ItsTrue($"add-device can't carry a level ({outcome.OnAddDevice})", outcome.OnAddDevice == "MalformedEntry@1");
                because.ItsFalse("reset-devices can't carry one either, so it can't change the chain's level", outcome.ResetWithLevelDecodes);
                because.ItsTrue("genesis writes level after protection", outcome.LevelAfterProtection);
                because.ItsTrue($"a level outside dev, test and prod isn't encoded ({outcome.BadLevelEncode})", outcome.BadLevelEncode is not null);
                because.ItsTrue("a verifier can't expect a level outside the three", outcome.BadExpectedLevelThrows);
                because.ItsTrue("only dev, test and prod in their one spelling name a level", outcome.OnlyThreeNames);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseEntriesThatBreakTheDeviceRules()
    {
        When.A<AccountKeyChainVerifierShould>("verifies chains that break each device-signed rule",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone");
                using TestDevice browser = new TestDevice("Browser", DeviceKeyProtection.Software);
                using TestDevice stranger = new TestDevice("Stranger");
                List<string> results = new List<string>
                {
                    Refusal(new AccountChainBuilder(laptop).Add(new AddDeviceOperation(browser.Key, null), laptop).Add(new AddDeviceOperation(phone.Key, null), browser)),
                    Refusal(new AccountChainBuilder(laptop).Add(new LinkOperation(DomainTag, HandleTag, Nonce), laptop.RequestKey, laptop.RequestFingerprint)),
                    Refusal(new AccountChainBuilder(laptop).Add(new LinkOperation(DomainTag, HandleTag, Nonce), stranger)),
                    Refusal(new AccountChainBuilder(laptop).Add(new LinkOperation(DomainTag, HandleTag, Nonce), laptop, seq: 2)),
                    Refusal(new AccountChainBuilder(laptop).Add(new LinkOperation(DomainTag, HandleTag, Nonce), laptop, prev: new string('b', 64))),
                    Refusal(new AccountChainBuilder(laptop).Add(new LinkOperation(DomainTag, HandleTag, Nonce), laptop, account: stranger.Fingerprint)),
                    Refusal(new AccountChainBuilder(laptop).Add(new UnlinkOperation(DomainTag), laptop)),
                    Refusal(new AccountChainBuilder(laptop).Add(new LinkOperation(DomainTag, HandleTag, Nonce), laptop).Add(new LinkOperation(DomainTag, HandleTag, Nonce), laptop)),
                    Refusal(new AccountChainBuilder(laptop).Add(new RemoveRecoveryOperation(DomainTag, new byte[] { 1, 2 }), laptop)),
                    Refusal(new AccountChainBuilder(laptop).Add(new MarkCompromisedOperation(laptop.Fingerprint, 5), laptop)),
                    Refusal(new AccountChainBuilder(laptop).Add(new AddDeviceOperation(phone.Key, null), laptop)
                        .Add(new RemoveDeviceOperation(phone.Fingerprint, AccountKeyRemovalReason.Compromised, 100), laptop)
                        .Add(new MarkCompromisedOperation(phone.Fingerprint, 100), laptop)),
                    Refusal(new AccountChainBuilder(laptop).Add(new AddDeviceOperation(phone.Key, null), laptop)
                        .Add(new RemoveDeviceOperation(phone.Fingerprint, AccountKeyRemovalReason.Retired, null), laptop)
                        .Add(new AddDeviceOperation(phone.Key, null), laptop)),
                    Refusal(new AccountChainBuilder(laptop).Add(new AddDeviceOperation(laptop.Key with { DeviceSpki = phone.Key.DeviceSpki }, null), laptop)),
                };
                return new RulesOutcome(results);
            })
            .TheTest
            .ShouldPass<RulesOutcome>((because, outcome) =>
            {
                string[] expected =
                {
                    "SoftwareKeyCannotAddDevice@2", "RequestKeyCannotSign@1", "SignerNotCurrent@1", "SeqOutOfOrder@1", "BadPrev@1", "WrongAccount@1",
                    "DomainNotLinked@1", "DomainAlreadyLinked@2", "UnknownRecovery@1", "UnknownKey@1", "WouldLoosenRemoval@3", "KeyAlreadyListed@3", "KeyAlreadyListed@1",
                };
                for (int index = 0; index < expected.Length; index++)
                {
                    because.ItsTrue($"rule {index + 1}: {expected[index]} ({outcome.Results[index]})", outcome.Results[index] == expected[index]);
                }
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void LetTheLastDeviceRemoveItselfAndThenAcceptNoDeviceEntry()
    {
        When.A<AccountKeyChainVerifierShould>("removes the only device with its own key, then tries to add one back with it",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone");
                AccountChainBuilder builder = new AccountChainBuilder(laptop).Add(new RemoveDeviceOperation(laptop.Fingerprint, AccountKeyRemovalReason.Retired, null), laptop);
                AccountKeyVerification removed = AccountChainBuilder.Verifier().Verify(builder.Chain);
                string afterwards = Refusal(builder.Add(new AddDeviceOperation(phone.Key, null), laptop));
                return new LastDeviceOutcome(removed.IsVerified, ((removed as AccountKeyVerification.Verified)?.State.Devices.Count) ?? -1, afterwards);
            })
            .TheTest
            .ShouldPass<LastDeviceOutcome>((because, outcome) =>
            {
                because.ItsTrue("a device key may remove the last device, itself included", outcome.RemovedVerifies && outcome.DevicesLeft == 0);
                because.ItsTrue($"after which no device key can sign ({outcome.Afterwards}); only a recovery passkey can add one (part C)", outcome.Afterwards == "SignerNotCurrent@2");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseWhatPartCChecksAndTheStructureLimits()
    {
        When.A<AccountKeyChainVerifierShould>("verifies a passkey entry in a DER envelope, a reset, a passkey envelope from a device, an empty chain and chains over the limits",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone");
                AccountChainBuilder passkey = new AccountChainBuilder(laptop);
                AccountKeyEntry passkeyEntry = passkey.Next(new RemoveDeviceOperation(laptop.Fingerprint, AccountKeyRemovalReason.Retired, null), AccountKeySigner.Passkey("whoiam.is", new byte[] { 1, 2, 3 }));
                passkey.AddEnvelope(AccountChainBuilder.Envelope(passkeyEntry, laptop.DeviceKey));

                AccountChainBuilder reset = new AccountChainBuilder(laptop).Add(new ResetDevicesOperation(phone.Key, 0, null), laptop);

                AccountChainBuilder wrongKind = new AccountChainBuilder(laptop);
                byte[] payload = AccountKeyEntryCodec.Encode(wrongKind.Next(new UnlinkOperation(DomainTag), AccountKeySigner.Device(laptop.Fingerprint))).Value!;
                byte[] signature = laptop.DeviceKey.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
                wrongKind.AddEnvelope(AccountKeyEnvelopeCodec.Encode(AccountKeyEnvelope.WebAuthn(payload, new byte[37], new byte[] { 0x7b, 0x7d }, signature, "whoiam.is", new byte[16])).Value!);

                AccountChainBuilder three = new AccountChainBuilder(laptop)
                    .Add(new LinkOperation(DomainTag, HandleTag, Nonce), laptop)
                    .Add(new UnlinkOperation(DomainTag), laptop);
                AccountKeyChainVerifier small = AccountChainBuilder.Verifier(new AccountKeyChainOptions { ExpectedLevel = ProcessModes.Dev, MaximumEntries = 2, MaximumEnvelopeBytes = 400 });

                bool zeroEntries = Throws(() => AccountChainBuilder.Verifier(new AccountKeyChainOptions { ExpectedLevel = ProcessModes.Dev, MaximumEntries = 0 }));
                bool hugeEnvelope = Throws(() => AccountChainBuilder.Verifier(new AccountKeyChainOptions { ExpectedLevel = ProcessModes.Dev, MaximumEnvelopeBytes = AccountKeyEnvelopeCodec.MaximumEnvelopeBytes + 1 }));
                return new LimitsOutcome(
                    Refusal(passkey),
                    Refusal(reset),
                    Refusal(wrongKind),
                    Describe(AccountChainBuilder.Verifier().Verify(new AccountKeyChain(Array.Empty<byte[]>()))),
                    Describe(small.Verify(three.Chain)),
                    Describe(small.Verify(new AccountKeyChain(three.Envelopes.Take(1)))),
                    zeroEntries && hugeEnvelope);
            })
            .TheTest
            .ShouldPass<LimitsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a passkey signer's entry in a DER envelope is refused ({outcome.Passkey})", outcome.Passkey == "WrongSignatureKind@1");
                because.ItsTrue($"reset-devices waits for part C's delays ({outcome.Reset})", outcome.Reset == "NotYetSupported@1");
                because.ItsTrue($"a device signature in a passkey envelope is refused ({outcome.WrongKind})", outcome.WrongKind == "WrongSignatureKind@1");
                because.ItsTrue($"an empty chain is refused ({outcome.Empty})", outcome.Empty == "EmptyChain@-1");
                because.ItsTrue($"a chain over the entry limit is refused ({outcome.TooMany})", outcome.TooMany == "TooManyEntries@-1");
                because.ItsTrue($"an envelope over the byte limit is refused ({outcome.TooLarge})", outcome.TooLarge == "EnvelopeTooLarge@0");
                because.ItsTrue("limits out of range refuse to build a verifier", outcome.BadOptionsThrow);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AcceptOnlyLowSStrictDerSignatures()
    {
        When.A<AccountKeyChainVerifierShould>("signs until it gets a high S, then checks both forms, a padded integer, trailing bytes, and a chain carrying the high-S twin",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone");
                AccountChainBuilder builder = new AccountChainBuilder(laptop);
                AccountKeyEntry entry = builder.Next(new AddDeviceOperation(phone.Key, null), AccountKeySigner.Device(laptop.Fingerprint));
                byte[] payload = AccountKeyEntryCodec.Encode(entry).Value!;
                byte[] high = Array.Empty<byte>();
                for (int attempt = 0; attempt < 64 && high.Length == 0; attempt++)
                {
                    byte[] candidate = laptop.DeviceKey.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
                    if (!AccountKeyDerSignature.IsCanonical(candidate))
                    {
                        high = candidate;
                    }
                }

                byte[] low = AccountKeyDerSignature.Canonicalize(high);
                byte[] padded = PadFirstInteger(low);
                byte[] trailing = low.Append((byte)0).ToArray();
                bool lowVerifies = laptop.DeviceKey.VerifyData(payload, low, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
                bool highVerifies = laptop.DeviceKey.VerifyData(payload, high, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
                builder.AddEnvelope(AccountKeyEnvelopeCodec.Encode(AccountKeyEnvelope.Der(payload, high)).Value!);
                return new LowSOutcome(high.Length > 0, lowVerifies && highVerifies, AccountKeyDerSignature.IsCanonical(low),
                    AccountKeyDerSignature.Canonicalize(low).AsSpan().SequenceEqual(low),
                    AccountKeyDerSignature.IsCanonical(padded) || AccountKeyDerSignature.IsCanonical(trailing), Refusal(builder),
                    Throws<ArgumentException>(() => AccountKeyDerSignature.Canonicalize(new byte[] { 0x30, 0x00 })));
            })
            .TheTest
            .ShouldPass<LowSOutcome>((because, outcome) =>
            {
                because.ItsTrue("the signer produced a high-S signature to test with", outcome.FoundHigh);
                because.ItsTrue("both S values verify, which is why only one may be carried", outcome.BothVerify);
                because.ItsTrue("the low-S form is canonical", outcome.LowIsCanonical);
                because.ItsTrue("canonicalizing a canonical signature changes nothing", outcome.CanonicalizeIsIdempotent);
                because.ItsTrue("a padded integer or a trailing byte is not canonical", !outcome.LooseFormsAccepted);
                because.ItsTrue($"a chain carrying the high-S twin is refused ({outcome.Refusal})", outcome.Refusal == "NonCanonicalSignature@1");
                because.ItsTrue("Canonicalize refuses bytes that aren't a signature", outcome.GarbageThrows);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void CountANamesLengthInCodePointsAndRefuseWhiteSpaceAtItsEnds()
    {
        When.A<AccountKeyChainVerifierShould>("encodes names of 64 and 65 emoji, with inner and edge white space, and with a lone surrogate",
            () => this,
            _ =>
            {
                using TestDevice device = new TestDevice("Laptop");
                string key = char.ConvertFromUtf32(0x1F511);
                string? Named(string name) => Encode(new AccountKeyEntry(device.Fingerprint, 1, new string('a', 64), new AddDeviceOperation(device.Key with { Name = name }, null), AccountKeySigner.Device(device.Fingerprint)));
                return new NameOutcome(
                    Named(string.Concat(Enumerable.Repeat(key, 64))),
                    Named(string.Concat(Enumerable.Repeat(key, 65))),
                    Named("My laptop"),
                    Named("Laptop "),
                    Named("　Laptop"),
                    Named("Laptop\ud83d"));
            })
            .TheTest
            .ShouldPass<NameOutcome>((because, outcome) =>
            {
                because.ItsTrue($"64 emoji are 64 code points, though 128 UTF-16 units ({outcome.SixtyFour})", outcome.SixtyFour is null);
                because.ItsTrue("65 emoji are one too many", outcome.SixtyFive is not null);
                because.ItsTrue($"a space inside the name is fine ({outcome.InnerSpace})", outcome.InnerSpace is null);
                because.ItsTrue("a trailing no-break space is refused", outcome.TrailingNoBreak is not null);
                because.ItsTrue("a leading ideographic space is refused", outcome.LeadingIdeographic is not null);
                because.ItsTrue("a lone surrogate is refused", outcome.LoneSurrogate is not null);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseALineOrParagraphSeparatorInsideAName()
    {
        When.A<AccountKeyChainVerifierShould>("encodes names with U+2028 and U+2029 inside them, and decodes a payload whose name carries one",
            () => this,
            _ =>
            {
                using TestDevice device = new TestDevice("Laptop");
                AccountKeyEntry Entry(string name) => new AccountKeyEntry(device.Fingerprint, 1, new string('a', 64), new AddDeviceOperation(device.Key with { Name = name }, null), AccountKeySigner.Device(device.Fingerprint));
                string? line = Encode(Entry("phone" + (char)0x2028 + "laptop"));
                string? paragraph = Encode(Entry("phone" + (char)0x2029 + "laptop"));
                string? control = Encode(Entry("phone laptop"));

                // A payload as a client following the old spec would sign it: the valid encoding of "phone laptop"
                // with the space replaced by U+2028's UTF-8 bytes. TaggedPayload.Build can't make it, so it's spliced.
                byte[] valid = AccountKeyEntryCodec.Encode(Entry("phone laptop")).Value!;
                byte[] spaced = System.Text.Encoding.UTF8.GetBytes("name:phone laptop");
                byte[] separated = System.Text.Encoding.UTF8.GetBytes("name:phone").Concat(new byte[] { 0xE2, 0x80, 0xA8 }).Concat(System.Text.Encoding.UTF8.GetBytes("laptop")).ToArray();
                int at = valid.AsSpan().IndexOf(spaced);
                byte[] spliced = at < 0 ? Array.Empty<byte>() : valid.Take(at).Concat(separated).Concat(valid.Skip(at + spaced.Length)).ToArray();
                string? decoded = at < 0 ? "the name line wasn't found" : AccountKeyEntryCodec.Decode(spliced).Error;
                return new SeparatorNameOutcome(line, paragraph, control, at >= 0, decoded);
            })
            .TheTest
            .ShouldPass<SeparatorNameOutcome>((because, outcome) =>
            {
                because.ItsTrue($"U+2028 inside a name is refused for the name ({outcome.Line})", (outcome.Line ?? string.Empty).StartsWith("name may not contain a line or paragraph separator", StringComparison.Ordinal));
                because.ItsTrue($"so is U+2029 ({outcome.Paragraph})", (outcome.Paragraph ?? string.Empty).StartsWith("name may not contain a line or paragraph separator", StringComparison.Ordinal));
                because.ItsTrue($"the same name with a space encodes ({outcome.Control})", outcome.Control is null);
                because.ItsTrue("the spliced payload was built", outcome.Spliced);
                because.ItsTrue($"and decoding it is refused for the same reason ({outcome.Decoded})", (outcome.Decoded ?? string.Empty).StartsWith("name may not contain a line or paragraph separator", StringComparison.Ordinal));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static string? Encode(AccountKeyEntry entry) => AccountKeyEntryCodec.Encode(entry).Error;

    private static AccountKeyChainVerifier VerifierAt(ProcessModes level) => AccountChainBuilder.Verifier(new AccountKeyChainOptions { ExpectedLevel = level });

    private static string Text(byte[] envelope) => Encoding.UTF8.GetString(AccountKeyEnvelopeCodec.Decode(envelope).Value!.Payload);

    /// <summary>An envelope holding this payload text, validly signed by the device, whether or not the text is an entry.</summary>
    private static byte[] Signed(string payloadText, TestDevice signer)
    {
        byte[] payload = Encoding.UTF8.GetBytes(payloadText);
        byte[] signature = AccountKeyDerSignature.Canonicalize(signer.DeviceKey.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        return AccountKeyEnvelopeCodec.Encode(AccountKeyEnvelope.Der(payload, signature)).Value!;
    }

    /// <summary>The same signature with a needless leading zero on r: valid BER, not strict DER.</summary>
    private static byte[] PadFirstInteger(byte[] der)
    {
        int rLength = der[3];
        List<byte> result = new List<byte> { 0x30, (byte)(der[1] + 1), 0x02, (byte)(rLength + 1), 0x00 };
        result.AddRange(der.Skip(4));
        return result.ToArray();
    }

    private static bool Throws<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (TException)
        {
            return true;
        }
    }

    [UnitTest]
    public void LetASoftwareKeyRemoveOrMarkOnlySoftwareKeys()
    {
        When.A<AccountKeyChainVerifierShould>("has a Software key remove and mark Software, Hardware and StrongBox keys (D8)",
            () => this,
            _ =>
            {
                using TestDevice laptop = new TestDevice("Laptop");
                using TestDevice phone = new TestDevice("Phone", DeviceKeyProtection.StrongBox);
                using TestDevice browser = new TestDevice("Browser", DeviceKeyProtection.Software);
                using TestDevice tablet = new TestDevice("Tablet", DeviceKeyProtection.Software);
                AccountChainBuilder Start() => new AccountChainBuilder(laptop)
                    .Add(new AddDeviceOperation(phone.Key, null), laptop)
                    .Add(new AddDeviceOperation(browser.Key, null), laptop)
                    .Add(new AddDeviceOperation(tablet.Key, null), laptop);
                List<string> results = new List<string>
                {
                    Refusal(Start().Add(new RemoveDeviceOperation(laptop.Fingerprint, AccountKeyRemovalReason.Retired, null), browser)),
                    Refusal(Start().Add(new RemoveDeviceOperation(phone.Fingerprint, AccountKeyRemovalReason.Compromised, 100), browser)),
                    Refusal(Start().Add(new RemoveDeviceOperation(phone.Fingerprint, AccountKeyRemovalReason.Retired, null), laptop)
                        .Add(new MarkCompromisedOperation(phone.Fingerprint, 100), browser)),
                    Refusal(Start().Add(new RemoveDeviceOperation(browser.Fingerprint, AccountKeyRemovalReason.Retired, null), browser)),
                    Refusal(Start().Add(new RemoveDeviceOperation(tablet.Fingerprint, AccountKeyRemovalReason.Compromised, 100), browser)),
                    Refusal(Start().Add(new RemoveDeviceOperation(tablet.Fingerprint, AccountKeyRemovalReason.Retired, null), laptop)
                        .Add(new MarkCompromisedOperation(tablet.Fingerprint, 100), browser)),
                    Refusal(Start().Add(new RemoveDeviceOperation(browser.Fingerprint, AccountKeyRemovalReason.Compromised, 100), phone)
                        .Add(new RemoveDeviceOperation(laptop.Fingerprint, AccountKeyRemovalReason.Retired, null), phone)),
                    Refusal(Start().Add(new MarkCompromisedOperation(laptop.Fingerprint, 100), browser)),
                    Refusal(Start().Add(new RemoveDeviceOperation(phone.Fingerprint, AccountKeyRemovalReason.Compromised, 100), laptop)
                        .Add(new MarkCompromisedOperation(phone.Fingerprint, 200), browser)),
                };
                return new RulesOutcome(results);
            })
            .TheTest
            .ShouldPass<RulesOutcome>((because, outcome) =>
            {
                string[] expected =
                {
                    "SoftwareKeyCannotRemoveHardware@4", "SoftwareKeyCannotRemoveHardware@4", "SoftwareKeyCannotRemoveHardware@5",
                    "Verified", "Verified", "Verified", "Verified",
                    "UnknownKey@4", "SoftwareKeyCannotRemoveHardware@5",
                };
                string[] cases =
                {
                    "a Software key can't remove a Hardware key", "or a StrongBox key", "or mark a removed StrongBox key compromised",
                    "it may remove itself", "or another Software key", "or mark a removed Software key compromised",
                    "and a StrongBox key may still remove a Software key and a Hardware key",
                    "the target lookup runs first: marking a current Hardware key is UnknownKey",
                    "and D8 runs before tightening: a later T on a compromised StrongBox key is D8, not WouldLoosenRemoval",
                };
                for (int index = 0; index < expected.Length; index++)
                {
                    because.ItsTrue($"{cases[index]}: {expected[index]} ({outcome.Results[index]})", outcome.Results[index] == expected[index]);
                }
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static string Refusal(AccountChainBuilder builder) => Describe(AccountChainBuilder.Verifier().Verify(builder.Chain));

    private static string Describe(AccountKeyVerification verification) => verification is AccountKeyVerification.Refused refused ? $"{refused.Code}@{refused.Seq}" : "Verified";

    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (ArgumentOutOfRangeException)
        {
            return true;
        }
    }

    /// <summary>An EC2 P-256 COSE_Key for a key: {1: 2, 3: -7, -1: 1, -2: x, -3: y}.</summary>
    private static byte[] CoseKeyFor(ECDsa key)
    {
        ECParameters parameters = key.ExportParameters(false);
        return Convert.FromHexString("a5010203262001215820").Concat(parameters.Q.X!).Concat(Convert.FromHexString("225820")).Concat(parameters.Q.Y!).ToArray();
    }

    /// <summary>The same P-256 key with its point compressed: a valid encoding, but not the canonical one.</summary>
    private static byte[] CompressedFormOf(byte[] namedCurveSpki)
    {
        byte[] point = namedCurveSpki[^65..];
        byte[] prefix = Convert.FromHexString("3039301306072a8648ce3d020106082a8648ce3d030107032200");
        return prefix.Append((byte)(2 + (point[64] & 1))).Concat(point[1..33]).ToArray();
    }

    private sealed record LevelOutcome(string AtItsOwnLevel, ProcessModes? StateLevel, string AtDev, string AtProd, string ProdAtProd, string Missing, string Unknown,
        string OtherSpelling, string OnAddDevice, bool ResetWithLevelDecodes, bool LevelAfterProtection, string? BadLevelEncode, bool BadExpectedLevelThrows, bool OnlyThreeNames);

    private sealed record RoundTripOutcome(int Expected, int RoundTripped, bool Genesis);

    private sealed record LowSOutcome(bool FoundHigh, bool BothVerify, bool LowIsCanonical, bool CanonicalizeIsIdempotent, bool LooseFormsAccepted, string Refusal, bool GarbageThrows);

    private sealed record SeparatorNameOutcome(string? Line, string? Paragraph, string? Control, bool Spliced, string? Decoded);

    private sealed record NameOutcome(string? SixtyFour, string? SixtyFive, string? InnerSpace, string? TrailingNoBreak, string? LeadingIdeographic, string? LoneSurrogate);

    private sealed record RefusedEncodingOutcome(int Attempted, int Refused, string Errors);

    private sealed record FoldOutcome(string Verification, bool AccountIsGenesis, long HeadSeq, bool OnlyPhone, int Recoveries, int Links,
        AccountKeyStatus Laptop, AccountKeyStatus LaptopRequest, AccountKeyStatus Browser, AccountKeyStatus PhoneRequest, AccountKeyStatus Never, bool HashesKept);

    private sealed record RulesOutcome(IReadOnlyList<string> Results);

    private sealed record ListedOutcome(bool Verified, bool GenesisIsLaptop, AccountKeyStatusKind LaptopRequestStatus, bool AddedIsPhone, bool RemovalListsNone, bool OutOfRangeGivesNone);

    private sealed record LastDeviceOutcome(bool RemovedVerifies, int DevicesLeft, string Afterwards);

    private sealed record LimitsOutcome(string Passkey, string Reset, string WrongKind, string Empty, string TooMany, string TooLarge, bool BadOptionsThrow);
}
