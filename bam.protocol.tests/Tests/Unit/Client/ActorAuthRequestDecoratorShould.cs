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
                BamClient client = Client(host, clock, out EccKeyPair actor);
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
                BamClient client = Client(host, clock, out EccKeyPair actor);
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
                BamClient client = Client(recovering, clock, out EccKeyPair actor);
                IBamClientResponse recovered = client.ReceiveResponseAsync(Post(client, "hello")).GetAwaiter().GetResult();

                FakeHost refusing = new FakeHost(clock, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized);
                BamClient refused = Client(refusing, clock, out EccKeyPair other);
                IBamClientResponse stillRefused = refused.ReceiveResponseAsync(Post(refused, "hello")).GetAwaiter().GetResult();

                FakeHost failing = new FakeHost(clock, HttpStatusCode.InternalServerError);
                BamClient failed = Client(failing, clock, out EccKeyPair third);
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
    public void SayWhenTheHostIssuesNoToken()
    {
        When.A<ActorAuthClient>("throws with the host's status when no token is issued, and sends nothing", (scenario) =>
            {
                ManualClock clock = new ManualClock(Start);
                FakeHost host = new FakeHost(clock) { TokenStatus = HttpStatusCode.Unauthorized };
                BamClient client = Client(host, clock, out EccKeyPair actor);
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
                BamClient second = Client(garbled, clock, out EccKeyPair other);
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

    private static BamClient Client(FakeHost host, ManualClock clock, out EccKeyPair actor)
    {
        actor = new EccKeyPair();
        ActorAuthRequestDecorator decorator = new ActorAuthRequestDecorator(
            new PrivateKeyProvider(actor.PrivateKey.Value),
            "ada",
            new Uri(Host.ToString()),
            new ActorAuthRequestDecoratorOptions { Audience = Audience, Clock = clock, TokenClient = new HttpClient(host) });
        return new BamClient(new JsonObjectDataEncoder(), Host) { HttpClient = new HttpClient(host), RequestDecorator = decorator };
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

    private sealed record SentCall(string? Bearer, int ProofHeaderCount, string? Nonce, string Body);

    private sealed record SentOutcome(IReadOnlyList<SentCall> Calls, IReadOnlyList<string> TokenRequests);

    private sealed record TokenOutcome(IReadOnlyList<SentCall> Calls, int TokenRequestCount, string ClientTokenHandle, string? ClientTokenAudience, TimeSpan ClientTokenLifetime);

    private sealed record ResendOutcome(IReadOnlyList<SentCall> Calls, int TokenRequestCount, int RecoveredStatus, int RefusedCallCount, int RefusedStatus, int FailedCallCount);

    private sealed record RefusalOutcome(int Status, int CallCount, bool GarbledThrew);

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

        internal IReadOnlyList<SentCall> Calls => _calls;

        internal IReadOnlyList<string> TokenRequests => _tokenRequests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            if (request.RequestUri!.AbsolutePath == "/actor/token")
            {
                TokenRequestBody asked = System.Text.Json.JsonSerializer.Deserialize<TokenRequestBody>(body)!;
                _tokenRequests.Add(asked.ClientToken);
                string expires = (_clock.GetUtcNow() + TokenLifetime).ToString("o");
                string answer = TokenBody ?? "{\"token\":\"server-token-" + _tokenRequests.Count + "\",\"expiresUtc\":\"" + expires + "\",\"keyFingerprint\":\"00\"}";
                return new HttpResponseMessage(TokenStatus) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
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
            _calls.Add(new SentCall(request.Headers.Authorization?.Parameter, proofHeaders, nonce, body));
            HttpStatusCode status = _statuses.Count > 0 ? _statuses.Dequeue() : HttpStatusCode.OK;
            return new HttpResponseMessage(status) { Content = new StringContent("done") };
        }
    }
}
