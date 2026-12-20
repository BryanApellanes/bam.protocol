using System.Net;
using Bam.DependencyInjection;
using Bam.Protocol.Accounts;
using Bam.Protocol.ContentSignatures;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// <see cref="HttpAccountChainSource"/>'s cache, its offline behavior and what it refuses (bam.protocol#124). The
/// repository is scripted; the documents are spec/vectors/key-history.json's.
/// </summary>
[UnitTestMenu("HttpAccountChainSource Should", Selector = "hacs")]
public class HttpAccountChainSourceShould : UnitTestMenuContainer
{
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public void FetchOnceThenServeFromTheCache()
    {
        When.A<HttpAccountChainSourceShould>("looks the vector account up twice within CacheFor",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ScriptedRepository repository = new ScriptedRepository().Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, new ManualClock(Start));
                AccountChainLookup first = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                AccountChainLookup second = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                AccountKeyChain? found = source.FindAsync(accountId, CancellationToken.None).GetAwaiter().GetResult();
                return new CacheOutcome(first, second, found?.Envelopes.Count, repository.Seen.Count, repository.Seen[0].Uri.ToString(), new Uri(KeyHistoryFixture.Repository, "keys/" + accountId).ToString());
            })
            .TheTest
            .ShouldPass<CacheOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the first lookup fetches and verifies ({outcome.First})", outcome.First is AccountChainLookup.Found { FromCache: false, State.HeadSeq: 9 });
                because.ItsTrue($"the second comes from the cache ({outcome.Second})", outcome.Second is AccountChainLookup.Found { FromCache: true });
                because.ItsTrue("FindAsync returns the whole chain", outcome.FoundEntries == 10);
                because.ItsTrue($"the repository was asked once ({outcome.Requests})", outcome.Requests == 1);
                because.ItsTrue($"at keys/{{accountId}} under the base address ({outcome.Asked})", outcome.Asked == outcome.Expected);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void FetchWhenTheCachedChainDoesNotReachTheChainRefSeq()
    {
        When.A<HttpAccountChainSourceShould>("asks for seq 9 with a chain cached at head 7",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, new ManualClock(Start));
                AccountChainLookup first = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                AccountKeyChain? second = ((IAccountKeyChainSource)source).FindAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                return new SeqOutcome(first, second?.Envelopes.Count, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<SeqOutcome>((because, outcome) =>
            {
                because.ItsTrue("the first lookup gets head 7", outcome.First is AccountChainLookup.Found { State.HeadSeq: 7 });
                because.ItsTrue("the second fetches again and gets head 9", outcome.SecondEntries == 10);
                because.ItsTrue("the repository was asked twice", outcome.Requests == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RevalidateWithTheETagAndSeeALaterRemoval()
    {
        When.A<HttpAccountChainSourceShould>("revalidates after CacheFor, then gets a chain with a device compromised",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7), "\"h7\""))
                    .Then(_ => KeyHistoryFixture.Status(HttpStatusCode.NotModified))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9), "\"h9\""));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                AccountChainLookup first = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup revalidated = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup later = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                string? thirdDevice = (first as AccountChainLookup.Found)?.State.DeviceListedAt(4)?.DeviceFingerprint;
                AccountKeyStatus? before = thirdDevice is null ? null : (first as AccountChainLookup.Found)?.State.KeyStatusAt(thirdDevice);
                AccountKeyStatus? after = thirdDevice is null ? null : (later as AccountChainLookup.Found)?.State.KeyStatusAt(thirdDevice);
                return new RevalidateOutcome(revalidated, repository.Seen.Count > 1 ? repository.Seen[1].IfNoneMatch : null, before, after, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<RevalidateOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a 304 keeps the cached chain ({outcome.Revalidated})", outcome.Revalidated is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 7 });
                because.ItsTrue($"the revalidation sends the cached ETag ({outcome.IfNoneMatch})", outcome.IfNoneMatch == "\"h7\"");
                because.ItsTrue("the third device is current at head 7", outcome.Before?.Kind == AccountKeyStatusKind.Current);
                because.ItsTrue("and seen compromised once the cache ages out again",
                    outcome.After is { Kind: AccountKeyStatusKind.Removed, Reason: AccountKeyRemovalReason.Compromised, RemovedSeq: 9 });
                because.ItsTrue("the repository was asked three times", outcome.Requests == 3);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AnswerAShorterChainWithTheCachedOne()
    {
        When.A<HttpAccountChainSourceShould>("gets head 9, then head 7 from the repository",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup shorter = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                AccountKeyChain? found = source.FindAsync(accountId, CancellationToken.None).GetAwaiter().GetResult();
                return new HeadOutcome(shorter, found?.Envelopes.Count);
            })
            .TheTest
            .ShouldPass<HeadOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the cached head 9 is kept and returned ({outcome.Lookup})", outcome.Lookup is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 9 });
                because.ItsTrue("and FindAsync still gives the head 9 chain", outcome.FoundEntries == 10);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAChainThatForksBelowTheCachedHead()
    {
        When.A<HttpAccountChainSourceShould>("gets head 9, then a chain with a different entry at seq 7",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.ForkedDocument()));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup forked = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                ScriptedRepository fresh = new ScriptedRepository().Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.ForkedDocument()));
                AccountChainLookup alone = KeyHistoryFixture.Source(fresh, clock).LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new ForkOutcome(forked, alone is AccountChainLookup.Found);
            })
            .TheTest
            .ShouldPass<ForkOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the fork is refused as rewound ({outcome.Lookup})", outcome.Lookup is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Rewound });
                because.ItsTrue("though a reader with no cached chain accepts the forked document, which is valid on its own", outcome.AcceptedAlone);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheCachedHeadWhenOverlappingLookupsAnswerOutOfOrder()
    {
        When.A<HttpAccountChainSourceShould>("caches head 7, then two lookups overlap and the newer answer lands first",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                GatedRepository repository = new GatedRepository();
                HttpAccountChainSource source = new HttpAccountChainSource(new HttpClient(repository), KeyHistoryFixture.DevLevel(), new Bam.Encryption.DetachedSignatureVerifier(), new HttpAccountChainSourceOptions(), clock);
                Task<AccountChainLookup> seed = source.LookupAsync(accountId, 0, CancellationToken.None);
                repository.WaitForRequest();
                repository.Answer(0, KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7), "\"h7\""));
                seed.GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));

                Task<AccountChainLookup> slow200 = source.LookupAsync(accountId, 0, CancellationToken.None);
                repository.WaitForRequest();
                Task<AccountChainLookup> slow304 = source.LookupAsync(accountId, 0, CancellationToken.None);
                repository.WaitForRequest();
                Task<AccountChainLookup> fast = source.LookupAsync(accountId, 9, CancellationToken.None);
                repository.WaitForRequest();
                repository.Answer(3, KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9), "\"h9\""));
                AccountChainLookup newer = fast.GetAwaiter().GetResult();
                repository.Answer(1, KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7), "\"h7\""));
                repository.Answer(2, KeyHistoryFixture.Status(System.Net.HttpStatusCode.NotModified));
                AccountChainLookup older200 = slow200.GetAwaiter().GetResult();
                AccountChainLookup older304 = slow304.GetAwaiter().GetResult();
                AccountChainLookup afterwards = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new OverlapOutcome(newer, older200, older304, afterwards);
            })
            .TheTest
            .ShouldPass<OverlapOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the newer lookup gets head 9 ({outcome.Newer})", outcome.Newer is AccountChainLookup.Found { FromCache: false, State.HeadSeq: 9 });
                because.ItsTrue($"the late 200 with head 7 is answered with head 9 ({outcome.Older200})", outcome.Older200 is AccountChainLookup.Found { State.HeadSeq: 9 });
                because.ItsTrue($"the late 304 for head 7 is answered with head 9 ({outcome.Older304})", outcome.Older304 is AccountChainLookup.Found { State.HeadSeq: 9 });
                because.ItsTrue($"and the cache still holds head 9 ({outcome.Afterwards})", outcome.Afterwards is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 9 });
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void FallBackWhenTheBodyStallsOrBreaks()
    {
        When.A<HttpAccountChainSourceShould>("gets headers and then a body that stalls past FetchTimeout, or a connection reset mid-body",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                HttpAccountChainSourceOptions quick = new HttpAccountChainSourceOptions { FetchTimeout = TimeSpan.FromMilliseconds(300) };
                ManualClock clock = new ManualClock(Start);
                HttpAccountChainSource stalled = KeyHistoryFixture.Source(new ScriptedRepository().Then(_ => KeyHistoryFixture.Streamed(new BrokenBodyStream(true))), clock, quick);
                HttpAccountChainSource reset = KeyHistoryFixture.Source(new ScriptedRepository().Then(_ => KeyHistoryFixture.Streamed(new BrokenBodyStream(false))), clock, quick);
                ScriptedRepository cachedRepository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => KeyHistoryFixture.Streamed(new BrokenBodyStream(true)));
                HttpAccountChainSource withCache = KeyHistoryFixture.Source(cachedRepository, clock, quick);
                withCache.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
                AccountChainLookup stall = stalled.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                long stallMilliseconds = watch.ElapsedMilliseconds;
                return new BodyOutcome(stall, stallMilliseconds,
                    reset.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult(),
                    withCache.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult());
            })
            .TheTest
            .ShouldPass<BodyOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a stalled body ends as unavailable ({outcome.Stalled})", outcome.Stalled is AccountChainLookup.Unavailable);
                because.ItsTrue($"within the fetch timeout, not the caller's patience ({outcome.StallMilliseconds} ms)", outcome.StallMilliseconds < 5000);
                because.ItsTrue($"a reset mid-body ends as unavailable, not an exception ({outcome.Reset})", outcome.Reset is AccountChainLookup.Unavailable);
                because.ItsTrue($"with a cached chain that reaches the seq, a stalled body falls back to it ({outcome.WithCache})", outcome.WithCache is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 9 });
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void EvictTheOldestAccountWhenTheByteBudgetIsFull()
    {
        When.A<HttpAccountChainSourceShould>("caches two accounts under a byte budget that holds either chain but not both",
            () => this,
            _ =>
            {
                string first = KeyHistoryFixture.AccountId();
                string second = KeyHistoryFixture.OtherAccountId();
                string firstDocument = KeyHistoryFixture.DocumentAt(0);
                string secondDocument = KeyHistoryFixture.OtherAccountDocument();
                HttpAccountChainSourceOptions tight = new HttpAccountChainSourceOptions { MaximumDocumentBytes = Math.Max(System.Text.Encoding.UTF8.GetByteCount(firstDocument), System.Text.Encoding.UTF8.GetByteCount(secondDocument)) };
                tight = new HttpAccountChainSourceOptions { MaximumDocumentBytes = tight.MaximumDocumentBytes, MaximumCachedBytes = tight.SmallestCachedBytes };
                long firstBytes = KeyHistoryFixture.EnvelopeBytes(firstDocument);
                long secondBytes = KeyHistoryFixture.EnvelopeBytes(secondDocument);
                bool bothDoNotFit = tight.Problem() is null && firstBytes <= tight.MaximumCachedBytes && secondBytes <= tight.MaximumCachedBytes && firstBytes + secondBytes > tight.MaximumCachedBytes;
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(firstDocument))
                    .Then(_ => KeyHistoryFixture.Json(secondDocument))
                    .Then(_ => KeyHistoryFixture.Json(firstDocument));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, tight);
                source.LookupAsync(first, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromSeconds(1));
                source.LookupAsync(second, 0, CancellationToken.None).GetAwaiter().GetResult();
                AccountChainLookup secondAgain = source.LookupAsync(second, 0, CancellationToken.None).GetAwaiter().GetResult();
                AccountChainLookup firstAgain = source.LookupAsync(first, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new EvictionOutcome(bothDoNotFit, secondAgain, firstAgain, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<EvictionOutcome>((because, outcome) =>
            {
                because.ItsTrue("the smallest budget the options allow holds either chain but not both (the test's own precondition)", outcome.Precondition);
                because.ItsTrue($"the account cached last is still cached ({outcome.Kept})", outcome.Kept is AccountChainLookup.Found { FromCache: true });
                because.ItsTrue($"the account cached first was evicted, so it is fetched again ({outcome.Evicted}, {outcome.Requests} requests)", outcome.Evicted is AccountChainLookup.Found { FromCache: false } && outcome.Requests == 3);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void EvictTheOldestAccountWhenTheAccountLimitIsReached()
    {
        When.A<HttpAccountChainSourceShould>("caches two accounts with room for one",
            () => this,
            _ =>
            {
                string first = KeyHistoryFixture.AccountId();
                string second = KeyHistoryFixture.OtherAccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.OtherAccountDocument()))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, new HttpAccountChainSourceOptions { MaximumCachedAccounts = 1 });
                source.LookupAsync(first, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromSeconds(1));
                source.LookupAsync(second, 0, CancellationToken.None).GetAwaiter().GetResult();
                AccountChainLookup secondAgain = source.LookupAsync(second, 0, CancellationToken.None).GetAwaiter().GetResult();
                AccountChainLookup firstAgain = source.LookupAsync(first, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new EvictionOutcome(true, secondAgain, firstAgain, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<EvictionOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the account cached last is still cached ({outcome.Kept})", outcome.Kept is AccountChainLookup.Found { FromCache: true });
                because.ItsTrue($"the account cached first was evicted, so it is fetched again ({outcome.Evicted}, {outcome.Requests} requests)", outcome.Evicted is AccountChainLookup.Found { FromCache: false, State.HeadSeq: 9 } && outcome.Requests == 3);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void FallBackToTheChainCachedNowNotTheOneTheLookupStartedWith()
    {
        When.A<HttpAccountChainSourceShould>("caches head 7, then overlaps a lookup that gets head 9 with one that fails",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                GatedRepository repository = new GatedRepository();
                HttpAccountChainSource source = new HttpAccountChainSource(new HttpClient(repository), KeyHistoryFixture.DevLevel(), new Bam.Encryption.DetachedSignatureVerifier(), new HttpAccountChainSourceOptions(), clock);
                Task<AccountChainLookup> seed = source.LookupAsync(accountId, 0, CancellationToken.None);
                repository.WaitForRequest();
                repository.Answer(0, KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)));
                seed.GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));

                Task<AccountChainLookup> failing500 = source.LookupAsync(accountId, 0, CancellationToken.None);
                repository.WaitForRequest();
                Task<AccountChainLookup> failingReset = source.LookupAsync(accountId, 0, CancellationToken.None);
                repository.WaitForRequest();
                Task<AccountChainLookup> newer = source.LookupAsync(accountId, 9, CancellationToken.None);
                repository.WaitForRequest();
                repository.Answer(3, KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                AccountChainLookup stored = newer.GetAwaiter().GetResult();
                repository.Answer(1, KeyHistoryFixture.Status(HttpStatusCode.InternalServerError));
                repository.Answer(2, KeyHistoryFixture.Streamed(new BrokenBodyStream(false)));
                return new FallbackOutcome(stored, failing500.GetAwaiter().GetResult(), failingReset.GetAwaiter().GetResult());
            })
            .TheTest
            .ShouldPass<FallbackOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the overlapping lookup stores head 9 ({outcome.Stored})", outcome.Stored is AccountChainLookup.Found { State.HeadSeq: 9 });
                because.ItsTrue($"a lookup that started at head 7 and got a 500 falls back to head 9 ({outcome.After500})", outcome.After500 is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 9 });
                because.ItsTrue($"and so does one whose body broke off ({outcome.AfterReset})", outcome.AfterReset is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 9 });
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void FailClosedOfflineWithNoCache()
    {
        When.A<HttpAccountChainSourceShould>("looks up an account while the repository is unreachable or failing",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                HttpAccountChainSource unreachable = KeyHistoryFixture.Source(new ScriptedRepository().Then(_ => null), new ManualClock(Start));
                HttpAccountChainSource failing = KeyHistoryFixture.Source(new ScriptedRepository().Then(_ => KeyHistoryFixture.Status(HttpStatusCode.ServiceUnavailable)), new ManualClock(Start));
                return new OfflineOutcome(
                    unreachable.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult(),
                    unreachable.FindAsync(accountId, CancellationToken.None).GetAwaiter().GetResult() is null,
                    failing.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult());
            })
            .TheTest
            .ShouldPass<OfflineOutcome>((because, outcome) =>
            {
                because.ItsTrue($"an unreachable repository is unavailable ({outcome.Unreachable})", outcome.Unreachable is AccountChainLookup.Unavailable);
                because.ItsTrue("FindAsync returns no chain, so nothing verifies", outcome.FindReturnedNull);
                because.ItsTrue($"a 503 is unavailable too ({outcome.Failing})", outcome.Failing is AccountChainLookup.Unavailable);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void UseACachedChainOfflineOnlyWhenItReachesTheSeq()
    {
        When.A<HttpAccountChainSourceShould>("caches head 9, loses the repository, then asks for seq 9 and seq 10",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => null);
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromHours(1));
                AccountChainLookup reaching = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                AccountChainLookup beyond = source.LookupAsync(accountId, 10, CancellationToken.None).GetAwaiter().GetResult();
                return new StaleOutcome(reaching, beyond);
            })
            .TheTest
            .ShouldPass<StaleOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a stale chain that reaches seq 9 is used ({outcome.Reaching})", outcome.Reaching is AccountChainLookup.Found { FromCache: true });
                because.ItsTrue($"one that doesn't reach seq 10 isn't ({outcome.Beyond})", outcome.Beyond is AccountChainLookup.Unavailable);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReturnNotFoundButKeepTheCachedHeadOn404()
    {
        When.A<HttpAccountChainSourceShould>("caches head 9, gets a 404, then a forked chain, then head 7",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => KeyHistoryFixture.Status(HttpStatusCode.NotFound))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.ForkedDocument()))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup missing = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                AccountChainLookup forked = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                AccountChainLookup older = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new NotFoundOutcome(missing, forked, older);
            })
            .TheTest
            .ShouldPass<NotFoundOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a 404 is not found ({outcome.Missing})", outcome.Missing is AccountChainLookup.NotFound);
                because.ItsTrue($"a fork served after it is still refused as rewound ({outcome.Forked})", outcome.Forked is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Rewound });
                because.ItsTrue($"and an older chain served after it is answered with the cached head 9 ({outcome.Older})", outcome.Older is AccountChainLookup.Found { State.HeadSeq: 9 });
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseADocumentOverTheSizeLimit()
    {
        When.A<HttpAccountChainSourceShould>("reads a document bigger than MaximumDocumentBytes",
            () => this,
            _ =>
            {
                ScriptedRepository repository = new ScriptedRepository().Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, new ManualClock(Start), new HttpAccountChainSourceOptions { MaximumDocumentBytes = 100 });
                return new RefusalOutcome(source.LookupAsync(KeyHistoryFixture.AccountId(), 0, CancellationToken.None).GetAwaiter().GetResult(), false);
            })
            .TheTest
            .ShouldPass<RefusalOutcome>((because, outcome) =>
                because.ItsTrue($"it's refused as too large ({outcome.Lookup})", outcome.Lookup is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.TooLarge }))
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseALevelOrAccountIdItCannotUse()
    {
        When.A<HttpAccountChainSourceShould>("builds sources with bad levels and asks for a bad account id",
            () => this,
            _ =>
            {
                string? Problem(RepositoryLevel level) => level.Problem();
                RepositoryLevel dev = KeyHistoryFixture.DevLevel();
                string? badAccount = null;
                try
                {
                    KeyHistoryFixture.Source(new ScriptedRepository(), new ManualClock(Start)).LookupAsync("../admin", 0, CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (ArgumentException ex)
                {
                    badAccount = ex.ParamName;
                }

                string? constructorThrew = null;
                try
                {
                    HttpAccountChainSource unusable = new HttpAccountChainSource(new HttpClient(), dev with { BaseUri = new Uri("http://keys.example/") }, new Bam.Encryption.DetachedSignatureVerifier(), new HttpAccountChainSourceOptions(), TimeProvider.System);
                    constructorThrew = unusable.Level.ToString();
                }
                catch (ArgumentException ex)
                {
                    constructorThrew = ex.ParamName;
                }

                return new SetupOutcome(
                    Problem(dev),
                    Problem(dev with { BaseUri = new Uri("http://localhost:5000/") }),
                    Problem(dev with { BaseUri = new Uri("http://keys.example/") }),
                    Problem(dev with { BaseUri = new Uri("https://keys.example/repo") }),
                    Problem(dev with { BaseUri = new Uri("https://keys.example/?x=1") }),
                    Problem(dev with { Level = (ProcessModes)7 }),
                    Problem(dev with { TrustedReceiptDomains = new[] { "StarTribe.io" } }),
                    new HttpAccountChainSourceOptions { CacheFor = TimeSpan.FromSeconds(-1) }.Problem()
                        ?? new HttpAccountChainSourceOptions { FetchTimeout = TimeSpan.Zero }.Problem()
                        ?? new HttpAccountChainSourceOptions { MaximumCachedBytes = 0 }.Problem(),
                    badAccount, constructorThrew,
                    new HttpAccountChainSourceOptions { FetchTimeout = TimeSpan.Zero }.Problem() is not null
                        && new HttpAccountChainSourceOptions { FetchTimeout = TimeSpan.FromHours(2) }.Problem() is not null
                        && new HttpAccountChainSourceOptions { MaximumCachedBytes = 0 }.Problem() is not null
                        && new HttpAccountChainSourceOptions { MaximumDocumentBytes = 1000, MaximumCachedBytes = 749 }.Problem() is not null
                        && new HttpAccountChainSourceOptions { MaximumDocumentBytes = 1000, MaximumCachedBytes = 750, FetchTimeout = TimeSpan.FromHours(1) }.Problem() is null);
            })
            .TheTest
            .ShouldPass<SetupOutcome>((because, outcome) =>
            {
                because.ItsTrue("an HTTPS base address ending in / is fine", outcome.Https is null);
                because.ItsTrue("HTTP to a loopback host is fine", outcome.Loopback is null);
                because.ItsTrue("HTTP to anything else is refused", outcome.PlainHttp is not null);
                because.ItsTrue("a base address without a trailing / is refused", outcome.NoSlash is not null);
                because.ItsTrue("a base address with a query is refused", outcome.Query is not null);
                because.ItsTrue("a level that isn't dev, test or prod is refused", outcome.BadLevel is not null);
                because.ItsTrue("a receipt domain that isn't a lowercase domain is refused", outcome.BadDomain is not null);
                because.ItsTrue("a negative CacheFor is refused", outcome.NegativeCache is not null);
                because.ItsTrue("a zero or over-an-hour FetchTimeout, and a byte budget below three quarters of a document, are refused; exactly three quarters and an hour are not", outcome.ZeroTimeoutAndBudget);
                because.ItsTrue($"an account id that isn't 64 hex digits never reaches a URL ({outcome.BadAccount})", outcome.BadAccount == "accountId");
                because.ItsTrue($"the constructor refuses an unusable level ({outcome.ConstructorThrew})", outcome.ConstructorThrew == "level");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RegisterAsTheChainSourceForItsLevel()
    {
        When.A<HttpAccountChainSourceShould>("calls AddAccountChainSource with the dev level",
            () => this,
            _ =>
            {
                ServiceRegistry registry = new ServiceRegistry();
                RepositoryLevel level = KeyHistoryFixture.DevLevel();
                registry.AddAccountChainSource(level);
                IAccountKeyChainSource source = registry.Get<IAccountKeyChainSource>();
                return new RegistrationOutcome(source is HttpAccountChainSource http && ReferenceEquals(http.Level, level),
                    ReferenceEquals(registry.Get<HttpAccountChainSource>(), source), ReferenceEquals(registry.Get<RepositoryLevel>(), level));
            })
            .TheTest
            .ShouldPass<RegistrationOutcome>((because, outcome) =>
            {
                because.ItsTrue("the chain source is an HttpAccountChainSource for that level", outcome.IsHttpSourceForLevel);
                because.ItsTrue("the same instance is registered as itself", outcome.SameInstance);
                because.ItsTrue("the level is registered", outcome.LevelRegistered);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void LetASourceWithoutACacheIgnoreTheSeq()
    {
        When.A<HttpAccountChainSourceShould>("calls the seq overload on a source that implements only FindAsync(accountId)",
            () => this,
            _ =>
            {
                AccountKeyChain chain = new AccountKeyChain(new[] { new byte[] { 1 } });
                IAccountKeyChainSource source = new FixedSource(chain);
                return new OverloadOutcome(ReferenceEquals(source.FindAsync("a", 42, CancellationToken.None).GetAwaiter().GetResult(), chain));
            })
            .TheTest
            .ShouldPass<OverloadOutcome>((because, outcome) => because.ItsTrue("the default overload calls FindAsync(accountId)", outcome.SameChain))
            .SoBeHappy()
            .UnlessItFailed();
    }

    private sealed class FixedSource : IAccountKeyChainSource
    {
        private readonly AccountKeyChain _chain;

        internal FixedSource(AccountKeyChain chain)
        {
            _chain = chain;
        }

        public Task<AccountKeyChain?> FindAsync(string accountId, CancellationToken cancellationToken) => Task.FromResult<AccountKeyChain?>(_chain);
    }

    private sealed record CacheOutcome(AccountChainLookup First, AccountChainLookup Second, int? FoundEntries, int Requests, string Asked, string Expected);

    private sealed record SeqOutcome(AccountChainLookup First, int? SecondEntries, int Requests);

    private sealed record RevalidateOutcome(AccountChainLookup Revalidated, string? IfNoneMatch, AccountKeyStatus? Before, AccountKeyStatus? After, int Requests);

    private sealed record RefusalOutcome(AccountChainLookup Lookup, bool FindReturnedNull);

    private sealed record OfflineOutcome(AccountChainLookup Unreachable, bool FindReturnedNull, AccountChainLookup Failing);

    private sealed record StaleOutcome(AccountChainLookup Reaching, AccountChainLookup Beyond);

    private sealed record SetupOutcome(string? Https, string? Loopback, string? PlainHttp, string? NoSlash, string? Query, string? BadLevel, string? BadDomain, string? NegativeCache, string? BadAccount, string? ConstructorThrew, bool ZeroTimeoutAndBudget);

    private sealed record ForkOutcome(AccountChainLookup Lookup, bool AcceptedAlone);

    private sealed record HeadOutcome(AccountChainLookup Lookup, int? FoundEntries);

    private sealed record OverlapOutcome(AccountChainLookup Newer, AccountChainLookup Older200, AccountChainLookup Older304, AccountChainLookup Afterwards);

    private sealed record BodyOutcome(AccountChainLookup Stalled, long StallMilliseconds, AccountChainLookup Reset, AccountChainLookup WithCache);

    private sealed record EvictionOutcome(bool Precondition, AccountChainLookup Kept, AccountChainLookup Evicted, int Requests);

    private sealed record FallbackOutcome(AccountChainLookup Stored, AccountChainLookup After500, AccountChainLookup AfterReset);

    private sealed record NotFoundOutcome(AccountChainLookup Missing, AccountChainLookup Forked, AccountChainLookup Older);

    private sealed record RegistrationOutcome(bool IsHttpSourceForLevel, bool SameInstance, bool LevelRegistered);

    private sealed record OverloadOutcome(bool SameChain);
}
