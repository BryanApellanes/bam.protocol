using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Reflection;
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
                because.ItsTrue($"with no cache the lookup is unavailable, not refused ({outcome.TooLargeNoCache})", outcome.TooLargeNoCache is AccountChainLookup.Unavailable { Message: string message } && message.Contains("TooLarge"));
                because.ItsTrue($"the repository's own malformed document is still refused ({outcome.FromRepository})", outcome.FromRepository is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Malformed });
                because.ItsTrue($"and each home document was logged as a warning naming the home domain ({string.Join(" | ", outcome.Warnings)})",
                    outcome.Warnings.Count == 2 && outcome.Warnings.All(warning => warning.Contains(KeyHistoryFixture.Home.Host)));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepASettledChainWhenTheDiscardedBranchComesBack()
    {
        When.A<HttpAccountChainSourcePushShould>("caches the laptop's branch, takes the phone's settled branch, then is served the laptop's branch again, then a 304",
            () => this,
            _ =>
            {
                using Branches branches = new Branches();
                AccountChainBuilder held = branches.Held();
                AccountChainBuilder settled = branches.Pushed().AddPasskey(new SettleOperation(3, AccountKeyEnvelopeCodec.Hash(held.Envelopes[3])), branches.Passkey);
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(branches.Document(held), "\"held\""))
                    .Then(_ => KeyHistoryFixture.Json(branches.Document(settled), "\"settled\""))
                    .Then(_ => KeyHistoryFixture.Json(branches.Document(held), "\"held\""))
                    .Then(_ => KeyHistoryFixture.Status(HttpStatusCode.NotModified));
                HttpAccountChainSource source = new HttpAccountChainSource(new HttpClient(repository), KeyHistoryFixture.DevLevel(), new DetachedSignatureVerifier(),
                    new HttpAccountChainSourceOptions { RelyingParties = branches.Policy() }, clock);
                List<AccountChainLookup> answers = new List<AccountChainLookup>();
                for (int fetch = 0; fetch < 4; fetch++)
                {
                    answers.Add(source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult());
                    clock.Advance(TimeSpan.FromMinutes(6));
                }

                return new FlipBackOutcome(answers[1], answers[2], answers[3], repository.Seen.Count > 3 ? repository.Seen[3].IfNoneMatch : null);
            })
            .TheTest
            .ShouldPass<FlipBackOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the settled branch replaced the laptop's ({outcome.Settled})", outcome.Settled is AccountChainLookup.Found { State.HeadSeq: 4 });
                because.ItsTrue($"the discarded branch served again is rewound ({outcome.FlippedBack})", outcome.FlippedBack is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Rewound });
                because.ItsTrue($"and the settled chain is still the one cached: its ETag is sent ({outcome.IfNoneMatch})", outcome.IfNoneMatch == "\"settled\"");
                because.ItsTrue($"and the 304 renews it ({outcome.Revalidated})", outcome.Revalidated is AccountChainLookup.Found { State.HeadSeq: 4 });
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseARemovedDeviceRewritingHistory()
    {
        When.A<HttpAccountChainSourcePushShould>("caches a chain where the phone removed the laptop at seq 3, then is served one where the laptop wrote seq 3",
            () => this,
            _ =>
            {
                using Branches branches = new Branches();
                AccountChainBuilder removed = branches.Start().Add(new RemoveDeviceOperation(branches.Laptop.Fingerprint, AccountKeyRemovalReason.Compromised, 1764633600), branches.Phone);
                AccountChainBuilder rewritten = branches.Held();
                return Second(branches, removed, rewritten, new HttpAccountChainSourceOptions());
            })
            .TheTest
            .ShouldPass<AccountChainLookup>((because, lookup) =>
            {
                because.ItsTrue($"the removed laptop's entry at seq 3 is rewound ({lookup})", lookup is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Rewound, Message: var message } && message.Contains("removed"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseARelyingPartyPolicyForAnotherLevel()
    {
        When.A<HttpAccountChainSourcePushShould>("builds a dev source with a test-level relying-party policy",
            () => this,
            _ =>
            {
                IRelyingPartyPolicy testLevel = RelyingPartyPolicy.For(ProcessModes.Test, new[] { new RelyingPartyEntry("whoiam.is", new[] { "https://test.whoiam.is" }) });
                try
                {
                    HttpAccountChainSource built = KeyHistoryFixture.Source(new ScriptedRepository(), new ManualClock(Start), new HttpAccountChainSourceOptions { RelyingParties = testLevel });
                    GC.KeepAlive(built);
                    return "no exception";
                }
                catch (ArgumentException ex)
                {
                    return ex.ParamName ?? "no ParamName";
                }
            })
            .TheTest
            .ShouldPass<string>((because, paramName) =>
            {
                because.ItsTrue($"the constructor refuses it, naming options ({paramName})", paramName == "options");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void CutACachedChainThatNoLongerVerifiesBackToTheEntriesThatDo()
    {
        When.A<HttpAccountChainSourcePushShould>("caches a settled chain (the settle at seq 4), stops allowing the passkey's relying party, then is served the laptop's branch, which forks from what is left at seq 3",
            () => this,
            _ =>
            {
                using Branches branches = new Branches();
                using WarningLogger logger = new WarningLogger();
                AccountChainBuilder held = branches.Held();
                AccountChainBuilder settled = branches.Pushed().AddPasskey(new SettleOperation(3, AccountKeyEnvelopeCodec.Hash(held.Envelopes[3])), branches.Passkey);
                SwitchedPolicy policy = new SwitchedPolicy(branches.Policy());
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(branches.Document(settled)))
                    .Then(_ => KeyHistoryFixture.Json(branches.Document(held)));
                HttpAccountChainSource source = new HttpAccountChainSource(new HttpClient(repository), KeyHistoryFixture.DevLevel(), null, new DetachedSignatureVerifier(),
                    new HttpAccountChainSourceOptions { RelyingParties = policy }, clock, logger);
                source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                policy.On = false;
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup after = source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new RepairOutcome(after, logger.Warnings.ToList(), held.AccountId);
            })
            .TheTest
            .ShouldPass<RepairOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the cached chain is cut back to seq 3 and still anchors the account: the laptop's branch is rewound ({outcome.After})", outcome.After is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Rewound, Message: var message } && message.Contains("head 3"));
                because.ItsTrue($"and the cut is logged as a warning naming the account and seq 4 ({string.Join(" | ", outcome.Warnings)})",
                    outcome.Warnings.Count == 1 && outcome.Warnings[0].Contains(outcome.AccountId) && outcome.Warnings[0].Contains("seq 4"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheRepositorysETagWhenTheHomeDomainServesTheSameChain()
    {
        When.A<HttpAccountChainSourcePushShould>("caches head 9 with the repository's ETag, gets the same head 9 from the home domain during an outage, then asks the repository again",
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
                    return repositoryCalls == 2 ? KeyHistoryFixture.Status(HttpStatusCode.ServiceUnavailable) : KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9), "\"p9\"");
                });
                HttpAccountChainSource source = KeyHistoryFixture.SourceWithHome(repository, clock);
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup viaHome = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                List<SeenRequest> toRepository = repository.Seen.Where(seen => seen.Uri.Host != KeyHistoryFixture.Home.Host).ToList();
                return new KeptETagOutcome(viaHome, toRepository.Count > 2 ? toRepository[2].IfNoneMatch : null);
            })
            .TheTest
            .ShouldPass<KeptETagOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the home domain's same chain renews the cached one ({outcome.ViaHome})", outcome.ViaHome is AccountChainLookup.Found { State.HeadSeq: 9 } found && found.FetchedAt == Start + TimeSpan.FromMinutes(6));
                because.ItsTrue($"and the repository is still sent its own ETag, so it can answer 304 ({outcome.NextIfNoneMatch})", outcome.NextIfNoneMatch == "\"p9\"");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseACachedChainThatStoppedVerifyingWhenThe304ComesBack()
    {
        When.A<HttpAccountChainSourcePushShould>("caches a settled chain (the settle at seq 4), stops allowing the passkey's relying party, then gets a 304, then the same chain as a 200",
            () => this,
            _ =>
            {
                using Branches branches = new Branches();
                using WarningLogger logger = new WarningLogger();
                AccountChainBuilder held = branches.Held();
                AccountChainBuilder settled = branches.Pushed().AddPasskey(new SettleOperation(3, AccountKeyEnvelopeCodec.Hash(held.Envelopes[3])), branches.Passkey);
                SwitchedPolicy policy = new SwitchedPolicy(branches.Policy());
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(branches.Document(settled), "\"settled\""))
                    .Then(_ => KeyHistoryFixture.Status(HttpStatusCode.NotModified))
                    .Then(_ => KeyHistoryFixture.Json(branches.Document(settled), "\"settled\""));
                HttpAccountChainSource source = new HttpAccountChainSource(new HttpClient(repository), KeyHistoryFixture.DevLevel(), null, new DetachedSignatureVerifier(),
                    new HttpAccountChainSourceOptions { RelyingParties = policy }, clock, logger);
                source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                policy.On = false;
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup revalidated = source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup again = source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new StoppedVerifyingOutcome(revalidated, again, repository.Seen.Count > 2 ? repository.Seen[2].IfNoneMatch : null);
            })
            .TheTest
            .ShouldPass<StoppedVerifyingOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the 304 doesn't renew a chain that stopped verifying ({outcome.Revalidated})", outcome.Revalidated is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Unverified });
                because.ItsTrue($"the same chain served again is refused against the cut-back anchor too ({outcome.Again})", outcome.Again is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Unverified });
                because.ItsTrue($"and the cut-back chain carries no ETag, so the dropped head's isn't sent again ({outcome.ThirdIfNoneMatch})", outcome.ThirdIfNoneMatch == string.Empty);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void JudgeOutsideTheGateEveryAccountShares()
    {
        When.A<HttpAccountChainSourcePushShould>("holds Judge's check of the cached laptop branch (its second, after the repair check) while a fork of it is judged, and looks another account up meanwhile",
            () => this,
            _ =>
            {
                using Branches branches = new Branches();
                AccountChainBuilder held = branches.Held();
                AccountChainBuilder fork = branches.Pushed();
                string other = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                int branchFetches = 0;
                ScriptedRepository repository = new ScriptedRepository().Then(request =>
                    request.RequestUri!.AbsoluteUri.Contains(other, StringComparison.Ordinal) ? KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9))
                    : KeyHistoryFixture.Json(branches.Document(++branchFetches == 1 ? held : fork)));
                using GatedVerifier verifier = new GatedVerifier(Encoding.UTF8.GetBytes(AccountChainBuilder.Tag("domain laptop")), 2);
                HttpAccountChainSource source = new HttpAccountChainSource(new HttpClient(repository), KeyHistoryFixture.DevLevel(), verifier, new HttpAccountChainSourceOptions(), clock);
                source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                verifier.Armed = true;
                Task<AccountChainLookup> judging = Task.Run(() => source.LookupAsync(held.AccountId, 0, CancellationToken.None));
                bool entered = verifier.Entered.Wait(TimeSpan.FromSeconds(10));
                Task<AccountChainLookup> meanwhile = Task.Run(() => source.LookupAsync(other, 0, CancellationToken.None));
                bool otherDone = meanwhile.Wait(TimeSpan.FromSeconds(10));
                verifier.Armed = false;
                verifier.Release.Set();
                AccountChainLookup judged = judging.GetAwaiter().GetResult();
                return new GateOutcome(entered, otherDone, otherDone ? meanwhile.Result : null, judged);
            })
            .TheTest
            .ShouldPass<GateOutcome>((because, outcome) =>
            {
                because.ItsTrue("Judge's check of the cached chain was reached and held", outcome.Entered);
                because.ItsTrue($"another account's lookup finished while it was held ({outcome.Other})", outcome.OtherDone && outcome.Other is AccountChainLookup.Found { State.HeadSeq: 9 });
                because.ItsTrue($"and the fork was then rewound ({outcome.Judged})", outcome.Judged is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Rewound });
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void VerifyTheFetchedChainAloneWhenNothingOfTheCachedOneVerifies()
    {
        When.A<HttpAccountChainSourcePushShould>("caches head 9, stops accepting every signature, gets a 304, then finds the repository down (bam.protocol#277)",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                using WarningLogger logger = new WarningLogger();
                ManualClock clock = new ManualClock(Start);
                SwitchedSignatures signatures = new SwitchedSignatures();
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9), "\"a\""))
                    .Then(_ => KeyHistoryFixture.Status(HttpStatusCode.NotModified))
                    .Then(_ => null);
                HttpAccountChainSource source = new HttpAccountChainSource(new HttpClient(repository), KeyHistoryFixture.DevLevel(), null, signatures, new HttpAccountChainSourceOptions(), clock, logger);
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                signatures.On = false;
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup revalidated = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup offline = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new FreshOutcome(revalidated, offline, logger.Warnings.ToList());
            })
            .TheTest
            .ShouldPass<FreshOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the 304's chain, verified on its own, is refused ({outcome.Revalidated})", outcome.Revalidated is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Unverified });
                because.ItsTrue($"the cached chain is dropped with one warning ({string.Join(" | ", outcome.Warnings)})", outcome.Warnings.Count == 1 && outcome.Warnings[0].Contains("no part of it does"));
                because.ItsTrue($"and isn't cached any more: with the repository down nothing answers ({outcome.Offline})", outcome.Offline is AccountChainLookup.Unavailable);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AnswerUnavailableAndKeepTheCacheWhenTheCachedChainStopsVerifyingMidJudgement()
    {
        When.A<HttpAccountChainSourcePushShould>("caches a settled chain with a five-minute staleness limit, is served the laptop's branch by a relying-party policy that allows the repair check and refuses Judge's, then is served it again with the policy back to normal (bam.protocol#277)",
            () => this,
            _ =>
            {
                using Branches branches = new Branches();
                AccountChainBuilder held = branches.Held();
                AccountChainBuilder settled = branches.Pushed().AddPasskey(new SettleOperation(3, AccountKeyEnvelopeCodec.Hash(held.Envelopes[3])), branches.Passkey);
                JudgeRefusingPolicy policy = new JudgeRefusingPolicy(branches.Policy());
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(branches.Document(settled), "\"settled\""))
                    .Then(_ => KeyHistoryFixture.Json(branches.Document(held), "\"held\""));
                // The limit keeps the cached chain from standing in for the undecided fetch, so the lookup's own answer shows.
                HttpAccountChainSource source = new HttpAccountChainSource(new HttpClient(repository), KeyHistoryFixture.DevLevel(), null, new DetachedSignatureVerifier(),
                    new HttpAccountChainSourceOptions { RelyingParties = policy, MaximumStaleFor = TimeSpan.FromMinutes(5) }, clock, null);
                source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                policy.Armed = true;
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup judged = source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                policy.Armed = false;
                clock.Advance(TimeSpan.FromMinutes(1));
                AccountChainLookup again = source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new UndecidedOutcome(judged, policy.Refused, again, repository.Seen.Count > 2 ? repository.Seen[2].IfNoneMatch : null);
            })
            .TheTest
            .ShouldPass<UndecidedOutcome>((because, outcome) =>
            {
                because.ItsTrue("the policy refused Judge's check of the cached chain", outcome.PolicyRefused);
                because.ItsTrue($"the lookup is unavailable, saying why ({outcome.Judged})", outcome.Judged is AccountChainLookup.Unavailable { Message: string message } && message.Contains("verified and then didn't"));
                because.ItsTrue($"the cached chain was left as it was: the branch served again is rewound against it ({outcome.Again})", outcome.Again is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Rewound });
                because.ItsTrue($"and the settled chain's ETag is still the one sent ({outcome.ThirdIfNoneMatch})", outcome.ThirdIfNoneMatch == "\"settled\"");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void GiveUpWhenTheCachedChainKeepsChangingWhileTheFetchedOneIsJudged()
    {
        When.A<HttpAccountChainSourcePushShould>("caches head 7, then fetches head 9 while every signature check replaces the cached entry with a copy (bam.protocol#277)",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ReplacingSignatures signatures = new ReplacingSignatures(accountId);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => null);
                HttpAccountChainSource source = new HttpAccountChainSource(new HttpClient(repository), KeyHistoryFixture.DevLevel(), signatures, new HttpAccountChainSourceOptions(), clock);
                source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                signatures.Source = source;
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup judged = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                signatures.Source = null;
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup offline = source.LookupAsync(accountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new ChangingOutcome(judged, signatures.Replaced, signatures.JudgeCalls, offline);
            })
            .TheTest
            .ShouldPass<ChangingOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the cached entry was replaced while the fetched chain was judged ({outcome.Replaced} times)", outcome.Replaced > 0);
                // MaximumSettleAttempts is 4: judged four times, each against a cached entry that changed under it, and then it gives up.
                because.ItsTrue($"Judge ran once per settle attempt, four times ({outcome.JudgeCalls})", outcome.JudgeCalls == 4);
                because.ItsTrue($"the lookup gives up as unavailable ({outcome.Judged})", outcome.Judged is AccountChainLookup.Unavailable { Message: string message } && message.Contains("kept changing"));
                because.ItsTrue($"and head 9 wasn't stored over the changing entry: head 7 answers the outage ({outcome.Offline})", outcome.Offline is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 7 });
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void HoldAReplayedOlderChainToMaximumStaleFor()
    {
        When.A<HttpAccountChainSourcePushShould>("caches head 9 at T0 with a one-hour staleness limit, is served head 7 at T0+3590s, and is asked again at T0+3602s (bam.protocol#277)",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, new HttpAccountChainSourceOptions { MaximumStaleFor = TimeSpan.FromHours(1) });
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromSeconds(3590));
                AccountChainLookup behind = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromSeconds(12));
                AccountChainLookup replayed = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                return new BehindReplayOutcome(behind, replayed, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<BehindReplayOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the older chain is answered from the cache ({outcome.Behind})", outcome.Behind is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 9 });
                because.ItsTrue($"the replay 12 seconds later is past the limit and unavailable ({outcome.Replayed})", outcome.Replayed is AccountChainLookup.Unavailable { Message: string message } && message.Contains("MaximumStaleFor"));
                because.ItsTrue($"and was answered without asking again ({outcome.Requests} requests)", outcome.Requests == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void HoldAReplayShortOfTheSeqAskedForToMaximumStaleFor()
    {
        When.A<HttpAccountChainSourcePushShould>("caches head 9 at T0 with a one-hour staleness limit, is served head 7 at T0+3590s, and is asked for seq 10 at T0+3595s and T0+3602s (bam.protocol#279)",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, new HttpAccountChainSourceOptions { MaximumStaleFor = TimeSpan.FromHours(1) });
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromSeconds(3590));
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromSeconds(5));
                AccountChainLookup within = source.LookupAsync(accountId, 10, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromSeconds(7));
                AccountChainLookup past = source.LookupAsync(accountId, 10, CancellationToken.None).GetAwaiter().GetResult();
                return new ShortReplayOutcome(within, past, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<ShortReplayOutcome>((because, outcome) =>
            {
                because.ItsTrue($"within the limit the replay shows how far the cached chain reaches ({outcome.Within})", outcome.Within is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 9 });
                because.ItsTrue($"past it the replay is unavailable ({outcome.Past})", outcome.Past is AccountChainLookup.Unavailable { Message: string message } && message.Contains("MaximumStaleFor"));
                because.ItsTrue($"and neither asked the repository again ({outcome.Requests} requests)", outcome.Requests == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void HoldAReplayShortOfTheSeqAfterAFoundAnswerToMaximumStaleFor()
    {
        When.A<HttpAccountChainSourcePushShould>("asks for seq 10 at T0 with a 10-second staleness limit and gets head 9, then asks for seq 10 again at T0+5s and T0+12s (bam.protocol#279)",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository().Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)));
                HttpAccountChainSourceOptions tight = new HttpAccountChainSourceOptions { CacheFor = TimeSpan.FromSeconds(5), MaximumStaleFor = TimeSpan.FromSeconds(10) };
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, tight);
                source.LookupAsync(accountId, 10, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromSeconds(5));
                AccountChainLookup within = source.LookupAsync(accountId, 10, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromSeconds(7));
                AccountChainLookup past = source.LookupAsync(accountId, 10, CancellationToken.None).GetAwaiter().GetResult();
                return new ShortReplayOutcome(within, past, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<ShortReplayOutcome>((because, outcome) =>
            {
                because.ItsTrue($"within the limit the replay shows head 9 ({outcome.Within})", outcome.Within is AccountChainLookup.Found { FromCache: true, State.HeadSeq: 9 });
                because.ItsTrue($"past it the replay is unavailable ({outcome.Past})", outcome.Past is AccountChainLookup.Unavailable { Message: string message } && message.Contains("MaximumStaleFor"));
                because.ItsTrue($"and neither asked the repository again ({outcome.Requests} request)", outcome.Requests == 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void HoldAChainToRealTimeAfterTheClockMovedBack()
    {
        When.A<HttpAccountChainSourcePushShould>("caches head 9, has its wall clock set back 48 hours, runs two hours, and finds the repository down (bam.protocol#280, #283)",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => null);
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, new HttpAccountChainSourceOptions { MaximumStaleFor = TimeSpan.FromHours(1) });
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.MoveWallBy(TimeSpan.FromHours(-48));
                clock.Advance(TimeSpan.FromHours(2));
                AccountChainLookup backwards = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                return new BackwardsOutcome(backwards, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<BackwardsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the cached chain isn't served as fresh: the repository was asked ({outcome.Requests} requests)", outcome.Requests == 2);
                because.ItsTrue($"and with it down, a chain confirmed two real hours ago is too stale to stand in, though the wall clock reads 46 hours before it ({outcome.Backwards})", outcome.Backwards is AccountChainLookup.Unavailable { Message: string message } && message.Contains("MaximumStaleFor"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void HoldAnOlderChainServedAfterTheClockMovedBack()
    {
        When.A<HttpAccountChainSourcePushShould>("caches head 9, has its wall clock set back 48 hours, runs two hours, and is served head 7 (bam.protocol#280, #283)",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(7)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, new HttpAccountChainSourceOptions { MaximumStaleFor = TimeSpan.FromHours(1) });
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.MoveWallBy(TimeSpan.FromHours(-48));
                clock.Advance(TimeSpan.FromHours(2));
                return source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
            })
            .TheTest
            .ShouldPass<AccountChainLookup>((because, lookup) =>
            {
                because.ItsTrue($"nothing confirmed the cached chain in the two real hours since, so it doesn't stand in ({lookup})", lookup is AccountChainLookup.Unavailable { Message: string message } && message.Contains("MaximumStaleFor"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void HoldASeqPastTheHeadWhenTheClockMovedBackDuringTheFetch()
    {
        When.A<HttpAccountChainSourcePushShould>("asks for seq 10 and gets head 9 while its wall clock is set back 48 hours, runs 20 minutes, then asks for seq 10 again (bam.protocol#280, #283)",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository().Then(_ =>
                {
                    clock.MoveWallBy(TimeSpan.FromHours(-48));
                    return KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9));
                });
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, new HttpAccountChainSourceOptions { MaximumStaleFor = TimeSpan.FromMinutes(10), RefetchAfter = TimeSpan.FromMinutes(30) });
                source.LookupAsync(accountId, 10, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(20));
                AccountChainLookup replayed = source.LookupAsync(accountId, 10, CancellationToken.None).GetAwaiter().GetResult();
                return new ShortReplayOutcome(replayed, replayed, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<ShortReplayOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the replay of a chain confirmed 20 real minutes ago, past MaximumStaleFor, is unavailable ({outcome.Past})", outcome.Past is AccountChainLookup.Unavailable { Message: string message } && message.Contains("MaximumStaleFor"));
                because.ItsTrue($"without asking again ({outcome.Requests} request)", outcome.Requests == 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheCachedAnchorWhateverACallerWritesIntoItsChain()
    {
        When.A<HttpAccountChainSourcePushShould>("caches the laptop's branch, writes into an envelope of the chain it was handed and tries to swap one, then is served the phone's fork (bam.protocol#278)",
            () => this,
            _ =>
            {
                using Branches branches = new Branches();
                AccountChainBuilder held = branches.Held();
                AccountChainBuilder fork = branches.Pushed();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(branches.Document(held)))
                    .Then(_ => KeyHistoryFixture.Json(branches.Document(fork)));
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock);
                AccountChainLookup first = source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                IReadOnlyList<byte[]> handed = ((AccountChainLookup.Found)first).Chain.Envelopes;
                handed[1][handed[1].Length - 1] ^= 0xFF;
                bool swapped = false;
                if (handed is byte[][] writable)
                {
                    writable[1] = new byte[] { 0 };
                    swapped = true;
                }

                AccountChainLookup again = source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromMinutes(6));
                AccountChainLookup forked = source.LookupAsync(held.AccountId, 0, CancellationToken.None).GetAwaiter().GetResult();
                return new AliasOutcome(swapped, again, forked);
            })
            .TheTest
            .ShouldPass<AliasOutcome>((because, outcome) =>
            {
                because.ItsTrue("the handed-out list can't be cast back to an array and swapped", !outcome.Swapped);
                because.ItsTrue($"the cache still hands out the chain as served ({outcome.Again})",
                    outcome.Again is AccountChainLookup.Found { Chain: var chain } && new AccountKeyChainVerifier(new AccountKeyChainOptions { ExpectedLevel = ProcessModes.Dev }, new DetachedSignatureVerifier()).Verify(chain) is AccountKeyVerification.Verified);
                because.ItsTrue($"and the fork is still rewound against the whole cached chain ({outcome.Forked})", outcome.Forked is AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Rewound });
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
            _start = new AccountChainBuilder(Laptop).Add(new AddDeviceOperation(Phone.Key, null), Laptop).Add(Passkey.AddRecovery(), Laptop);
        }

        public TestDevice Laptop { get; }

        public TestDevice Phone { get; }

        public TestRecoveryPasskey Passkey { get; }

        public AccountChainBuilder Start() => _start.Fork(3);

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

    /// <summary>A relying-party policy that can be switched off, as a host's changed configuration would.</summary>
    private sealed class SwitchedPolicy : IRelyingPartyPolicy
    {
        private readonly IRelyingPartyPolicy _inner;

        public SwitchedPolicy(IRelyingPartyPolicy inner)
        {
            _inner = inner;
        }

        public bool On { get; set; } = true;

        public ProcessModes? Level => _inner.Level;

        public bool AllowsRpId(string rpId) => On && _inner.AllowsRpId(rpId);

        public bool AllowsOrigin(string rpId, string origin) => On && _inner.AllowsOrigin(rpId, origin);
    }

    /// <summary>Accepts signatures as a real verifier does until turned off, then refuses every one.</summary>
    private sealed class SwitchedSignatures : IDetachedSignatureVerifier
    {
        private readonly DetachedSignatureVerifier _inner = new DetachedSignatureVerifier();

        public volatile bool On = true;

        public ISignatureVerification Verify(byte[] payload, byte[] signature, IPublicKey signerPublicKey, string algorithm) =>
            On ? _inner.Verify(payload, signature, signerPublicKey, algorithm)
            : new SignatureVerification { Success = false, Message = "Signatures are switched off.", IssuerPublicKey = signerPublicKey };
    }

    /// <summary>
    /// Replaces the source's cached entry for an account with a copy on every signature check, as another writer would.
    /// Nothing public can write the cache while a fetch is judged (lookups of one account share a fetch), so this reaches
    /// in to pin the defence-in-depth retry (bam.protocol#277), as bam.py#28 does.
    /// </summary>
    private sealed class ReplacingSignatures : IDetachedSignatureVerifier
    {
        private static readonly FieldInfo CacheField = typeof(HttpAccountChainSource).GetField("_cache", BindingFlags.NonPublic | BindingFlags.Instance)!;
        private static readonly FieldInfo GateField = typeof(HttpAccountChainSource).GetField("_gate", BindingFlags.NonPublic | BindingFlags.Instance)!;
        private static readonly MethodInfo Clone = typeof(HttpAccountChainSource).GetNestedType("CachedChain", BindingFlags.NonPublic)!.GetMethod("<Clone>$")!;

        private readonly DetachedSignatureVerifier _inner = new DetachedSignatureVerifier();
        private readonly string _accountId;

        public ReplacingSignatures(string accountId)
        {
            _accountId = accountId;
        }

        public HttpAccountChainSource? Source { get; set; }

        public int Replaced { get; private set; }

        /// <summary>
        /// Calls into <see cref="AccountKeyChainPush.Judge"/> while armed: one per settle attempt. A check made inside
        /// Judge after one made outside it starts a new call; between attempts the reader's own repair check of the
        /// cached chain runs outside Judge.
        /// </summary>
        public int JudgeCalls { get; private set; }

        private bool _inJudge;

        public ISignatureVerification Verify(byte[] payload, byte[] signature, IPublicKey signerPublicKey, string algorithm)
        {
            HttpAccountChainSource? source = Source;
            if (source is not null)
            {
                bool inJudge = JudgeRefusingPolicy.InJudge();
                if (inJudge && !_inJudge)
                {
                    JudgeCalls++;
                }

                _inJudge = inJudge;
                lock (GateField.GetValue(source)!)
                {
                    IDictionary cache = (IDictionary)CacheField.GetValue(source)!;
                    if (cache.Contains(_accountId))
                    {
                        // A record's copy (the entry's type is private): equal, but another reference, as a writer storing an entry makes.
                        cache[_accountId] = Clone.Invoke(cache[_accountId], null);
                        Replaced++;
                    }
                }
            }

            return _inner.Verify(payload, signature, signerPublicKey, algorithm);
        }
    }

    /// <summary>
    /// Answers as the inner policy does, except that once armed it refuses when asked from inside
    /// <see cref="AccountKeyChainPush.Judge"/>: the cached chain passes the reader's repair check and then fails Judge's own
    /// check of it, the one way a policy that answers differently from one call to the next can reach
    /// JudgeOrUnavailable (bam.protocol#277).
    /// </summary>
    private sealed class JudgeRefusingPolicy : IRelyingPartyPolicy
    {
        private readonly IRelyingPartyPolicy _inner;

        public JudgeRefusingPolicy(IRelyingPartyPolicy inner)
        {
            _inner = inner;
        }

        public volatile bool Armed;

        public bool Refused { get; private set; }

        public ProcessModes? Level => _inner.Level;

        public bool AllowsRpId(string rpId)
        {
            if (Armed && InJudge())
            {
                Refused = true;
                return false;
            }

            return _inner.AllowsRpId(rpId);
        }

        public bool AllowsOrigin(string rpId, string origin) => !(Armed && InJudge()) && _inner.AllowsOrigin(rpId, origin);

        internal static bool InJudge() =>
            new StackTrace().GetFrames().Any(frame => frame.GetMethod() is MethodBase method && method.DeclaringType == typeof(AccountKeyChainPush) && method.Name == nameof(AccountKeyChainPush.Judge));
    }

    /// <summary>Holds the Nth signature check, while armed, over a payload containing the marker, until released.</summary>
    private sealed class GatedVerifier : IDetachedSignatureVerifier, IDisposable
    {
        private readonly DetachedSignatureVerifier _inner = new DetachedSignatureVerifier();
        private readonly byte[] _marker;

        private int _hits;

        public GatedVerifier(byte[] marker, int holdOnHit)
        {
            _marker = marker;
            HoldOnHit = holdOnHit;
        }

        /// <summary>Which armed hit of the marker to hold: 1 for the first.</summary>
        public int HoldOnHit { get; }

        public volatile bool Armed;

        public ManualResetEventSlim Entered { get; } = new ManualResetEventSlim(false);

        public ManualResetEventSlim Release { get; } = new ManualResetEventSlim(false);

        public ISignatureVerification Verify(byte[] payload, byte[] signature, IPublicKey signerPublicKey, string algorithm)
        {
            if (Armed && payload.AsSpan().IndexOf(_marker) >= 0 && Interlocked.Increment(ref _hits) == HoldOnHit)
            {
                Entered.Set();
                Release.Wait(TimeSpan.FromSeconds(20));
            }

            return _inner.Verify(payload, signature, signerPublicKey, algorithm);
        }

        public void Dispose()
        {
            Entered.Dispose();
            Release.Dispose();
        }
    }

    [UnitTest]
    public void HoldTheChainToTheRealElapsedTimeAfterTheClockMovesBackAndCatchesUp()
    {
        When.A<HttpAccountChainSourcePushShould>("caches head 9, has its wall clock set back 48 hours, runs 48 hours and 10 minutes until the wall clock reads 10 minutes past the fetch, and finds the repository down (bam.protocol#283)",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => null);
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, new HttpAccountChainSourceOptions { MaximumStaleFor = TimeSpan.FromHours(1) });
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.MoveWallBy(TimeSpan.FromHours(-48));
                clock.Advance(TimeSpan.FromHours(48) + TimeSpan.FromMinutes(10));
                AccountChainLookup later = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                return new BackwardsOutcome(later, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<BackwardsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the cached chain isn't served as fresh: the repository was asked ({outcome.Requests} requests)", outcome.Requests == 2);
                because.ItsTrue($"with the repository down, a chain confirmed 48 hours ago is too stale to stand in, though the wall clock says 10 minutes ({outcome.Backwards})", outcome.Backwards is AccountChainLookup.Unavailable { Message: string message } && message.Contains("MaximumStaleFor"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void TreatTheAgeAsUnknownWhenAnInjectedTimestampGoesBack()
    {
        When.A<HttpAccountChainSourcePushShould>("caches head 9 on a clock whose timestamp and wall time both go back a minute, and finds the repository down (bam.protocol#283 review)",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => null);
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, new HttpAccountChainSourceOptions { MaximumStaleFor = TimeSpan.FromHours(1) });
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.BreakBackwardsBy(TimeSpan.FromMinutes(1));
                AccountChainLookup later = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                return new BackwardsOutcome(later, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<BackwardsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a chain of unknown age isn't fresh: the repository was asked ({outcome.Requests} requests)", outcome.Requests == 2);
                because.ItsTrue($"and with it down, it isn't within MaximumStaleFor either ({outcome.Backwards})", outcome.Backwards is AccountChainLookup.Unavailable { Message: string message } && message.Contains("MaximumStaleFor"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void GoStaleWhenTheMonotonicClockStopsWhileTheMachineSleeps()
    {
        When.A<HttpAccountChainSourcePushShould>("caches head 9, sleeps two hours with its monotonic clock stopped and its wall clock running, and finds the repository down (bam.protocol#283)",
            () => this,
            _ =>
            {
                string accountId = KeyHistoryFixture.AccountId();
                ManualClock clock = new ManualClock(Start);
                ScriptedRepository repository = new ScriptedRepository()
                    .Then(_ => KeyHistoryFixture.Json(KeyHistoryFixture.DocumentAt(9)))
                    .Then(_ => null);
                HttpAccountChainSource source = KeyHistoryFixture.Source(repository, clock, new HttpAccountChainSourceOptions { MaximumStaleFor = TimeSpan.FromHours(1) });
                source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                clock.MoveWallBy(TimeSpan.FromHours(2));
                AccountChainLookup later = source.LookupAsync(accountId, 9, CancellationToken.None).GetAwaiter().GetResult();
                return new BackwardsOutcome(later, repository.Seen.Count);
            })
            .TheTest
            .ShouldPass<BackwardsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the cached chain isn't served as fresh: the repository was asked ({outcome.Requests} requests)", outcome.Requests == 2);
                because.ItsTrue($"with the repository down, a chain confirmed two wall-clock hours ago is too stale to stand in, though the monotonic clock says no time passed ({outcome.Backwards})", outcome.Backwards is AccountChainLookup.Unavailable { Message: string message } && message.Contains("MaximumStaleFor"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private sealed record FreshOutcome(AccountChainLookup Revalidated, AccountChainLookup Offline, List<string> Warnings);

    private sealed record UndecidedOutcome(AccountChainLookup Judged, bool PolicyRefused, AccountChainLookup Again, string? ThirdIfNoneMatch);

    private sealed record ChangingOutcome(AccountChainLookup Judged, int Replaced, int JudgeCalls, AccountChainLookup Offline);

    private sealed record BackwardsOutcome(AccountChainLookup Backwards, int Requests);

    private sealed record ShortReplayOutcome(AccountChainLookup Within, AccountChainLookup Past, int Requests);

    private sealed record BehindReplayOutcome(AccountChainLookup Behind, AccountChainLookup Replayed, int Requests);

    private sealed record SettleOutcome(AccountChainLookup Fork, AccountChainLookup Settled, AccountChainLookup WithoutPolicy);

    private sealed record RenewOutcome(AccountChainLookup Again, AccountChainLookup Offline, string? LaterIfNoneMatch);

    private sealed record LaggingOutcome(bool AllHeld, int RequestsWithin, int RequestsAfter);

    private sealed record HomeETagOutcome(string? RepositoryIfNoneMatch, int HomeRequests, string? HomeIfNoneMatch);

    private sealed record FlipBackOutcome(AccountChainLookup Settled, AccountChainLookup FlippedBack, AccountChainLookup Revalidated, string? IfNoneMatch);

    private sealed record RepairOutcome(AccountChainLookup After, List<string> Warnings, string AccountId);

    private sealed record KeptETagOutcome(AccountChainLookup ViaHome, string? NextIfNoneMatch);

    private sealed record StoppedVerifyingOutcome(AccountChainLookup Revalidated, AccountChainLookup Again, string? ThirdIfNoneMatch);

    private sealed record GateOutcome(bool Entered, bool OtherDone, AccountChainLookup? Other, AccountChainLookup Judged);

    private sealed record HomeMalformedOutcome(AccountChainLookup MalformedWithCache, AccountChainLookup TooLargeNoCache, AccountChainLookup FromRepository, List<string> Warnings);

    private sealed record AliasOutcome(bool Swapped, AccountChainLookup Again, AccountChainLookup Forked);
}
