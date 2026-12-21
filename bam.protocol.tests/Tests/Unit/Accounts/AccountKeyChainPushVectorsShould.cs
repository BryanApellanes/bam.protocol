using System.Text.Json;
using Bam.Encryption;
using Bam.Protocol.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// Holds the C# push rules to spec/vectors/account-key-chain-push.json, which spec/vectors/tools/generate.py writes
/// independently of this code (bam.protocol#252): each accepted and pushed pair gets the result and fields given, and
/// each refused chain is refused where the file says.
/// </summary>
[UnitTestMenu("Account key chain push vectors Should", Selector = "akpushv")]
public class AccountKeyChainPushVectorsShould : UnitTestMenuContainer
{
    private const int Pairs = 21;

    private const int RefusedChains = 4;

    [UnitTest]
    public void JudgeEveryPairAsTheFileSays()
    {
        When.A<AccountKeyChainPushVectorsShould>("judges each pushed chain in the push vectors against its accepted chain",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                JsonElement root = document.RootElement;
                AccountKeyChainPush judge = new AccountKeyChainPush(Verifier(root));
                List<string> mismatches = new List<string>();
                int count = 0;
                foreach (JsonElement pair in root.GetProperty("pairs").EnumerateArray())
                {
                    count++;
                    AccountKeyPushResult result = judge.Judge(Chain(pair.GetProperty("acceptedBase64")), Chain(pair.GetProperty("pushedBase64")));
                    string expected = Expected(pair.GetProperty("expect"));
                    string actual = Actual(result);
                    if (expected != actual)
                    {
                        mismatches.Add($"{pair.GetProperty("name").GetString()}: expected {expected}, got {actual}");
                    }
                }

                return new PairsOutcome(count, mismatches.ToArray());
            })
            .TheTest
            .ShouldPass<PairsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the file has the {Pairs} pairs this test was written for ({outcome.Count})", outcome.Count == Pairs);
                because.ItsTrue($"each gets its result and fields ({string.Join("; ", outcome.Mismatches)})", outcome.Mismatches.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseEveryBadSettleWhereTheFileSays()
    {
        When.A<AccountKeyChainPushVectorsShould>("verifies each refused chain in the push vectors on its own",
            () => this,
            _ =>
            {
                using JsonDocument document = Load();
                JsonElement root = document.RootElement;
                AccountKeyChainVerifier verifier = Verifier(root);
                List<string> mismatches = new List<string>();
                int count = 0;
                foreach (JsonElement refused in root.GetProperty("refusedChains").EnumerateArray())
                {
                    count++;
                    string expected = $"{refused.GetProperty("refusal").GetString()}@{refused.GetProperty("seq").GetInt64()}";
                    string actual = verifier.Verify(Chain(refused.GetProperty("envelopesBase64"))) is AccountKeyVerification.Refused r ? $"{r.Code}@{r.Seq}" : "Verified";
                    if (expected != actual)
                    {
                        mismatches.Add($"{refused.GetProperty("name").GetString()}: expected {expected}, got {actual}");
                    }
                }

                return new PairsOutcome(count, mismatches.ToArray());
            })
            .TheTest
            .ShouldPass<PairsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the file has the {RefusedChains} refused chains this test was written for ({outcome.Count})", outcome.Count == RefusedChains);
                because.ItsTrue($"each is refused with its code at its seq ({string.Join("; ", outcome.Mismatches)})", outcome.Mismatches.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    // The expected and actual results in one spelling: the result name, then each field the file gives for it.
    private static string Expected(JsonElement expect)
    {
        string result = expect.GetProperty("result").GetString()!;
        return result switch
        {
            "Extended" => $"Extended first={expect.GetProperty("firstNewSeq").GetInt64()} head={expect.GetProperty("headSeq").GetInt64()}",
            "ConflictBelowHead" => $"ConflictBelowHead seq={expect.GetProperty("seq").GetInt64()} hash={expect.GetProperty("envelopeHash").GetString()} signer={expect.GetProperty("signer").GetString()}",
            "Fork" => $"Fork seq={expect.GetProperty("forkSeq").GetInt64()} held={Hashes(expect.GetProperty("heldBranch"))} pushed={Hashes(expect.GetProperty("pushedBranch"))}",
            "Settled" => $"Settled seq={expect.GetProperty("forkSeq").GetInt64()} discarded={Hashes(expect.GetProperty("discardedBranch"))} head={expect.GetProperty("headSeq").GetInt64()}",
            _ => result,
        };
    }

    private static string Actual(AccountKeyPushResult result) => result switch
    {
        AccountKeyPushResult.Extended extended => $"Extended first={extended.FirstNewSeq} head={extended.State.HeadSeq}",
        AccountKeyPushResult.ConflictBelowHead conflict => $"ConflictBelowHead seq={conflict.Seq} hash={conflict.EnvelopeHash} signer={conflict.Signer}",
        AccountKeyPushResult.Fork fork => $"Fork seq={fork.ForkSeq} held={string.Join(",", fork.HeldBranch)} pushed={string.Join(",", fork.PushedBranch)}",
        AccountKeyPushResult.Settled settled => $"Settled seq={settled.ForkSeq} discarded={string.Join(",", settled.DiscardedBranch)} head={settled.State.HeadSeq}",
        AccountKeyPushResult.Refused refused => $"Refused {refused.Code}@{refused.Seq}",
        AccountKeyPushResult.AlreadyHeld => "AlreadyHeld",
        AccountKeyPushResult.Behind => "Behind",
        _ => result.GetType().Name,
    };

    private static string Hashes(JsonElement array) => string.Join(",", array.EnumerateArray().Select(hash => hash.GetString()));

    private static AccountKeyChain Chain(JsonElement array) => new AccountKeyChain(array.EnumerateArray().Select(envelope => Convert.FromBase64String(envelope.GetString()!)).ToList());

    private static AccountKeyChainVerifier Verifier(JsonElement root)
    {
        JsonElement policy = root.GetProperty("relyingPartyPolicy");
        ProcessModes level = AccountKeyEntryCodec.LevelFromName(policy.GetProperty("level").GetString() ?? string.Empty)
            ?? throw new InvalidOperationException("The vector file names no level.");
        IEnumerable<RelyingPartyEntry> entries = policy.GetProperty("relyingParties").EnumerateArray()
            .Select(party => new RelyingPartyEntry(party.GetProperty("rpId").GetString()!, party.GetProperty("origins").EnumerateArray().Select(origin => origin.GetString()!).ToArray()));
        return new AccountKeyChainVerifier(new AccountKeyChainOptions { ExpectedLevel = level }, new DetachedSignatureVerifier(), RelyingPartyPolicy.For(level, entries));
    }

    private static JsonDocument Load() => JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "vectors", "account-key-chain-push.json")));

    private sealed record PairsOutcome(int Count, string[] Mismatches);
}
