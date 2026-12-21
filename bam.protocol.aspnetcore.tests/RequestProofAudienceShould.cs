using Bam.Encryption;
using Bam.Protocol.Profile;
using Bam.Test;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Bam.Protocol.AspNetCore.Tests;

/// <summary>
/// Covers version 2 request proofs, which name the receiving host (bam.protocol#112): a proof made for one host fails at
/// another that accepts the same key, the version header can't be used to downgrade a proof, a host refuses versions it
/// doesn't accept and says which it does, and version 1 keeps working where it's still accepted.
/// </summary>
[UnitTestMenu("Request proof audience should", Selector = "rpa")]
public class RequestProofAudienceShould : UnitTestMenuContainer
{
    private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private const string HostA = "https://www.bamapps.net";
    private const string HostB = "https://www.whoiam.is";

    [UnitTest]
    public void RefuseAProofReplayedToAnotherHostThatVersionOneAccepted()
    {
        EccKeyPair pair = TestKeys.NewEcc();
        When.A<RequestProofAudienceShould>("sends one version 1 proof and one version 2 proof for host A to hosts A and B",
            () => this,
            _ =>
            {
                RequestProofHeaders v1 = Sign(pair, 1, null);
                RequestProofHeaders v2 = Sign(pair, 2, HostA);
                RequestProofResult v1AtA = Evaluate(Host(new[] { 1 }, null), pair, v1);
                RequestProofResult v1AtB = Evaluate(Host(new[] { 1 }, null), pair, v1);
                RequestProofResult v2AtA = Evaluate(Host(new[] { 2 }, HostA), pair, v2);
                RequestProofResult v2AtB = Evaluate(Host(new[] { 2 }, HostB), pair, v2);
                return new ReplayOutcome(v1AtA.Success, v1AtB.Success, v2AtA.Success, v2AtB.Success, v2AtB.Failure, v2AtB.Reason ?? string.Empty);
            })
            .TheTest
            .ShouldPass<ReplayOutcome>((because, outcome) =>
            {
                because.ItsTrue("before this change, a version 1 proof verified at host A", outcome.Version1AtA);
                because.ItsTrue("and the same proof verified at host B too: the gap #112 closes", outcome.Version1AtB);
                because.ItsTrue("a version 2 proof for host A verifies at host A", outcome.Version2AtA);
                because.ItsTrue("the same version 2 proof is refused at host B", !outcome.Version2AtB);
                because.ItsTrue("as an invalid proof (401), not a version refusal", outcome.Version2AtBFailure == RequestProofFailure.Invalid);
                because.ItsTrue("and the reason names the audience host B expects", outcome.Version2AtBReason.Contains(HostB, StringComparison.Ordinal));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NotLetTheVersionHeaderDowngradeAProof()
    {
        EccKeyPair pair = TestKeys.NewEcc();
        When.A<RequestProofAudienceShould>("strips or changes the version header of a version 2 proof at a host that accepts both versions",
            () => this,
            _ =>
            {
                RequestProofHeaders v2 = Sign(pair, 2, HostA);
                RequestProofHeaders stripped = v2 with { Version = null };
                RequestProofHeaders saysOne = v2 with { Version = "1" };
                RequestProofHeaders v1 = Sign(pair, 1, null);
                RequestProofHeaders v1SaysTwo = v1 with { Version = "2" };
                return new DowngradeOutcome(
                    Evaluate(Host(new[] { 1, 2 }, HostA), pair, v2).Success,
                    Evaluate(Host(new[] { 1, 2 }, HostA), pair, stripped).Success,
                    Evaluate(Host(new[] { 1, 2 }, HostA), pair, saysOne).Success,
                    Evaluate(Host(new[] { 1, 2 }, HostA), pair, v1SaysTwo).Success);
            })
            .TheTest
            .ShouldPass<DowngradeOutcome>((because, outcome) =>
            {
                because.ItsTrue("the version 2 proof verifies as sent", outcome.AsSent);
                because.ItsTrue("without its header it is checked as version 1 and fails, because the version line was signed", !outcome.Stripped);
                because.ItsTrue("relabelled as version 1 it fails the same way", !outcome.SaysOne);
                because.ItsTrue("a version 1 proof relabelled as version 2 fails too", !outcome.Version1SaysTwo);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAVersionItDoesNotAcceptAndSayWhichItDoes()
    {
        EccKeyPair pair = TestKeys.NewEcc();
        When.A<RequestProofAudienceShould>("sends version 1, version 2 and malformed version headers to hosts accepting one version each",
            () => this,
            _ =>
            {
                ActorAuthenticationOptions onlyTwo = new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 2 }, RequestProofAudience = HostA };
                RequestProofResult v1AtTwo = Evaluate(Evaluators.Create(new FixedClock(Now), onlyTwo), pair, Sign(pair, 1, null));
                RequestProofResult v2AtOne = Evaluate(Host(new[] { 1 }, null), pair, Sign(pair, 2, HostA));
                RequestProofResult three = Evaluate(Host(new[] { 1, 2 }, HostA), pair, Sign(pair, 2, HostA) with { Version = "3" });
                RequestProofResult padded = Evaluate(Host(new[] { 1, 2 }, HostA), pair, Sign(pair, 2, HostA) with { Version = "02" });
                DefaultHttpContext answered = new DefaultHttpContext();
                RequestProofRefusal.ToProblem(answered, v1AtTwo, onlyTwo);
                DefaultHttpContext invalid = new DefaultHttpContext();
                RequestProofRefusal.ToProblem(invalid, three, onlyTwo);
                return new VersionGateOutcome(v1AtTwo.Failure, RequestProofRefusal.StatusCodeOf(v1AtTwo), answered.Response.Headers[CanonicalRequest.AcceptedVersionsHeader].ToString(),
                    v1AtTwo.Reason ?? string.Empty, v1AtTwo.IsRetryable, v2AtOne.Failure, three.Failure, padded.Failure,
                    invalid.Response.Headers.ContainsKey(CanonicalRequest.AcceptedVersionsHeader));
            })
            .TheTest
            .ShouldPass<VersionGateOutcome>((because, outcome) =>
            {
                because.ItsTrue("a version 1 proof at a version 2 host is a version refusal", outcome.Version1AtTwo == RequestProofFailure.Version);
                because.ItsTrue("answered 401", outcome.Status == StatusCodes.Status401Unauthorized);
                because.ItsTrue("with Bam-Proof-Versions: 2", outcome.Header == "2");
                because.ItsTrue("and a reason that says not to lower the version because a host asked", outcome.Reason.Contains("never lower it", StringComparison.Ordinal));
                because.ItsTrue("it is not retryable", !outcome.Retryable);
                because.ItsTrue("a version 2 proof at a version 1 host is a version refusal", outcome.Version2AtOne == RequestProofFailure.Version);
                because.ItsTrue("an unknown version is an invalid proof", outcome.Three == RequestProofFailure.Invalid);
                because.ItsTrue("so is a non-canonical one", outcome.Padded == RequestProofFailure.Invalid);
                because.ItsTrue("and only a version refusal carries the header", !outcome.InvalidHasHeader);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void WarnAboutVersionOneOncePerKeyPerHourOnlyWhileVersionTwoIsAlsoAccepted()
    {
        EccKeyPair pair = TestKeys.NewEcc();
        EccKeyPair other = TestKeys.NewEcc();
        When.A<FixedClock>("accepts version 1 and 2 proofs over two hours, at a rollover host and a version 1 host",
            () => new FixedClock(Now),
            clock =>
            {
                CapturingLogger<RequestProofEvaluator> rollover = new CapturingLogger<RequestProofEvaluator>();
                RequestProofEvaluator both = Evaluators.Create(clock, new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 1, 2 }, RequestProofAudience = HostA }, null, rollover);
                bool first = Evaluate(both, pair, Sign(pair, 1, null, clock.Now)).Success;
                bool again = Evaluate(both, pair, Sign(pair, 1, null, clock.Now)).Success;
                bool otherKey = Evaluate(both, other, Sign(other, 1, null, clock.Now)).Success;
                bool v2 = Evaluate(both, pair, Sign(pair, 2, HostA, clock.Now)).Success;
                int withinTheHour = rollover.Entries.Count(e => e.Key == LogLevel.Warning);
                clock.Now = Now.AddMinutes(61);
                Evaluate(both, pair, Sign(pair, 1, null, clock.Now));
                int afterTheHour = rollover.Entries.Count(e => e.Key == LogLevel.Warning);
                string firstWarning = rollover.Entries.First(e => e.Key == LogLevel.Warning).Value;

                CapturingLogger<RequestProofEvaluator> plain = new CapturingLogger<RequestProofEvaluator>();
                RequestProofEvaluator onlyOne = Evaluators.Create(clock, new ActorAuthenticationOptions(), null, plain);
                Evaluate(onlyOne, pair, Sign(pair, 1, null, clock.Now));
                return new WarningOutcome(first && again && otherKey && v2, withinTheHour, afterTheHour, firstWarning,
                    PublicKeyFingerprint.Of(pair.PublicPem) ?? string.Empty, plain.Entries.Count(e => e.Key == LogLevel.Warning));
            })
            .TheTest
            .ShouldPass<WarningOutcome>((because, outcome) =>
            {
                because.ItsTrue("every proof verifies", outcome.AllVerified);
                because.ItsTrue("two keys signing version 1 within the hour give one warning each, and version 2 gives none", outcome.WithinTheHour == 2);
                because.ItsTrue("the first key warns again after an hour", outcome.AfterTheHour == 3);
                because.ItsTrue("the warning names the key's fingerprint", outcome.FirstWarning.Contains(outcome.Fingerprint, StringComparison.Ordinal));
                because.ItsTrue("a host that accepts only version 1 doesn't warn", outcome.VersionOneHostWarnings == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseVersionSettingsThatCannotWorkAtStartUp()
    {
        When.A<RequestProofAudienceShould>("builds evaluators from good and bad version and audience settings",
            () => this,
            _ =>
            {
                string? noAudience = StartUpError(new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 2 } });
                string? pathAudience = StartUpError(new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 1, 2 }, RequestProofAudience = "https://www.bamapps.net/app" });
                string? unknown = StartUpError(new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 3 } });
                string? unset = StartUpError(new ActorAuthenticationOptions());
                string? empty = StartUpError(new ActorAuthenticationOptions { AcceptedProofVersions = Array.Empty<int>() });
                string? good = StartUpError(new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 2 }, RequestProofAudience = "HTTPS://WWW.BamApps.net:443/" });
                return new StartUpOutcome(noAudience, pathAudience, unknown, unset, empty, good,
                    string.Join(",", new ActorAuthenticationOptions().ProofVersionsInEffect()),
                    string.Join(",", new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 2, 1, 2 } }.ProofVersionsInEffect()));
            })
            .TheTest
            .ShouldPass<StartUpOutcome>((because, outcome) =>
            {
                because.ItsTrue("version 2 without an audience refuses to start", outcome.NoAudience is not null && outcome.NoAudience.Contains("RequestProofAudience", StringComparison.Ordinal));
                because.ItsTrue("an audience with a path refuses to start", outcome.PathAudience is not null);
                because.ItsTrue("an unknown version refuses to start", outcome.Unknown is not null);
                because.ItsTrue("unset starts, as version 1", outcome.Unset is null && outcome.UnsetVersions == "1");
                because.ItsTrue("an empty list starts, as version 1", outcome.Empty is null);
                because.ItsTrue("a non-canonical spelling of an origin starts", outcome.Good is null);
                because.ItsTrue("versions in effect are sorted and without repeats", outcome.Deduplicated == "1,2");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void BindAConfiguredVersionListWithoutKeepingVersionOne()
    {
        When.A<RequestProofAudienceShould>("binds ActorAuth settings that list only version 2",
            () => this,
            _ =>
            {
                IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ActorAuth:AcceptedProofVersions:0"] = "2",
                    ["ActorAuth:RequestProofAudience"] = HostA
                }).Build();
                ActorAuthenticationOptions bound = configuration.GetSection("ActorAuth").Get<ActorAuthenticationOptions>()!;
                return string.Join(",", bound.ProofVersionsInEffect()) + "|" + bound.RequestProofAudience;
            })
            .TheTest
            .ShouldPass<string>((because, outcome) =>
            {
                because.ItsTrue("the bound list is exactly {2}, so version 1 is really closed", outcome == "2|" + HostA);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void PutOriginsInOneCanonicalForm()
    {
        When.A<RequestProofAudienceShould>("canonicalises origins and refuses values that aren't origins",
            () => this,
            _ =>
            {
                string[] good =
                {
                    CanonicalRequest.CanonicalOrigin("https://www.bamapps.net"),
                    CanonicalRequest.CanonicalOrigin("HTTPS://WWW.BamApps.NET/"),
                    CanonicalRequest.CanonicalOrigin("https://www.bamapps.net:443"),
                    CanonicalRequest.CanonicalOrigin("http://localhost:80/"),
                    CanonicalRequest.CanonicalOrigin("https://localhost:8443"),
                    CanonicalRequest.CanonicalOrigin("https://XN--BCHER-KVA.example"),
                    CanonicalRequest.CanonicalOrigin("https://[::1]:8443")
                };
                string[] bad =
                {
                    "", "www.bamapps.net", "ftp://www.bamapps.net", "https://www.bamapps.net/app", "https://www.bamapps.net/?",
                    "https://www.bamapps.net/#", "https://www.bamapps.net?x=1", "https://user@www.bamapps.net", " https://www.bamapps.net",
                    "https://www.bamapps.net\n", "https://www.bamapps.net//", "https://www.bamapps.net.", "https://www.bamapps.net.:443/", "https://bücher.example", "https://straße.example",
                    "https://@www.bamapps.net", "https://www.bamapps.net:0443", "https://www.bamapps.net:", "http://127.1",
                    "http://[0:0:0:0:0:0:0:1]:8080", "http://[fe80::1%25eth0]"
                };
                int refused = bad.Count(b => !CanonicalRequest.TryCanonicalOrigin(b, out string? unused));
                return new OriginOutcome(string.Join(" ", good), refused, bad.Length);
            })
            .TheTest
            .ShouldPass<OriginOutcome>((because, outcome) =>
            {
                because.ItsTrue("each good origin takes its canonical form",
                    outcome.Canonical == "https://www.bamapps.net https://www.bamapps.net https://www.bamapps.net http://localhost https://localhost:8443 https://xn--bcher-kva.example https://[::1]:8443");
                because.ItsTrue("every value that isn't an origin is refused", outcome.Refused == outcome.BadCount);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ComposeVersionTwoAsVersionOneWithTheAudienceAfterTheVersionLine()
    {
        When.A<RequestProofAudienceShould>("composes the same request in both versions",
            () => this,
            _ =>
            {
                string body = CanonicalRequest.BodyDigest(Array.Empty<byte>());
                string v1 = CanonicalRequest.Compose("post", "/actor-api/hello", "?lang=en", 1760572800, "3f1c9d0a6b2e4f7a8c1d5e9b0a2f4c6d", body);
                string v1Explicit = CanonicalRequest.Compose(1, null, "post", "/actor-api/hello", "?lang=en", 1760572800, "3f1c9d0a6b2e4f7a8c1d5e9b0a2f4c6d", body);
                string v2 = CanonicalRequest.Compose(2, "HTTPS://WWW.BamApps.net/", "post", "/actor-api/hello", "?lang=en", 1760572800, "3f1c9d0a6b2e4f7a8c1d5e9b0a2f4c6d", body);
                bool v1WithAudience = Throws(() => CanonicalRequest.Compose(1, HostA, "POST", "/", "", 1, "3f1c9d0a6b2e4f7a8c1d5e9b0a2f4c6d", body));
                bool v2WithoutAudience = Throws(() => CanonicalRequest.Compose(2, null, "POST", "/", "", 1, "3f1c9d0a6b2e4f7a8c1d5e9b0a2f4c6d", body));
                bool v3 = Throws(() => CanonicalRequest.Compose(3, HostA, "POST", "/", "", 1, "3f1c9d0a6b2e4f7a8c1d5e9b0a2f4c6d", body));
                return new ComposeOutcome(v1, v1Explicit, v2, body, v1WithAudience, v2WithoutAudience, v3);
            })
            .TheTest
            .ShouldPass<ComposeOutcome>((because, outcome) =>
            {
                because.ItsTrue("the explicit version 1 form is byte for byte the original", outcome.Version1 == outcome.Version1Explicit);
                because.ItsTrue("version 2 is the version line, the canonical audience, then version 1's other lines",
                    outcome.Version2 == "BAM-REQUEST-PROOF-2\nhttps://www.bamapps.net\nPOST\n/actor-api/hello\n?lang=en\n1760572800\n3f1c9d0a6b2e4f7a8c1d5e9b0a2f4c6d\n" + outcome.BodyDigest);
                because.ItsTrue("version 1 with an audience is refused", outcome.Version1WithAudience);
                because.ItsTrue("version 2 without one is refused", outcome.Version2WithoutAudience);
                because.ItsTrue("an unknown version is refused", outcome.Version3);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SendTheVersionHeaderOnlyWithAVersionTwoProof()
    {
        EccKeyPair pair = TestKeys.NewEcc();
        When.A<RequestProofAudienceShould>("signs both versions and applies them to one request in turn",
            () => this,
            _ =>
            {
                RequestProofHeaders v1 = Sign(pair, 1, null);
                RequestProofHeaders v2 = Sign(pair, 2, HostA);
                using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, HostA + "/actor-api/hello");
                v2.ApplyTo(request);
                bool v2Sent = request.Headers.TryGetValues(CanonicalRequest.ProofVersionHeader, out IEnumerable<string>? sent) && sent.Single() == "2";
                v1.ApplyTo(request);
                bool staleRemoved = !request.Headers.Contains(CanonicalRequest.ProofVersionHeader);
                return new HeaderOutcome(v1.ToHeaders().Count, v1.Version, v2.ToHeaders().Count, v2.Version, v2Sent, staleRemoved);
            })
            .TheTest
            .ShouldPass<HeaderOutcome>((because, outcome) =>
            {
                because.ItsTrue("a version 1 proof sends the four headers it always did", outcome.Version1Count == 4 && outcome.Version1Version is null);
                because.ItsTrue("a version 2 proof adds X-Bam-Proof-Version: 2", outcome.Version2Count == 5 && outcome.Version2Version == "2");
                because.ItsTrue("which reaches the request", outcome.Version2Sent);
                because.ItsTrue("and a version 1 proof applied afterwards removes it", outcome.StaleRemoved);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void CheckEachRequestAgainstTheListedAudienceItsHostPicks()
    {
        EccKeyPair pair = TestKeys.NewEcc();
        When.A<RequestProofAudienceShould>("sends proofs for host A and host B to a host that lists both, at each hostname",
            () => this,
            _ =>
            {
                RequestProofEvaluator both = TwoAudienceHost();
                RequestProofHeaders forA = Sign(pair, 2, HostA);
                RequestProofHeaders forB = Sign(pair, 2, HostB);
                // Each proof goes to the wrong hostname first: if that refusal had claimed the nonce, the right one would fail.
                RequestProofResult aAtB = EvaluateAt(both, pair, forA, "https", "www.whoiam.is");
                RequestProofResult aAtA = EvaluateAt(both, pair, forA, "https", "www.bamapps.net");
                RequestProofResult bAtA = EvaluateAt(both, pair, forB, "https", "www.bamapps.net");
                RequestProofResult bAtB = EvaluateAt(both, pair, forB, "https", "www.whoiam.is");
                RequestProofResult aAgain = EvaluateAt(both, pair, forA, "https", "www.bamapps.net");
                return new TwoAudienceOutcome(aAtA.Success, aAtB.Success, aAtB.Failure, aAtB.Reason ?? string.Empty, bAtB.Success, bAtA.Success, bAtA.Reason ?? string.Empty, aAgain.Success);
            })
            .TheTest
            .ShouldPass<TwoAudienceOutcome>((because, outcome) =>
            {
                because.ItsTrue("a proof for A is refused at B", !outcome.AAtB);
                because.ItsTrue("as an invalid proof (401)", outcome.AAtBFailure == RequestProofFailure.Invalid);
                because.ItsTrue($"naming B's audience ({outcome.AAtBReason})", outcome.AAtBReason.Contains(HostB, StringComparison.Ordinal));
                because.ItsTrue("then the same headers verify at A: the refusal at B spent no nonce", outcome.AAtA);
                because.ItsTrue("a proof for B is refused at A", !outcome.BAtA && outcome.BAtAReason.Contains(HostA, StringComparison.Ordinal));
                because.ItsTrue("and verifies at B", outcome.BAtB);
                because.ItsTrue("a verified proof still can't be replayed", !outcome.AAgain);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseARequestWhoseOriginIsNotListed()
    {
        EccKeyPair pair = TestKeys.NewEcc();
        When.A<RequestProofAudienceShould>("sends a proof to a host listing A and B under a third hostname, over http, and with no Host header",
            () => this,
            _ =>
            {
                RequestProofEvaluator both = TwoAudienceHost();
                RequestProofHeaders forA = Sign(pair, 2, HostA);
                RequestProofResult other = EvaluateAt(both, pair, forA, "https", "www.example.com");
                RequestProofResult plain = EvaluateAt(both, pair, forA, "http", "www.bamapps.net");
                RequestProofResult noHost = EvaluateAt(both, pair, forA, "https", null);
                RequestProofResult thenAtA = EvaluateAt(both, pair, forA, "https", "www.bamapps.net");
                RequestProofHeaders forOther = Sign(pair, 2, "https://www.example.com");
                RequestProofResult signedForOther = EvaluateAt(both, pair, forOther, "https", "www.example.com");
                RequestProofResult invalid = EvaluateAt(both, pair, forA, "https", "www.bamapps.net:99999");
                return new UnlistedOutcome(other.Success, other.Failure, other.Reason ?? string.Empty, plain.Success, plain.Reason ?? string.Empty, noHost.Success, noHost.Reason ?? string.Empty,
                    invalid.Reason ?? string.Empty, thenAtA.Success, signedForOther.Success);
            })
            .TheTest
            .ShouldPass<UnlistedOutcome>((because, outcome) =>
            {
                because.ItsTrue("a request to an unlisted hostname is refused", !outcome.Other && outcome.OtherFailure == RequestProofFailure.Invalid);
                because.ItsTrue($"with a reason naming the listed audiences ({outcome.OtherReason})",
                    outcome.OtherReason.Contains(HostA, StringComparison.Ordinal) && outcome.OtherReason.Contains(HostB, StringComparison.Ordinal));
                because.ItsTrue($"and the origin the request reached the host as ({outcome.OtherReason})", outcome.OtherReason.Contains("https://www.example.com", StringComparison.Ordinal));
                because.ItsTrue($"the right hostname over the wrong scheme is refused, naming the origin it arrived as ({outcome.PlainReason})",
                    !outcome.Plain && outcome.PlainReason.Contains("http://www.bamapps.net", StringComparison.Ordinal));
                because.ItsTrue($"a request with no Host header is refused, saying so ({outcome.NoHostReason})", !outcome.NoHost && outcome.NoHostReason.Contains("no Host header", StringComparison.Ordinal));
                because.ItsTrue($"an origin that can't be canonicalised is refused without echoing it ({outcome.InvalidReason})",
                    outcome.InvalidReason.Contains("an invalid origin", StringComparison.Ordinal) && !outcome.InvalidReason.Contains("99999", StringComparison.Ordinal));
                because.ItsTrue("none of those spent the nonce", outcome.ThenAtA);
                because.ItsTrue("and a proof signed for the unlisted origin itself is refused there too", !outcome.SignedForOther);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void PickTheListedAudienceFromTheCanonicalFormOfTheRequestOrigin()
    {
        EccKeyPair pair = TestKeys.NewEcc();
        When.A<RequestProofAudienceShould>("sends proofs under a mixed-case Host with the default port, and to a listed origin on a non-default port",
            () => this,
            _ =>
            {
                RequestProofEvaluator withPort = Evaluators.Create(new FixedClock(Now), new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 2 }, RequestProofAudiences = new[] { HostA, "https://localhost:5001" } });
                bool mixedCase = EvaluateAt(TwoAudienceHost(), pair, Sign(pair, 2, HostA), "https", "WWW.BamApps.net:443").Success;
                bool nonDefault = EvaluateAt(withPort, pair, Sign(pair, 2, "https://localhost:5001"), "https", "localhost:5001").Success;
                bool wrongPort = EvaluateAt(withPort, pair, Sign(pair, 2, "https://localhost:5001"), "https", "localhost:5002").Success;
                return new CanonicalHostOutcome(mixedCase, nonDefault, wrongPort);
            })
            .TheTest
            .ShouldPass<CanonicalHostOutcome>((because, outcome) =>
            {
                because.ItsTrue("a mixed-case Host with the default port picks the listed origin and verifies", outcome.MixedCaseDefaultPort);
                because.ItsTrue("a listed origin on a non-default port is picked by a Host carrying that port", outcome.NonDefaultPort);
                because.ItsTrue("and another port is not that origin", !outcome.WrongPort);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void TreatAListOfOneLikeTheSingleAudience()
    {
        EccKeyPair pair = TestKeys.NewEcc();
        When.A<RequestProofAudienceShould>("sends a proof for A to hosts configured with A alone, as the single setting and as a list of one, under a rewritten Host",
            () => this,
            _ =>
            {
                RequestProofEvaluator single = Host(new[] { 2 }, HostA);
                RequestProofEvaluator listOfOne = Evaluators.Create(new FixedClock(Now), new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 2 }, RequestProofAudiences = new[] { HostA } });
                bool atSingle = EvaluateAt(single, pair, Sign(pair, 2, HostA), "http", "internal-backend:8080").Success;
                bool atList = EvaluateAt(listOfOne, pair, Sign(pair, 2, HostA), "http", "internal-backend:8080").Success;
                bool bAtList = EvaluateAt(listOfOne, pair, Sign(pair, 2, HostB), "https", "www.whoiam.is").Success;
                return new ListOfOneOutcome(atSingle, atList, bAtList);
            })
            .TheTest
            .ShouldPass<ListOfOneOutcome>((because, outcome) =>
            {
                because.ItsTrue("the single audience ignores the Host header, as before", outcome.AtSingle);
                because.ItsTrue("so does a list of one", outcome.AtList);
                because.ItsTrue("and it still refuses a proof for another origin, whatever Host says", !outcome.BAtList);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseToStartWithAmbiguousAudiences()
    {
        When.A<RequestProofAudienceShould>("starts hosts with both audience settings, a repeated origin, a bad entry and a good list",
            () => this,
            _ =>
            {
                string? both = StartUpError(new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 2 }, RequestProofAudience = HostA, RequestProofAudiences = new[] { HostB } });
                string? repeated = StartUpError(new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 2 }, RequestProofAudiences = new[] { HostA, "HTTPS://WWW.BamApps.net:443/" } });
                string? bad = StartUpError(new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 2 }, RequestProofAudiences = new[] { HostA, "https://www.whoiam.is/app" } });
                string? good = StartUpError(new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 1, 2 }, RequestProofAudiences = new[] { HostA, HostB } });
                string? listWithoutVersionTwo = StartUpError(new ActorAuthenticationOptions { RequestProofAudiences = new[] { HostA, HostB } });
                return new AmbiguousOutcome(both, repeated, bad, good, listWithoutVersionTwo);
            })
            .TheTest
            .ShouldPass<AmbiguousOutcome>((because, outcome) =>
            {
                because.ItsTrue($"setting both refuses to start ({outcome.Both})", outcome.Both is not null && outcome.Both.Contains("not both", StringComparison.Ordinal));
                because.ItsTrue($"an origin listed twice once canonical refuses to start ({outcome.Repeated})", outcome.Repeated is not null && outcome.Repeated.Contains("more than once", StringComparison.Ordinal));
                because.ItsTrue("an entry with a path refuses to start", outcome.Bad is not null && outcome.Bad.Contains("RequestProofAudiences", StringComparison.Ordinal));
                because.ItsTrue("a list of distinct origins starts", outcome.Good is null);
                because.ItsTrue("and a list is ignored while version 2 is off, like the single setting", outcome.ListWithoutVersionTwo is null);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static RequestProofEvaluator TwoAudienceHost()
    {
        return Evaluators.Create(new FixedClock(Now), new ActorAuthenticationOptions { AcceptedProofVersions = new[] { 2 }, RequestProofAudiences = new[] { HostA, HostB } });
    }

    private static RequestProofResult EvaluateAt(RequestProofEvaluator evaluator, EccKeyPair pair, RequestProofHeaders proof, string scheme, string? host)
    {
        DefaultHttpContext context = Requests.WithEndpoint().WithBody("{}").At("POST", "/actor-api/hello", "?lang=en").WithProof(proof);
        context.Request.Scheme = scheme;
        context.Request.Host = host is null ? default(HostString) : new HostString(host);
        return evaluator.EvaluateAsync(context.Request, pair.PublicPem).GetAwaiter().GetResult();
    }

    private static RequestProofEvaluator Host(int[] versions, string? audience)
    {
        return Evaluators.Create(new FixedClock(Now), new ActorAuthenticationOptions { AcceptedProofVersions = versions, RequestProofAudience = audience });
    }

    private static RequestProofHeaders Sign(EccKeyPair pair, int version, string? audience, DateTimeOffset? at = null)
    {
        return RequestProofSigner.Sign(new PrivateKeyProvider(pair.PrivateKey.Value), "POST", new Uri("/actor-api/hello?lang=en", UriKind.Relative),
            System.Text.Encoding.UTF8.GetBytes("{}"), at ?? Now, CanonicalRequest.DefaultAlgorithm, version, audience);
    }

    private static RequestProofResult Evaluate(RequestProofEvaluator evaluator, EccKeyPair pair, RequestProofHeaders proof)
    {
        DefaultHttpContext context = Requests.WithEndpoint().WithBody("{}").At("POST", "/actor-api/hello", "?lang=en").WithProof(proof);
        return evaluator.EvaluateAsync(context.Request, pair.PublicPem).GetAwaiter().GetResult();
    }

    private static string? StartUpError(ActorAuthenticationOptions options)
    {
        try
        {
            Evaluators.Create(new FixedClock(Now), options);
            return null;
        }
        catch (InvalidOperationException exception)
        {
            return exception.Message;
        }
    }

    private static bool Throws(Func<string> compose)
    {
        try
        {
            compose();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private sealed record TwoAudienceOutcome(bool AAtA, bool AAtB, RequestProofFailure AAtBFailure, string AAtBReason, bool BAtB, bool BAtA, string BAtAReason, bool AAgain);

    private sealed record UnlistedOutcome(bool Other, RequestProofFailure OtherFailure, string OtherReason, bool Plain, string PlainReason, bool NoHost, string NoHostReason,
        string InvalidReason, bool ThenAtA, bool SignedForOther);

    private sealed record CanonicalHostOutcome(bool MixedCaseDefaultPort, bool NonDefaultPort, bool WrongPort);

    private sealed record ListOfOneOutcome(bool AtSingle, bool AtList, bool BAtList);

    private sealed record AmbiguousOutcome(string? Both, string? Repeated, string? Bad, string? Good, string? ListWithoutVersionTwo);

    private sealed record ReplayOutcome(bool Version1AtA, bool Version1AtB, bool Version2AtA, bool Version2AtB, RequestProofFailure Version2AtBFailure, string Version2AtBReason);

    private sealed record DowngradeOutcome(bool AsSent, bool Stripped, bool SaysOne, bool Version1SaysTwo);

    private sealed record VersionGateOutcome(RequestProofFailure Version1AtTwo, int Status, string Header, string Reason, bool Retryable,
        RequestProofFailure Version2AtOne, RequestProofFailure Three, RequestProofFailure Padded, bool InvalidHasHeader);

    private sealed record WarningOutcome(bool AllVerified, int WithinTheHour, int AfterTheHour, string FirstWarning, string Fingerprint, int VersionOneHostWarnings);

    private sealed record StartUpOutcome(string? NoAudience, string? PathAudience, string? Unknown, string? Unset, string? Empty, string? Good, string UnsetVersions, string Deduplicated);

    private sealed record OriginOutcome(string Canonical, int Refused, int BadCount);

    private sealed record ComposeOutcome(string Version1, string Version1Explicit, string Version2, string BodyDigest, bool Version1WithAudience, bool Version2WithoutAudience, bool Version3);

    private sealed record HeaderOutcome(int Version1Count, string? Version1Version, int Version2Count, string? Version2Version, bool Version2Sent, bool StaleRemoved);
}
