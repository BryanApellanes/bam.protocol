using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bam.Encryption;
using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Client;
using Bam.Protocol.Client.Sealed;
using Bam.Protocol.Sealed;
using Bam.Test;

namespace Bam.Protocol.AspNetCore.Tests;

/// <summary>
/// The client side of opening a sealed session (bam.protocol#116, spec/sealed-frames.md sections 1 to 4): the host key and
/// its pins, the version 2 proof, the transcript built from the client's own audience, the signature checked before any
/// key is derived, and every answer the client must refuse.
/// </summary>
[UnitTestMenu("Sealed Session Opener Should", Selector = "sso")]
public class SealedSessionOpenerShould : UnitTestMenuContainer
{
    private const string ActorFingerprint = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly Uri HostAddress = new Uri("https://Host.Example:8443/some/path");
    private const string HostAudience = "https://host.example:8443";

    [UnitTest]
    public void OpenASessionBothEndsCanUse()
    {
        When.A<SealedSessionOpenerShould>("opens a session, pinned and unpinned, whose frames the host opens and whose answers the client opens",
            (test) =>
            {
                using FakeSessionHost host = new FakeSessionHost();
                string unpinned = RoundTrip(host, pins: Array.Empty<string>());
                string pinned = RoundTrip(host, pins: new[] { host.Fingerprint });
                using FakeSessionHost again = new FakeSessionHost();
                string firstKey;
                string secondKey;
                using (SealedSessionOpener opener = Opener(again, new TestDecorator("2"), Array.Empty<string>()))
                {
                    using SealedSession one = opener.OpenAsync().GetAwaiter().GetResult();
                    firstKey = again.LastClientPublicKey;
                    using SealedSession two = opener.OpenAsync().GetAwaiter().GetResult();
                    secondKey = again.LastClientPublicKey;
                }

                return new OpenOutcome(unpinned, pinned, host.LastRequestJson, host.LastProofVersion, firstKey != secondKey && firstKey.Length > 0);
            })
            .TheTest
            .ShouldPass<OpenOutcome>((because, outcome) =>
            {
                because.ItsTrue($"an unpinned session carries a request and an answer ({outcome.Unpinned})", outcome.Unpinned == "request:ping answer:pong");
                because.ItsTrue($"a pinned session carries a request and an answer ({outcome.Pinned})", outcome.Pinned == "request:ping answer:pong");
                because.ItsTrue($"the session request names clientPublicKey in camel case ({outcome.RequestJson})", outcome.RequestJson.StartsWith("{\"clientPublicKey\":\"", StringComparison.Ordinal));
                because.ItsTrue($"the session request carries a version 2 proof ({outcome.ProofVersion})", outcome.ProofVersion == "2");
                because.ItsTrue("each session gets a new client key", outcome.FreshKeyEachTime);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseASessionItCannotTrust()
    {
        When.A<SealedSessionOpenerShould>("refuses every session answer the spec says a client must not use",
            (test) =>
            {
                List<Refused> refused = new List<Refused>
                {
                    Refuse("an unpinned host key", host => { }, pins: new[] { new string('a', 64) }),
                    Refuse("a signature by another key", host => host.SignWithOtherKey = true),
                    Refuse("a signature over another audience", host => host.SignedAudience = "https://elsewhere.example"),
                    Refuse("a missing signature", host => host.Tamper = answer => answer with { Signature = null }),
                    Refuse("an expiry in the past", host => host.Tamper = answer => answer with { Expires = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeSeconds() }),
                    Refuse("an expiry more than an hour ahead", host => host.Tamper = answer => answer with { Expires = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds() }),
                    Refuse("an expiry past the calendar", host => host.Tamper = answer => answer with { Expires = long.MaxValue }),
                    Refuse("an upper-case session id", host => host.Tamper = answer => answer with { SessionId = answer.SessionId!.ToUpperInvariant() }),
                    Refuse("a short session id", host => host.Tamper = answer => answer with { SessionId = "abc" }),
                    Refuse("a server key in another encoding", host => host.Tamper = answer => answer with { ServerPublicKey = "AAAA" }),
                    Refuse("the client's own key sent back", host => host.EchoClientKey = true),
                    Refuse("a redirect from the session endpoint", host => host.SessionStatus = HttpStatusCode.TemporaryRedirect),
                    Refuse("a redirect from the host-key endpoint", host => host.ServerKeyStatus = HttpStatusCode.PermanentRedirect),
                    Refuse("a refusal from the session endpoint", host => host.SessionStatus = HttpStatusCode.Forbidden),
                    Refuse("a host-key answer with no usable key", host => host.PublishedKey = "AAAA"),
                    Refuse("a session answer that is not JSON", host => host.RawSessionBody = "<html>"),
                    Refuse("a redirect from the host-key endpoint that the client followed", host => host.AnsweredFrom["/actor/server-key"] = new Uri("https://evil.example/collect")),
                    Refuse("a redirect from the session endpoint that the client followed", host => host.AnsweredFrom["/actor/session"] = new Uri("https://evil.example/collect")),
                    Refuse("a signed upper-case session id", host => host.SignedSessionId = new string('A', 32)),
                    Refuse("a session id with a line break after 32 hex characters", host => host.SignedSessionId = new string('a', 32) + "\n"),
                    Refuse("a session answer longer than 64 KiB", host => host.RawSessionBody = "{\"sessionId\":\"" + new string('a', 70 * 1024) + "\"}"),
                };
                return new RefusalOutcome(refused);
            })
            .TheTest
            .ShouldPass<RefusalOutcome>((because, outcome) =>
            {
                foreach (Refused one in outcome.Refused)
                {
                    because.ItsTrue($"{one.Case} is refused with SealedSessionException ({one.Result})", one.Result.StartsWith("refused:", StringComparison.Ordinal));
                }

                Refused unpinned = outcome.Refused[0];
                because.ItsTrue($"with no pinned key published, no session is even asked for ({unpinned.SessionRequests})", unpinned.SessionRequests == 0);
                Refused redirect = outcome.Refused[11];
                because.ItsTrue($"a redirect is not followed ({redirect.Result})", redirect.Result.Contains("307", StringComparison.Ordinal) && redirect.SessionRequests == 1);
                Refused followedKey = outcome.Refused[16];
                because.ItsTrue($"a followed host-key redirect stops before any session is asked for ({followedKey.SessionRequests})", followedKey.SessionRequests == 0 && followedKey.Result.Contains("another address", StringComparison.Ordinal));
                Refused followedSession = outcome.Refused[17];
                because.ItsTrue($"a followed session redirect is refused ({followedSession.Result})", followedSession.Result.Contains("another address", StringComparison.Ordinal));
                foreach (Refused badId in new[] { outcome.Refused[18], outcome.Refused[19] })
                {
                    because.ItsTrue($"{badId.Case} is refused by the session id check ({badId.Result})", badId.Result.Contains("session id", StringComparison.Ordinal));
                }

                Refused tooLong = outcome.Refused[20];
                because.ItsTrue($"an oversized answer is refused for its length ({tooLong.Result})", tooLong.Result.Contains("longer than", StringComparison.Ordinal));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void TrustASignedExpiryOnlyWithinItsOwnLimit()
    {
        When.A<SealedSessionOpenerShould>("opens a properly signed session that lasts longer than the host default but within the client's limit, and refuses one past it",
            (test) =>
            {
                string longerThanDefault = AttemptWithLifetime(TimeSpan.FromMinutes(45), new SealedSessionOpenerOptions());
                string pastDefaultLimit = AttemptWithLifetime(TimeSpan.FromHours(2), new SealedSessionOpenerOptions());
                string pastTightLimit = AttemptWithLifetime(TimeSpan.FromMinutes(30), new SealedSessionOpenerOptions { MaximumSessionLifetime = TimeSpan.FromMinutes(10) });
                return new LifetimeOutcome(longerThanDefault, pastDefaultLimit, pastTightLimit);
            })
            .TheTest
            .ShouldPass<LifetimeOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a 45-minute session opens under the default one-hour limit ({outcome.LongerThanDefault})", outcome.LongerThanDefault == "opened");
                because.ItsTrue($"a signed two-hour session is refused for its lifetime, not its signature ({outcome.PastDefaultLimit})", outcome.PastDefaultLimit.StartsWith("refused: The session would last until", StringComparison.Ordinal));
                because.ItsTrue($"a 30-minute session is refused under a 10-minute limit ({outcome.PastTightLimit})", outcome.PastTightLimit.StartsWith("refused: The session would last until", StringComparison.Ordinal));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SendOnlyVersionTwoProofsAndResendOnceAfterA401()
    {
        When.A<SealedSessionOpenerShould>("refuses to send with a version 1 proof, resends once after a 401, and stops after a second 401",
            (test) =>
            {
                using FakeSessionHost versionOneHost = new FakeSessionHost();
                string versionOne;
                using (SealedSessionOpener opener = Opener(versionOneHost, new TestDecorator("1"), Array.Empty<string>()))
                {
                    try
                    {
                        opener.OpenAsync().GetAwaiter().GetResult().Dispose();
                        versionOne = "opened";
                    }
                    catch (InvalidOperationException refused)
                    {
                        versionOne = "refused: " + refused.Message;
                    }
                }

                using FakeSessionHost onceHost = new FakeSessionHost { UnauthorizedAnswers = 1 };
                TestDecorator onceDecorator = new TestDecorator("2");
                string once = Attempt(onceHost, onceDecorator);

                using FakeSessionHost twiceHost = new FakeSessionHost { UnauthorizedAnswers = 2 };
                TestDecorator twiceDecorator = new TestDecorator("2");
                string twice = Attempt(twiceHost, twiceDecorator);

                return new ResendOutcome(versionOne, versionOneHost.SessionRequests, once, onceHost.SessionRequests, onceDecorator.ResendAsks, twice, twiceHost.SessionRequests);
            })
            .TheTest
            .ShouldPass<ResendOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a version 1 proof is refused before sending ({outcome.VersionOne})", outcome.VersionOne.Contains("ProofVersion = 2", StringComparison.Ordinal));
                because.ItsTrue($"nothing was sent with it ({outcome.VersionOneRequests})", outcome.VersionOneRequests == 0);
                because.ItsTrue($"one 401 is followed by one resend that opens ({outcome.Once}, {outcome.OnceRequests} requests)", outcome.Once == "opened" && outcome.OnceRequests == 2 && outcome.OnceResendAsks == 1);
                because.ItsTrue($"a second 401 ends it ({outcome.Twice}, {outcome.TwiceRequests} requests)", outcome.Twice.Contains("401", StringComparison.Ordinal) && outcome.TwiceRequests == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void GiveUpOnABodyThatStallsAtTheClientsTimeout()
    {
        When.A<SealedSessionOpenerShould>("gets headers and then a body that never arrives, from each endpoint, with a client whose timeout is 500 ms",
            (test) =>
            {
                return new StallsOutcome(Stall("/actor/server-key"), Stall("/actor/session"));
            })
            .TheTest
            .ShouldPass<StallsOutcome>((because, outcome) =>
            {
                foreach (StallOutcome one in new[] { outcome.HostKey, outcome.Session })
                {
                    because.ItsTrue($"the {one.Path} call ends with a timeout ({one.Thrown})", one.Thrown == nameof(TimeoutException));
                    because.ItsTrue($"soon after the client's timeout ({one.Elapsed.TotalMilliseconds:0} ms)", one.Elapsed < TimeSpan.FromSeconds(10));
                }
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheSettingsItWasMadeWith()
    {
        When.A<SealedSessionOpenerShould>("ignores changes made to the options object after the opener was made",
            (test) =>
            {
                using FakeSessionHost host = new FakeSessionHost();
                SealedSessionOpenerOptions options = OptionsWith(new[] { host.Fingerprint });
                using SealedSessionOpener opener = new SealedSessionOpener(HostAddress, new TestDecorator("2"), ActorFingerprint, options, new HttpClient(host));
                options.PinnedHostKeys.Clear();
                options.PinnedHostKeys.Add(new string('a', 64));
                options.MaximumSessionLifetime = TimeSpan.MaxValue;
                options.SessionPath = "https://evil.example/session";
                using SealedSession session = opener.OpenAsync().GetAwaiter().GetResult();
                return new KeptOutcome(session.HostKeyFingerprint == host.Fingerprint, host.SessionRequests);
            })
            .TheTest
            .ShouldPass<KeptOutcome>((because, outcome) =>
            {
                because.ItsTrue("the session opens with the pin it was made with", outcome.SignedByPinnedKey);
                because.ItsTrue($"at the session path it was made with ({outcome.SessionRequests} request)", outcome.SessionRequests == 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseBadSettings()
    {
        When.A<SealedSessionOpenerShould>("refuses a relative host, a host with a password, a malformed actor fingerprint, a malformed pin, an audience with a path, a lifetime or skew out of bounds, and an endpoint path that leaves the host's origin",
            (test) =>
            {
                TestDecorator decorator = new TestDecorator("2");
                List<string> results = new List<string>
                {
                    Construct(() => new SealedSessionOpener(new Uri("/relative", UriKind.Relative), decorator, ActorFingerprint)),
                    Construct(() => new SealedSessionOpener(HostAddress, decorator, ActorFingerprint.ToUpperInvariant())),
                    Construct(() => new SealedSessionOpener(HostAddress, decorator, ActorFingerprint, OptionsWith(new[] { "not-a-fingerprint" }))),
                    Construct(() => new SealedSessionOpener(HostAddress, decorator, ActorFingerprint, new SealedSessionOpenerOptions { Audience = "https://host.example/path" })),
                    Construct(() => new SealedSessionOpener(HostAddress, decorator, ActorFingerprint, new SealedSessionOpenerOptions { MaximumSessionLifetime = TimeSpan.Zero })),
                    Construct(() => new SealedSessionOpener(HostAddress, decorator, ActorFingerprint, new SealedSessionOpenerOptions { MaximumSessionLifetime = TimeSpan.MaxValue })),
                    Construct(() => new SealedSessionOpener(HostAddress, decorator, ActorFingerprint, new SealedSessionOpenerOptions { ClockSkew = TimeSpan.FromSeconds(-1) })),
                    Construct(() => new SealedSessionOpener(HostAddress, decorator, ActorFingerprint, new SealedSessionOpenerOptions { ClockSkew = TimeSpan.FromHours(1) })),
                    Construct(() => new SealedSessionOpener(HostAddress, decorator, ActorFingerprint, new SealedSessionOpenerOptions { ServerKeyPath = "https://evil.example/key" })),
                    Construct(() => new SealedSessionOpener(HostAddress, decorator, ActorFingerprint, new SealedSessionOpenerOptions { SessionPath = "//evil.example/session" })),
                    Construct(() => new SealedSessionOpener(HostAddress, decorator, ActorFingerprint, new SealedSessionOpenerOptions { SessionPath = " " })),
                    Construct(() => new SealedSessionOpener(new Uri("https://user:pass@host.example/"), decorator, ActorFingerprint)),
                };
                using SealedSessionOpener defaulted = new SealedSessionOpener(new Uri("https://bücher.example/x"), decorator, ActorFingerprint);
                return new SettingsOutcome(results, defaulted.Audience);
            })
            .TheTest
            .ShouldPass<SettingsOutcome>((because, outcome) =>
            {
                foreach (string result in outcome.Results)
                {
                    because.ItsTrue($"a bad setting is refused ({result})", result.StartsWith("refused:", StringComparison.Ordinal));
                }

                because.ItsTrue($"the default audience is the host's origin in its xn-- form ({outcome.DefaultAudience})", outcome.DefaultAudience == "https://xn--bcher-kva.example");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private sealed record StallOutcome(string Path, string Thrown, TimeSpan Elapsed);

    private sealed record StallsOutcome(StallOutcome HostKey, StallOutcome Session);

    private static StallOutcome Stall(string path)
    {
        using FakeSessionHost host = new FakeSessionHost();
        host.StalledBodies.Add(path);
        using HttpClient http = new HttpClient(host) { Timeout = TimeSpan.FromMilliseconds(500) };
        using SealedSessionOpener opener = new SealedSessionOpener(HostAddress, new TestDecorator("2"), ActorFingerprint, null, http);
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        string thrown = "none";
        try
        {
            opener.OpenAsync().GetAwaiter().GetResult().Dispose();
        }
        catch (Exception ex)
        {
            thrown = ex.GetType().Name;
        }

        watch.Stop();
        return new StallOutcome(path, thrown, watch.Elapsed);
    }

    private sealed record KeptOutcome(bool SignedByPinnedKey, int SessionRequests);

    private static string RoundTrip(FakeSessionHost host, string[] pins)
    {
        using SealedSessionOpener opener = Opener(host, new TestDecorator("2"), pins);
        using SealedSession session = opener.OpenAsync().GetAwaiter().GetResult();
        SealedChannel hostEnd = host.Channels[session.SessionId];
        SealedFrameOpenResult request = hostEnd.Open(session.Channel.Seal("text/plain", true, Encoding.UTF8.GetBytes("ping")));
        SealedFrameOpenResult answer = session.Channel.Open(hostEnd.Seal("text/plain", true, Encoding.UTF8.GetBytes("pong")));
        return "request:" + (request.Opened ? Encoding.UTF8.GetString(request.Plaintext!) : request.Refusal.ToString())
            + " answer:" + (answer.Opened ? Encoding.UTF8.GetString(answer.Plaintext!) : answer.Refusal.ToString());
    }

    private static Refused Refuse(string name, Action<FakeSessionHost> arrange, string[]? pins = null)
    {
        using FakeSessionHost host = new FakeSessionHost();
        arrange(host);
        string result = Attempt(host, new TestDecorator("2"), pins ?? Array.Empty<string>());
        return new Refused(name, result, host.SessionRequests);
    }

    private static string Attempt(FakeSessionHost host, TestDecorator decorator, string[]? pins = null)
    {
        using SealedSessionOpener opener = Opener(host, decorator, pins ?? Array.Empty<string>());
        try
        {
            opener.OpenAsync().GetAwaiter().GetResult().Dispose();
            return "opened";
        }
        catch (SealedSessionException refused)
        {
            return "refused: " + refused.Message + " (" + refused.StatusCode + ")";
        }
    }

    private static string AttemptWithLifetime(TimeSpan lifetime, SealedSessionOpenerOptions options)
    {
        using FakeSessionHost host = new FakeSessionHost { Lifetime = lifetime };
        using SealedSessionOpener opener = new SealedSessionOpener(HostAddress, new TestDecorator("2"), ActorFingerprint, options, new HttpClient(host));
        try
        {
            opener.OpenAsync().GetAwaiter().GetResult().Dispose();
            return "opened";
        }
        catch (SealedSessionException refused)
        {
            return "refused: " + refused.Message;
        }
    }

    private static string Construct(Func<SealedSessionOpener> make)
    {
        try
        {
            make().Dispose();
            return "made";
        }
        catch (ArgumentException refused)
        {
            return "refused: " + refused.Message;
        }
    }

    private static SealedSessionOpener Opener(FakeSessionHost host, TestDecorator decorator, string[] pins)
    {
        return new SealedSessionOpener(HostAddress, decorator, ActorFingerprint, OptionsWith(pins), new HttpClient(host));
    }

    private static SealedSessionOpenerOptions OptionsWith(string[] pins)
    {
        SealedSessionOpenerOptions options = new SealedSessionOpenerOptions();
        foreach (string pin in pins)
        {
            options.PinnedHostKeys.Add(pin);
        }

        return options;
    }

    /// <summary>Adds a bearer token and a proof-version header; the opener only reads the version.</summary>
    private sealed class TestDecorator : IBamClientRequestDecorator
    {
        private readonly string _version;

        public TestDecorator(string version)
        {
            _version = version;
        }

        public int ResendAsks { get; private set; }

        public Task DecorateAsync(HttpRequestMessage request, byte[] body, CancellationToken cancellationToken = default)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "token");
            request.Headers.Add(CanonicalRequest.ProofVersionHeader, _version);
            return Task.CompletedTask;
        }

        public Task<bool> ShouldResendAsync(HttpRequestMessage sent, HttpResponseMessage response, CancellationToken cancellationToken = default)
        {
            bool resend = response.StatusCode == HttpStatusCode.Unauthorized;
            if (resend)
            {
                ResendAsks++;
            }

            return Task.FromResult(resend);
        }
    }

    /// <summary>A host that publishes its key and opens sessions as the spec says, with knobs to answer wrongly.</summary>
    private sealed class FakeSessionHost : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        private readonly ECDsa _hostKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly ECDsa _otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public FakeSessionHost()
        {
            byte[] spki = _hostKey.ExportSubjectPublicKeyInfo();
            PublishedKey = SealedPublicKey.Encode(spki);
            Fingerprint = Convert.ToHexString(SHA256.HashData(spki)).ToLowerInvariant();
        }

        public string Fingerprint { get; }

        public string PublishedKey { get; set; }

        public string SignedAudience { get; set; } = HostAudience;

        public bool SignWithOtherKey { get; set; }

        /// <summary>How far ahead the expiry it signs is: 30 minutes, the spec's default session lifetime.</summary>
        public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(30);

        public bool EchoClientKey { get; set; }

        /// <summary>A session id the host signs instead of a fresh one, so only the client's own id check can refuse it.</summary>
        public string? SignedSessionId { get; set; }

        public Func<SessionAnswer, SessionAnswer>? Tamper { get; set; }

        public HttpStatusCode SessionStatus { get; set; } = HttpStatusCode.OK;

        public HttpStatusCode ServerKeyStatus { get; set; } = HttpStatusCode.OK;

        public string? RawSessionBody { get; set; }

        /// <summary>Paths whose answer sends its headers and then a body that never arrives.</summary>
        public HashSet<string> StalledBodies { get; } = new HashSet<string>(StringComparer.Ordinal);

        public int UnauthorizedAnswers { get; set; }

        public int SessionRequests { get; private set; }

        public string LastRequestJson { get; private set; } = string.Empty;

        public string LastProofVersion { get; private set; } = string.Empty;

        public string LastClientPublicKey { get; private set; } = string.Empty;

        public Dictionary<string, SealedChannel> Channels { get; } = new Dictionary<string, SealedChannel>(StringComparer.Ordinal);

        /// <summary>Paths whose answer reports another address, as a client that followed a redirect would see it.</summary>
        public Dictionary<string, Uri> AnsweredFrom { get; } = new Dictionary<string, Uri>(StringComparer.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = StalledBodies.Contains(request.RequestUri!.AbsolutePath)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) }
                : await AnswerAsync(request, cancellationToken);
            // What a real handler does; a handler that follows a redirect reports the address it ended at.
            response.RequestMessage = AnsweredFrom.TryGetValue(request.RequestUri!.AbsolutePath, out Uri? elsewhere)
                ? new HttpRequestMessage(request.Method, elsewhere)
                : request;
            return response;
        }

        private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/actor/server-key")
            {
                if (ServerKeyStatus != HttpStatusCode.OK)
                {
                    return Redirect(ServerKeyStatus);
                }

                return JsonAnswer(HttpStatusCode.OK, "{\"current\":{\"publicKey\":\"" + PublishedKey + "\",\"fingerprint\":\"" + Fingerprint + "\"}}");
            }

            if (request.Method == HttpMethod.Post && path == "/actor/session")
            {
                SessionRequests++;
                LastRequestJson = await request.Content!.ReadAsStringAsync(cancellationToken);
                LastProofVersion = request.Headers.TryGetValues(CanonicalRequest.ProofVersionHeader, out IEnumerable<string>? values) ? string.Join(",", values) : string.Empty;
                if (UnauthorizedAnswers > 0)
                {
                    UnauthorizedAnswers--;
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                if (SessionStatus != HttpStatusCode.OK)
                {
                    return (int)SessionStatus is >= 300 and < 400 ? Redirect(SessionStatus) : new HttpResponseMessage(SessionStatus);
                }

                if (RawSessionBody is not null)
                {
                    return JsonAnswer(HttpStatusCode.OK, RawSessionBody);
                }

                return JsonAnswer(HttpStatusCode.OK, JsonSerializer.Serialize(OpenSession(LastRequestJson), Json));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (SealedChannel channel in Channels.Values)
                {
                    channel.Dispose();
                }

                _hostKey.Dispose();
                _otherKey.Dispose();
            }

            base.Dispose(disposing);
        }

        private SessionAnswer OpenSession(string requestJson)
        {
            using JsonDocument document = JsonDocument.Parse(requestJson);
            string clientPublicKey = document.RootElement.GetProperty("clientPublicKey").GetString()!;
            LastClientPublicKey = clientPublicKey;
            SealedPublicKey.TryDecode(clientPublicKey, out byte[] clientSpki);
            using EphemeralEcdh serverKey = EphemeralEcdh.Generate();
            string serverPublicKey = EchoClientKey ? clientPublicKey : SealedPublicKey.Encode(serverKey.PublicKeySpki);
            string sessionId = SignedSessionId ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            long expires = DateTimeOffset.UtcNow.Add(Lifetime).ToUnixTimeSeconds();
            byte[] transcript;
            try
            {
                transcript = SealedSessionTranscript.Build(SignedAudience, ActorFingerprint, sessionId, clientPublicKey, serverPublicKey, expires);
            }
            catch (ArgumentException)
            {
                // A field the transcript can't carry (a line break): the host signs something else, as a broken host might.
                transcript = RandomNumberGenerator.GetBytes(32);
            }

            byte[] signature = (SignWithOtherKey ? _otherKey : _hostKey).SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            EcdhAgreementResult agreed = serverKey.Agree(clientSpki);
            using (EcdhAgreement agreement = agreed.Agreement!)
            {
                Channels[sessionId] = new SealedChannel(sessionId, SealedFrameKeys.Derive(agreement, transcript), SealedChannelRole.Server);
            }

            SessionAnswer answer = new SessionAnswer(sessionId, serverPublicKey, expires, Base64UrlEncoder.Default.Encode(signature));
            return Tamper is null ? answer : Tamper(answer);
        }

        private static HttpResponseMessage Redirect(HttpStatusCode status)
        {
            HttpResponseMessage response = new HttpResponseMessage(status);
            response.Headers.Location = new Uri("https://evil.example/collect");
            return response;
        }

        private static HttpResponseMessage JsonAnswer(HttpStatusCode status, string json)
        {
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed record LifetimeOutcome(string LongerThanDefault, string PastDefaultLimit, string PastTightLimit);

    private sealed record SessionAnswer(string? SessionId, string? ServerPublicKey, long? Expires, string? Signature);

    private sealed record Refused(string Case, string Result, int SessionRequests);

    private sealed record OpenOutcome(string Unpinned, string Pinned, string RequestJson, string ProofVersion, bool FreshKeyEachTime);

    private sealed record RefusalOutcome(List<Refused> Refused);

    private sealed record ResendOutcome(string VersionOne, int VersionOneRequests, string Once, int OnceRequests, int OnceResendAsks, string Twice, int TwiceRequests);

    private sealed record SettingsOutcome(List<string> Results, string DefaultAudience);
}
