using System.Text;
using System.Text.Json;
using Bam.Encryption;
using Bam.Protocol.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// Holds the C# passkey rules to spec/vectors/account-key-chain-passkeys.json, which spec/vectors/tools/generate.py writes
/// independently of this code (bam.protocol#251): the WebAuthn envelope's one form, and what a recovery passkey may sign.
/// </summary>
[UnitTestMenu("Account key chain passkey vectors Should", Selector = "akpv")]
public class AccountKeyPasskeyVectorsShould : UnitTestMenuContainer
{
    private const int RefusedChains = 29;

    [UnitTest]
    public void VerifyThePasskeyChainAndReachItsState()
    {
        When.A<AccountKeyPasskeyVectorsShould>("verifies the passkey vector chain under the level's relying parties and reads its state",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                JsonElement root = document.RootElement;
                List<byte[]> envelopes = new List<byte[]>();
                int sameBytes = 0;
                int hashesMatched = 0;
                foreach (JsonElement item in root.GetProperty("chain").EnumerateArray())
                {
                    byte[] envelope = Convert.FromBase64String(item.GetProperty("envelopeBase64").GetString()!);
                    envelopes.Add(envelope);
                    AccountKeyCodecResult<AccountKeyEnvelope> decoded = AccountKeyEnvelopeCodec.Decode(envelope);
                    byte[] payload = Encoding.UTF8.GetBytes(item.GetProperty("payloadText").GetString()!);
                    AccountKeyCodecResult<AccountKeyEntry> entry = AccountKeyEntryCodec.Decode(payload);
                    sameBytes += decoded.Succeeded && decoded.Value!.Payload.AsSpan().SequenceEqual(payload)
                        && entry.Succeeded && AccountKeyEntryCodec.Encode(entry.Value!).Value!.AsSpan().SequenceEqual(payload)
                        && AccountKeyEnvelopeCodec.Encode(decoded.Value!).Value!.AsSpan().SequenceEqual(envelope) ? 1 : 0;
                    hashesMatched += AccountKeyEnvelopeCodec.Hash(envelope) == item.GetProperty("hash").GetString() ? 1 : 0;
                }

                AccountKeyChain chain = new AccountKeyChain(envelopes);
                AccountKeyVerification verification = Verifier(root).Verify(chain);
                AccountKeyState? state = (verification as AccountKeyVerification.Verified)?.State;
                JsonElement expected = root.GetProperty("state");
                List<string> mismatches = new List<string>();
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
                        mismatches.Add(status.GetProperty("fingerprint").GetString()![..12] + " " + actual);
                    }
                }

                string[] expectedDevices = expected.GetProperty("currentDevices").EnumerateArray().Select(device => device.GetString()!).OrderBy(device => device, StringComparer.Ordinal).ToArray();
                string[] actualDevices = state?.Devices.Keys.OrderBy(device => device, StringComparer.Ordinal).ToArray() ?? Array.Empty<string>();
                JsonElement recovery = expected.GetProperty("recoveries")[0];
                bool recoveryListed = state is not null && state.Recoveries.Count == 1
                    && state.Recoveries.Single().RpTag == recovery.GetProperty("rpTag").GetString()
                    && Convert.ToBase64String(state.Recoveries.Single().CredentialId).TrimEnd('=').Replace('+', '-').Replace('/', '_') == recovery.GetProperty("credentialBase64Url").GetString();
                AccountKeyVerification noPolicy = AccountChainBuilder.Verifier().Verify(chain);
                return new PasskeyChainOutcome(envelopes.Count, sameBytes, hashesMatched, Describe(verification),
                    state?.HeadSeq == expected.GetProperty("headSeq").GetInt64() && state.HeadHash == expected.GetProperty("headHash").GetString(),
                    expectedDevices.SequenceEqual(actualDevices, StringComparer.Ordinal), recoveryListed, string.Join(" | ", mismatches), Describe(noPolicy));
            })
            .TheTest
            .ShouldPass<PasskeyChainOutcome>((because, outcome) =>
            {
                because.ItsTrue($"every payload and envelope round-trips byte for byte ({outcome.SameBytes}/{outcome.Entries})", outcome.SameBytes == outcome.Entries && outcome.Entries == 6);
                because.ItsTrue($"every hash matches ({outcome.HashesMatched}/{outcome.Entries})", outcome.HashesMatched == outcome.Entries);
                because.ItsTrue($"the chain verifies under the dev policy ({outcome.Verification})", outcome.Verification == "Verified");
                because.ItsTrue("the head is the vector's", outcome.HeadMatches);
                because.ItsTrue("the current devices are the vector's: the passkey removed the phone", outcome.DevicesMatch);
                because.ItsTrue("the recovery stays listed", outcome.RecoveryListed);
                because.ItsTrue($"every key status is the vector's, the phone compromised since the earlier T ({outcome.StatusMismatches})", outcome.StatusMismatches.Length == 0);
                because.ItsTrue($"a verifier with no relying parties refuses the first passkey entry ({outcome.NoPolicy})", outcome.NoPolicy == "RpIdNotAllowed@4");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseEveryRefusedPasskeyChain()
    {
        When.A<AccountKeyPasskeyVectorsShould>("refuses each refused passkey chain with its code at its seq",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                AccountKeyChainVerifier verifier = Verifier(document.RootElement);
                List<string> wrong = new List<string>();
                int count = 0;
                foreach (JsonElement item in document.RootElement.GetProperty("refusedChains").EnumerateArray())
                {
                    count++;
                    IEnumerable<byte[]> envelopes = item.GetProperty("envelopesBase64").EnumerateArray().Select(e => Convert.FromBase64String(e.GetString()!));
                    AccountKeyVerification verification = verifier.Verify(new AccountKeyChain(envelopes));
                    if (verification is not AccountKeyVerification.Refused refused || refused.Code.ToString() != item.GetProperty("refusal").GetString() || refused.Seq != item.GetProperty("seq").GetInt64())
                    {
                        wrong.Add($"{item.GetProperty("name").GetString()}: {Describe(verification)}");
                    }
                }

                return new RefusedOutcome(count, string.Join(" | ", wrong));
            })
            .TheTest
            .ShouldPass<RefusedOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the file held its refused chains ({outcome.Count})", outcome.Count == RefusedChains);
                because.ItsTrue($"each is refused with its code at its seq ({outcome.Wrong})", outcome.Wrong.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    /// <summary>A verifier at the file's level with the file's relying-party policy.</summary>
    private static AccountKeyChainVerifier Verifier(JsonElement root)
    {
        JsonElement policy = root.GetProperty("relyingPartyPolicy");
        ProcessModes level = AccountKeyEntryCodec.LevelFromName(policy.GetProperty("level").GetString() ?? string.Empty)
            ?? throw new InvalidOperationException("The vector file names no level.");
        IEnumerable<RelyingPartyEntry> entries = policy.GetProperty("relyingParties").EnumerateArray()
            .Select(party => new RelyingPartyEntry(party.GetProperty("rpId").GetString()!, party.GetProperty("origins").EnumerateArray().Select(origin => origin.GetString()!).ToArray()));
        return new AccountKeyChainVerifier(new AccountKeyChainOptions { ExpectedLevel = level }, new DetachedSignatureVerifier(), RelyingPartyPolicy.For(level, entries));
    }

    private static string Describe(AccountKeyVerification verification) => verification switch
    {
        AccountKeyVerification.Verified => "Verified",
        AccountKeyVerification.Refused refused => $"{refused.Code}@{refused.Seq}",
        _ => "?",
    };

    private static JsonDocument Load() => JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "vectors", "account-key-chain-passkeys.json")));

    private static string? NullableString(JsonElement element) => element.ValueKind == JsonValueKind.Null ? null : element.GetString();

    private static long? NullableLong(JsonElement element) => element.ValueKind == JsonValueKind.Null ? null : element.GetInt64();

    private sealed record PasskeyChainOutcome(int Entries, int SameBytes, int HashesMatched, string Verification, bool HeadMatches, bool DevicesMatch,
        bool RecoveryListed, string StatusMismatches, string NoPolicy);

    private sealed record RefusedOutcome(int Count, string Wrong);
}
