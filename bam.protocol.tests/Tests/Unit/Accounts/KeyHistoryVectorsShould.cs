using System.Text;
using System.Text.Json;
using Bam.Protocol.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// Holds the C# key history document, projection and reader to spec/vectors/key-history.json, which
/// spec/vectors/tools/generate.py writes independently of this code (bam.protocol#124).
/// </summary>
[UnitTestMenu("Key history vectors Should", Selector = "khv")]
public class KeyHistoryVectorsShould : UnitTestMenuContainer
{
    [UnitTest]
    public void ProjectEachVectorDocumentFromItsEnvelopes()
    {
        When.A<KeyHistoryVectorsShould>("reads each vector document, re-verifies it and projects it",
            () => this,
            _ =>
            {
                using JsonDocument vectors = KeyHistoryFixture.Load();
                AccountKeyChainVerifier verifier = AccountChainBuilder.Verifier(new AccountKeyChainOptions { ExpectedLevel = ProcessModes.Dev });
                KeyHistoryProjection projection = new KeyHistoryProjection();
                List<string> wrong = new List<string>();
                int count = 0;
                foreach (JsonElement item in vectors.RootElement.GetProperty("documents").EnumerateArray())
                {
                    count++;
                    string name = item.GetProperty("name").GetString()!;
                    AccountKeyCodecResult<KeyHistoryDocument> decoded = KeyHistoryDocumentCodec.Decode(Encoding.UTF8.GetBytes(item.GetProperty("documentJson").GetString()!), 1024);
                    if (!decoded.Succeeded)
                    {
                        wrong.Add($"{name}: didn't read ({decoded.Error})");
                        continue;
                    }

                    KeyHistoryDocument claimed = decoded.Value!;
                    AccountKeyChain chain = new AccountKeyChain(claimed.Envelopes);
                    if (verifier.Verify(chain) is not AccountKeyVerification.Verified verified)
                    {
                        wrong.Add($"{name}: didn't verify");
                        continue;
                    }

                    KeyHistoryDocument projected = projection.Project(chain, verified.State);
                    AccountKeyCodecResult<KeyHistoryDocument> roundTrip = KeyHistoryDocumentCodec.Decode(KeyHistoryDocumentCodec.Encode(projected), 1024);
                    if (!KeyHistoryProjection.Agrees(claimed, projected))
                    {
                        wrong.Add($"{name}: the C# projection differs");
                    }
                    else if (claimed.HeadSeq != item.GetProperty("headSeq").GetInt64())
                    {
                        wrong.Add($"{name}: the head seq differs");
                    }
                    else if (!roundTrip.Succeeded || !KeyHistoryProjection.Agrees(roundTrip.Value!, projected)
                        || !roundTrip.Value!.Envelopes.Zip(projected.Envelopes).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second)))
                    {
                        wrong.Add($"{name}: the C# encoding doesn't read back the same ({roundTrip.Error})");
                    }
                }

                return new ListOutcome(count, string.Join("; ", wrong));
            })
            .TheTest
            .ShouldPass<ListOutcome>((because, outcome) =>
            {
                because.ItsTrue("there are five vector documents", outcome.Count == 5);
                because.ItsTrue($"each one agrees with the C# projection and round-trips ({outcome.Wrong})", outcome.Wrong.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ShowRetiredCompromisedAndNarrowedKeys()
    {
        When.A<KeyHistoryVectorsShould>("reads the removal lines at heads 7, 8 and 9",
            () => this,
            _ =>
            {
                KeyHistoryRemoval? Removal(long head, int line) => KeyHistoryDocumentCodec.Decode(Encoding.UTF8.GetBytes(KeyHistoryFixture.DocumentAt(head)), 1024).Value!.Keys[line].Removal;
                return new RemovalOutcome(Removal(7, 0), Removal(8, 0), Removal(9, 4), Removal(9, 2),
                    KeyHistoryDocumentCodec.Decode(Encoding.UTF8.GetBytes(KeyHistoryFixture.DocumentAt(1)), 1024).Value!.Keys.Count);
            })
            .TheTest
            .ShouldPass<RemovalOutcome>((because, outcome) =>
            {
                because.ItsTrue("a rotation lists both devices' keys", outcome.LinesAfterRotation == 4);
                because.ItsTrue("the genesis device is retired at seq 7", outcome.Retired == new KeyHistoryRemoval(AccountKeyRemovalReason.Retired, 7, null));
                because.ItsTrue("mark-compromised narrows it to compromised since T and keeps removedSeq 7",
                    outcome.Narrowed == new KeyHistoryRemoval(AccountKeyRemovalReason.Compromised, 7, 1764460800));
                because.ItsTrue("the third device is compromised since its T at seq 9",
                    outcome.Compromised == new KeyHistoryRemoval(AccountKeyRemovalReason.Compromised, 9, 1764547200));
                because.ItsTrue("the second device is still current", outcome.Current is null);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseEachRefusedDocumentWithItsCode()
    {
        When.A<KeyHistoryVectorsShould>("serves each refused vector document to a dev reader",
            () => this,
            _ =>
            {
                using JsonDocument vectors = KeyHistoryFixture.Load();
                string accountId = vectors.RootElement.GetProperty("accountId").GetString()!;
                List<string> wrong = new List<string>();
                int count = 0;
                foreach (JsonElement item in vectors.RootElement.GetProperty("refusedDocuments").EnumerateArray())
                {
                    count++;
                    byte[] body = item.TryGetProperty("documentBase64", out JsonElement raw)
                        ? Convert.FromBase64String(raw.GetString()!)
                        : Encoding.UTF8.GetBytes(item.GetProperty("documentJson").GetString()!);
                    ScriptedRepository repository = new ScriptedRepository().Then(_ => KeyHistoryFixture.Bytes(body));
                    HttpAccountChainSource source = KeyHistoryFixture.Source(repository, new ManualClock(DateTimeOffset.UnixEpoch));
                    AccountChainLookup lookup = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                    string expected = item.GetProperty("refusal").GetString()!;
                    if (lookup is not AccountChainLookup.Refused refused || refused.Code.ToString() != expected)
                    {
                        wrong.Add($"{item.GetProperty("name").GetString()}: {lookup}, not {expected}");
                    }
                }

                return new ListOutcome(count, string.Join("; ", wrong));
            })
            .TheTest
            .ShouldPass<ListOutcome>((because, outcome) =>
            {
                because.ItsTrue($"there are refused documents ({outcome.Count})", outcome.Count == 23);
                because.ItsTrue($"each is refused with its code ({outcome.Wrong})", outcome.Wrong.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private sealed record ListOutcome(int Count, string Wrong);

    private sealed record RemovalOutcome(KeyHistoryRemoval? Retired, KeyHistoryRemoval? Narrowed, KeyHistoryRemoval? Compromised, KeyHistoryRemoval? Current, int LinesAfterRotation);
}
