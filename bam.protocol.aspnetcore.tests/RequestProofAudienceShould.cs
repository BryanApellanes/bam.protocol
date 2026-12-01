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
