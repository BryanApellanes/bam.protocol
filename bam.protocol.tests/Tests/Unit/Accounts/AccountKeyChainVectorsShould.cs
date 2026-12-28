using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Bam.Protocol.Accounts;
using Bam.Protocol.Profile;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// Holds the C# account key chain to spec/vectors/account-key-chain.json, which spec/vectors/tools/generate.py writes
/// independently of this code. The C# side passes only when the two implementations agree byte for byte.
/// </summary>
[UnitTestMenu("Account key chain vectors Should", Selector = "akcv")]
public class AccountKeyChainVectorsShould : UnitTestMenuContainer
{
    [UnitTest]
    public void VerifyTheVectorChainAndReachItsState()
    {
        When.A<AccountKeyChainVectorsShould>("verifies the vector chain from genesis and reads its state",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                JsonElement root = document.RootElement;
                List<byte[]> envelopes = new List<byte[]>();
                int payloadsMatched = 0;
                int hashesMatched = 0;
                foreach (JsonElement item in root.GetProperty("chain").EnumerateArray())
                {
                    byte[] envelope = Convert.FromBase64String(item.GetProperty("envelopeBase64").GetString()!);
                    envelopes.Add(envelope);
                    AccountKeyCodecResult<AccountKeyEnvelope> decoded = AccountKeyEnvelopeCodec.Decode(envelope);
                    byte[] payload = Encoding.UTF8.GetBytes(item.GetProperty("payloadText").GetString()!);
                    AccountKeyCodecResult<AccountKeyEntry> entry = AccountKeyEntryCodec.Decode(payload);
                    bool sameBytes = decoded.Succeeded && decoded.Value!.Payload.AsSpan().SequenceEqual(payload)
                        && entry.Succeeded && AccountKeyEntryCodec.Encode(entry.Value!).Value!.AsSpan().SequenceEqual(payload)
                        && AccountKeyEnvelopeCodec.Encode(decoded.Value!).Value!.AsSpan().SequenceEqual(envelope);
                    payloadsMatched += sameBytes ? 1 : 0;
                    hashesMatched += AccountKeyEnvelopeCodec.Hash(envelope) == item.GetProperty("hash").GetString() ? 1 : 0;
                }

                AccountKeyVerification verification = VectorVerifier().Verify(new AccountKeyChain(envelopes));
                AccountKeyState? state = (verification as AccountKeyVerification.Verified)?.State;
                JsonElement expected = root.GetProperty("state");
                List<string> statusMismatches = new List<string>();
                foreach (JsonElement status in expected.GetProperty("keyStatus").EnumerateArray())
                {
                    AccountKeyStatus actual = state?.KeyStatusAt(status.GetProperty("fingerprint").GetString()!) ?? AccountKeyStatus.Unknown;
                    bool same = actual.Kind.ToString() == status.GetProperty("kind").GetString()
                        && actual.Role.ToString() == status.GetProperty("role").GetString()
                        && actual.AddedSeq == status.GetProperty("addedSeq").GetInt64()
                        && actual.Reason?.ToString() == NullableString(status.GetProperty("reason"))
                        && actual.CompromisedSince == NullableLong(status.GetProperty("compromisedSince"))
                        && actual.RemovedSeq == NullableLong(status.GetProperty("removedSeq"));
                    if (!same)
                    {
                        statusMismatches.Add(status.GetProperty("fingerprint").GetString()![..12] + " " + actual);
                    }
                }

                string devices = string.Join(",", state?.Devices.Keys.OrderBy(k => k, StringComparer.Ordinal) ?? Enumerable.Empty<string>());
                string expectedDevices = string.Join(",", expected.GetProperty("currentDevices").EnumerateArray().Select(e => e.GetString()).OrderBy(k => k, StringComparer.Ordinal));
                string links = string.Join(",", state?.Links.Keys ?? Enumerable.Empty<string>());
                string expectedLinks = string.Join(",", expected.GetProperty("linkedDomainTags").EnumerateArray().Select(e => e.GetString()));
                string recoveries = string.Join(",", state?.Recoveries.Select(r => r.RpTag) ?? Enumerable.Empty<string>());
                string expectedRecoveries = string.Join(",", expected.GetProperty("recoveries").EnumerateArray().Select(e => e.GetProperty("rpTag").GetString()));
                return new ChainOutcome(envelopes.Count, payloadsMatched, hashesMatched, verification.ToString(),
                    state?.AccountId == root.GetProperty("accountId").GetString(),
                    state?.HeadSeq == expected.GetProperty("headSeq").GetInt64() && state?.HeadHash == expected.GetProperty("headHash").GetString(),
                    state is not null && AccountKeyEntryCodec.LevelName(state.Level) == expected.GetProperty("level").GetString(),
                    devices == expectedDevices, links == expectedLinks, recoveries == expectedRecoveries, string.Join("; ", statusMismatches));
            })
            .TheTest
            .ShouldPass<ChainOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the vector chain verifies ({outcome.Verification})", outcome.Verification.StartsWith("Verified", StringComparison.Ordinal));
                because.ItsTrue($"every payload and envelope decodes and re-encodes to its bytes ({outcome.PayloadsMatched}/{outcome.Entries})", outcome.PayloadsMatched == outcome.Entries && outcome.Entries == 10);
                because.ItsTrue($"every envelope hashes to its vector ({outcome.HashesMatched}/{outcome.Entries})", outcome.HashesMatched == outcome.Entries);
                because.ItsTrue("the account id is the genesis key's fingerprint", outcome.AccountMatches);
                because.ItsTrue("the head seq and hash match", outcome.HeadMatches);
                because.ItsTrue("the state names the chain's level", outcome.LevelMatches);
                because.ItsTrue("the current devices match", outcome.DevicesMatch);
                because.ItsTrue("the linked domains match", outcome.LinksMatch);
                because.ItsTrue("the recovery passkeys match", outcome.RecoveriesMatch);
                because.ItsTrue($"every key's status matches ({outcome.StatusMismatches})", outcome.StatusMismatches.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseEachRefusedChainWithItsCodeAndSeq()
    {
        When.A<AccountKeyChainVectorsShould>("verifies each refused vector chain",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                List<string> wrong = new List<string>();
                int count = 0;
                foreach (JsonElement item in document.RootElement.GetProperty("refusedChains").EnumerateArray())
                {
                    count++;
                    IEnumerable<byte[]> envelopes = item.GetProperty("envelopesBase64").EnumerateArray().Select(e => Convert.FromBase64String(e.GetString()!));
                    AccountKeyVerification verification = VectorVerifier().Verify(new AccountKeyChain(envelopes));
                    AccountKeyVerification.Refused? refused = verification as AccountKeyVerification.Refused;
                    if (refused is null || refused.Code.ToString() != item.GetProperty("refusal").GetString() || refused.Seq != item.GetProperty("seq").GetInt64())
                    {
                        wrong.Add($"{item.GetProperty("name").GetString()}: {verification}");
                    }
                }

                return new ListOutcome(count, string.Join(" | ", wrong));
            })
            .TheTest
            .ShouldPass<ListOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the file held its refused chains ({outcome.Count})", outcome.Count == 33);
                because.ItsTrue($"each is refused with its code at its seq ({outcome.Wrong})", outcome.Wrong.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseEachMalformedPayloadAndEnvelope()
    {
        When.A<AccountKeyChainVectorsShould>("decodes each malformed payload and envelope",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                List<string> accepted = new List<string>();
                int count = 0;
                foreach (JsonElement item in document.RootElement.GetProperty("malformedPayloads").EnumerateArray())
                {
                    count++;
                    if (AccountKeyEntryCodec.Decode(Encoding.UTF8.GetBytes(item.GetProperty("payloadText").GetString()!)).Succeeded)
                    {
                        accepted.Add(item.GetProperty("name").GetString()!);
                    }
                }

                foreach (JsonElement item in document.RootElement.GetProperty("malformedEnvelopes").EnumerateArray())
                {
                    count++;
                    if (AccountKeyEnvelopeCodec.Decode(Convert.FromBase64String(item.GetProperty("envelopeBase64").GetString()!)).Succeeded)
                    {
                        accepted.Add(item.GetProperty("name").GetString()!);
                    }
                }

                return new ListOutcome(count, string.Join(" | ", accepted));
            })
            .TheTest
            .ShouldPass<ListOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the file held its malformed vectors ({outcome.Count})", outcome.Count == 30);
                because.ItsTrue($"none of them decodes ({outcome.Wrong})", outcome.Wrong.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RebuildEachConsentPayloadAndCheckItsTwoSignatures()
    {
        When.A<AccountKeyChainVectorsShould>("rebuilds the BAM-ACCOUNT-JOIN-1 payload of each entry that lists a device, and verifies its two signatures",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                JsonElement root = document.RootElement;
                ProcessModes level = AccountKeyEntryCodec.LevelFromName(root.GetProperty("level").GetString()!)!.Value;
                string accountId = root.GetProperty("accountId").GetString()!;
                Dictionary<long, JsonElement> chain = root.GetProperty("chain").EnumerateArray().ToDictionary(item => item.GetProperty("seq").GetInt64());
                List<string> wrong = new List<string>();
                int count = 0;
                foreach (JsonElement item in root.GetProperty("consent").GetProperty("entries").EnumerateArray())
                {
                    count++;
                    long seq = item.GetProperty("seq").GetInt64();
                    AccountKeyEntry entry = AccountKeyEntryCodec.Decode(Encoding.UTF8.GetBytes(chain[seq].GetProperty("payloadText").GetString()!)).Value!;
                    AccountDeviceKey device = entry.Operation is GenesisOperation genesis ? genesis.Device : ((AddDeviceOperation)entry.Operation).Device;
                    AddedKeyConsent consent = (entry.Operation is GenesisOperation listedAtGenesis ? listedAtGenesis.Consent : ((AddDeviceOperation)entry.Operation).Consent)!;
                    byte[] payload = AddedKeyConsent.Payload(level, accountId, device, consent.Nonce).Value!;
                    bool samePayload = Encoding.UTF8.GetString(payload) == item.GetProperty("payloadText").GetString();
                    bool sameSignatures = Base64Url(consent.DeviceSignature) == item.GetProperty("deviceSignatureBase64Url").GetString()
                        && Base64Url(consent.RequestSignature) == item.GetProperty("requestSignatureBase64Url").GetString();
                    bool verifies = VerifiesUnder(device.DeviceSpki, payload, consent.DeviceSignature) && VerifiesUnder(device.RequestSpki, payload, consent.RequestSignature);
                    if (!samePayload || !sameSignatures || !verifies)
                    {
                        wrong.Add($"seq {seq}: payload {samePayload}, signatures {sameSignatures}, verifies {verifies}");
                    }
                }

                return new ConsentVectorOutcome(root.GetProperty("consent").GetProperty("tag").GetString()!, count, string.Join(" | ", wrong));
            })
            .TheTest
            .ShouldPass<ConsentVectorOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the payload tag is BAM-ACCOUNT-JOIN-1 ({outcome.Tag})", outcome.Tag == AddedKeyConsent.Tag);
                because.ItsTrue($"the file held a consent for genesis and both add-device entries ({outcome.Count})", outcome.Count == 3);
                because.ItsTrue($"each payload is rebuilt byte for byte, and both its signatures verify ({outcome.Wrong})", outcome.Wrong.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReadAndWriteTheWebAuthnEnvelopeLayout()
    {
        When.A<AccountKeyChainVectorsShould>("decodes the passkey envelope vector and encodes its parts again",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                JsonElement vector = document.RootElement.GetProperty("webAuthnEnvelope");
                byte[] encoded = Convert.FromBase64String(vector.GetProperty("envelopeBase64").GetString()!);
                AccountKeyCodecResult<AccountKeyEnvelope> decoded = AccountKeyEnvelopeCodec.Decode(encoded);
                AccountKeyEnvelope? envelope = decoded.Value;
                AccountKeyEnvelope built = AccountKeyEnvelope.WebAuthn(
                    Encoding.UTF8.GetBytes(vector.GetProperty("payloadText").GetString()!),
                    Convert.FromBase64String(vector.GetProperty("authenticatorDataBase64").GetString()!),
                    Convert.FromBase64String(vector.GetProperty("clientDataJsonBase64").GetString()!),
                    Convert.FromBase64String(vector.GetProperty("signatureBase64").GetString()!),
                    vector.GetProperty("rpId").GetString()!,
                    Convert.FromHexString(vector.GetProperty("saltHex").GetString()!));
                byte[]? reencoded = AccountKeyEnvelopeCodec.Encode(built).Value;
                return new WebAuthnOutcome(envelope?.Kind == AccountKeySignatureKind.WebAuthn, envelope?.RpId, reencoded is not null && reencoded.AsSpan().SequenceEqual(encoded));
            })
            .TheTest
            .ShouldPass<WebAuthnOutcome>((because, outcome) =>
            {
                because.ItsTrue("it decodes as a WebAuthn envelope", outcome.IsWebAuthn);
                because.ItsTrue($"with its RP id ({outcome.RpId})", outcome.RpId == "whoiam.is");
                because.ItsTrue("and its parts encode to the same bytes", outcome.SameBytes);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void EncodeDecodeAndResolveEachChainRefVector()
    {
        When.A<AccountKeyChainVectorsShould>("encodes, decodes and resolves each chainRef vector against the vector chain, and decodes each malformed one",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                JsonElement root = document.RootElement;
                List<byte[]> envelopes = root.GetProperty("chain").EnumerateArray().Select(item => Convert.FromBase64String(item.GetProperty("envelopeBase64").GetString()!)).ToList();
                AccountKeyState state = ((AccountKeyVerification.Verified)VectorVerifier().Verify(new AccountKeyChain(envelopes))).State;
                JsonElement section = root.GetProperty("chainRef");
                List<string> wrong = new List<string>();
                int references = 0;
                foreach (JsonElement item in section.GetProperty("references").EnumerateArray())
                {
                    references++;
                    string name = item.GetProperty("name").GetString()!;
                    AccountChainRef reference = new AccountChainRef(item.GetProperty("accountId").GetString()!, item.GetProperty("seq").GetInt64(), item.GetProperty("envelopeHash").GetString()!);
                    byte[] der = Convert.FromHexString(item.GetProperty("derHex").GetString()!);
                    AccountKeyCodecResult<byte[]> encoded = AccountChainRefCodec.Encode(reference);
                    AccountKeyCodecResult<AccountChainRef> decoded = AccountChainRefCodec.Decode(der);
                    AccountKeyRole role = Enum.Parse<AccountKeyRole>(item.GetProperty("role").GetString()!);
                    string resolution = state.ResolveChainRef(reference, item.GetProperty("keyFingerprint").GetString()!, role).ToString();
                    if (!encoded.Succeeded || !encoded.Value!.AsSpan().SequenceEqual(der))
                    {
                        wrong.Add($"{name}: encodes differently");
                    }
                    if (!decoded.Succeeded || decoded.Value != reference)
                    {
                        wrong.Add($"{name}: decodes differently ({decoded.Error})");
                    }
                    if (resolution != item.GetProperty("resolution").GetString())
                    {
                        wrong.Add($"{name}: resolves {resolution}");
                    }
                }

                // Each malformed value must be refused for its own reason, not an earlier, accidental one.
                Dictionary<string, string> reasons = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["a byte after the sequence"] = "bytes after the chainRef sequence",
                    ["a seq with a needless leading zero"] = "not DER",
                    ["a negative seq"] = "seq is not between",
                    ["a seq past 2^53 - 1"] = "seq is not between",
                    ["a 31-byte account id"] = "must each be 32 bytes",
                    ["a long-form length where the short form fits"] = "not DER",
                    ["a fourth field"] = "more than three fields",
                    ["a set instead of a sequence"] = "not DER",
                };
                int malformed = 0;
                foreach (JsonElement item in section.GetProperty("malformed").EnumerateArray())
                {
                    malformed++;
                    string name = item.GetProperty("name").GetString()!;
                    AccountKeyCodecResult<AccountChainRef> decoded = AccountChainRefCodec.Decode(Convert.FromHexString(item.GetProperty("derHex").GetString()!));
                    if (decoded.Succeeded)
                    {
                        wrong.Add($"{name}: decoded");
                    }
                    else if (!reasons.TryGetValue(name, out string? reason) || !decoded.Error!.Contains(reason, StringComparison.Ordinal))
                    {
                        wrong.Add($"{name}: refused for another reason ({decoded.Error})");
                    }
                }
                return new ChainRefOutcome(section.GetProperty("oid").GetString()!, references, malformed, string.Join("; ", wrong));
            })
            .TheTest
            .ShouldPass<ChainRefOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the OID is the codec's ({outcome.Oid})", outcome.Oid == AccountChainRefCodec.Oid);
                because.ItsTrue($"the file held its references and malformed values ({outcome.References}, {outcome.Malformed})", outcome.References == 10 && outcome.Malformed == 8);
                because.ItsTrue($"each reference encodes, decodes and resolves as the file says, and each malformed value is refused for its own reason ({outcome.Wrong})", outcome.Wrong.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseToEncodeAChainRefThatIsNotCanonical()
    {
        When.A<AccountKeyChainVectorsShould>("encodes chainRefs with uppercase, non-hex, short, long or null fields, and seqs outside 0 to 2^53 - 1",
            () => this,
            _ =>
            {
                string account = new string('a', 64);
                string hash = new string('b', 64);
                List<string> accepted = new List<string>();
                List<string> wrongMessage = new List<string>();
                void Refuses(string label, AccountChainRef reference, string expected)
                {
                    AccountKeyCodecResult<byte[]> encoded = AccountChainRefCodec.Encode(reference);
                    if (encoded.Succeeded)
                    {
                        accepted.Add(label);
                    }
                    else if (!encoded.Error!.Contains(expected, StringComparison.Ordinal))
                    {
                        wrongMessage.Add($"{label}: {encoded.Error}");
                    }
                }

                Refuses("an uppercase account id", new AccountChainRef(new string('A', 64), 1, hash), "account id");
                Refuses("an uppercase envelope hash", new AccountChainRef(account, 1, "B" + new string('b', 63)), "envelope hash");
                Refuses("a non-hex account id", new AccountChainRef(new string('g', 64), 1, hash), "account id");
                Refuses("a 62-digit account id", new AccountChainRef(new string('a', 62), 1, hash), "account id");
                Refuses("a 66-digit envelope hash", new AccountChainRef(account, 1, new string('b', 66)), "envelope hash");
                Refuses("a null account id", new AccountChainRef(null!, 1, hash), "account id");
                Refuses("a null envelope hash", new AccountChainRef(account, 1, null!), "envelope hash");
                Refuses("seq -1", new AccountChainRef(account, -1, hash), "seq");
                Refuses("seq 2^53", new AccountChainRef(account, AccountChainRefCodec.MaximumSeq + 1, hash), "seq");

                bool largestEncodes = AccountChainRefCodec.Encode(new AccountChainRef(account, AccountChainRefCodec.MaximumSeq, hash)).Succeeded
                    && AccountChainRefCodec.Encode(new AccountChainRef(account, 0, hash)).Succeeded;
                string? thrown = null;
                try
                {
                    AccountChainRefCodec.ToExtension(new AccountChainRef(new string('A', 64), 1, hash));
                }
                catch (ArgumentException ex)
                {
                    thrown = ex.Message;
                }
                return new EncodeRefusalOutcome(string.Join(", ", accepted), string.Join("; ", wrongMessage), largestEncodes, thrown);
            })
            .TheTest
            .ShouldPass<EncodeRefusalOutcome>((because, outcome) =>
            {
                because.ItsTrue($"every non-canonical reference is refused (accepted: {outcome.Accepted})", outcome.Accepted.Length == 0);
                because.ItsTrue($"each refusal names the field at fault ({outcome.WrongMessage})", outcome.WrongMessage.Length == 0);
                because.ItsTrue("seqs 0 and 2^53 - 1 still encode", outcome.BoundsEncode);
                because.ItsTrue($"ToExtension throws ArgumentException on a reference Encode refuses ({outcome.ToExtensionThrew})", outcome.ToExtensionThrew is not null && outcome.ToExtensionThrew.Contains("account id", StringComparison.Ordinal));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReadTheChainRefOnlyFromOneCriticalExtension()
    {
        When.A<AccountKeyChainVectorsShould>("reads chainRef from certificates with one critical extension, a non-critical one, two, and none",
            () => this,
            _ =>
            {
                AccountChainRef reference = new AccountChainRef(new string('a', 64), 1, new string('b', 64));
                byte[] value = AccountChainRefCodec.Encode(reference).Value!;
                byte[] Build(params X509Extension[] extensions)
                {
                    using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    CertificateRequest request = new CertificateRequest("CN=device", key, HashAlgorithmName.SHA256);
                    foreach (X509Extension extension in extensions)
                    {
                        request.CertificateExtensions.Add(extension);
                    }
                    using X509Certificate2 built = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
                    return built.RawData;
                }
                AccountKeyCodecResult<AccountChainRef> Read(byte[] raw)
                {
                    using X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(raw);
                    return AccountChainRefCodec.FromCertificate(certificate);
                }

                // .NET won't build a certificate with one extension twice, but a certificate made elsewhere can carry
                // two. Build one with chainRef and a decoy whose OID encodes to the same length, then rewrite the decoy's
                // OID bytes into chainRef's. Loading doesn't check the signature, so the rewritten bytes still load.
                string decoyOid = new ThreeHeadzPenOidProvider().GetIdentifier(AccountChainRefCodec.CertificateExtensionsArc, AccountChainRefCodec.ChainRefArc + 1);
                byte[] twice = Build(AccountChainRefCodec.ToExtension(reference), new X509Extension(decoyOid, value, true));
                byte[] chainRefOid = EncodedOid(AccountChainRefCodec.Oid);
                byte[] decoy = EncodedOid(decoyOid);
                int at = twice.AsSpan().IndexOf(decoy);
                bool rewritten = chainRefOid.Length == decoy.Length && at >= 0 && twice.AsSpan(at + 1).IndexOf(decoy) < 0;
                if (rewritten)
                {
                    chainRefOid.CopyTo(twice, at);
                }

                AccountKeyCodecResult<AccountChainRef> critical = Read(Build(AccountChainRefCodec.ToExtension(reference)));
                return new ChainRefCertificateOutcome(
                    critical.Succeeded && critical.Value == reference,
                    Read(Build(new X509Extension(AccountChainRefCodec.Oid, value, false))).Error,
                    rewritten,
                    Read(twice).Error,
                    Read(Build()).Error);
            })
            .TheTest
            .ShouldPass<ChainRefCertificateOutcome>((because, outcome) =>
            {
                because.ItsTrue("one critical extension gives the reference back", outcome.CriticalRead);
                because.ItsTrue($"a non-critical one is refused ({outcome.NonCritical})", outcome.NonCritical is not null && outcome.NonCritical.Contains("critical", StringComparison.Ordinal));
                because.ItsTrue("the test certificate carries chainRef twice", outcome.TwiceBuilt);
                because.ItsTrue($"two are refused ({outcome.Two})", outcome.Two is not null && outcome.Two.Contains("more than one", StringComparison.Ordinal));
                because.ItsTrue($"none is refused ({outcome.None})", outcome.None is not null && outcome.None.Contains("no chainRef", StringComparison.Ordinal));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static byte[] EncodedOid(string oid)
    {
        AsnWriter writer = new AsnWriter(AsnEncodingRules.DER);
        writer.WriteObjectIdentifier(oid);
        return writer.Encode();
    }

    /// <summary>A verifier expecting the level the vector file names (genesis's <c>level</c>; bam.protocol#235).</summary>
    private static AccountKeyChainVerifier VectorVerifier()
    {
        using JsonDocument document = Load();
        ProcessModes level = AccountKeyEntryCodec.LevelFromName(document.RootElement.GetProperty("level").GetString() ?? string.Empty)
            ?? throw new InvalidOperationException("The vector file names no level.");
        return AccountChainBuilder.Verifier(new AccountKeyChainOptions { ExpectedLevel = level });
    }

    private static JsonDocument Load() => JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "vectors", "account-key-chain.json")));

    private static bool VerifiesUnder(byte[] spki, byte[] payload, byte[] derSignature)
    {
        using ECDsa key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(spki, out int _);
        return AccountKeyDerSignature.IsCanonical(derSignature) && key.VerifyData(payload, derSignature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? NullableString(JsonElement element) => element.ValueKind == JsonValueKind.Null ? null : element.GetString();

    private static long? NullableLong(JsonElement element) => element.ValueKind == JsonValueKind.Null ? null : element.GetInt64();

    private sealed record ChainOutcome(int Entries, int PayloadsMatched, int HashesMatched, string Verification, bool AccountMatches, bool HeadMatches,
        bool LevelMatches, bool DevicesMatch, bool LinksMatch, bool RecoveriesMatch, string StatusMismatches);

    private sealed record ListOutcome(int Count, string Wrong);

    private sealed record ConsentVectorOutcome(string Tag, int Count, string Wrong);

    private sealed record WebAuthnOutcome(bool IsWebAuthn, string? RpId, bool SameBytes);

    private sealed record ChainRefOutcome(string Oid, int References, int Malformed, string Wrong);

    private sealed record EncodeRefusalOutcome(string Accepted, string WrongMessage, bool BoundsEncode, string? ToExtensionThrew);

    private sealed record ChainRefCertificateOutcome(bool CriticalRead, string? NonCritical, bool TwiceBuilt, string? Two, string? None);
}
