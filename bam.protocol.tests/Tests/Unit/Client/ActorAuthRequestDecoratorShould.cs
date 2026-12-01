using System.Net;
using System.Text;
using Bam.Data.Objects;
using Bam.DependencyInjection;
using Bam.Encryption;
using Bam.Protocol.Client;
using Bam.Protocol.Server;
using Bam.Server;
using Bam.Test;

namespace Bam.Protocol.Tests;

[UnitTestMenu("ActorAuthRequestDecorator should", "aard")]
public class ActorAuthRequestDecoratorShould : UnitTestMenuContainer
{
    private const string Audience = "https://host.test";
    private static readonly HostBinding Host = new HostBinding("host.test", 80);
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    public ActorAuthRequestDecoratorShould(ServiceRegistry serviceRegistry) : base(serviceRegistry)
    {
    }

    [UnitTest]
    public void LeaveARequestAloneWhenThereIsNoDecorator()
    {
        When.A<ActorAuthClient>("sends no credentials and no proof without a decorator", (scenario) =>
            {
                FakeHost host = new FakeHost(new ManualClock(Start));
                BamClient client = new BamClient(new JsonObjectDataEncoder(), Host) { HttpClient = new HttpClient(host) };
                client.ReceiveResponseAsync(Post(client, "hello")).GetAwaiter().GetResult();
                return new SentOutcome(host.Calls, host.TokenRequests);
            })
            .TheTest
            .ShouldPass<SentOutcome>((because, outcome) =>
            {
                because.ItsTrue("one request was sent", outcome.Calls.Count == 1);
                because.ItsTrue("it carries no Authorization", outcome.Calls[0].Bearer is null);
                because.ItsTrue("it carries no proof headers", outcome.Calls[0].ProofHeaderCount == 0);
                because.ItsTrue("no token was asked for", outcome.TokenRequests.Count == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SendTheServerTokenAndAProofAndKeepTheToken()
    {
        When.A<ActorAuthClient>("sends the bearer token and the four proof headers, and asks for a token once", (scenario) =>
            {
                ManualClock clock = new ManualClock(Start);
                FakeHost host = new FakeHost(clock);
                BamClient client = Client(host, clock);
                client.ReceiveResponseAsync(Post(client, "hello")).GetAwaiter().GetResult();
                client.ReceiveResponseAsync(Post(client, "again")).GetAwaiter().GetResult();
                BamJwtToken clientToken = BamJwtToken.Decode(host.TokenRequests[0]);
                return new TokenOutcome(host.Calls, host.TokenRequests.Count, clientToken.ActorHandle, clientToken.Audience, clientToken.Expiry - clientToken.IssuedAt);
            })
            .TheTest
            .ShouldPass<TokenOutcome>((because, outcome) =>
            {
                because.ItsTrue("two requests were sent", outcome.Calls.Count == 2);
                because.ItsTrue("the first carries the issued token", outcome.Calls[0].Bearer == "server-token-1");
                because.ItsTrue("it carries all four proof headers", outcome.Calls[0].ProofHeaderCount == 4);
                because.ItsTrue("the proof is over the body that was sent", outcome.Calls[0].Body == "hello");
                because.ItsTrue("the second reuses the token", outcome.Calls[1].Bearer == "server-token-1");
                because.ItsTrue("each request has its own nonce", outcome.Calls[0].Nonce != outcome.Calls[1].Nonce);
                because.ItsTrue("one token was asked for", outcome.TokenRequestCount == 1);
                because.ItsTrue("the client token names the handle", outcome.ClientTokenHandle == "ada");
                because.ItsTrue("the client token carries the audience", outcome.ClientTokenAudience == Audience);
                because.ItsTrue("the client token lives two minutes", outcome.ClientTokenLifetime == TimeSpan.FromMinutes(2));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void GetANewTokenBeforeTheOldOneExpires()
    {
        When.A<ActorAuthClient>("keeps a token until a minute before it expires, then gets a new one", (scenario) =>
            {
                ManualClock clock = new ManualClock(Start);
                FakeHost host = new FakeHost(clock);
                BamClient client = Client(host, clock);
                client.ReceiveResponseAsync(Post(client, "one")).GetAwaiter().GetResult();
                clock.Advance(FakeHost.TokenLifetime - TimeSpan.FromSeconds(61));
                client.ReceiveResponseAsync(Post(client, "two")).GetAwaiter().GetResult();
                clock.Advance(TimeSpan.FromSeconds(2));
                client.ReceiveResponseAsync(Post(client, "three")).GetAwaiter().GetResult();
                return new SentOutcome(host.Calls, host.TokenRequests);
            })
            .TheTest
            .ShouldPass<SentOutcome>((because, outcome) =>
            {
                because.ItsTrue("the token is kept while more than a minute remains", outcome.Calls[1].Bearer == "server-token-1");
                because.ItsTrue("a new token is fetched inside the last minute", outcome.Calls[2].Bearer == "server-token-2");
                because.ItsTrue("two tokens were asked for", outcome.TokenRequests.Count == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void GetANewTokenAndResendOnceAfterA401()
    {
        When.A<ActorAuthClient>("resends once with a new token after a 401, and gives up after the second", (scenario) =>
            {
                ManualClock clock = new ManualClock(Start);
                FakeHost recovering = new FakeHost(clock, HttpStatusCode.Unauthorized);
                BamClient client = Client(recovering, clock);
                IBamClientResponse recovered = client.ReceiveResponseAsync(Post(client, "hello")).GetAwaiter().GetResult();

                FakeHost refusing = new FakeHost(clock, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized);
                BamClient refused = Client(refusing, clock);
                IBamClientResponse stillRefused = refused.ReceiveResponseAsync(Post(refused, "hello")).GetAwaiter().GetResult();

                FakeHost failing = new FakeHost(clock, HttpStatusCode.InternalServerError);
                BamClient failed = Client(failing, clock);
                failed.ReceiveResponseAsync(Post(failed, "hello")).GetAwaiter().GetResult();

                return new ResendOutcome(recovering.Calls, recovering.TokenRequests.Count, recovered.StatusCode, refusing.Calls.Count, stillRefused.StatusCode, failing.Calls.Count);
            })
            .TheTest
            .ShouldPass<ResendOutcome>((because, outcome) =>
            {
                because.ItsTrue("the request was sent twice", outcome.Calls.Count == 2);
                because.ItsTrue("the resend carries a new token", outcome.Calls[0].Bearer == "server-token-1" && outcome.Calls[1].Bearer == "server-token-2");
                because.ItsTrue("the resend carries the same body", outcome.Calls[1].Body == "hello");
                because.ItsTrue("the resend has a new proof nonce", outcome.Calls[0].Nonce != outcome.Calls[1].Nonce);
                because.ItsTrue("two tokens were asked for", outcome.TokenRequestCount == 2);
                because.ItsTrue("the caller sees the second answer", outcome.RecoveredStatus == 200);
                because.ItsTrue("a host that keeps refusing is asked twice, not three times", outcome.RefusedCallCount == 2);
                because.ItsTrue("the caller then sees the 401", outcome.RefusedStatus == 401);
                because.ItsTrue("an answer that is not a 401 is not resent", outcome.FailedCallCount == 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseARedirectFromTheTokenEndpoint()
    {
        When.A<ActorAuthClient>("refuses a 3xx token answer, naming only the redirect's origin, and sends nothing", (scenario) =>
            {
                (HttpStatusCode Status, Uri? Location)[] answers =
                {
                    (HttpStatusCode.TemporaryRedirect, new Uri("https://evil.test/collect?k=1")),
                    (HttpStatusCode.PermanentRedirect, new Uri("https://www.host.test/actor/token")),
                    (HttpStatusCode.Found, new Uri("/elsewhere", UriKind.Relative)),
                    (HttpStatusCode.MultipleChoices, null),
                    (HttpStatusCode.TemporaryRedirect, new Uri("https://ada:hunter2@evil.test:8443/collect")),
                };
                List<RedirectAnswer> seen = new List<RedirectAnswer>();
                int calls = 0;
                foreach ((HttpStatusCode status, Uri? location) in answers)
                {
                    ManualClock clock = new ManualClock(Start);
                    FakeHost host = new FakeHost(clock) { TokenStatus = status, TokenLocation = location };
                    BamClient client = Client(host, clock);
                    try
                    {
                        client.ReceiveResponseAsync(Post(client, "hello")).GetAwaiter().GetResult();
                        seen.Add(new RedirectAnswer(0, "none"));
                    }
                    catch (ActorAuthException refused)
                    {
                        seen.Add(new RedirectAnswer(refused.StatusCode, refused.Message));
                    }

                    calls += host.Calls.Count;
                }

                return new RedirectOutcome(seen, calls);
            })
            .TheTest
            .ShouldPass<RedirectOutcome>((because, outcome) =>
            {
                because.ItsTrue("each redirect is refused with its status", outcome.Answers.Select(answer => answer.Status).SequenceEqual(new[] { 307, 308, 302, 300, 307 }));
                because.ItsTrue($"userinfo in the location never reaches the message ({outcome.Answers[4].Message})",
                    outcome.Answers[4].Message.Contains("'https://evil.test:8443'", StringComparison.Ordinal)
                    && !outcome.Answers[4].Message.Contains("hunter2", StringComparison.Ordinal)
                    && !outcome.Answers[4].Message.Contains("ada", StringComparison.Ordinal));
                because.ItsTrue("each refusal says it was a redirect", outcome.Answers.All(answer => answer.Message.Contains("answered with a redirect", StringComparison.Ordinal)));
                because.ItsTrue($"the refusal names the target's origin only ({outcome.Answers[0].Message})",
                    outcome.Answers[0].Message.Contains("'https://evil.test'", StringComparison.Ordinal) && !outcome.Answers[0].Message.Contains("collect", StringComparison.Ordinal));
                because.ItsTrue("a relative location is described, not echoed", outcome.Answers[2].Message.Contains("a path on the host", StringComparison.Ordinal));
                because.ItsTrue("a redirect with no location says so", outcome.Answers[3].Message.Contains("no location", StringComparison.Ordinal));
                because.ItsTrue("no request is sent", outcome.CallCount == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SayWhenTheHostIssuesNoToken()
    {
        When.A<ActorAuthClient>("throws with the host's status when no token is issued, and sends nothing", (scenario) =>
            {
                ManualClock clock = new ManualClock(Start);
                FakeHost host = new FakeHost(clock) { TokenStatus = HttpStatusCode.Unauthorized };
                BamClient client = Client(host, clock);
                int status = 0;
                try
                {
                    client.ReceiveResponseAsync(Post(client, "hello")).GetAwaiter().GetResult();
                }
                catch (ActorAuthException refused)
                {
                    status = refused.StatusCode;
                }

                FakeHost garbled = new FakeHost(clock) { TokenBody = "not json" };
                BamClient second = Client(garbled, clock);
                bool garbledThrew = false;
                try
                {
                    second.ReceiveResponseAsync(Post(second, "hello")).GetAwaiter().GetResult();
                }
                catch (ActorAuthException)
                {
                    garbledThrew = true;
                }

                return new RefusalOutcome(status, host.Calls.Count, garbledThrew);
            })
            .TheTest
            .ShouldPass<RefusalOutcome>((because, outcome) =>
            {
                because.ItsTrue("the exception carries the 401", outcome.Status == 401);
                because.ItsTrue("the request itself was not sent", outcome.CallCount == 0);
                because.ItsTrue("an answer that is not JSON is refused too", outcome.GarbledThrew);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static BamClient Client(FakeHost host, ManualClock clock, HostBinding? sendTo = null, HostBinding? decoratorFor = null)
    {
        EccKeyPair actor = new EccKeyPair();
        ActorAuthRequestDecorator decorator = new ActorAuthRequestDecorator(
            new PrivateKeyProvider(actor.PrivateKey.Value),
            "ada",
            new Uri((decoratorFor ?? Host).ToString()),
            new ActorAuthRequestDecoratorOptions { Audience = Audience, Clock = clock, TokenClient = new HttpClient(host) });
        return new BamClient(new JsonObjectDataEncoder(), sendTo ?? Host) { HttpClient = new HttpClient(host), RequestDecorator = decorator };
    }

    [UnitTest]
    public void SignVersionTwoProofsForTheHostsOriginUnlessToldOtherwise()
    {
        When.A<ActorAuthClient>("sends one request with the default settings, one at version 2, and one at version 2 with an audience set", (scenario) =>
            {
                ManualClock clock = new ManualClock(Start);
                EccKeyPair actor = new EccKeyPair();
                SentCall plain = SendOne(actor, clock, new ActorAuthRequestDecoratorOptions { Audience = Audience, Clock = clock });
                SentCall two = SendOne(actor, clock, new ActorAuthRequestDecoratorOptions { Audience = Audience, Clock = clock, ProofVersion = 2 });
                SentCall overridden = SendOne(actor, clock, new ActorAuthRequestDecoratorOptions { Audience = Audience, Clock = clock, ProofVersion = 2, ProofAudience = "https://www.bamapps.net" });
                PrivateKeyProvider key = new PrivateKeyProvider(actor.PrivateKey.Value);
                Uri host = new Uri(Host.ToString());
                string? unknown = Refusal(() => new ActorAuthRequestDecorator(key, "ada", host, new ActorAuthRequestDecoratorOptions { ProofVersion = 3 }));
                bool badAudience;
                try
                {
                    new ActorAuthRequestDecorator(key, "ada", host, new ActorAuthRequestDecoratorOptions { ProofVersion = 2, ProofAudience = "https://www.bamapps.net/app" }).Dispose();
                    badAudience = false;
                }
                catch (ArgumentException refused) when (refused is not ArgumentOutOfRangeException)
                {
                    badAudience = true;
                }

                SentCall international = DecorateOne(actor, clock, new Uri("https://bücher.example:8443/"));
                SentCall ipv6 = DecorateOne(actor, clock, new Uri("http://[::1]:8080/"));
                DefaultAudienceOutcome defaults = new DefaultAudienceOutcome(
                    VerifiesAs(international, actor, "https://xn--bcher-kva.example:8443"),
                    VerifiesAs(international, actor, "https://xn--bcher-kva.example"),
                    VerifiesAs(ipv6, actor, "http://[::1]:8080"),
                    VerifiesAs(ipv6, actor, "http://[::1]"));

                return new VersionTwoOutcome(plain.ProofVersion, two.ProofVersion,
                    VerifiesAs(two, actor, "http://host.test"), VerifiesAs(two, actor, "https://host.test"),
                    VerifiesAs(overridden, actor, "https://www.bamapps.net"), unknown, badAudience, defaults);
            })
            .TheTest
            .ShouldPass<VersionTwoOutcome>((because, outcome) =>
            {
                because.ItsTrue("the default is version 1, which sends no version header", outcome.DefaultVersion is null);
                because.ItsTrue("version 2 sends X-Bam-Proof-Version: 2", outcome.TwoVersion == "2");
                because.ItsTrue("and signs for the host address's origin, with its default port dropped", outcome.VerifiesForHostOrigin);
                because.ItsTrue("which another origin doesn't match", !outcome.VerifiesForOtherScheme);
                because.ItsTrue("a configured audience is signed instead", outcome.OverrideVerifies);
                because.ItsTrue("an unknown version is refused", outcome.UnknownVersion == "options");
                because.ItsTrue("a version 2 audience that isn't an origin is refused", outcome.BadAudienceRefused);
                because.ItsTrue("an internationalised host on port 8443 signs its xn-- form with the port", outcome.Defaults.InternationalWithPort);
                because.ItsTrue("and not without the port", !outcome.Defaults.InternationalWithoutPort);
                because.ItsTrue("an IPv6 host on port 8080 signs it in brackets with the port", outcome.Defaults.Ipv6WithPort);
                because.ItsTrue("and not without the port", !outcome.Defaults.Ipv6WithoutPort);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static SentCall SendOne(EccKeyPair actor, ManualClock clock, ActorAuthRequestDecoratorOptions options)
    {
        FakeHost host = new FakeHost(clock);
        options.TokenClient = new HttpClient(host);
        using ActorAuthRequestDecorator decorator = new ActorAuthRequestDecorator(new PrivateKeyProvider(actor.PrivateKey.Value), "ada", new Uri(Host.ToString()), options);
        BamClient client = new BamClient(new JsonObjectDataEncoder(), Host) { HttpClient = new HttpClient(host), RequestDecorator = decorator };
        client.ReceiveResponseAsync(Post(client, "hello")).GetAwaiter().GetResult();
        return host.Calls.Single();
    }

    /// <summary>
    /// Decorates one POST to <paramref name="hostAddress"/> with a version 2 decorator built for that address and no
    /// configured audience, and returns what it put on the request, so the default audience is checked by what it signs.
    /// </summary>
    private static SentCall DecorateOne(EccKeyPair actor, ManualClock clock, Uri hostAddress)
    {
        FakeHost tokens = new FakeHost(clock);
        ActorAuthRequestDecoratorOptions options = new ActorAuthRequestDecoratorOptions { Audience = Audience, Clock = clock, TokenClient = new HttpClient(tokens), ProofVersion = 2 };
        using ActorAuthRequestDecorator decorator = new ActorAuthRequestDecorator(new PrivateKeyProvider(actor.PrivateKey.Value), "ada", hostAddress, options);
        byte[] body = Encoding.UTF8.GetBytes("hello");
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, new Uri(hostAddress, "/things")) { Content = new ByteArrayContent(body) };
        decorator.DecorateAsync(request, body).GetAwaiter().GetResult();
        return new SentCall(request.Headers.Authorization?.Parameter, 0, Header(request, CanonicalRequest.NonceHeader), "hello",
            Header(request, CanonicalRequest.ProofVersionHeader), Header(request, Bam.Web.Headers.BodySignature),
            Header(request, CanonicalRequest.TimestampHeader), request.RequestUri!.PathAndQuery);
    }

    private static string? Header(HttpRequestMessage request, string name)
    {
        return request.Headers.TryGetValues(name, out IEnumerable<string>? values) ? values.First() : null;
    }

    private static bool VerifiesAs(SentCall call, EccKeyPair actor, string audience)
    {
        int question = call.Target!.IndexOf('?');
        string path = question < 0 ? call.Target : call.Target.Substring(0, question);
        string query = question < 0 ? string.Empty : call.Target.Substring(question);
        string canonical = CanonicalRequest.Compose(2, audience, "POST", path, query, long.Parse(call.Timestamp!, System.Globalization.CultureInfo.InvariantCulture),
            call.Nonce!, CanonicalRequest.BodyDigest(Encoding.UTF8.GetBytes(call.Body)));
        Signature signature = new Signature
        {
            SignatureBytes = Convert.FromBase64String(call.Signature!),
            Data = canonical,
            Algorithm = CanonicalRequest.DefaultAlgorithm,
        };
        return new EccSignatureProvider().VerifySignature(signature, new EccPublicKey(actor.PublicPem)).Success;
    }

    private static string? Refusal(Action build)
    {
        try
        {
            build();
            return null;
        }
        catch (ArgumentException refused)
        {
            return refused.ParamName;
        }
    }

    [UnitTest]
    public void RefuseToSendCredentialsToAnotherOrigin()
    {
        When.A<ActorAuthClient>("refuses a request to a host, scheme or port other than its own, before asking for a token", (scenario) =>
            {
                ManualClock clock = new ManualClock(Start);
                FakeHost host = new FakeHost(clock);
                List<string> refusals = new List<string>();
                HostBinding[] elsewhere =
                {
                    new HostBinding("other.test", 80),
                    new HostBinding("host.test", 80) { Ssl = true },
                    new HostBinding("host.test", 8080),
                };
                foreach (HostBinding binding in elsewhere)
                {
                    BamClient client = Client(host, clock, binding);
                    try
                    {
                        client.ReceiveResponseAsync(Post(client, "hello")).GetAwaiter().GetResult();
                    }
                    catch (InvalidOperationException refused)
                    {
                        refusals.Add(refused.Message);
                    }
                }

                // The other direction: a decorator built for HTTPS, a client sending over HTTP.
                BamClient downgraded = Client(host, clock, Host, new HostBinding("host.test", 443) { Ssl = true });
                try
                {
                    downgraded.ReceiveResponseAsync(Post(downgraded, "hello")).GetAwaiter().GetResult();
                }
                catch (InvalidOperationException refused)
                {
                    refusals.Add(refused.Message);
                }

                BamClient sameOrigin = Client(host, clock, new HostBinding("HOST.TEST", 80));
                int sameOriginStatus = sameOrigin.ReceiveResponseAsync(Post(sameOrigin, "hello")).GetAwaiter().GetResult().StatusCode;

                return new OriginOutcome(refusals, host.TokenRequests.Count, host.Calls.Count, sameOriginStatus);
            })
            .TheTest
            .ShouldPass<OriginOutcome>((because, outcome) =>
            {
                because.ItsTrue($"each of the three other origins, and an HTTP client for an HTTPS decorator, is refused ({outcome.Refusals.Count})", outcome.Refusals.Count == 4);
                because.ItsTrue("the refusal names both origins", outcome.Refusals.All(message => message.Contains("http://host.test", StringComparison.Ordinal)));
                because.ItsTrue("an HTTP client is refused for an HTTPS decorator", outcome.Refusals.Count > 3 && outcome.Refusals[3].Contains("https://host.test", StringComparison.Ordinal));
                because.ItsTrue("an HTTPS client is refused for an HTTP host", outcome.Refusals.Count > 1 && outcome.Refusals[1].Contains("https://host.test", StringComparison.Ordinal));
                because.ItsTrue($"only the same-origin call asked for a token ({outcome.TokenRequestCount})", outcome.TokenRequestCount == 1);
                because.ItsTrue($"only the same-origin call was sent ({outcome.CallCount})", outcome.CallCount == 1);
                because.ItsTrue("the host name is compared without regard to case", outcome.SameOriginStatus == 200);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseATokenAnswerWithNoExpiry()
    {
        When.A<ActorAuthClient>("refuses a token answer that has no expiresUtc, on every call, without sending", (scenario) =>
            {
                ManualClock clock = new ManualClock(Start);
                FakeHost host = new FakeHost(clock) { TokenBody = "{\"token\":\"t\",\"expires_utc\":\"2026-11-29T12:10:00Z\"}" };
                BamClient client = Client(host, clock);
                List<string> thrown = new List<string>();
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        client.ReceiveResponseAsync(Post(client, "hello")).GetAwaiter().GetResult();
                        thrown.Add("none");
                    }
                    catch (Exception refused)
                    {
                        thrown.Add(refused.GetType().Name);
                    }
                }

                return new ExpiryOutcome(thrown, host.TokenRequests.Count, host.Calls.Count);
            })
            .TheTest
            .ShouldPass<ExpiryOutcome>((because, outcome) =>
            {
                because.ItsTrue($"every call throws ActorAuthException ({string.Join(", ", outcome.Thrown)})", outcome.Thrown.All(name => name == nameof(ActorAuthException)));
                because.ItsTrue($"each call asks again rather than keeping the token ({outcome.TokenRequestCount})", outcome.TokenRequestCount == 3);
                because.ItsTrue("no request is sent with it", outcome.CallCount == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseATokenAnswerThatHasAlreadyExpired()
    {
        When.A<ActorAuthClient>("refuses a token whose expiresUtc is now, earlier, or the earliest time there is, without sending", (scenario) =>
            {
                string[] expiries = { "2026-11-29T12:00:00Z", "2026-11-29T11:59:00Z", "0001-01-01T00:00:01Z" };
                List<string> thrown = new List<string>();
                int calls = 0;
                foreach (string expiry in expiries)
                {
                    ManualClock clock = new ManualClock(Start);
                    FakeHost host = new FakeHost(clock) { TokenBody = "{\"token\":\"t\",\"expiresUtc\":\"" + expiry + "\"}" };
                    BamClient client = Client(host, clock);
                    try
                    {
                        client.ReceiveResponseAsync(Post(client, "hello")).GetAwaiter().GetResult();
                        thrown.Add("none");
                    }
                    catch (ActorAuthException refused)
                    {
                        thrown.Add(refused.Message.Contains("Check the host's clock", StringComparison.Ordinal) ? "expired" : refused.Message);
                    }

                    calls += host.Calls.Count;
                }

                return new ExpiredOutcome(thrown, calls);
            })
            .TheTest
            .ShouldPass<ExpiredOutcome>((because, outcome) =>
            {
                because.ItsTrue($"each answer is refused as expired ({string.Join(", ", outcome.Thrown)})", outcome.Thrown.Count == 3 && outcome.Thrown.All(reason => reason == "expired"));
                because.ItsTrue("no request is sent with an expired token", outcome.CallCount == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AskForOneTokenForConcurrentCalls()
    {
        When.A<ActorAuthClient>("shares one token request among 25 concurrent calls", (scenario) =>
            {
                ManualClock clock = new ManualClock(Start);
                FakeHost host = new FakeHost(clock) { TokenDelay = TimeSpan.FromMilliseconds(300) };
                BamClient client = Client(host, clock);
                Task<IBamClientResponse>[] calls = Enumerable.Range(0, 25)
                    .Select(index => Task.Run(() => client.ReceiveResponseAsync(Post(client, "call " + index))))
                    .ToArray();
                Task.WaitAll(calls);
                return new ConcurrencyOutcome(
                    host.TokenRequests.Count,
                    host.Calls.Count,
                    host.Calls.Select(call => call.Nonce).Distinct().Count(),
                    host.Calls.Select(call => call.Bearer).Distinct().Count(),
                    calls.All(call => call.Result.StatusCode == 200));
            })
            .TheTest
            .ShouldPass<ConcurrencyOutcome>((because, outcome) =>
            {
                because.ItsTrue($"one token was asked for ({outcome.TokenRequestCount})", outcome.TokenRequestCount == 1);
                because.ItsTrue($"all 25 calls were sent ({outcome.CallCount})", outcome.CallCount == 25);
                because.ItsTrue($"each carries its own nonce ({outcome.DistinctNonces})", outcome.DistinctNonces == 25);
                because.ItsTrue($"all carry the one token ({outcome.DistinctBearers})", outcome.DistinctBearers == 1);
                because.ItsTrue("every call succeeded", outcome.AllSucceeded);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseSettingsAHostWouldNotAccept()
    {
        When.A<ActorAuthClient>("refuses a client-token lifetime over five minutes or of zero, and a negative renewal margin", (scenario) =>
            {
                PrivateKeyProvider key = new PrivateKeyProvider(new EccKeyPair().PrivateKey.Value);
                Uri host = new Uri(Host.ToString());
                return new SettingsOutcome(
                    Refusal(() => new ActorAuthRequestDecorator(key, "ada", host, new ActorAuthRequestDecoratorOptions { ClientTokenLifetime = TimeSpan.FromMinutes(6) })),
                    Refusal(() => new ActorAuthRequestDecorator(key, "ada", host, new ActorAuthRequestDecoratorOptions { ClientTokenLifetime = TimeSpan.Zero })),
                    Refusal(() => new ActorAuthRequestDecorator(key, "ada", host, new ActorAuthRequestDecoratorOptions { RenewBefore = TimeSpan.FromSeconds(-1) })),
                    Refusal(() => new ActorAuthRequestDecorator(key, "ada", host, new ActorAuthRequestDecoratorOptions { ClientTokenLifetime = TimeSpan.FromMinutes(5) }).Dispose()),
                    Refusal(() => new ActorAuthRequestDecorator(key, "ada", host, new ActorAuthRequestDecoratorOptions { TokenPath = "https://other.test/actor/token" })),
                    Refusal(() => new ActorAuthRequestDecorator(key, "ada", host, new ActorAuthRequestDecoratorOptions { TokenPath = "//other.test/actor/token" })),
                    Refusal(() => new ActorAuthRequestDecorator(key, "ada", host, new ActorAuthRequestDecoratorOptions { TokenPath = "/api/actor/token" }).Dispose()));
            })
            .TheTest
            .ShouldPass<SettingsOutcome>((because, outcome) =>
            {
                because.ItsTrue("a six-minute lifetime is refused", outcome.TooLong == "options");
                because.ItsTrue("a zero lifetime is refused", outcome.Zero == "options");
                because.ItsTrue("a negative renewal margin is refused", outcome.NegativeRenew == "options");
                because.ItsTrue("five minutes is allowed", outcome.FiveMinutes is null);
                because.ItsTrue("an absolute token path on another origin is refused", outcome.AbsoluteTokenPath == "options");
                because.ItsTrue("a scheme-relative token path on another origin is refused", outcome.SchemeRelativeTokenPath == "options");
                because.ItsTrue("a path under a path base on the host is allowed", outcome.PathBaseTokenPath is null);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static IBamClientRequest Post(BamClient client, string body)
    {
        return client.CreateRequestBuilder(BamClientProtocols.Http)
            .Path("/things")
            .HttpMethod(HttpMethods.POST)
            .Content(body)
            .Build();
    }

    /// <summary>Names the thing under test in the test output: a BamClient with the decorator attached.</summary>
    public sealed class ActorAuthClient
    {
    }

    private sealed record SentCall(string? Bearer, int ProofHeaderCount, string? Nonce, string Body,
        string? ProofVersion = null, string? Signature = null, string? Timestamp = null, string? Target = null);

    private sealed record VersionTwoOutcome(string? DefaultVersion, string? TwoVersion, bool VerifiesForHostOrigin, bool VerifiesForOtherScheme,
        bool OverrideVerifies, string? UnknownVersion, bool BadAudienceRefused, DefaultAudienceOutcome Defaults);

    private sealed record DefaultAudienceOutcome(bool InternationalWithPort, bool InternationalWithoutPort, bool Ipv6WithPort, bool Ipv6WithoutPort);

    private sealed record SentOutcome(IReadOnlyList<SentCall> Calls, IReadOnlyList<string> TokenRequests);

    private sealed record TokenOutcome(IReadOnlyList<SentCall> Calls, int TokenRequestCount, string ClientTokenHandle, string? ClientTokenAudience, TimeSpan ClientTokenLifetime);

    private sealed record ResendOutcome(IReadOnlyList<SentCall> Calls, int TokenRequestCount, int RecoveredStatus, int RefusedCallCount, int RefusedStatus, int FailedCallCount);

    private sealed record RefusalOutcome(int Status, int CallCount, bool GarbledThrew);

    private sealed record OriginOutcome(IReadOnlyList<string> Refusals, int TokenRequestCount, int CallCount, int SameOriginStatus);

    private sealed record ExpiryOutcome(IReadOnlyList<string> Thrown, int TokenRequestCount, int CallCount);

    private sealed record ConcurrencyOutcome(int TokenRequestCount, int CallCount, int DistinctNonces, int DistinctBearers, bool AllSucceeded);

    private sealed record SettingsOutcome(string? TooLong, string? Zero, string? NegativeRenew, string? FiveMinutes, string? AbsoluteTokenPath, string? SchemeRelativeTokenPath, string? PathBaseTokenPath);

    private sealed record ExpiredOutcome(IReadOnlyList<string> Thrown, int CallCount);

    private sealed record RedirectAnswer(int Status, string Message);

    private sealed record RedirectOutcome(IReadOnlyList<RedirectAnswer> Answers, int CallCount);

    private sealed record TokenRequestBody(string ClientToken);

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now;

        internal ManualClock(DateTimeOffset now)
        {
            _now = now;
        }

        public override DateTimeOffset GetUtcNow()
        {
            return _now;
        }

        internal void Advance(TimeSpan by)
        {
            _now += by;
        }
    }

    /// <summary>
    /// Stands in for a host: issues numbered tokens at <c>/actor/token</c> and records every other request.
    /// The statuses given answer the first requests in order; after them every request answers 200.
    /// </summary>
    private sealed class FakeHost : HttpMessageHandler
    {
        internal static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(10);
        private static readonly string[] ProofHeaders = [Bam.Web.Headers.BodySignature, Bam.Web.Headers.BodySignatureAlgorithm, CanonicalRequest.TimestampHeader, CanonicalRequest.NonceHeader];
        private readonly ManualClock _clock;
        private readonly Queue<HttpStatusCode> _statuses;
        private readonly List<SentCall> _calls = new List<SentCall>();
        private readonly List<string> _tokenRequests = new List<string>();

        internal FakeHost(ManualClock clock, params HttpStatusCode[] statuses)
        {
            _clock = clock;
            _statuses = new Queue<HttpStatusCode>(statuses);
        }

        internal HttpStatusCode TokenStatus { get; init; } = HttpStatusCode.OK;

        internal string? TokenBody { get; init; }

        internal Uri? TokenLocation { get; init; }

        internal TimeSpan TokenDelay { get; init; }

        internal IReadOnlyList<SentCall> Calls
        {
            get
            {
                lock (_calls)
                {
                    return _calls.ToList();
                }
            }
        }

        internal IReadOnlyList<string> TokenRequests
        {
            get
            {
                lock (_tokenRequests)
                {
                    return _tokenRequests.ToList();
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            if (request.RequestUri!.AbsolutePath == "/actor/token")
            {
                TokenRequestBody asked = System.Text.Json.JsonSerializer.Deserialize<TokenRequestBody>(body)!;
                int count;
                lock (_tokenRequests)
                {
                    _tokenRequests.Add(asked.ClientToken);
                    count = _tokenRequests.Count;
                }

                if (TokenDelay > TimeSpan.Zero)
                {
                    await Task.Delay(TokenDelay, cancellationToken);
                }
                string expires = (_clock.GetUtcNow() + TokenLifetime).ToString("o");
                string answer = TokenBody ?? "{\"token\":\"server-token-" + count + "\",\"expiresUtc\":\"" + expires + "\",\"keyFingerprint\":\"00\"}";
                HttpResponseMessage tokenAnswer = new HttpResponseMessage(TokenStatus) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
                tokenAnswer.Headers.Location = TokenLocation;
                return tokenAnswer;
            }

            int proofHeaders = 0;
            foreach (string header in ProofHeaders)
            {
                if (request.Headers.Contains(header))
                {
                    proofHeaders++;
                }
            }

            string? nonce = request.Headers.TryGetValues(CanonicalRequest.NonceHeader, out IEnumerable<string>? values) ? values.First() : null;
            HttpStatusCode status;
            lock (_calls)
            {
                string? version = request.Headers.TryGetValues(CanonicalRequest.ProofVersionHeader, out IEnumerable<string>? versions) ? versions.First() : null;
                string? signature = request.Headers.TryGetValues(Bam.Web.Headers.BodySignature, out IEnumerable<string>? signatures) ? signatures.First() : null;
                string? timestamp = request.Headers.TryGetValues(CanonicalRequest.TimestampHeader, out IEnumerable<string>? timestamps) ? timestamps.First() : null;
                _calls.Add(new SentCall(request.Headers.Authorization?.Parameter, proofHeaders, nonce, body, version, signature, timestamp, request.RequestUri!.PathAndQuery));
                status = _statuses.Count > 0 ? _statuses.Dequeue() : HttpStatusCode.OK;
            }

            return new HttpResponseMessage(status) { Content = new StringContent("done") };
        }
    }
}
