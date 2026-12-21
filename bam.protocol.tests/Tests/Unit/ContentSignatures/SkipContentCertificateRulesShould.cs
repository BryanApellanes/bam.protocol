using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Bam;
using Bam.Encryption;
using Bam.Protocol.Accounts;
using Bam.Protocol.ContentSignatures;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.ContentSignatures;

/// <summary>
/// The SKIP content certificate rules (socialkeyinfrastructure.io#77) against bam.protocol's vectors
/// (spec/vectors/content-signature.json and account-key-chain.json) and certificates minted here from the vector keys.
/// The vector account's chain: device a (seq 0) was retired at seq 7 and marked compromised since 1764460800 at seq 8;
/// device b (seq 1) is current and is the vectors' signer; device s (seq 4) was removed as compromised at seq 9.
/// </summary>
[UnitTestMenu("SKIP content certificate rules Should", Selector = "skipcert")]
public class SkipContentCertificateRulesShould : UnitTestMenuContainer
{
    [UnitTest]
    public void AcceptTheValidVectorsAtTheSignersTime()
    {
        When.A<SkipContentCertificateRulesShould>("verifies every valid content-signature vector through the SKIP rules",
            () => this,
            _ =>
            {
                using JsonDocument content = LoadVectors("content-signature.json");
                List<string> problems = new List<string>();
                int count = 0;
                foreach (JsonElement vector in content.RootElement.GetProperty("valid").EnumerateArray())
                {
                    count++;
                    ContentSignatureResult result = Verify(Rules(), Bytes(vector, "contentBase64"), Bytes(vector, "envelopeBase64"));
                    long expected = vector.GetProperty("expect").GetProperty("referenceTime").GetInt64();
                    if (result.Refusal != ContentSignatureRefusal.None || result.ReferenceTime.ToUnixTimeSeconds() != expected || result.TimeFromReceipt)
                    {
                        problems.Add($"{vector.GetProperty("name").GetString()}: {result.Refusal} {result.CertificateCode} {result.Message}");
                    }
                }

                return new VectorOutcome(count, problems.ToArray());
            })
            .TheTest
            .ShouldPass<VectorOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the vectors have valid signatures to check ({outcome.Count})", outcome.Count > 0);
                because.ItsTrue($"each verifies at its signed time, which only the signer asserts ({string.Join("; ", outcome.Problems)})", outcome.Problems.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AskTheChainSourceForTheChainRefsSeq()
    {
        When.A<SkipContentCertificateRulesShould>("verifies the first valid vector, whose certificates name device b's entry (seq 1)",
            () => this,
            _ =>
            {
                using JsonDocument content = LoadVectors("content-signature.json");
                using JsonDocument chain = LoadVectors("account-key-chain.json");
                AccountKeyChain envelopes = new AccountKeyChain(chain.RootElement.GetProperty("chain").EnumerateArray().Select(entry => Bytes(entry, "envelopeBase64")).ToList());
                VectorChainSource source = new VectorChainSource(envelopes);
                JsonElement vector = content.RootElement.GetProperty("valid")[0];
                ContentSignatureResult result = Verify(new SkipContentCertificateRules(source, new NoTrustedReceipts(), new DetachedSignatureVerifier(), VectorLevelOptions()),
                    Bytes(vector, "contentBase64"), Bytes(vector, "envelopeBase64"));
                return new ChainSourceOutcome(result.Refusal, source.MinimumHeadSeqs.ToArray(), source.CallsWithoutSeq);
            })
            .TheTest
            .ShouldPass<ChainSourceOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the signature verifies ({outcome.Refusal})", outcome.Refusal == ContentSignatureRefusal.None);
                because.ItsTrue($"the source is asked once, for a chain reaching the chainRef's seq, so a caching source can answer from its cache ({string.Join(",", outcome.MinimumHeadSeqs)})",
                    outcome.MinimumHeadSeqs.SequenceEqual(new long[] { 1 }));
                because.ItsTrue($"and never through the overload without a seq ({outcome.CallsWithoutSeq})", outcome.CallsWithoutSeq == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void VerifyThroughASourceThatIgnoresTheSeq()
    {
        When.A<SkipContentCertificateRulesShould>("verifies the first valid vector through a source that only implements the lookup without a seq",
            () => this,
            _ =>
            {
                using JsonDocument content = LoadVectors("content-signature.json");
                using JsonDocument chain = LoadVectors("account-key-chain.json");
                AccountKeyChain envelopes = new AccountKeyChain(chain.RootElement.GetProperty("chain").EnumerateArray().Select(entry => Bytes(entry, "envelopeBase64")).ToList());
                SeqlessChainSource source = new SeqlessChainSource(envelopes);
                JsonElement vector = content.RootElement.GetProperty("valid")[0];
                ContentSignatureResult result = Verify(new SkipContentCertificateRules(source, new NoTrustedReceipts(), new DetachedSignatureVerifier(), VectorLevelOptions()),
                    Bytes(vector, "contentBase64"), Bytes(vector, "envelopeBase64"));
                return new SeqlessOutcome(result.Refusal, source.Calls);
            })
            .TheTest
            .ShouldPass<SeqlessOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the signature verifies ({outcome.Refusal})", outcome.Refusal == ContentSignatureRefusal.None);
                because.ItsTrue($"the interface's default sends the rules' seq lookup to the overload without a seq, once ({outcome.Calls})", outcome.Calls == 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseEachProcessCertificateTheVectorsRefuse()
    {
        When.A<SkipContentCertificateRulesShould>("checks each processCertificatesRefused vector in the process certificate's place",
            () => this,
            _ =>
            {
                using JsonDocument content = LoadVectors("content-signature.json");
                JsonElement valid = content.RootElement.GetProperty("valid")[0];
                List<string> accepted = new List<string>();
                Dictionary<string, string> codes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JsonElement refused in content.RootElement.GetProperty("processCertificatesRefused").GetProperty("certificates").EnumerateArray())
                {
                    string name = refused.GetProperty("name").GetString()!;
                    ContentCertificateVerdict verdict = CheckWithProcessCertificate(Rules(), Bytes(valid, "envelopeBase64"), Bytes(refused, "certificateBase64"));
                    if (verdict.Accepted)
                    {
                        accepted.Add(name);
                    }
                    else
                    {
                        codes[name] = verdict.Code!;
                    }
                }

                return new RefusedCertificatesOutcome(codes.Count + accepted.Count, accepted.ToArray(), codes);
            })
            .TheTest
            .ShouldPass<RefusedCertificatesOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the vectors list eight process certificates to refuse ({outcome.Count})", outcome.Count == 8);
                because.ItsTrue($"the rules refuse every one ({string.Join("; ", outcome.Accepted)})", outcome.Accepted.Length == 0);
                because.ItsTrue("a certificate authority is refused as one", Code(outcome, "a certificate authority") == SkipCertificateRefusal.ProcessCertificateIsCa);
                because.ItsTrue("so is one valid a second longer than 24 hours", Code(outcome, "valid for 24 hours and one second") == SkipCertificateRefusal.ProcessValidityTooLong);
                because.ItsTrue("one without a chainRef has none to anchor it", Code(outcome, "no chainRef") == SkipCertificateRefusal.NoChainRef);
                because.ItsTrue("nor does one whose chainRef isn't critical", Code(outcome, "chainRef not critical") == SkipCertificateRefusal.NoChainRef);
                because.ItsTrue("one the device key signed wasn't issued by the request key", Code(outcome, "signed by the device key, not the request key") == SkipCertificateRefusal.NotIssuedByRequestKey);
                because.ItsTrue("an unknown critical extension is outside the allow-list", Code(outcome, "an unknown critical extension") == SkipCertificateRefusal.CriticalExtensionNotAllowed);
                because.ItsTrue("an extension listed twice is refused", Code(outcome, "keyUsage repeated") == SkipCertificateRefusal.DuplicateExtension);
                because.ItsTrue($"the device certificate in part 3 is held to the process profile and refused ({Code(outcome, "the device certificate, offered as a process certificate")})",
                    Code(outcome, "the device certificate, offered as a process certificate") == SkipCertificateRefusal.NotIssuedByRequestKey);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AnchorMintedCertificatesInTheAccountChain()
    {
        When.A<SkipContentCertificateRulesShould>("signs with minted process and device certificates and checks each rule",
            () => this,
            _ =>
            {
                using JsonDocument chain = LoadVectors("account-key-chain.json");
                using ECDsa deviceB = Key(chain, "account device b");
                using ECDsa requestB = Key(chain, "account request b");
                using ECDsa deviceS = Key(chain, "account device s");
                using ECDsa stranger = Key(chain, "account device x");
                using ECDsa processKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                AccountChainRef seq1 = Reference(chain, 1);
                AccountChainRef seq4 = Reference(chain, 4);
                DateTimeOffset signed = DateTimeOffset.FromUnixTimeSeconds(1765587600);
                byte[] device = Mint(deviceB, deviceB, "CN=Phone", "CN=Phone", seq1, signed.AddDays(-30), signed.AddDays(365));
                byte[] process = Mint(processKey, requestB, "CN=process", "CN=Phone", seq1, signed.AddHours(-1), signed.AddHours(11));

                ContentSignatureResult good = SignAndVerify(Rules(), processKey, process, device, signed);
                ContentSignatureResult expiredProcess = SignAndVerify(Rules(), processKey, Mint(processKey, requestB, "CN=process", "CN=Phone", seq1, signed.AddHours(-13), signed.AddHours(-1)), device, signed);
                ContentSignatureResult notYetDevice = SignAndVerify(Rules(), processKey, process, Mint(deviceB, deviceB, "CN=Phone", "CN=Phone", seq1, signed.AddMinutes(1), signed.AddDays(365)), signed);
                ContentSignatureResult wrongAccount = SignAndVerify(Rules(), processKey, process, Mint(deviceB, deviceB, "CN=Phone", "CN=Phone", seq1 with { AccountId = new string('a', 64) }, signed.AddDays(-30), signed.AddDays(365)), signed);
                ContentSignatureResult otherDevice = SignAndVerify(Rules(), processKey, process, Mint(deviceS, deviceS, "CN=Browser", "CN=Browser", seq4, signed.AddDays(-30), signed.AddDays(365)), signed);
                ContentSignatureResult strangerDevice = SignAndVerify(Rules(), processKey, process, Mint(stranger, stranger, "CN=Phone", "CN=Phone", seq1, signed.AddDays(-30), signed.AddDays(365)), signed);
                ContentSignatureResult deviceSignedByAnother = SignAndVerify(Rules(), processKey, process, Mint(deviceB, stranger, "CN=Phone", "CN=Phone", seq1, signed.AddDays(-30), signed.AddDays(365)), signed);
                ContentSignatureResult unknownCritical = SignAndVerify(Rules(), processKey, process, Mint(deviceB, deviceB, "CN=Phone", "CN=Phone", seq1, signed.AddDays(-30), signed.AddDays(365), new X509Extension("1.3.6.1.4.1.64015.1.99", new byte[] { 0x05, 0x00 }, true)), signed);
                ContentSignatureResult noChain = SignAndVerify(new SkipContentCertificateRules(new VectorChainSource(null), new NoTrustedReceipts(), new DetachedSignatureVerifier(), VectorLevelOptions()), processKey, process, device, signed);
                AccountKeyChain withoutGenesis = new AccountKeyChain(chain.RootElement.GetProperty("chain").EnumerateArray().Skip(1).Select(entry => Bytes(entry, "envelopeBase64")).ToList());
                ContentSignatureResult brokenChain = SignAndVerify(new SkipContentCertificateRules(new VectorChainSource(withoutGenesis), new NoTrustedReceipts(), new DetachedSignatureVerifier(), VectorLevelOptions()), processKey, process, device, signed);
                using ECDsa p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
                ContentSignatureResult otherCurve = SignAndVerify(Rules(), processKey, process, Mint(p384, p384, "CN=Phone", "CN=Phone", seq1, signed.AddDays(-30), signed.AddDays(365)), signed);
                return new MintedOutcome(good, expiredProcess, notYetDevice, wrongAccount, otherDevice, strangerDevice, deviceSignedByAnother, unknownCritical, noChain, brokenChain, otherCurve);
            })
            .TheTest
            .ShouldPass<MintedOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a process certificate the request key issued, with its device's certificate, verifies ({Describe(outcome.Good)})",
                    outcome.Good.Refusal == ContentSignatureRefusal.None && !outcome.Good.TimeFromReceipt);
                because.ItsTrue($"a process certificate expired at the signing time is refused ({Describe(outcome.ExpiredProcess)})", IsRefused(outcome.ExpiredProcess, SkipCertificateRefusal.ProcessCertificateNotValid));
                because.ItsTrue($"a device certificate not yet valid at the signing time is refused ({Describe(outcome.NotYetDevice)})", IsRefused(outcome.NotYetDevice, SkipCertificateRefusal.DeviceCertificateNotValid));
                because.ItsTrue($"a device certificate naming another account is refused ({Describe(outcome.WrongAccount)})", IsRefused(outcome.WrongAccount, SkipCertificateRefusal.WrongAccount));
                because.ItsTrue($"a device certificate of another device than the process certificate's is refused ({Describe(outcome.OtherDevice)})", IsRefused(outcome.OtherDevice, SkipCertificateRefusal.DeviceMismatch));
                because.ItsTrue($"a key the entry didn't list can't pass as the device ({Describe(outcome.StrangerDevice)})", IsRefused(outcome.StrangerDevice, SkipCertificateRefusal.KeyNotListedThere));
                because.ItsTrue($"a device certificate its own key didn't sign is refused ({Describe(outcome.DeviceSignedByAnother)})", IsRefused(outcome.DeviceSignedByAnother, SkipCertificateRefusal.DeviceNotSelfSigned));
                because.ItsTrue($"a chainRef certificate with a second, unknown critical extension is refused ({Describe(outcome.UnknownCritical)})", IsRefused(outcome.UnknownCritical, SkipCertificateRefusal.CriticalExtensionNotAllowed));
                because.ItsTrue($"without the account's chain nothing is anchored ({Describe(outcome.NoChain)})", IsRefused(outcome.NoChain, SkipCertificateRefusal.ChainNotFound));
                because.ItsTrue($"a chain that doesn't verify from genesis anchors nothing either ({Describe(outcome.BrokenChain)})", IsRefused(outcome.BrokenChain, SkipCertificateRefusal.ChainRefused));
                because.ItsTrue($"a device key off P-256 is refused before any parser reads it ({Describe(outcome.OtherCurve)})", IsRefused(outcome.OtherCurve, SkipCertificateRefusal.UnsupportedKey));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void HoldTheChainToTheLevelTheRulesExpect()
    {
        When.A<SkipContentCertificateRulesShould>("checks one good post against rules expecting each level",
            () => this,
            _ =>
            {
                using JsonDocument chain = LoadVectors("account-key-chain.json");
                using ECDsa deviceB = Key(chain, "account device b");
                using ECDsa requestB = Key(chain, "account request b");
                using ECDsa processKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                AccountChainRef seq1 = Reference(chain, 1);
                DateTimeOffset signed = DateTimeOffset.FromUnixTimeSeconds(1765587600);
                byte[] device = Mint(deviceB, deviceB, "CN=Phone", "CN=Phone", seq1, signed.AddDays(-30), signed.AddDays(365));
                byte[] process = Mint(processKey, requestB, "CN=process", "CN=Phone", seq1, signed.AddHours(-1), signed.AddHours(11));
                SkipContentCertificateRules rules(AccountKeyChainOptions options) => new SkipContentCertificateRules(new VectorChainSource(null), new NoTrustedReceipts(), new DetachedSignatureVerifier(), options);
                return new LevelOutcome(
                    chain.RootElement.GetProperty("level").GetString(),
                    SignAndVerify(Rules(), processKey, process, device, signed),
                    SignAndVerify(Rules(level: ProcessModes.Test), processKey, process, device, signed),
                    SignAndVerify(Rules(level: ProcessModes.Prod), processKey, process, device, signed),
                    Throws<ArgumentNullException>(() => rules(null!)),
                    Throws<ArgumentOutOfRangeException>(() => rules(new AccountKeyChainOptions { ExpectedLevel = (ProcessModes)7 })));
            })
            .TheTest
            .ShouldPass<LevelOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the vector chain is a dev chain ({outcome.VectorLevel})", outcome.VectorLevel == "dev");
                because.ItsTrue($"rules expecting the chain's own level verify the post ({Describe(outcome.AtItsLevel)})", outcome.AtItsLevel.Refusal == ContentSignatureRefusal.None);
                because.ItsTrue($"rules expecting test chains refuse it at genesis as WrongLevel ({Describe(outcome.AtTest)})",
                    IsRefused(outcome.AtTest, SkipCertificateRefusal.ChainRefused) && outcome.AtTest.Message!.Contains("seq 0: WrongLevel", StringComparison.Ordinal));
                because.ItsTrue($"and so do rules expecting prod chains ({Describe(outcome.AtProd)})",
                    IsRefused(outcome.AtProd, SkipCertificateRefusal.ChainRefused) && outcome.AtProd.Message!.Contains("seq 0: WrongLevel", StringComparison.Ordinal));
                because.ItsTrue("the rules can't be built without chain options", outcome.NoOptionsThrows);
                because.ItsTrue("or with a level outside dev, test and prod", outcome.BadLevelThrows);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseARemovedKeyUnlessAReceiptPredatesTheCompromise()
    {
        When.A<SkipContentCertificateRulesShould>("signs with device a, which the chain marks compromised since 1764460800",
            () => this,
            _ =>
            {
                using JsonDocument chain = LoadVectors("account-key-chain.json");
                using ECDsa deviceA = Key(chain, "account device a");
                using ECDsa requestA = Key(chain, "account request a");
                using ECDsa processKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                AccountChainRef seq0 = Reference(chain, 0);
                DateTimeOffset since = DateTimeOffset.FromUnixTimeSeconds(1764460800);
                DateTimeOffset signed = since.AddHours(-2);
                byte[] device = Mint(deviceA, deviceA, "CN=Laptop", "CN=Laptop", seq0, signed.AddDays(-30), signed.AddDays(365));
                byte[] process = Mint(processKey, requestA, "CN=process", "CN=Laptop", seq0, signed.AddHours(-1), signed.AddHours(11));

                ContentSignatureResult withoutReceipt = SignAndVerify(Rules(), processKey, process, device, signed);
                ContentSignatureResult receiptBefore = SignAndVerify(Rules(new FixedReceiptTime(signed.AddMinutes(5))), processKey, process, device, signed);
                ContentSignatureResult receiptAfter = SignAndVerify(Rules(new FixedReceiptTime(since.AddSeconds(1))), processKey, process, device, signed);
                return new RemovedOutcome(withoutReceipt, receiptBefore, receiptAfter, signed.AddMinutes(5));
            })
            .TheTest
            .ShouldPass<RemovedOutcome>((because, outcome) =>
            {
                because.ItsTrue($"without a receipt, the signer's own date can't save a compromised key ({Describe(outcome.WithoutReceipt)})", IsRefused(outcome.WithoutReceipt, SkipCertificateRefusal.KeyRemoved));
                because.ItsTrue($"a receipt dated before the compromise keeps the content ({Describe(outcome.ReceiptBefore)})",
                    outcome.ReceiptBefore.Refusal == ContentSignatureRefusal.None && outcome.ReceiptBefore.TimeFromReceipt && outcome.ReceiptBefore.ReferenceTime == outcome.ReceiptTime);
                because.ItsTrue($"a receipt dated after it doesn't ({Describe(outcome.ReceiptAfter)})", IsRefused(outcome.ReceiptAfter, SkipCertificateRefusal.KeyRemoved));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseCertificatesNestedToThePartLimitAndStayAlive()
    {
        When.A<SkipContentCertificateRulesShould>("checks certificates nested to the 65 536-byte part limit, including one the account's own device key signed",
            () => this,
            _ =>
            {
                using JsonDocument content = LoadVectors("content-signature.json");
                using JsonDocument chain = LoadVectors("account-key-chain.json");
                using ECDsa stranger = Key(chain, "account device x");
                using ECDsa deviceB = Key(chain, "account device b");
                JsonElement valid = content.RootElement.GetProperty("valid")[0];
                JsonElement signer = content.RootElement.GetProperty("signer");
                byte[] envelope = Bytes(valid, "envelopeBase64");
                DateTimeOffset signed = VectorSigned(envelope);
                byte[] processSpki = Base64Url(signer.GetProperty("processKey").GetProperty("spkiBase64Url").GetString()!);
                byte[] deviceBSpki = deviceB.ExportSubjectPublicKeyInfo();
                AccountChainRef seq1 = Reference(chain, 1);
                byte[] phone = FlatName("Phone");

                Dictionary<string, byte[]> certificates = new Dictionary<string, byte[]>(StringComparer.Ordinal)
                {
                    ["a process certificate with a nested issuer, signed by a stranger"] = RawCertificate(processSpki, stranger, seq1, NestedName(61000), FlatName("nested"), signed.AddHours(-1), signed.AddHours(11)),
                    ["a device certificate with a nested issuer, signed by a stranger"] = RawCertificate(stranger.ExportSubjectPublicKeyInfo(), stranger, seq1, NestedName(61000), FlatName("nested"), signed.AddDays(-1), signed.AddDays(365)),
                    ["a self-issued device certificate with nested names, signed by listed device b"] = RawCertificate(deviceBSpki, deviceB, seq1, NestedName(30400), NestedName(30400), signed.AddDays(-1), signed.AddDays(365)),
                    ["a device certificate signed by device b, nested in a non-critical extension"] = RawCertificate(deviceBSpki, deviceB, seq1, phone, phone, signed.AddDays(-1), signed.AddDays(365), Extension("1.3.6.1.4.1.64015.1.98", NestedSequences(61000))),
                };

                Dictionary<string, string?> codes = new Dictionary<string, string?>(StringComparer.Ordinal);
                Dictionary<string, int> sizes = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, byte[]> certificate in certificates)
                {
                    bool isProcess = certificate.Key.StartsWith("a process", StringComparison.Ordinal);
                    ContentCertificateVerdict verdict = isProcess
                        ? CheckWithProcessCertificate(Rules(), envelope, certificate.Value)
                        : CheckWithDeviceCertificate(Rules(), envelope, certificate.Value);
                    codes[certificate.Key] = verdict.Accepted ? null : verdict.Code;
                    sizes[certificate.Key] = certificate.Value.Length;
                }

                byte[] atTheCap = RawCertificate(deviceBSpki, deviceB, seq1, phone, phone, signed.AddDays(-1), signed.AddDays(365), Extension("1.3.6.1.4.1.64015.1.98", NestedSequences(SkipCertificateProfile.MaximumOtherExtensionBytes)));
                ContentCertificateVerdict built = CheckWithDeviceCertificate(Rules(), envelope, atTheCap);
                return new NestedOutcome(codes, sizes, SkipCertificateFields.Read(atTheCap)!.Extensions[^1].Value.Length, built.Accepted, built.Code);
            })
            .TheTest
            .ShouldPass<NestedOutcome>((because, outcome) =>
            {
                foreach (KeyValuePair<string, int> size in outcome.Sizes)
                {
                    because.ItsTrue($"{size.Key} fills a part ({size.Value} bytes)", size.Value > 60000 && size.Value <= 65536);
                }

                string expectedNames = SkipCertificateRefusal.MalformedName;
                foreach (KeyValuePair<string, string?> code in outcome.Codes)
                {
                    string expected = code.Key.Contains("extension", StringComparison.Ordinal) ? SkipCertificateRefusal.ExtensionTooLarge : expectedNames;
                    because.ItsTrue($"{code.Key} is refused by its shape, before any platform build, and the process lives ({code.Value})", code.Value == expected);
                }

                because.ItsTrue($"a device-b certificate nested to the extension cap ({outcome.CapBytes} bytes) reaches the platform build and gets a verdict back ({(outcome.CapAccepted ? "accepted" : outcome.CapCode)})",
                    outcome.CapBytes <= SkipCertificateProfile.MaximumOtherExtensionBytes && outcome.CapBytes > 1000 && (outcome.CapAccepted || outcome.CapCode == SkipCertificateRefusal.DevicePathRefused));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAnyDeclaredAlgorithmButEcdsaWithSha256()
    {
        When.A<SkipContentCertificateRulesShould>("checks process certificates signed with SHA-256 by request key b but declaring other algorithms",
            () => this,
            _ =>
            {
                using JsonDocument content = LoadVectors("content-signature.json");
                using JsonDocument chain = LoadVectors("account-key-chain.json");
                using ECDsa requestB = Key(chain, "account request b");
                JsonElement signer = content.RootElement.GetProperty("signer");
                byte[] envelope = Bytes(content.RootElement.GetProperty("valid")[0], "envelopeBase64");
                DateTimeOffset signed = VectorSigned(envelope);
                byte[] processSpki = Base64Url(signer.GetProperty("processKey").GetProperty("spkiBase64Url").GetString()!);
                AccountChainRef seq1 = Reference(chain, 1);

                ContentCertificateVerdict control = CheckWithProcessCertificate(Rules(), envelope,
                    RawCertificate(processSpki, requestB, seq1, FlatName("process"), FlatName("Phone"), signed.AddHours(-1), signed.AddHours(11)));
                ContentCertificateVerdict sha384 = CheckWithProcessCertificate(Rules(), envelope,
                    RawCertificate(processSpki, requestB, seq1, FlatName("process"), FlatName("Phone"), signed.AddHours(-1), signed.AddHours(11), EcdsaWithSha384Oid, EcdsaWithSha384Oid));
                ContentCertificateVerdict mismatched = CheckWithProcessCertificate(Rules(), envelope,
                    RawCertificate(processSpki, requestB, seq1, FlatName("process"), FlatName("Phone"), signed.AddHours(-1), signed.AddHours(11), ContentSignatureCertificates.EcdsaWithSha256Oid, EcdsaWithSha384Oid));
                return new AlgorithmOutcome(control.Accepted, control.Code, sha384.Code, mismatched.Code);
            })
            .TheTest
            .ShouldPass<AlgorithmOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the same certificate declaring ecdsa-with-SHA256 in both fields is accepted ({outcome.ControlCode})", outcome.ControlAccepted);
                because.ItsTrue($"one declaring ecdsa-with-SHA384 in both fields is refused ({outcome.Sha384Code})", outcome.Sha384Code == SkipCertificateRefusal.UnsupportedSignatureAlgorithm);
                because.ItsTrue($"so is one whose two fields differ ({outcome.MismatchedCode})", outcome.MismatchedCode == SkipCertificateRefusal.UnsupportedSignatureAlgorithm);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseTimesPastTheYear9999InsteadOfThrowing()
    {
        When.A<SkipContentCertificateRulesShould>("checks a payload signed at 2^53 - 1, and receipts against a compromisedSince past the year 9999",
            () => this,
            _ =>
            {
                using JsonDocument content = LoadVectors("content-signature.json");
                byte[] envelope = Bytes(content.RootElement.GetProperty("valid")[0], "envelopeBase64");
                ContentSignatureEnvelope decoded = ContentSignatureEnvelopeCodec.Decode(envelope).Value!;
                ContentCertificateVerdict farFuture = Check(Rules(), decoded, 9007199254740991L);
                DateTimeOffset receipt = DateTimeOffset.FromUnixTimeSeconds(1764460800);
                bool[] predates =
                [
                    SkipContentCertificateRules.ReceiptPredatesCompromise(receipt, 1764460801),
                    SkipContentCertificateRules.ReceiptPredatesCompromise(receipt, 1764460800),
                    SkipContentCertificateRules.ReceiptPredatesCompromise(receipt, 9007199254740991L),
                    SkipContentCertificateRules.ReceiptPredatesCompromise(null, 1764460801),
                    SkipContentCertificateRules.ReceiptPredatesCompromise(receipt, null),
                ];
                return new FarFutureOutcome(farFuture.Accepted, farFuture.Code, predates);
            })
            .TheTest
            .ShouldPass<FarFutureOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a payload signed at 2^53 - 1 is refused, not thrown ({outcome.SignedCode})", !outcome.SignedAccepted && outcome.SignedCode == SkipCertificateRefusal.ProcessCertificateNotValid);
                because.ItsTrue("a receipt a second before compromisedSince predates it", outcome.Predates[0]);
                because.ItsTrue("one at compromisedSince doesn't", !outcome.Predates[1]);
                because.ItsTrue("a compromisedSince past the year 9999 fails closed instead of throwing", !outcome.Predates[2]);
                because.ItsTrue("no receipt predates nothing", !outcome.Predates[3]);
                because.ItsTrue("no compromisedSince is never predated", !outcome.Predates[4]);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void HoldNamesAndSerialsToSkipsFlatShape()
    {
        When.A<SkipContentCertificateRulesShould>("reads names (as the issuer) and serial numbers under the byte caps, shaped every way the profile counts",
            () => this,
            _ =>
            {
                using JsonDocument content = LoadVectors("content-signature.json");
                using JsonDocument chain = LoadVectors("account-key-chain.json");
                using ECDsa deviceB = Key(chain, "account device b");
                byte[] envelope = Bytes(content.RootElement.GetProperty("valid")[0], "envelopeBase64");
                DateTimeOffset signed = VectorSigned(envelope);
                byte[] deviceBSpki = deviceB.ExportSubjectPublicKeyInfo();
                AccountChainRef seq1 = Reference(chain, 1);
                byte[] phone = FlatName("Phone");

                byte[] smallNested = NestedName(900);
                ContentCertificateVerdict nestedVerdict = CheckWithDeviceCertificate(Rules(), envelope,
                    RawCertificate(deviceBSpki, deviceB, seq1, smallNested, smallNested, signed.AddDays(-1), signed.AddDays(365)));

                (string Oid, byte[] Value)[] one = [("2.5.4.3", Text(UniversalTagNumber.UTF8String, "Phone"))];
                Dictionary<string, byte[]> names = new Dictionary<string, byte[]>(StringComparer.Ordinal)
                {
                    ["a realistic name: CN, O and C as UTF8 and Printable strings"] = NameOf(one,
                        [("2.5.4.10", Text(UniversalTagNumber.UTF8String, "Three Headz"))], [("2.5.4.6", Text(UniversalTagNumber.PrintableString, "US"))]),
                    ["16 RDNs"] = NameOf(Enumerable.Range(0, 16).Select(_ => one).ToArray()),
                    ["8 attributes in one RDN"] = NameOf(CommonNames(8)),
                    ["an empty issuer"] = NameOf(),
                    ["17 RDNs"] = NameOf(Enumerable.Range(0, 17).Select(_ => one).ToArray()),
                    ["9 attributes in one RDN"] = NameOf(CommonNames(9)),
                    ["an RDN with no attributes"] = NameOf(Array.Empty<(string Oid, byte[] Value)>()),
                    ["an INTEGER value"] = NameOf([("2.5.4.3", new byte[] { 0x02, 0x01, 0x05 })]),
                    ["an OCTET STRING value"] = NameOf([("2.5.4.3", new byte[] { 0x04, 0x01, 0x41 })]),
                    ["a context-specific value"] = NameOf([("2.5.4.3", new byte[] { 0x80, 0x01, 0x41 })]),
                    ["a constructed UTF8String value"] = NameOf([("2.5.4.3", new byte[] { 0x2C, 0x03, 0x0C, 0x01, 0x41 })]),
                };

                Dictionary<string, bool> flat = new Dictionary<string, bool>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, byte[]> name in names)
                {
                    SkipCertificateFields? fields = SkipCertificateFields.Read(RawCertificate(deviceBSpki, deviceB, seq1, name.Value, phone, signed.AddDays(-1), signed.AddDays(365)));
                    flat[name.Key] = fields?.HasFlatNames() == true;
                }

                bool emptySubject = SkipCertificateFields.Read(RawCertificate(deviceBSpki, deviceB, seq1, phone, NameOf(), signed.AddDays(-1), signed.AddDays(365)))?.HasFlatNames() == true;
                string sha256 = ContentSignatureCertificates.EcdsaWithSha256Oid;
                byte[] twentyOctets = [0x02, 0x14, 0x7F, .. Enumerable.Repeat((byte)0x01, 19)];
                byte[] twentyOneOctets = [0x02, 0x15, 0x7F, .. Enumerable.Repeat((byte)0x01, 20)];
                byte[] octetStringSerial = [0x04, 0x01, 0x01];
                bool serialAtCap = SkipCertificateFields.Read(RawCertificateWithSerial(deviceBSpki, deviceB, seq1, phone, phone, signed.AddDays(-1), signed.AddDays(365), sha256, sha256, twentyOctets, [])) is not null;
                bool serialPastCap = SkipCertificateFields.Read(RawCertificateWithSerial(deviceBSpki, deviceB, seq1, phone, phone, signed.AddDays(-1), signed.AddDays(365), sha256, sha256, twentyOneOctets, [])) is not null;
                bool serialNotInteger = SkipCertificateFields.Read(RawCertificateWithSerial(deviceBSpki, deviceB, seq1, phone, phone, signed.AddDays(-1), signed.AddDays(365), sha256, sha256, octetStringSerial, [])) is not null;
                return new NameShapeOutcome(smallNested.Length, nestedVerdict.Accepted, nestedVerdict.Code, flat, emptySubject, serialAtCap, serialPastCap, serialNotInteger);
            })
            .TheTest
            .ShouldPass<NameShapeOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a device-b-signed certificate whose names nest inside the byte cap ({outcome.NestedNameBytes} bytes) is refused by the attribute rules ({outcome.NestedCode})",
                    outcome.NestedNameBytes <= SkipCertificateFields.MaximumNameBytes && !outcome.NestedAccepted && outcome.NestedCode == SkipCertificateRefusal.MalformedName);
                foreach (KeyValuePair<string, bool> name in outcome.Flat)
                {
                    bool expected = name.Key.StartsWith("a realistic", StringComparison.Ordinal) || name.Key is "16 RDNs" or "8 attributes in one RDN";
                    because.ItsTrue($"{name.Key} is {(expected ? "accepted" : "refused")} as a name", name.Value == expected);
                }

                because.ItsTrue("an empty subject is accepted, as RFC 5280 allows", outcome.EmptySubject);
                because.ItsTrue("a 20-octet serial number reads", outcome.SerialAtCap);
                because.ItsTrue("a 21-octet one doesn't", !outcome.SerialPastCap);
                because.ItsTrue("nor does a serial number that isn't an INTEGER", !outcome.SerialNotInteger);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReadCertificateFieldsStrictly()
    {
        When.A<SkipContentCertificateRulesShould>("reads minted, truncated and trailing-byte certificates",
            () => this,
            _ =>
            {
                using JsonDocument chain = LoadVectors("account-key-chain.json");
                using ECDsa deviceB = Key(chain, "account device b");
                DateTimeOffset notBefore = DateTimeOffset.FromUnixTimeSeconds(1765584000);
                byte[] certificate = Mint(deviceB, deviceB, "CN=Phone", "CN=Phone", Reference(chain, 1), notBefore, notBefore.AddDays(1));
                SkipCertificateFields? fields = SkipCertificateFields.Read(certificate);
                bool truncated = SkipCertificateFields.Read(certificate.AsMemory(0, certificate.Length - 1)) is null;
                bool trailing = SkipCertificateFields.Read(certificate.Append((byte)0).ToArray()) is null;
                bool empty = SkipCertificateFields.Read(Array.Empty<byte>()) is null;
                return new FieldsOutcome(fields, deviceB.ExportSubjectPublicKeyInfo(), notBefore, truncated, trailing, empty);
            })
            .TheTest
            .ShouldPass<FieldsOutcome>((because, outcome) =>
            {
                because.ItsTrue("a minted certificate reads", outcome.Fields is not null);
                because.ItsTrue("its validity is the minted one", outcome.Fields!.NotBefore == outcome.NotBefore && outcome.Fields.NotAfter == outcome.NotBefore.AddDays(1));
                because.ItsTrue("its key is the minted one, canonical P-256", outcome.Fields.SubjectPublicKeyInfo.Span.SequenceEqual(outcome.Spki) && outcome.Fields.SubjectKeyFingerprint() is not null);
                because.ItsTrue("it is signed by that key", outcome.Fields.IsSignedBy(outcome.Spki));
                because.ItsTrue("it carries chainRef among its extensions", outcome.Fields.Extensions.Any(extension => extension.Oid == AccountChainRefCodec.Oid && extension.Critical));
                because.ItsTrue("a certificate cut short is refused", outcome.Truncated);
                because.ItsTrue("so is one with a byte after it", outcome.Trailing);
                because.ItsTrue("and so are no bytes at all", outcome.Empty);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static SkipContentCertificateRules Rules(IContentReceiptTimes? receipts = null, ProcessModes? level = null)
    {
        using JsonDocument chain = LoadVectors("account-key-chain.json");
        AccountKeyChain envelopes = new AccountKeyChain(chain.RootElement.GetProperty("chain").EnumerateArray().Select(entry => Bytes(entry, "envelopeBase64")).ToList());
        AccountKeyChainOptions options = level is null ? VectorLevelOptions() : new AccountKeyChainOptions { ExpectedLevel = level.Value };
        return new SkipContentCertificateRules(new VectorChainSource(envelopes), receipts ?? new NoTrustedReceipts(), new DetachedSignatureVerifier(), options);
    }

    /// <summary>Options expecting the level the vector chain's genesis names, read from the file (bam.protocol#235).</summary>
    private static AccountKeyChainOptions VectorLevelOptions()
    {
        using JsonDocument chain = LoadVectors("account-key-chain.json");
        string name = chain.RootElement.GetProperty("level").GetString() ?? string.Empty;
        return new AccountKeyChainOptions { ExpectedLevel = AccountKeyEntryCodec.LevelFromName(name) ?? throw new InvalidOperationException($"The vector chain's level '{name}' isn't a level.") };
    }

    private static ContentSignatureResult Verify(SkipContentCertificateRules rules, byte[] content, byte[] envelope)
        => new ContentSignatureVerifier(new DetachedSignatureVerifier(), rules).VerifyAsync(content, envelope).GetAwaiter().GetResult();

    private static ContentSignatureResult SignAndVerify(SkipContentCertificateRules rules, ECDsa processKey, byte[] process, byte[] device, DateTimeOffset signed)
    {
        byte[] post = Encoding.UTF8.GetBytes("A post the SKIP rules check.");
        ContentSignaturePayload payload = ContentSignaturePayload.For(VectorAccountId(), "text/plain", post, signed);
        byte[] envelope = ContentSigner.Sign(processKey, payload, process, device);
        return Verify(rules, post, envelope);
    }

    private static ContentCertificateVerdict CheckWithProcessCertificate(SkipContentCertificateRules rules, byte[] envelope, byte[] process)
    {
        ContentSignatureEnvelope decoded = ContentSignatureEnvelopeCodec.Decode(envelope).Value!;
        return Check(rules, decoded with { ProcessCertificate = process });
    }

    private static ContentCertificateVerdict CheckWithDeviceCertificate(SkipContentCertificateRules rules, byte[] envelope, byte[] device)
    {
        ContentSignatureEnvelope decoded = ContentSignatureEnvelopeCodec.Decode(envelope).Value!;
        return Check(rules, decoded with { DeviceCertificate = device });
    }

    /// <summary>Calls the rules directly, as the verifier would once steps 1 to 3 passed, with the vector signer's
    /// chainRef as the process certificate's.</summary>
    private static ContentCertificateVerdict Check(SkipContentCertificateRules rules, ContentSignatureEnvelope envelope, long? signed = null)
    {
        ContentSignaturePayload decoded = ContentSignaturePayloadCodec.Decode(envelope.Payload).Value!;
        ContentSignaturePayload payload = signed is long overridden ? decoded with { Signed = overridden } : decoded;
        using X509Certificate2 process = X509CertificateLoader.LoadCertificate(envelope.ProcessCertificate);
        using X509Certificate2 device = X509CertificateLoader.LoadCertificate(envelope.DeviceCertificate);
        using JsonDocument chain = LoadVectors("account-key-chain.json");
        ContentCertificateCheck check = new ContentCertificateCheck(envelope, payload, process, device, Reference(chain, 1));
        return rules.CheckAsync(check, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static byte[] Mint(ECDsa subjectKey, ECDsa issuerKey, string subject, string issuer, AccountChainRef reference, DateTimeOffset notBefore, DateTimeOffset notAfter, params X509Extension[] extra)
    {
        CertificateRequest request = new CertificateRequest(new X500DistinguishedName(subject), subjectKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(AccountChainRefCodec.ToExtension(reference));
        foreach (X509Extension extension in extra)
        {
            request.CertificateExtensions.Add(extension);
        }

        byte[] serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7f;
        using X509Certificate2 certificate = request.Create(new X500DistinguishedName(issuer), X509SignatureGenerator.CreateForECDsa(issuerKey), notBefore, notAfter, serial);
        return certificate.RawData;
    }

    private const string EcdsaWithSha384Oid = "1.2.840.10045.4.3.3";

    /// <summary>
    /// A v3 certificate for <paramref name="spki"/>, signed with SHA-256 by <paramref name="signingKey"/>, built by hand so
    /// the tests can give it shapes <see cref="CertificateRequest"/> won't: nested names, other declared algorithms, and
    /// extra non-critical extensions after the critical chainRef.
    /// </summary>
    private static byte[] RawCertificate(byte[] spki, ECDsa signingKey, AccountChainRef reference, byte[] issuer, byte[] subject,
        DateTimeOffset notBefore, DateTimeOffset notAfter, params byte[][] extensions)
        => RawCertificate(spki, signingKey, reference, issuer, subject, notBefore, notAfter, ContentSignatureCertificates.EcdsaWithSha256Oid, ContentSignatureCertificates.EcdsaWithSha256Oid, extensions);

    private static byte[] RawCertificate(byte[] spki, ECDsa signingKey, AccountChainRef reference, byte[] issuer, byte[] subject,
        DateTimeOffset notBefore, DateTimeOffset notAfter, string innerAlgorithm, string outerAlgorithm, params byte[][] extensions)
        => RawCertificateWithSerial(spki, signingKey, reference, issuer, subject, notBefore, notAfter, innerAlgorithm, outerAlgorithm, [0x02, 0x01, 0x01], extensions);

    private static byte[] RawCertificateWithSerial(byte[] spki, ECDsa signingKey, AccountChainRef reference, byte[] issuer, byte[] subject,
        DateTimeOffset notBefore, DateTimeOffset notAfter, string innerAlgorithm, string outerAlgorithm, byte[] serial, byte[][] extensions)
    {
        X509Extension chainRef = AccountChainRefCodec.ToExtension(reference);
        AsnWriter tbs = new AsnWriter(AsnEncodingRules.DER);
        using (tbs.PushSequence())
        {
            using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
            {
                tbs.WriteInteger(2);
            }

            tbs.WriteEncodedValue(serial);
            tbs.WriteEncodedValue(Algorithm(innerAlgorithm));
            tbs.WriteEncodedValue(issuer);
            using (tbs.PushSequence())
            {
                tbs.WriteUtcTime(notBefore);
                tbs.WriteUtcTime(notAfter);
            }

            tbs.WriteEncodedValue(subject);
            tbs.WriteEncodedValue(spki);
            using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 3, true)))
            using (tbs.PushSequence())
            {
                using (tbs.PushSequence())
                {
                    tbs.WriteObjectIdentifier(AccountChainRefCodec.Oid);
                    tbs.WriteBoolean(true);
                    tbs.WriteOctetString(chainRef.RawData);
                }

                foreach (byte[] extension in extensions)
                {
                    tbs.WriteEncodedValue(extension);
                }
            }
        }

        byte[] tbsBytes = tbs.Encode();
        byte[] signature = signingKey.SignData(tbsBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        AsnWriter certificate = new AsnWriter(AsnEncodingRules.DER);
        using (certificate.PushSequence())
        {
            certificate.WriteEncodedValue(tbsBytes);
            certificate.WriteEncodedValue(Algorithm(outerAlgorithm));
            certificate.WriteBitString(signature);
        }

        return certificate.Encode();
    }

    private static byte[] Algorithm(string oid)
    {
        AsnWriter algorithm = new AsnWriter(AsnEncodingRules.DER);
        using (algorithm.PushSequence())
        {
            algorithm.WriteObjectIdentifier(oid);
        }

        return algorithm.Encode();
    }

    /// <summary>A name with one CN in a UTF8String.</summary>
    private static byte[] FlatName(string commonName)
    {
        AsnWriter name = new AsnWriter(AsnEncodingRules.DER);
        using (name.PushSequence())
        using (name.PushSetOf())
        using (name.PushSequence())
        {
            name.WriteObjectIdentifier("2.5.4.3");
            name.WriteCharacterString(UniversalTagNumber.UTF8String, commonName);
        }

        return name.Encode();
    }

    /// <summary>A name of the given RDNs, each a SET of (OID, encoded value) attributes.</summary>
    private static byte[] NameOf(params (string Oid, byte[] Value)[][] relativeNames)
    {
        AsnWriter name = new AsnWriter(AsnEncodingRules.DER);
        using (name.PushSequence())
        {
            foreach ((string Oid, byte[] Value)[] relativeName in relativeNames)
            {
                using (name.PushSetOf())
                {
                    foreach ((string oid, byte[] value) in relativeName)
                    {
                        using (name.PushSequence())
                        {
                            name.WriteObjectIdentifier(oid);
                            name.WriteEncodedValue(value);
                        }
                    }
                }
            }
        }

        return name.Encode();
    }

    private static byte[] Text(UniversalTagNumber type, string value)
    {
        AsnWriter text = new AsnWriter(AsnEncodingRules.DER);
        text.WriteCharacterString(type, value);
        return text.Encode();
    }

    private static (string Oid, byte[] Value)[] CommonNames(int count)
        => Enumerable.Range(0, count).Select(index => ("2.5.4.3", Text(UniversalTagNumber.UTF8String, $"n{index}"))).ToArray();

    /// <summary>A name whose one CN value is nested SEQUENCEs filling about <paramref name="bytes"/> bytes.</summary>
    private static byte[] NestedName(int bytes)
    {
        AsnWriter name = new AsnWriter(AsnEncodingRules.DER);
        using (name.PushSequence())
        using (name.PushSetOf())
        using (name.PushSequence())
        {
            name.WriteObjectIdentifier("2.5.4.3");
            name.WriteEncodedValue(NestedSequences(bytes));
        }

        return name.Encode();
    }

    /// <summary>A non-critical extension with the given value.</summary>
    private static byte[] Extension(string oid, byte[] value)
    {
        AsnWriter extension = new AsnWriter(AsnEncodingRules.DER);
        using (extension.PushSequence())
        {
            extension.WriteObjectIdentifier(oid);
            extension.WriteOctetString(value);
        }

        return extension.Encode();
    }

    /// <summary>The <c>signed</c> time of a vector envelope's payload.</summary>
    private static DateTimeOffset VectorSigned(byte[] envelope)
    {
        ContentSignatureEnvelope decoded = ContentSignatureEnvelopeCodec.Decode(envelope).Value!;
        return DateTimeOffset.FromUnixTimeSeconds(ContentSignaturePayloadCodec.Decode(decoded.Payload).Value!.Signed);
    }

    /// <summary>SEQUENCEs nested inside each other around a NULL, written from the inside out, filling about
    /// <paramref name="bytes"/> bytes.</summary>
    private static byte[] NestedSequences(int bytes)
    {
        byte[] buffer = new byte[bytes + 8];
        int start = buffer.Length - 2;
        buffer[start] = 0x05;
        buffer[start + 1] = 0x00;
        while (true)
        {
            int length = buffer.Length - start;
            int header = length < 0x80 ? 2 : length < 0x100 ? 3 : 4;
            if (start - header < 8)
            {
                break;
            }

            start -= header;
            buffer[start] = 0x30;
            if (header == 2)
            {
                buffer[start + 1] = (byte)length;
            }
            else if (header == 3)
            {
                buffer[start + 1] = 0x81;
                buffer[start + 2] = (byte)length;
            }
            else
            {
                buffer[start + 1] = 0x82;
                buffer[start + 2] = (byte)(length >> 8);
                buffer[start + 3] = (byte)length;
            }
        }

        return buffer[start..];
    }

    private static ECDsa Key(JsonDocument chain, string name)
    {
        JsonElement key = chain.RootElement.GetProperty("keys").EnumerateArray().Single(element => element.GetProperty("name").GetString() == name);
        byte[] point = Base64Url(key.GetProperty("spkiBase64Url").GetString()!)[^64..];
        return ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = Convert.FromHexString(key.GetProperty("privateScalarHex").GetString()!),
            Q = new ECPoint { X = point[..32], Y = point[32..] },
        });
    }

    private static AccountChainRef Reference(JsonDocument chain, long seq)
    {
        JsonElement entry = chain.RootElement.GetProperty("chain")[(int)seq];
        return new AccountChainRef(chain.RootElement.GetProperty("accountId").GetString()!, seq, entry.GetProperty("hash").GetString()!);
    }

    private static string VectorAccountId()
    {
        using JsonDocument chain = LoadVectors("account-key-chain.json");
        return chain.RootElement.GetProperty("accountId").GetString()!;
    }

    private static string? Code(RefusedCertificatesOutcome outcome, string name) => outcome.Codes.TryGetValue(name, out string? code) ? code : null;

    private static bool IsRefused(ContentSignatureResult result, string code) => result.Refusal == ContentSignatureRefusal.CertificateRefused && result.CertificateCode == code;

    private static string Describe(ContentSignatureResult result) => $"{result.Refusal} {result.CertificateCode} {result.Message}";

    private static byte[] Bytes(JsonElement element, string property) => Convert.FromBase64String(element.GetProperty(property).GetString()!);

    private static byte[] Base64Url(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));

    private static JsonDocument LoadVectors(string file) => JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "vectors", file)));

    private sealed class VectorChainSource : IAccountKeyChainSource
    {
        private readonly AccountKeyChain? _chain;

        public VectorChainSource(AccountKeyChain? chain)
        {
            _chain = chain;
        }

        /// <summary>Each <c>minimumHeadSeq</c> the rules asked for, in order.</summary>
        public List<long> MinimumHeadSeqs { get; } = new List<long>();

        /// <summary>How often the rules called the overload without a seq.</summary>
        public int CallsWithoutSeq { get; private set; }

        public Task<AccountKeyChain?> FindAsync(string accountId, CancellationToken cancellationToken)
        {
            CallsWithoutSeq++;
            return Task.FromResult(_chain);
        }

        public Task<AccountKeyChain?> FindAsync(string accountId, long minimumHeadSeq, CancellationToken cancellationToken)
        {
            MinimumHeadSeqs.Add(minimumHeadSeq);
            return Task.FromResult(_chain);
        }
    }

    /// <summary>A source written before the seq overload existed: it implements only the lookup without a seq (bam.protocol#261).</summary>
    private sealed class SeqlessChainSource : IAccountKeyChainSource
    {
        private readonly AccountKeyChain _chain;

        public SeqlessChainSource(AccountKeyChain chain)
        {
            _chain = chain;
        }

        public int Calls { get; private set; }

        public Task<AccountKeyChain?> FindAsync(string accountId, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<AccountKeyChain?>(_chain);
        }
    }

    private sealed class FixedReceiptTime : IContentReceiptTimes
    {
        private readonly DateTimeOffset _time;

        public FixedReceiptTime(DateTimeOffset time)
        {
            _time = time;
        }

        public Task<DateTimeOffset?> EarliestAsync(ContentCertificateCheck check, CancellationToken cancellationToken) => Task.FromResult<DateTimeOffset?>(_time);
    }

    private sealed record VectorOutcome(int Count, string[] Problems);

    private sealed record SeqlessOutcome(ContentSignatureRefusal Refusal, int Calls);

    private sealed record ChainSourceOutcome(ContentSignatureRefusal Refusal, long[] MinimumHeadSeqs, int CallsWithoutSeq);

    private sealed record RefusedCertificatesOutcome(int Count, string[] Accepted, Dictionary<string, string> Codes);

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

    private sealed record LevelOutcome(string? VectorLevel, ContentSignatureResult AtItsLevel, ContentSignatureResult AtTest, ContentSignatureResult AtProd,
        bool NoOptionsThrows, bool BadLevelThrows);

    private sealed record MintedOutcome(ContentSignatureResult Good, ContentSignatureResult ExpiredProcess, ContentSignatureResult NotYetDevice, ContentSignatureResult WrongAccount,
        ContentSignatureResult OtherDevice, ContentSignatureResult StrangerDevice, ContentSignatureResult DeviceSignedByAnother, ContentSignatureResult UnknownCritical, ContentSignatureResult NoChain,
        ContentSignatureResult BrokenChain, ContentSignatureResult OtherCurve);

    private sealed record RemovedOutcome(ContentSignatureResult WithoutReceipt, ContentSignatureResult ReceiptBefore, ContentSignatureResult ReceiptAfter, DateTimeOffset ReceiptTime);

    private sealed record NestedOutcome(Dictionary<string, string?> Codes, Dictionary<string, int> Sizes, int CapBytes, bool CapAccepted, string? CapCode);

    private sealed record NameShapeOutcome(int NestedNameBytes, bool NestedAccepted, string? NestedCode, Dictionary<string, bool> Flat, bool EmptySubject, bool SerialAtCap, bool SerialPastCap, bool SerialNotInteger);

    private sealed record AlgorithmOutcome(bool ControlAccepted, string? ControlCode, string? Sha384Code, string? MismatchedCode);

    private sealed record FarFutureOutcome(bool SignedAccepted, string? SignedCode, bool[] Predates);

    private sealed record FieldsOutcome(SkipCertificateFields? Fields, byte[] Spki, DateTimeOffset NotBefore, bool Truncated, bool Trailing, bool Empty);
}
