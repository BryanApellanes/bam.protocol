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
        When.A<HttpAccountChainSourceShould>("asks for seq 9, RefetchAfter after a chain was cached at head 7",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                ManualClock clock = new ManualClock(Start);
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                AccountChainLookup first = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(new HttpAccountChainSourceOptions().RefetchAfter);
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
    public void AskAgainAfterCacheForEvenWhenTheCachedChainReachesTheSeq()
    {
        When.A<HttpAccountChainSourceShould>("caches head 7, then asks for seq 4 after CacheFor while the repository has head 9 with a device compromised",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                AccountChainLookup first = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                AccountChainLookup withinCacheFor = source.LookupAsync(accountId, 4, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(new HttpAccountChainSourceOptions().CacheFor);
                AccountChainLookup later = source.LookupAsync(accountId, 4, CancellationToken.None).GetAwaiter().GetResult();
                string? thirdDevice = (first as AccountChainLookup.Found)?.State.DeviceListedAt(4)?.DeviceFingerprint;
                AccountKeyStatus? after = thirdDevice is null ? null : (later as AccountChainLookup.Found)?.State.KeyStatusAt(thirdDevice);
                return new LowerBoundOutcome(withinCacheFor, later, after, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<LowerBoundOutcome>((because, outcome) =>
            {
                because.ItsTrue($"within CacheFor, a chain that reaches seq 4 comes from the cache ({outcome.WithinCacheFor})", outcome.WithinCacheFor is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 7 });
                because.ItsTrue($"after CacheFor the reader asks again though head 7 still reaches seq 4 ({outcome.Later})", outcome.Later is AccountChainLookup.Found { FromCache: false, State.HeadSeq: 9 });
                because.ItsTrue("and sees the device compromised", outcome.After is { Kind: AccountKeyStatusKind.Removed, Reason: AccountKeyRemovalReason.Compromised });
                because.ItsTrue($"the repository was asked twice ({outcome.Requests})", outcome.Requests == 2);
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
    public void ShareOneRequestBetweenConcurrentLookups()
    {
        When.A<HttpAccountChainSourceShould>("caches head 7, lets it age, then starts three lookups for the account before the repository answers",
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

                Task<AccountChainLookup> first = source.LookupAsync(accountId, 0, CancellationToken.None);
                repository.WaitForRequest();
                Task<AccountChainLookup> second = source.LookupAsync(accountId, 0, CancellationToken.None);
                Task<AccountChainLookup> third = source.LookupAsync(accountId, 9, CancellationToken.None);
                bool waitingBeforeTheAnswer = !second.IsCompleted && !third.IsCompleted;
                repository.Answer(1, KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9), "\"h9\""));
                AccountChainLookup asked = first.GetAwaiter().GetResult();
                AccountChainLookup joined = second.GetAwaiter().GetResult();
                AccountChainLookup joinedForSeq9 = third.GetAwaiter().GetResult();
                AccountChainLookup afterwards = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new SharedOutcome(asked, joined, joinedForSeq9, afterwards, waitingBeforeTheAnswer, repository.Arrived);
            })
            .TheTest
            .ShouldPass<SharedOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the lookup that asked gets head 9 ({outcome.First})", outcome.First is AccountChainLookup.Found { FromCache: false, State.HeadSeq: 9 });
                because.ItsTrue($"the ones that joined it get head 9 too ({outcome.Second}, {outcome.Third})", outcome.Second is AccountChainLookup.Found { State.HeadSeq: 9 } && outcome.Third is AccountChainLookup.Found { State.HeadSeq: 9 });
                because.ItsTrue("they waited for the repository's answer", outcome.WaitedForTheAnswer);
                because.ItsTrue($"the cache holds head 9 afterwards ({outcome.Afterwards})", outcome.Afterwards is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 9 });
                because.ItsTrue($"the repository was asked twice in all, once for the seed and once for the three ({outcome.Requests})", outcome.Requests == 2);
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
    public void FallBackPerCallerWhenASharedFetchFails()
    {
        When.A<HttpAccountChainSourceShould>("caches head 7, lets it age, then lookups for seq 7 and seq 9 share a fetch that gets a 500",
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

                Task<AccountChainLookup> reaching = source.LookupAsync(accountId, 7, CancellationToken.None);
                repository.WaitForRequest();
                Task<AccountChainLookup> beyond = source.LookupAsync(accountId, 9, CancellationToken.None);
                repository.Answer(1, KeyHistoryFixture.Status(HttpStatusCode.InternalServerError));
                return new SharedFailureOutcome(reaching.GetAwaiter().GetResult(), beyond.GetAwaiter().GetResult(),
                    source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult(), repository.Arrived);
            })
            .TheTest
            .ShouldPass<SharedFailureOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the lookup for seq 7 falls back to the cached head 7 ({outcome.Reaching})", outcome.Reaching is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 7 });
                because.ItsTrue($"the one for seq 9, sharing the same fetch, is unavailable ({outcome.Beyond})", outcome.Beyond is AccountChainLookup.Unavailable);
                because.ItsTrue($"and so is a seq 9 lookup right after, without asking again ({outcome.Replayed}, {outcome.Requests} requests)", outcome.Replayed is AccountChainLookup.Unavailable && outcome.Requests == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AnswerASeqPastTheHeadFromTheCacheUntilRefetchAfter()
    {
        When.A<HttpAccountChainSourceShould>("caches head 7, then gets fifty lookups for seq 9 before and after RefetchAfter",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository().Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                List<AccountChainLookup> within = new List<AccountChainLookup>();
                for (int i = 0; i < 50; i++)
                {
                    within.Add(source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult());
                    clock.Advance(TimeSpan.FromMilliseconds(250));
                }

                int requestsWithin = repository.Seen.Count;
                clock.Advance(TimeSpan.FromSeconds(3));
                for (int i = 0; i < 50; i++)
                {
                    source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                }

                return new ThrottleOutcome(within.TrueForAll(lookup => lookup is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 7 }), requestsWithin, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<ThrottleOutcome>((because, outcome) =>
            {
                because.ItsTrue("every lookup within RefetchAfter gets the cached head 7", outcome.AllCached);
                because.ItsTrue($"without asking the repository again ({outcome.RequestsWithin} requests)", outcome.RequestsWithin == 1);
                because.ItsTrue($"after RefetchAfter, fifty more lookups ask once ({outcome.RequestsAfter} requests)", outcome.RequestsAfter == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NeverReplayAChainThatReachesTheSeqPastCacheFor()
    {
        When.A<HttpAccountChainSourceShould>("caches head 7 with CacheFor shorter than RefetchAfter, then asks for seq 4 after CacheFor; and looks up twice with CacheFor zero",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, new HttpAccountChainSourceOptions { CacheFor = TimeSpan.FromSeconds(5) });
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromSeconds(10));
                AccountChainLookup later = source.LookupAsync(accountId, 4, CancellationToken.None).GetAwaiter().GetResult();

                ScriptedRepository uncached = new ScriptedRepository().Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                HttpAccountChainSource noCache = KeyHistoryFixture.Source(uncached, clock, new HttpAccountChainSourceOptions { CacheFor = TimeSpan.Zero });
                noCache.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                noCache.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new CacheForOutcome(later, repository.Seen.Count, uncached.Seen.Count);
            })
            .TheTest
            .ShouldPass<CacheForOutcome>((because, outcome) =>
            {
                because.ItsTrue($"past CacheFor, within RefetchAfter, a chain that reaches seq 4 isn't replayed: the reader asks and gets head 9 ({outcome.Later})", outcome.Later is AccountChainLookup.Found { FromCache: false, State.HeadSeq: 9 });
                because.ItsTrue($"the repository was asked twice ({outcome.Requests})", outcome.Requests == 2);
                because.ItsTrue($"with CacheFor zero every lookup asks ({outcome.UncachedRequests})", outcome.UncachedRequests == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheReplayToItsIntervalWhenTheClockStepsBack()
    {
        When.A<HttpAccountChainSourceShould>("caches head 7, replays a seq 9 lookup, has its wall clock set back a second, then lets RefetchAfter pass (bam.protocol#283)",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository().Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.MoveWallBy(TimeSpan.FromSeconds(-1));
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                int afterStep = repository.Seen.Count;
                clock.Advance(new HttpAccountChainSourceOptions().RefetchAfter);
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                return new StepBackOutcome(afterStep, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<StepBackOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the step back neither ends nor stretches the replay: still one request after it ({outcome.BeforeStep})", outcome.BeforeStep == 1);
                because.ItsTrue($"once RefetchAfter has really passed, the reader asks again ({outcome.AfterStep} requests)", outcome.AfterStep == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReplayARefusalUntilRefetchAfter()
    {
        When.A<HttpAccountChainSourceShould>("gets another account's document, looks up again, then again after RefetchAfter",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.OtherAccountDocument()))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                AccountChainLookup first = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                AccountChainLookup replayed = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                int requestsWithin = repository.Seen.Count;
                clock.Advance(new HttpAccountChainSourceOptions().RefetchAfter);
                AccountChainLookup later = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new RefusalReplayOutcome(first, replayed, requestsWithin, later, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<RefusalReplayOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the document is refused ({outcome.First})", outcome.First is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.WrongAccount });
                because.ItsTrue($"the same refusal is replayed ({outcome.Replayed})", outcome.Replayed is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.WrongAccount });
                because.ItsTrue($"without asking ({outcome.RequestsWithin} requests)", outcome.RequestsWithin == 1);
                because.ItsTrue($"after RefetchAfter the reader asks and gets head 9 ({outcome.Later}, {outcome.RequestsAfter} requests)", outcome.Later is AccountChainLookup.Found { FromCache: false, State.HeadSeq: 9 } && outcome.RequestsAfter == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReplayAnUnavailableAnswerWithTheCachedChainOnlyWhenItReachesTheSeq()
    {
        When.A<HttpAccountChainSourceShould>("caches head 9, lets it age, loses the repository, then asks for seq 9 twice and seq 10",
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
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup asked = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                AccountChainLookup replayed = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                AccountChainLookup beyond = source.LookupAsync(accountId, 10, CancellationToken.None).GetAwaiter().GetResult();
                return new UnavailableReplayOutcome(asked, replayed, beyond, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<UnavailableReplayOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the failed fetch falls back to head 9 ({outcome.Asked})", outcome.Asked is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 9 });
                because.ItsTrue($"the replay does too ({outcome.Replayed})", outcome.Replayed is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 9 });
                because.ItsTrue($"a seq past it is unavailable ({outcome.Beyond})", outcome.Beyond is AccountChainLookup.Unavailable);
                because.ItsTrue($"with no request after the failed one ({outcome.Requests})", outcome.Requests == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AskEveryTimeWhenTheIntervalsAreZero()
    {
        When.A<HttpAccountChainSourceShould>("caches head 7 and asks for seq 9 three times with RefetchAfter zero, and looks an unknown account up three times with NotFoundFor zero",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository chains = new ScriptedRepository().Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)));
                HttpAccountChainSource noReplay = KeyHistoryFixture.Source(chains, clock, new HttpAccountChainSourceOptions { RefetchAfter = TimeSpan.Zero });
                noReplay.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                for (int i = 0; i < 3; i++)
                {
                    noReplay.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                }

                ScriptedRepository missing = new ScriptedRepository().Then(_ => KeyHistoryFixture.Status(HttpStatusCode.NotFound));
                HttpAccountChainSource noNegative = KeyHistoryFixture.Source(missing, clock, new HttpAccountChainSourceOptions { NotFoundFor = TimeSpan.Zero });
                for (int i = 0; i < 3; i++)
                {
                    noNegative.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                }

                return new ZeroIntervalOutcome(chains.Seen.Count, missing.Seen.Count);
            })
            .TheTest
            .ShouldPass<ZeroIntervalOutcome>((because, outcome) =>
            {
                because.ItsTrue($"with RefetchAfter zero each seq 9 lookup asks ({outcome.ChainRequests} requests)", outcome.ChainRequests == 4);
                because.ItsTrue($"with NotFoundFor zero each lookup asks ({outcome.NotFoundRequests} requests)", outcome.NotFoundRequests == 3);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void PassAnUnexpectedExceptionToEveryWaiterAndAskAgainAfter()
    {
        When.A<HttpAccountChainSourceShould>("shares a fetch between two lookups, the handler throws InvalidOperationException, then a third lookup comes",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                GatedRepository repository = new GatedRepository();
                HttpAccountChainSource source = new HttpAccountChainSource(new HttpClient(repository), KeyHistoryFixture.DevLevel(), new Bam.Encryption.DetachedSignatureVerifier(), new HttpAccountChainSourceOptions(), new ManualClock(Start));
                Task<AccountChainLookup> first = source.LookupAsync(accountId, 0, CancellationToken.None);
                repository.WaitForRequest();
                Task<AccountChainLookup> second = source.LookupAsync(accountId, 0, CancellationToken.None);
                repository.Fail(0, new InvalidOperationException("handler broke"));
                bool firstThrew = Throws(first);
                bool secondThrew = Throws(second);
                Task<AccountChainLookup> third = source.LookupAsync(accountId, 0, CancellationToken.None);
                repository.WaitForRequest();
                repository.Answer(1, KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                return new FaultOutcome(firstThrew, secondThrew, third.GetAwaiter().GetResult(), repository.Arrived);
            })
            .TheTest
            .ShouldPass<FaultOutcome>((because, outcome) =>
            {
                because.ItsTrue("the lookup that asked gets the exception", outcome.FirstThrew);
                because.ItsTrue("so does the one that joined it", outcome.SecondThrew);
                because.ItsTrue($"the slot is cleared and nothing is remembered, so the next lookup asks and gets head 9 ({outcome.Third}, {outcome.Requests} requests)", outcome.Third is AccountChainLookup.Found { FromCache: false, State.HeadSeq: 9 } && outcome.Requests == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static bool Throws(Task<AccountChainLookup> lookup)
    {
        try
        {
            lookup.GetAwaiter().GetResult();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    [UnitTest]
    public void RememberA404ForNotFoundFor()
    {
        When.A<HttpAccountChainSourceShould>("looks an unknown account up fifty times, then again after NotFoundFor",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Status(HttpStatusCode.NotFound))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                bool allMissing = true;
                for (int i = 0; i < 50; i++)
                {
                    allMissing &= source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult() is AccountChainLookup.NotFound;
                    clock.Advance(TimeSpan.FromSeconds(1));
                }

                int requestsWithin = repository.Seen.Count;
                clock.Advance(TimeSpan.FromSeconds(10));
                AccountChainLookup created = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new NegativeOutcome(allMissing, requestsWithin, created, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<NegativeOutcome>((because, outcome) =>
            {
                because.ItsTrue("every lookup within NotFoundFor is not found", outcome.AllMissing);
                because.ItsTrue($"from one request ({outcome.RequestsWithin})", outcome.RequestsWithin == 1);
                because.ItsTrue($"after NotFoundFor the account, created meanwhile, is found ({outcome.Created}, {outcome.RequestsAfter} requests)", outcome.Created is AccountChainLookup.Found { FromCache: false, State.HeadSeq: 9 } && outcome.RequestsAfter == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheRememberedAnswersBounded()
    {
        When.A<HttpAccountChainSourceShould>("remembers 404s for three accounts with room for two, then asks for the first again",
            () => this,
            _ =>
            {
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository().Then(_ => KeyHistoryFixture.Status(HttpStatusCode.NotFound));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, new HttpAccountChainSourceOptions { MaximumCachedAccounts = 2 });
                string[] accounts = { new string('a', 64), new string('b', 64), new string('c', 64) };
                foreach (string account in accounts)
                {
                    source.LookupAsync(account, 0, CancellationToken.None).GetAwaiter().GetResult();
                }

                int afterThree = repository.Seen.Count;
                source.LookupAsync(accounts[2], 0, CancellationToken.None).GetAwaiter().GetResult();
                int afterNewest = repository.Seen.Count;
                source.LookupAsync(accounts[0], 0, CancellationToken.None).GetAwaiter().GetResult();
                return new BoundOutcome(afterThree, afterNewest, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<BoundOutcome>((because, outcome) =>
            {
                because.ItsTrue($"each account is asked once ({outcome.AfterThree})", outcome.AfterThree == 3);
                because.ItsTrue($"the newest 404 is still remembered ({outcome.AfterNewest})", outcome.AfterNewest == 3);
                because.ItsTrue($"the oldest was dropped, so it is asked again ({outcome.AfterOldest})", outcome.AfterOldest == 4);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void LetOneCallerGiveUpWithoutCancellingTheSharedFetch()
    {
        When.A<HttpAccountChainSourceShould>("starts two lookups for one account and cancels the first before the repository answers",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                GatedRepository repository = new GatedRepository();
                HttpAccountChainSource source = new HttpAccountChainSource(new HttpClient(repository), KeyHistoryFixture.DevLevel(), new Bam.Encryption.DetachedSignatureVerifier(), new HttpAccountChainSourceOptions(), new ManualClock(Start));
                using CancellationTokenSource giveUp = new CancellationTokenSource();
                Task<AccountChainLookup> impatient = source.LookupAsync(accountId, 0, giveUp.Token);
                repository.WaitForRequest();
                Task<AccountChainLookup> patient = source.LookupAsync(accountId, 0, CancellationToken.None);
                giveUp.Cancel();
                bool cancelled = false;
                try
                {
                    impatient.GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }

                repository.Answer(0, KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                return new GiveUpOutcome(cancelled, patient.GetAwaiter().GetResult(), repository.Arrived);
            })
            .TheTest
            .ShouldPass<GiveUpOutcome>((because, outcome) =>
            {
                because.ItsTrue("the cancelled caller stops waiting with OperationCanceledException", outcome.Cancelled);
                because.ItsTrue($"the other still gets the chain ({outcome.Patient})", outcome.Patient is AccountChainLookup.Found { State.HeadSeq: 9 });
                because.ItsTrue($"from the one request ({outcome.Requests})", outcome.Requests == 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void StopUsingAStaleChainPastMaximumStaleFor()
    {
        When.A<HttpAccountChainSourceShould>("caches head 9, loses the repository, then asks for seq 9 within and past MaximumStaleFor, and with no bound",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                HttpAccountChainSourceOptions hour = new HttpAccountChainSourceOptions { MaximumStaleFor = TimeSpan.FromHours(1) };
                ScriptedRepository repository = new ScriptedRepository().Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9))).Then(_ => null);
                HttpAccountChainSource bounded = KeyHistoryFixture.Source(repository, clock, hour);
                ScriptedRepository unboundedRepository = new ScriptedRepository().Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9))).Then(_ => null);
                HttpAccountChainSource unbounded = KeyHistoryFixture.Source(unboundedRepository, clock, new HttpAccountChainSourceOptions { MaximumStaleFor = null });
                bounded.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                unbounded.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(59) + TimeSpan.FromSeconds(50));
                AccountChainLookup within = bounded.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                int requestsBeforeReplay = repository.Seen.Count;
                clock.Advance(TimeSpan.FromSeconds(11));
                AccountChainLookup replayedPast = bounded.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                bool replayAsked = repository.Seen.Count != requestsBeforeReplay;
                clock.Advance(hour.RefetchAfter);
                AccountChainLookup fetchedPast = bounded.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromDays(10));
                AccountChainLookup noBound = unbounded.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                return new StaleBoundOutcome(within, replayedPast, replayAsked, fetchedPast, noBound);
            })
            .TheTest
            .ShouldPass<StaleBoundOutcome>((because, outcome) =>
            {
                because.ItsTrue($"within MaximumStaleFor the stale chain stands in ({outcome.Within})", outcome.Within is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 9 });
                because.ItsTrue($"past it, a replayed error doesn't use it ({outcome.ReplayedPast})", outcome.ReplayedPast is AccountChainLookup.Unavailable { Message: var replayed } && replayed.Contains("MaximumStaleFor") && !outcome.ReplayAsked);
                because.ItsTrue($"nor does a fresh failed fetch ({outcome.FetchedPast})", outcome.FetchedPast is AccountChainLookup.Unavailable { Message: var fetched } && fetched.Contains("MaximumStaleFor"));
                because.ItsTrue($"with no bound, a ten-day-old chain still stands in (Q13) ({outcome.NoBound})", outcome.NoBound is AccountChainLookup.Found { FromCache: true });
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SayWhenARepositoryLastConfirmedTheChain()
    {
        When.A<HttpAccountChainSourceShould>("fetches head 7, hits the cache, revalidates with a 304, gets a shorter chain, then falls back",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7), "\"h7\""))
                    .Then(_ => KeyHistoryFixture.Status(HttpStatusCode.NotModified))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(0)))
                    .Then(_ => null);
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                DateTimeOffset? Fetched(AccountChainLookup lookup) => (lookup as AccountChainLookup.Found)?.FetchedAt;
                DateTimeOffset? fetched = Fetched(source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult());
                clock.Advance(TimeSpan.FromMinutes(1));
                DateTimeOffset? cacheHit = Fetched(source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult());
                clock.Advance(TimeSpan.FromMinutes(5));
                DateTimeOffset revalidatedAt = clock.GetUtcNow();
                DateTimeOffset? revalidated = Fetched(source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult());
                clock.Advance(TimeSpan.FromMinutes(6));
                DateTimeOffset? shorter = Fetched(source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult());
                clock.Advance(TimeSpan.FromMinutes(6));
                DateTimeOffset? fellBack = Fetched(source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult());
                return new FetchedAtOutcome(fetched, cacheHit, revalidated, revalidatedAt, shorter, fellBack);
            })
            .TheTest
            .ShouldPass<FetchedAtOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a fetch is confirmed when it was made ({outcome.Fetched})", outcome.Fetched == Start);
                because.ItsTrue($"a cache hit keeps that time ({outcome.CacheHit})", outcome.CacheHit == Start);
                because.ItsTrue($"a 304 renews it ({outcome.Revalidated})", outcome.Revalidated == outcome.RevalidatedAt);
                because.ItsTrue($"a shorter chain the repository serves doesn't, since it didn't confirm the cached one ({outcome.Shorter})", outcome.Shorter == outcome.RevalidatedAt);
                because.ItsTrue($"and a fallback says how old its chain is ({outcome.FellBack})", outcome.FellBack == outcome.RevalidatedAt);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AskTheHomeDomainWhenTheRepositoryIsDown()
    {
        When.A<HttpAccountChainSourceShould>("has the repository unreachable, failing with a 503, or answering 404, with the home domain serving head 9",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository unreachable = new ScriptedRepository().Then(request => KeyHistoryFixture.ToHome(request) ? KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9), "\"home9\"") : null);
                AccountChainLookup viaHome = KeyHistoryFixture.SourceWithHome(unreachable, clock).LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                ScriptedRepository failing = new ScriptedRepository().Then(request => KeyHistoryFixture.ToHome(request) ? KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)) : KeyHistoryFixture.Status(HttpStatusCode.ServiceUnavailable));
                AccountChainLookup after503 = KeyHistoryFixture.SourceWithHome(failing, clock).LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                ScriptedRepository missing = new ScriptedRepository().Then(request => KeyHistoryFixture.ToHome(request) ? KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)) : KeyHistoryFixture.Status(HttpStatusCode.NotFound));
                AccountChainLookup after404 = KeyHistoryFixture.SourceWithHome(missing, clock).LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                return new HomeOutcome(viaHome, unreachable.Seen.Select(seen => seen.Uri.ToString()).ToList(), unreachable.Seen.Count > 1 ? unreachable.Seen[1].IfNoneMatch : null, after503, after404, missing.Seen.Count,
                    new Uri(KeyHistoryFixture.Home, "keys/" + accountId).ToString());
            })
            .TheTest
            .ShouldPass<HomeOutcome>((because, outcome) =>
            {
                because.ItsTrue($"with the repository unreachable the home domain's head 9 is found ({outcome.ViaHome})", outcome.ViaHome is AccountChainLookup.Found { FromCache: false, State.HeadSeq: 9 });
                because.ItsTrue($"dated when the home domain was asked ({(outcome.ViaHome as AccountChainLookup.Found)?.FetchedAt})", (outcome.ViaHome as AccountChainLookup.Found)?.FetchedAt == Start);
                because.ItsTrue($"asked after the repository, at keys/{{accountId}} under the home domain ({string.Join(", ", outcome.Asked)})", outcome.Asked.Count == 2 && outcome.Asked[1] == outcome.HomeDocument);
                because.ItsTrue($"without If-None-Match ({outcome.HomeIfNoneMatch})", outcome.HomeIfNoneMatch == string.Empty);
                because.ItsTrue($"a 503 from the repository also goes to the home domain ({outcome.After503})", outcome.After503 is AccountChainLookup.Found { State.HeadSeq: 9 });
                because.ItsTrue($"but a 404 doesn't: it's an answer, not an outage ({outcome.After404}, {outcome.RequestsAfter404} request)", outcome.After404 is AccountChainLookup.NotFound && outcome.RequestsAfter404 == 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void HoldTheHomeDomainToTheSameAnchorAndChecks()
    {
        When.A<HttpAccountChainSourceShould>("caches head 9 from the repository, loses it, then the home domain serves a fork, head 7, another account's chain, and a 404",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                Queue<HttpResponseMessage> homeAnswers = new Queue<HttpResponseMessage>(new[]
                {
                    KeyHistoryFixture.Json(KeyHistoryFixture.ForkedDocument()),
                    KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)),
                    KeyHistoryFixture.Json(KeyHistoryFixture.OtherAccountDocument()),
                    KeyHistoryFixture.Status(HttpStatusCode.NotFound),
                });
                bool repositoryUp = true;
                ScriptedRepository repository = new ScriptedRepository().Then(request =>
                    KeyHistoryFixture.ToHome(request) ? homeAnswers.Dequeue()
                    : repositoryUp ? KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)) : null);
                HttpAccountChainSource source = KeyHistoryFixture.SourceWithHome(repository, clock);
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                repositoryUp = false;
                TimeSpan apart = TimeSpan.FromMinutes(6);
                clock.Advance(apart);
                AccountChainLookup fork = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(apart);
                AccountChainLookup older = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(apart);
                AccountChainLookup other = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(apart);
                AccountChainLookup homeMissing = source.LookupAsync(accountId, 10, CancellationToken.None).GetAwaiter().GetResult();
                return new HomeAnchorOutcome(fork, older, other, homeMissing);
            })
            .TheTest
            .ShouldPass<HomeAnchorOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the home domain's fork is refused as rewound ({outcome.Fork})", outcome.Fork is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Rewound });
                because.ItsTrue($"its head 7 is answered with the repository's head 9 ({outcome.Older})", outcome.Older is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 9 });
                because.ItsTrue($"another account's chain is refused ({outcome.Other})", outcome.Other is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.WrongAccount });
                because.ItsTrue($"and its 404 with the repository down is unavailable, saying both ({outcome.HomeMissing})", outcome.HomeMissing is AccountChainLookup.Unavailable { Message: var message } && message.Contains("repository") && message.Contains("home domain"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void HoldAnOlderChainFromEitherSourceToMaximumStaleFor()
    {
        When.A<HttpAccountChainSourceShould>("caches head 9 at T0, then the home domain (repository down) or the repository itself serves head 7, within and past MaximumStaleFor",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                HttpAccountChainSourceOptions hour = new HttpAccountChainSourceOptions { MaximumStaleFor = TimeSpan.FromHours(1) };

                ManualClock homeClock = new ManualClock(Start);
                bool repositoryUp = true;
                ScriptedRepository viaHome = new ScriptedRepository().Then(request =>
                    KeyHistoryFixture.ToHome(request) ? KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7))
                    : repositoryUp ? KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)) : null);
                HttpAccountChainSource withHome = KeyHistoryFixture.SourceWithHome(viaHome, homeClock, hour);
                withHome.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                repositoryUp = false;
                homeClock.Advance(TimeSpan.FromMinutes(30));
                AccountChainLookup homeWithin = withHome.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                homeClock.Advance(TimeSpan.FromMinutes(31));
                AccountChainLookup homePast = withHome.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();

                ManualClock repositoryClock = new ManualClock(Start);
                ScriptedRepository lagging = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)));
                HttpAccountChainSource repositoryOnly = KeyHistoryFixture.Source(lagging, repositoryClock, hour);
                repositoryOnly.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                repositoryClock.Advance(TimeSpan.FromMinutes(30));
                AccountChainLookup repositoryWithin = repositoryOnly.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                repositoryClock.Advance(TimeSpan.FromMinutes(31));
                AccountChainLookup repositoryPast = repositoryOnly.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                return new OlderChainOutcome(homeWithin, homePast, repositoryWithin, repositoryPast);
            })
            .TheTest
            .ShouldPass<OlderChainOutcome>((because, outcome) =>
            {
                because.ItsTrue($"within the limit the home domain's head 7 is answered with head 9, still dated T0 ({outcome.HomeWithin})", outcome.HomeWithin is AccountChainLookup.Found { State.HeadSeq: 9 } found && found.FetchedAt == Start);
                because.ItsTrue($"past it, the lookup is unavailable, saying how old the held chain is ({outcome.HomePast})", outcome.HomePast is AccountChainLookup.Unavailable { Message: var home } && home.Contains("older chain") && home.Contains("MaximumStaleFor"));
                because.ItsTrue($"a lagging repository is held to the same limit: head 9 within it ({outcome.RepositoryWithin})", outcome.RepositoryWithin is AccountChainLookup.Found { State.HeadSeq: 9 } held && held.FetchedAt == Start);
                because.ItsTrue($"and unavailable past it ({outcome.RepositoryPast})", outcome.RepositoryPast is AccountChainLookup.Unavailable { Message: var repository } && repository.Contains("older chain"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepOnlyTheRepositorysETags()
    {
        When.A<HttpAccountChainSourceShould>("caches head 7 with the repository's ETag, gets head 9 with another ETag from the home domain during an outage, then asks the repository again",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                int repositoryCalls = 0;
                ScriptedRepository repository = new ScriptedRepository().Then(request =>
                {
                    if (KeyHistoryFixture.ToHome(request))
                    {
                        return KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9), "\"home9\"");
                    }

                    repositoryCalls++;
                    return repositoryCalls == 1 ? KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7), "\"p7\"")
                        : repositoryCalls == 2 ? KeyHistoryFixture.Status(HttpStatusCode.ServiceUnavailable)
                        : KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9), "\"p9\"");
                });
                HttpAccountChainSource source = KeyHistoryFixture.SourceWithHome(repository, clock);
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup viaHome = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                List<SeenRequest> toRepository = repository.Seen.Where(seen => seen.Uri.Host != KeyHistoryFixture.Home.Host).ToList();
                return new ETagOutcome(viaHome, toRepository.Count > 1 ? toRepository[1].IfNoneMatch : null, toRepository.Count > 2 ? toRepository[2].IfNoneMatch : null);
            })
            .TheTest
            .ShouldPass<ETagOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the home domain's head 9 extends the cache ({outcome.ViaHome})", outcome.ViaHome is AccountChainLookup.Found { State.HeadSeq: 9 });
                because.ItsTrue($"the revalidation before the outage sent the repository's ETag ({outcome.BeforeOutage})", outcome.BeforeOutage == "\"p7\"");
                because.ItsTrue($"after the home domain's answer the repository is sent no ETag, not the home domain's ({outcome.AfterHome})", outcome.AfterHome == string.Empty);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAHomeDomainItCannotUse()
    {
        When.A<HttpAccountChainSourceShould>("builds sources with home domains at another level, at the repository's address, over plain HTTP, and registers one",
            () => this,
            _ =>
            {
                RepositoryLevel dev = KeyHistoryFixture.DevLevel();
                string? Problem(RepositoryLevel home)
                {
                    try
                    {
                        new HttpAccountChainSource(new HttpClient(), dev, home, new Bam.Encryption.DetachedSignatureVerifier(), new HttpAccountChainSourceOptions(), TimeProvider.System);
                        return null;
                    }
                    catch (ArgumentException ex)
                    {
                        return ex.ParamName;
                    }
                }

                ServiceRegistry registry = new ServiceRegistry();
                registry.AddAccountChainSource(dev, KeyHistoryFixture.HomeLevel());
                return new HomeSetupOutcome(
                    Problem(KeyHistoryFixture.HomeLevel() with { Level = ProcessModes.Prod }),
                    Problem(KeyHistoryFixture.HomeLevel() with { BaseUri = dev.BaseUri }),
                    Problem(KeyHistoryFixture.HomeLevel() with { BaseUri = new Uri("http://whoiam.example/") }),
                    Problem(KeyHistoryFixture.HomeLevel()),
                    registry.Get<HttpAccountChainSource>().HomeDomain?.BaseUri,
                    new HttpAccountChainSourceOptions { MaximumStaleFor = TimeSpan.Zero }.Problem() is not null
                        && new HttpAccountChainSourceOptions { MaximumStaleFor = TimeSpan.FromSeconds(-1) }.Problem() is not null
                        && new HttpAccountChainSourceOptions { MaximumStaleFor = null }.Problem() is null
                        && new HttpAccountChainSourceOptions().MaximumStaleFor == TimeSpan.FromDays(1)
                        && new HttpAccountChainSourceOptions { CacheFor = TimeSpan.FromHours(2), MaximumStaleFor = TimeSpan.FromHours(1) }.Problem() is not null
                        && new HttpAccountChainSourceOptions { CacheFor = TimeSpan.FromHours(1), MaximumStaleFor = TimeSpan.FromHours(1) }.Problem() is null
                        && new HttpAccountChainSourceOptions { CacheFor = TimeSpan.FromDays(3), MaximumStaleFor = null }.Problem() is null);
            })
            .TheTest
            .ShouldPass<HomeSetupOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a home domain at another level is refused ({outcome.OtherLevel})", outcome.OtherLevel == "homeDomain");
                because.ItsTrue($"so is one at the repository's address ({outcome.SameAddress})", outcome.SameAddress == "homeDomain");
                because.ItsTrue($"and one over plain HTTP to a public host ({outcome.PlainHttp})", outcome.PlainHttp == "homeDomain");
                because.ItsTrue("a usable home domain is accepted", outcome.Usable is null);
                because.ItsTrue($"the registration overload passes it through ({outcome.Registered})", outcome.Registered == KeyHistoryFixture.Home);
                because.ItsTrue("MaximumStaleFor must be positive or null, defaults to a day, and can't be shorter than CacheFor", outcome.StaleOptions);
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
                clock.Advance(new HttpAccountChainSourceOptions().NotFoundFor);
                AccountChainLookup forked = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(new HttpAccountChainSourceOptions().RefetchAfter);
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
                        && new HttpAccountChainSourceOptions { MaximumDocumentBytes = 1000, MaximumCachedBytes = 750, FetchTimeout = TimeSpan.FromHours(1) }.Problem() is null,
                    new HttpAccountChainSourceOptions { RefetchAfter = TimeSpan.FromSeconds(-1) }.Problem() is not null
                        && new HttpAccountChainSourceOptions { NotFoundFor = TimeSpan.FromSeconds(-1) }.Problem() is not null
                        && new HttpAccountChainSourceOptions { RefetchAfter = TimeSpan.FromHours(2) }.Problem() is not null
                        && new HttpAccountChainSourceOptions { NotFoundFor = TimeSpan.FromHours(2) }.Problem() is not null
                        && new HttpAccountChainSourceOptions { RefetchAfter = TimeSpan.Zero, NotFoundFor = TimeSpan.FromHours(1) }.Problem() is null);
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
                because.ItsTrue("a negative or over-an-hour RefetchAfter or NotFoundFor is refused; zero and an hour are not", outcome.ReplayIntervals);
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
                ServiceRegistry clocked = new ServiceRegistry();
                ManualClock clock = new ManualClock(Start);
                clocked.For<TimeProvider>().UseSingleton<TimeProvider>(clock);
                clocked.AddAccountChainSource(level);
                return new RegistrationOutcome(source is HttpAccountChainSource http && ReferenceEquals(http.Level, level),
                    ReferenceEquals(registry.Get<HttpAccountChainSource>(), source), ReferenceEquals(registry.Get<RepositoryLevel>(), level),
                    ReferenceEquals(registry.Get<HttpAccountChainSource>().Clock, TimeProvider.System),
                    ReferenceEquals(clocked.Get<HttpAccountChainSource>().Clock, clock));
            })
            .TheTest
            .ShouldPass<RegistrationOutcome>((because, outcome) =>
            {
                because.ItsTrue("the chain source is an HttpAccountChainSource for that level", outcome.IsHttpSourceForLevel);
                because.ItsTrue("the same instance is registered as itself", outcome.SameInstance);
                because.ItsTrue("the level is registered", outcome.LevelRegistered);
                because.ItsTrue("with no TimeProvider registered, ages are measured on TimeProvider.System, whose timestamp is monotonic (bam.protocol#283)", outcome.SystemClockByDefault);
                because.ItsTrue("a registered TimeProvider is used instead", outcome.RegisteredClockUsed);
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

    private sealed record SetupOutcome(string? Https, string? Loopback, string? PlainHttp, string? NoSlash, string? Query, string? BadLevel, string? BadDomain, string? NegativeCache, string? BadAccount, string? ConstructorThrew, bool ZeroTimeoutAndBudget, bool ReplayIntervals);

    private sealed record ForkOutcome(AccountChainLookup Lookup, bool AcceptedAlone);

    private sealed record HeadOutcome(AccountChainLookup Lookup, int? FoundEntries);

    private sealed record SharedOutcome(AccountChainLookup First, AccountChainLookup Second, AccountChainLookup Third, AccountChainLookup Afterwards, bool WaitedForTheAnswer, int Requests);

    private sealed record SharedFailureOutcome(AccountChainLookup Reaching, AccountChainLookup Beyond, AccountChainLookup Replayed, int Requests);

    private sealed record LowerBoundOutcome(AccountChainLookup WithinCacheFor, AccountChainLookup Later, AccountKeyStatus? After, int Requests);

    private sealed record CacheForOutcome(AccountChainLookup Later, int Requests, int UncachedRequests);

    private sealed record StepBackOutcome(int BeforeStep, int AfterStep);

    private sealed record RefusalReplayOutcome(AccountChainLookup First, AccountChainLookup Replayed, int RequestsWithin, AccountChainLookup Later, int RequestsAfter);

    private sealed record UnavailableReplayOutcome(AccountChainLookup Asked, AccountChainLookup Replayed, AccountChainLookup Beyond, int Requests);

    private sealed record ZeroIntervalOutcome(int ChainRequests, int NotFoundRequests);

    private sealed record FaultOutcome(bool FirstThrew, bool SecondThrew, AccountChainLookup Third, int Requests);

    private sealed record StaleBoundOutcome(AccountChainLookup Within, AccountChainLookup ReplayedPast, bool ReplayAsked, AccountChainLookup FetchedPast, AccountChainLookup NoBound);

    private sealed record FetchedAtOutcome(DateTimeOffset? Fetched, DateTimeOffset? CacheHit, DateTimeOffset? Revalidated, DateTimeOffset RevalidatedAt, DateTimeOffset? Shorter, DateTimeOffset? FellBack);

    private sealed record HomeOutcome(AccountChainLookup ViaHome, List<string> Asked, string? HomeIfNoneMatch, AccountChainLookup After503, AccountChainLookup After404, int RequestsAfter404, string HomeDocument);

    private sealed record HomeAnchorOutcome(AccountChainLookup Fork, AccountChainLookup Older, AccountChainLookup Other, AccountChainLookup HomeMissing);

    private sealed record OlderChainOutcome(AccountChainLookup HomeWithin, AccountChainLookup HomePast, AccountChainLookup RepositoryWithin, AccountChainLookup RepositoryPast);

    private sealed record ETagOutcome(AccountChainLookup ViaHome, string? BeforeOutage, string? AfterHome);

    private sealed record HomeSetupOutcome(string? OtherLevel, string? SameAddress, string? PlainHttp, string? Usable, Uri? Registered, bool StaleOptions);

    private sealed record ThrottleOutcome(bool AllCached, int RequestsWithin, int RequestsAfter);

    private sealed record NegativeOutcome(bool AllMissing, int RequestsWithin, AccountChainLookup Created, int RequestsAfter);

    private sealed record BoundOutcome(int AfterThree, int AfterNewest, int AfterOldest);

    private sealed record GiveUpOutcome(bool Cancelled, AccountChainLookup Patient, int Requests);

    private sealed record BodyOutcome(AccountChainLookup Stalled, long StallMilliseconds, AccountChainLookup Reset, AccountChainLookup WithCache);

    private sealed record EvictionOutcome(bool Precondition, AccountChainLookup Kept, AccountChainLookup Evicted, int Requests);

    private sealed record NotFoundOutcome(AccountChainLookup Missing, AccountChainLookup Forked, AccountChainLookup Older);

    private sealed record RegistrationOutcome(bool IsHttpSourceForLevel, bool SameInstance, bool LevelRegistered, bool SystemClockByDefault, bool RegisteredClockUsed);

    private sealed record OverloadOutcome(bool SameChain);
}
