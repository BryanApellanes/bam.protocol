using System.Net;
using System.Text;
using Bam.Encryption;
using Bam.Encryption.DeviceKeys;
using Bam.Logging;
using Bam.Protocol.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// How <see cref="HttpAccountChainSource"/> judges a fetched chain against the cached one with
/// <see cref="AccountKeyChainPush.Judge"/> (bam.protocol#252, part C slice C3 B), and the reader fixes that ride with it:
/// a lagging repository costs one request per interval (bam.protocol#266), the home domain is never sent the
/// repository's ETag (bam.protocol#267), and a home document that doesn't read counts as the home domain being down
/// (bam.protocol#268).
/// </summary>
[UnitTestMenu("HttpAccountChainSource Push Should", Selector = "hacsp")]
public class HttpAccountChainSourcePushShould : UnitTestMenuContainer
{
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public void TakeAChainThatSettlesAForkOverTheCachedOne()
    {
        When.A<HttpAccountChainSourcePushShould>("caches the laptop's branch, then fetches the phone's branch with and without a passkey settle, with and without the level's relying parties",
            () => this,
            _ =>
            {
                using Branches branches = new Branches();
                AccountChainBuilder held = branches.Held();
                AccountChainBuilder fork = branches.Pushed();
                AccountChainBuilder settled = branches.Pushed().AddPasskey(new SettleOperation(3, AccountKeyEnvelopeCodec.Hash(held.Envelopes[3])), branches.Passkey);
                HttpAccountChainSourceOptions withPolicy = new HttpAccountChainSourceOptions { RelyingParties = branches.Policy() };

                AccountChainLookup unsettled = Second(branches, held, fork, withPolicy);
                AccountChainLookup settle = Second(branches, held, settled, withPolicy);
                AccountChainLookup noPolicy = Second(branches, held, settled, new HttpAccountChainSourceOptions());
                return new SettleOutcome(unsettled, settle, noPolicy);
            })
            .TheTest
            .ShouldPass<SettleOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a fork nothing settles is refused as rewound ({outcome.Fork})", outcome.Fork is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Rewound, Message: var fork } && fork.Contains("forks"));
                because.ItsTrue($"a fork the shared passkey settled replaces the cached chain, dated by this fetch ({outcome.Settled})",
                    outcome.Settled is AccountChainLookup.Found { FromCache: false, State.HeadSeq: 4 } found && found.FetchedAt == Start + TimeSpan.FromMinutes(6));
                because.ItsTrue($"without the level's relying parties the passkey's entry doesn't verify ({outcome.WithoutPolicy})", outcome.WithoutPolicy is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Unverified });
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RenewTheCachedChainWhenTheSameChainComesBack()
    {
        When.A<HttpAccountChainSourcePushShould>("caches head 9 at T0, gets head 9 again in a 200 at T0+50m, then finds the repository down at T0+70m with a one-hour staleness limit",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9), "\"a\""))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9), "\"b\""))
                    .Then(_ => null)
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9), "\"c\""));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, new HttpAccountChainSourceOptions { MaximumStaleFor = TimeSpan.FromHours(1) });
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(50));
                AccountChainLookup again = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(20));
                AccountChainLookup offline = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(1));
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                return new RenewOutcome(again, offline, repository.Seen.Count > 3 ? repository.Seen[3].IfNoneMatch : null);
            })
            .TheTest
            .ShouldPass<RenewOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the same chain is renewed with this fetch's time ({outcome.Again})", outcome.Again is AccountChainLookup.Found { State.HeadSeq: 9 } again && again.FetchedAt == Start + TimeSpan.FromMinutes(50));
                because.ItsTrue($"so 70 minutes after the first fetch the outage is still within the limit ({outcome.Offline})", outcome.Offline is AccountChainLookup.Found { State.HeadSeq: 9 } offline && offline.FetchedAt == Start + TimeSpan.FromMinutes(50));
                because.ItsTrue($"and the renewal kept that 200's ETag ({outcome.LaterIfNoneMatch})", outcome.LaterIfNoneMatch == "\"b\"");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NeverHoldBackAChainTheFetchStoredHoweverLongItTook()
    {
        When.A<HttpAccountChainSourcePushShould>("fetches head 9 with a 5-second staleness limit and a 10-second fetch timeout, the 200 arriving after 6 seconds",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository().Then(_ =>
                {
                    clock.Advance(TimeSpan.FromSeconds(6));
                    return KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9));
                });
                HttpAccountChainSourceOptions tight = new HttpAccountChainSourceOptions { CacheFor = TimeSpan.FromSeconds(5), MaximumStaleFor = TimeSpan.FromSeconds(5), FetchTimeout = TimeSpan.FromSeconds(10) };
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, tight);
                return source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
            })
            .TheTest
            .ShouldPass<AccountChainLookup>((because, lookup) =>
            {
                because.ItsTrue($"the slow 200 is found, dated when it was asked for ({lookup})", lookup is AccountChainLookup.Found { State.HeadSeq: 9 } found && found.FetchedAt == Start);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AskALaggingRepositoryOncePerRefetchAfter()
    {
        When.A<HttpAccountChainSourcePushShould>("caches head 9, then makes 50 lookups for seq 9 while the repository serves head 7, then one more after RefetchAfter",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                bool allHeld = true;
                for (int lookup = 0; lookup < 50; lookup++)
                {
                    AccountChainLookup answer = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                    allHeld &= answer is AccountChainLookup.Found { State.HeadSeq: 9 } held && held.FetchedAt == Start;
                }

                int within = repository.Seen.Count;
                clock.Advance(TimeSpan.FromSeconds(16));
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                return new LaggingOutcome(allHeld, within, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<LaggingOutcome>((because, outcome) =>
            {
                because.ItsTrue("every lookup gets the cached head 9, still dated by the first fetch", outcome.AllHeld);
                because.ItsTrue($"the 50 lookups cost one request after the first ({outcome.RequestsWithin})", outcome.RequestsWithin == 2);
                because.ItsTrue($"and the next interval one more ({outcome.RequestsAfter})", outcome.RequestsAfter == 3);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NeverSendTheHomeDomainTheRepositorysETag()
    {
        When.A<HttpAccountChainSourcePushShould>("caches head 7 with the repository's ETag, then asks the home domain while the repository is down",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                bool repositoryUp = true;
                ScriptedRepository repository = new ScriptedRepository().Then(request =>
                    KeyHistoryFixture.ToHome(request) ? KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9), "\"home9\"")
                    : repositoryUp ? KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7), "\"p7\"")
                    : KeyHistoryFixture.Status(HttpStatusCode.ServiceUnavailable));
                HttpAccountChainSource source = KeyHistoryFixture.SourceWithHome(repository, clock);
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                repositoryUp = false;
                clock.Advance(TimeSpan.FromMinutes(6));
                source.LookupAsync(accountId, 7, CancellationToken.None).GetAwaiter().GetResult();
                List<SeenRequest> toHome = repository.Seen.Where(seen => seen.Uri.Host == KeyHistoryFixture.Home.Host).ToList();
                List<SeenRequest> toRepository = repository.Seen.Where(seen => seen.Uri.Host != KeyHistoryFixture.Home.Host).ToList();
                return new HomeETagOutcome(toRepository.Count > 1 ? toRepository[1].IfNoneMatch : null, toHome.Count, toHome.Count > 0 ? toHome[0].IfNoneMatch : null);
            })
            .TheTest
            .ShouldPass<HomeETagOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the repository was sent its own ETag ({outcome.RepositoryIfNoneMatch})", outcome.RepositoryIfNoneMatch == "\"p7\"");
                because.ItsTrue($"the home domain was asked once ({outcome.HomeRequests})", outcome.HomeRequests == 1);
                because.ItsTrue($"with no ETag, though a chain is cached ({outcome.HomeIfNoneMatch})", outcome.HomeIfNoneMatch == string.Empty);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void TreatAHomeDocumentThatDoesNotReadAsTheHomeDomainBeingDown()
    {
        When.A<HttpAccountChainSourcePushShould>("asks a home domain that serves an HTML page or a document over the size limit while the repository is down, with and without a cached chain",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                using WarningLogger logger = new WarningLogger();
                bool repositoryUp = true;
                ScriptedRepository withCache = new ScriptedRepository().Then(request =>
                    KeyHistoryFixture.ToHome(request) ? KeyHistoryFixture.Json("<html>maintenance</html>")
                    : repositoryUp ? KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)) : null);
                HttpAccountChainSource cached = WithHome(withCache, clock, new HttpAccountChainSourceOptions(), logger);
                cached.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                repositoryUp = false;
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup malformedWithCache = cached.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();

                ScriptedRepository noCache = new ScriptedRepository().Then(request =>
                    KeyHistoryFixture.ToHome(request) ? KeyHistoryFixture.Bytes(new byte[2048]) : null);
                HttpAccountChainSource uncached = WithHome(noCache, clock, new HttpAccountChainSourceOptions { MaximumDocumentBytes = 1024, MaximumCachedBytes = 1024 }, logger);
                AccountChainLookup tooLargeNoCache = uncached.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();

                ScriptedRepository repositoryMalformed = new ScriptedRepository().Then(_ => KeyHistoryFixture.Json("<html>maintenance</html>"));
                AccountChainLookup fromRepository = WithHome(repositoryMalformed, clock, new HttpAccountChainSourceOptions(), logger)
                    .LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new HomeMalformedOutcome(malformedWithCache, tooLargeNoCache, fromRepository, logger.Warnings.ToList());
            })
            .TheTest
            .ShouldPass<HomeMalformedOutcome>((because, outcome) =>
            {
                because.ItsTrue($"with a fresh cache the cached chain is found, not renewed ({outcome.MalformedWithCache})", outcome.MalformedWithCache is AccountChainLookup.Found { State.HeadSeq: 9 } found && found.FetchedAt == Start);
                because.ItsTrue($"with no cache the lookup is unavailable, not refused ({outcome.TooLargeNoCache})", outcome.TooLargeNoCache is AccountChainLookup.Unavailable { Message: var message } && message.Contains("TooLarge"));
                because.ItsTrue($"the repository's own malformed document is still refused ({outcome.FromRepository})", outcome.FromRepository is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Malformed });
                because.ItsTrue($"and each home document was logged as a warning naming the home domain ({string.Join(" | ", outcome.Warnings)})",
                    outcome.Warnings.Count == 2 && outcome.Warnings.All(warning => warning.Contains(KeyHistoryFixture.Home.Host)));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static AccountChainLookup Second(Branches branches, AccountChainBuilder held, AccountChainBuilder second, HttpAccountChainSourceOptions options)
    {
        ManualClock clock = new ManualClock(Start);
        ScriptedRepository repository = new ScriptedRepository()
            .Then(_ => KeyHistoryFixture.Json(branches.Document(held)))
            .Then(_ => KeyHistoryFixture.Json(branches.Document(second)));
        HttpAccountChainSource source = new HttpAccountChainSource(new HttpClient(repository), KeyHistoryFixture.DevLevel(), new DetachedSignatureVerifier(), options, clock);
        source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
        clock.Advance(TimeSpan.FromMinutes(6));
        return source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static HttpAccountChainSource WithHome(ScriptedRepository repository, ManualClock clock, HttpAccountChainSourceOptions options, ILogger logger) =>
        new HttpAccountChainSource(new HttpClient(repository), KeyHistoryFixture.DevLevel(), KeyHistoryFixture.HomeLevel(), new DetachedSignatureVerifier(), options, clock, logger);

    /// <summary>A laptop (genesis), a phone added at seq 1, and a recovery passkey the laptop listed at seq 2.</summary>
    private sealed class Branches : IDisposable
    {
        private readonly AccountChainBuilder _start;

        public Branches()
        {
            Laptop = new TestDevice("Laptop");
            Phone = new TestDevice("Phone", DeviceKeyProtection.StrongBox);
            Passkey = new TestRecoveryPasskey();
            _start = new AccountChainBuilder(Laptop).Add(new AddDeviceOperation(Phone.Key), Laptop).Add(Passkey.AddRecovery(), Laptop);
        }

        public TestDevice Laptop { get; }

        public TestDevice Phone { get; }

        public TestRecoveryPasskey Passkey { get; }

        public AccountChainBuilder Held() => _start.Fork(3).Add(Link("laptop"), Laptop);

        public AccountChainBuilder Pushed() => _start.Fork(3).Add(Link("phone"), Phone);

        public IRelyingPartyPolicy Policy() =>
            RelyingPartyPolicy.For(ProcessModes.Dev, new[] { new RelyingPartyEntry(Passkey.RpId, new[] { Passkey.Origin }) });

        /// <summary>The chain as the repository serves it: its key history document.</summary>
        public string Document(AccountChainBuilder builder)
        {
            AccountKeyChain chain = builder.Chain;
            AccountKeyState state = ((AccountKeyVerification.Verified)AccountChainBuilder.PasskeyVerifier(Passkey).Verify(chain)).State;
            return Encoding.UTF8.GetString(KeyHistoryDocumentCodec.Encode(new KeyHistoryProjection().Project(chain, state)));
        }

        public void Dispose()
        {
            Laptop.Dispose();
            Phone.Dispose();
            Passkey.Dispose();
        }

        private static LinkOperation Link(string label) => new LinkOperation(AccountChainBuilder.Tag("domain " + label), AccountChainBuilder.Tag("handle " + label), "link-nonce-0000000001");
    }

    /// <summary>Collects the warnings logged to it.</summary>
    private sealed class WarningLogger : Logger, IDisposable
    {
        private readonly List<string> _warnings = new List<string>();

        public WarningLogger()
        {
            WarnEventOccurred += (_, logEvent) =>
            {
                lock (_warnings)
                {
                    _warnings.Add(string.Format(logEvent.MessageSignature, logEvent.MessageVariableValues.Cast<object?>().ToArray()));
                }
            };
        }

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_warnings)
                {
                    return _warnings.ToList();
                }
            }
        }

        public override void CommitLogEvent(LogEvent logEvent)
        {
        }

        public void Dispose() => StopLoggingThread();
    }

    private sealed record SettleOutcome(AccountChainLookup Fork, AccountChainLookup Settled, AccountChainLookup WithoutPolicy);

    private sealed record RenewOutcome(AccountChainLookup Again, AccountChainLookup Offline, string? LaterIfNoneMatch);

    private sealed record LaggingOutcome(bool AllHeld, int RequestsWithin, int RequestsAfter);

    private sealed record HomeETagOutcome(string? RepositoryIfNoneMatch, int HomeRequests, string? HomeIfNoneMatch);

    private sealed record HomeMalformedOutcome(AccountChainLookup MalformedWithCache, AccountChainLookup TooLargeNoCache, AccountChainLookup FromRepository, List<string> Warnings);
}
