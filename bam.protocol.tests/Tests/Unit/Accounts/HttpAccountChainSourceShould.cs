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
    public void RefuseAChainThatRewindsTheCachedOne()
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
                AccountChainLookup rewound = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                AccountKeyChain? found = source.FindAsync(accountId, CancellationToken.None).GetAwaiter().GetResult();
                return new RefusalOutcome(rewound, found is null);
            })
            .TheTest
            .ShouldPass<RefusalOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the shorter chain is refused as rewound ({outcome.Lookup})", outcome.Lookup is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Rewound });
                because.ItsTrue("and FindAsync gives the verifier nothing", outcome.FindReturnedNull);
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
    public void ReturnNotFoundAndForgetTheCacheOn404()
    {
        When.A<HttpAccountChainSourceShould>("caches a chain, gets a 404, then loses the repository",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => KeyHistoryFixture.Status(HttpStatusCode.NotFound))
                    .Then(_ => null);
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup missing = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                AccountChainLookup afterwards = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new StaleOutcome(missing, afterwards);
            })
            .TheTest
            .ShouldPass<StaleOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a 404 is not found ({outcome.Reaching})", outcome.Reaching is AccountChainLookup.NotFound);
                because.ItsTrue($"and the cached chain is gone ({outcome.Beyond})", outcome.Beyond is AccountChainLookup.Unavailable);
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
                    new HttpAccountChainSourceOptions { CacheFor = TimeSpan.FromSeconds(-1) }.Problem(),
                    badAccount, constructorThrew);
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

    private sealed record SetupOutcome(string? Https, string? Loopback, string? PlainHttp, string? NoSlash, string? Query, string? BadLevel, string? BadDomain, string? NegativeCache, string? BadAccount, string? ConstructorThrew);

    private sealed record RegistrationOutcome(bool IsHttpSourceForLevel, bool SameInstance, bool LevelRegistered);

    private sealed record OverloadOutcome(bool SameChain);
}
