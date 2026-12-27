using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Bam.Data.Objects;
using Bam.Encryption;
using Bam.Protocol.Client;
using Bam.Server;
using Bam.Test;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Bam.Protocol.AspNetCore.Tests;

/// <summary>
/// A <see cref="BamClient"/> doesn't resend a call's body to, or accept a reply from, an address it wasn't sent to
/// (bam.protocol#136). Real Kestrel hosts: one answers with a redirect, another counts what reaches it.
/// </summary>
[UnitTestMenu("BamClient redirect Should", Selector = "bcrs")]
public class BamClientRedirectShould
{
    private const string RedirectBody = "redirect-body-marker";

    private const string OtherHostReply = "\"from the other host\"";

    private static readonly string[] TokenAndProofHeaders =
    {
        "Authorization", "X-Bam-Body-Signature", CanonicalRequest.TimestampHeader, CanonicalRequest.NonceHeader,
    };

    [UnitTest]
    public void RefuseARedirectToAnotherHost()
    {
        When.A<RedirectingClient>("refuses a 307 or 308 naming another host, decorated or not, and the other host hears nothing", (scenario) =>
            {
                Collector other = new Collector();
                WebApplication otherHost = Host(app => app.Run(other.Collect));
                try
                {
                    string otherOrigin = otherHost.Urls.First();
                    List<RedirectAttempt> attempts = new List<RedirectAttempt>();
                    foreach (bool decorated in new[] { false, true })
                    {
                        foreach (int status in new[] { 307, 308 })
                        {
                            WebApplication redirecting = Host(app =>
                            {
                                MapToken(app);
                                app.MapPost("/invoke", (HttpContext context) => Redirect(context, status, otherOrigin + "/invoke?k=secret"));
                            });
                            try
                            {
                                attempts.Add(Invoke(new Uri(redirecting.Urls.First()), decorated, status));
                            }
                            finally
                            {
                                Stop(redirecting);
                            }
                        }
                    }

                    return new AnotherHostOutcome(attempts, otherOrigin, other.Requests, other.BodyBytes, other.CarriedHeaders);
                }
                finally
                {
                    Stop(otherHost);
                }
            })
            .TheTest
            .ShouldPass<AnotherHostOutcome>((because, outcome) =>
            {
                because.ItsTrue($"four calls were made ({outcome.Attempts.Count})", outcome.Attempts.Count == 4);
                foreach (RedirectAttempt attempt in outcome.Attempts)
                {
                    string label = $"{(attempt.Decorated ? "decorated" : "undecorated")} {attempt.Sent}";
                    because.ItsTrue($"the {label} call is refused with its status ({attempt.Status})", attempt.Status == attempt.Sent);
                    because.ItsTrue($"the {label} call does not return the other host's reply ({attempt.Returned})", attempt.Returned is null);
                    because.ItsTrue($"the {label} refusal names the other host's origin ({attempt.Message})", attempt.Message.Contains($"'{outcome.OtherOrigin}'"));
                    because.ItsTrue($"the {label} refusal names no path or query ({attempt.Message})", !attempt.Message.Contains("/invoke") && !attempt.Message.Contains("secret"));
                    because.ItsTrue($"the {label} refusal carries no body ({attempt.Message})", !attempt.Message.Contains(RedirectBody));
                }

                because.ItsTrue($"no request reached the other host ({outcome.Requests})", outcome.Requests == 0);
                because.ItsTrue($"no body reached the other host ({outcome.BodyBytes})", outcome.BodyBytes == 0);
                because.ItsTrue($"no token or proof header reached the other host ({outcome.CarriedHeaders})", outcome.CarriedHeaders == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseARedirectOnTheSameHost()
    {
        When.A<RedirectingClient>("refuses a 307 naming a path on the same host, decorated or not", (scenario) =>
            {
                Collector elsewhere = new Collector();
                WebApplication host = Host(app =>
                {
                    MapToken(app);
                    app.MapPost("/invoke", (HttpContext context) => Redirect(context, 307, "/elsewhere"));
                    app.MapPost("/elsewhere", elsewhere.Collect);
                });
                try
                {
                    Uri address = new Uri(host.Urls.First());
                    List<RedirectAttempt> attempts = new List<RedirectAttempt>
                    {
                        Invoke(address, false, 307),
                        Invoke(address, true, 307),
                    };
                    return new SameHostOutcome(attempts, elsewhere.Requests);
                }
                finally
                {
                    Stop(host);
                }
            })
            .TheTest
            .ShouldPass<SameHostOutcome>((because, outcome) =>
            {
                foreach (RedirectAttempt attempt in outcome.Attempts)
                {
                    string label = attempt.Decorated ? "decorated" : "undecorated";
                    because.ItsTrue($"the {label} call is refused with 307 ({attempt.Status})", attempt.Status == 307);
                    because.ItsTrue($"the {label} refusal says a path on the host ({attempt.Message})", attempt.Message.Contains("a path on the host"));
                    because.ItsTrue($"the {label} refusal carries no body ({attempt.Message})", !attempt.Message.Contains(RedirectBody));
                }

                because.ItsTrue($"the redirect target was never called ({outcome.ElsewhereRequests})", outcome.ElsewhereRequests == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseARedirectOnAnyCall()
    {
        When.A<RedirectingClient>("refuses a redirect on a plain request and on starting a session, names a scheme-relative location's host, and leaves a 304 alone", (scenario) =>
            {
                Collector other = new Collector();
                WebApplication otherHost = Host(app => app.Run(other.Collect));
                try
                {
                    string otherOrigin = otherHost.Urls.First();
                    WebApplication host = Host(app =>
                    {
                        app.MapGet("/status", (HttpContext context) => Redirect(context, 302, otherOrigin + "/status"));
                        app.MapGet("/scheme-relative", (HttpContext context) => Redirect(context, 302, "//other.test/p?k=secret"));
                        app.MapGet("/not-modified", (HttpContext context) =>
                        {
                            context.Response.StatusCode = 304;
                            return Task.CompletedTask;
                        });
                        app.MapPost(BamSessionPaths.Create, (HttpContext context) => Redirect(context, 308, otherOrigin + BamSessionPaths.Create));
                    });
                    try
                    {
                        Uri address = new Uri(host.Urls.First());
                        BamClient client = new BamClient(new JsonObjectDataEncoder(), new HostBinding(address.Host, address.Port));
                        IBamClientResponse response = client.ReceiveResponseAsync(client.CreateHttpRequest("/status")).GetAwaiter().GetResult();
                        IBamClientResponse schemeRelative = client.ReceiveResponseAsync(client.CreateHttpRequest("/scheme-relative")).GetAwaiter().GetResult();
                        IBamClientResponse notModified = client.ReceiveResponseAsync(client.CreateHttpRequest("/not-modified")).GetAwaiter().GetResult();
                        string sessionRefusal = string.Empty;
                        try
                        {
                            client.EstablishSessionAsync().GetAwaiter().GetResult();
                        }
                        catch (BamProtocolException refused)
                        {
                            sessionRefusal = refused.Message;
                        }

                        return new AnyCallOutcome(response.StatusCode, response.Content, sessionRefusal, otherOrigin, other.Requests, schemeRelative.Content, notModified.StatusCode, notModified.Content);
                    }
                    finally
                    {
                        Stop(host);
                    }
                }
                finally
                {
                    Stop(otherHost);
                }
            })
            .TheTest
            .ShouldPass<AnyCallOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the request's answer keeps the 302 ({outcome.Status})", outcome.Status == 302);
                because.ItsTrue($"its content is the refusal naming the other origin ({outcome.Content})", outcome.Content.Contains($"'{outcome.OtherOrigin}'") && outcome.Content.Contains("302"));
                because.ItsTrue($"its content carries no body ({outcome.Content})", !outcome.Content.Contains(RedirectBody));
                because.ItsTrue($"starting a session is refused with the 308 ({outcome.SessionRefusal})", outcome.SessionRefusal.Contains("308") && outcome.SessionRefusal.Contains($"'{outcome.OtherOrigin}'"));
                because.ItsTrue($"no request reached the other host ({outcome.Requests})", outcome.Requests == 0);
                because.ItsTrue($"a scheme-relative location is named by its host ({outcome.SchemeRelativeContent})", outcome.SchemeRelativeContent.Contains("'http://other.test'") && !outcome.SchemeRelativeContent.Contains("secret"));
                because.ItsTrue($"a 304 keeps its status ({outcome.NotModifiedStatus})", outcome.NotModifiedStatus == 304);
                because.ItsTrue($"a 304 is not described as a redirect ({outcome.NotModifiedContent})", !outcome.NotModifiedContent.Contains("redirects"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseARedirectAfterAResend()
    {
        When.A<RedirectingClient>("refuses a 307 to another host on the resend after a 401", (scenario) =>
            {
                Collector other = new Collector();
                WebApplication otherHost = Host(app => app.Run(other.Collect));
                try
                {
                    string otherOrigin = otherHost.Urls.First();
                    int invoked = 0;
                    WebApplication host = Host(app =>
                    {
                        MapToken(app);
                        app.MapPost("/invoke", (HttpContext context) =>
                        {
                            if (Interlocked.Increment(ref invoked) == 1)
                            {
                                context.Response.StatusCode = 401;
                                return Task.CompletedTask;
                            }

                            return Redirect(context, 307, otherOrigin + "/invoke");
                        });
                    });
                    try
                    {
                        RedirectAttempt attempt = Invoke(new Uri(host.Urls.First()), true, 307);
                        return new ResendOutcome(attempt, otherOrigin, Volatile.Read(ref invoked), other.Requests, other.BodyBytes);
                    }
                    finally
                    {
                        Stop(host);
                    }
                }
                finally
                {
                    Stop(otherHost);
                }
            })
            .TheTest
            .ShouldPass<ResendOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the call was sent, refused with 401 and resent ({outcome.Invoked})", outcome.Invoked == 2);
                because.ItsTrue($"the resend's 307 is refused ({outcome.Attempt.Status})", outcome.Attempt.Status == 307);
                because.ItsTrue($"the refusal names the other host's origin ({outcome.Attempt.Message})", outcome.Attempt.Message.Contains($"'{outcome.OtherOrigin}'"));
                because.ItsTrue($"the refusal carries no body ({outcome.Attempt.Message})", !outcome.Attempt.Message.Contains(RedirectBody));
                because.ItsTrue($"no request reached the other host ({outcome.Requests})", outcome.Requests == 0);
                because.ItsTrue($"no body reached the other host ({outcome.BodyBytes})", outcome.BodyBytes == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void StartASessionOverHttps()
    {
        When.A<RedirectingClient>("starts a session over HTTPS when the binding says Ssl", (scenario) =>
            {
                using X509Certificate2 certificate = LoopbackCertificate();
                int sessions = 0;
                int secure = 0;
                string serverKey = new EccPublicPrivateKeyPair().GetEccPublicKey().Pem;
                WebApplication host = Host(
                    app => app.MapPost(BamSessionPaths.Create, (HttpContext context) =>
                    {
                        Interlocked.Increment(ref sessions);
                        if (context.Request.IsHttps)
                        {
                            Interlocked.Increment(ref secure);
                        }

                        string answer = System.Text.Json.JsonSerializer.Serialize(new SessionAnswer("session-1", "nonce-1", serverKey));
                        return Results.Text(answer, "application/json");
                    }),
                    certificate);
                try
                {
                    Uri address = new Uri(host.Urls.First());
                    using HttpClient trusting = new HttpClient(new HttpClientHandler
                    {
                        AllowAutoRedirect = false,
                        // Trusts the test's own certificate only.
                        ServerCertificateCustomValidationCallback = (message, presented, chain, errors) => presented is not null && presented.Thumbprint == certificate.Thumbprint,
                    });
                    BamClient client = new BamClient(new JsonObjectDataEncoder(), new HostBinding(address.Host, address.Port) { Ssl = true }) { HttpClient = trusting };
                    client.EstablishSessionAsync().GetAwaiter().GetResult();
                    BamServiceClient serviceClient = new BamServiceClient(new JsonObjectDataEncoder()) { HttpClient = trusting };
                    StartSessionResponse started = serviceClient.StartSession(address.Host, address.Port, true);
                    return new HttpsSessionOutcome(address.Scheme, client.SessionState?.SessionId, started.SessionId, Volatile.Read(ref sessions), Volatile.Read(ref secure));
                }
                finally
                {
                    Stop(host);
                }
            })
            .TheTest
            .ShouldPass<HttpsSessionOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the host listens on https ({outcome.Scheme})", outcome.Scheme == "https");
                because.ItsTrue($"EstablishSessionAsync started a session ({outcome.ClientSessionId})", outcome.ClientSessionId == "session-1");
                because.ItsTrue($"StartSession with ssl started a session ({outcome.ServiceSessionId})", outcome.ServiceSessionId == "session-1");
                because.ItsTrue($"both session starts arrived over HTTPS ({outcome.Secure} of {outcome.Sessions})", outcome.Sessions == 2 && outcome.Secure == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AnswerA200AsBefore()
    {
        When.A<RedirectingClient>("returns a 200's reply unchanged", (scenario) =>
            {
                WebApplication host = Host(app => app.MapPost("/invoke", () => Results.Text("\"pong\"", "application/json")));
                try
                {
                    Uri address = new Uri(host.Urls.First());
                    BamClient<TestInvocationService> client = new BamClient<TestInvocationService>(new HostBinding(address.Host, address.Port));
                    return client.InvokeAsync<string>("Echo", "ping").GetAwaiter().GetResult();
                }
                finally
                {
                    Stop(host);
                }
            })
            .TheTest
            .ShouldPass<string>((because, reply) =>
            {
                because.ItsTrue($"the reply is the host's ({reply})", reply == "pong");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void UseACallerSuppliedClientAsGiven()
    {
        When.A<RedirectingClient>("sends through the HttpClient a caller set, unchanged", (scenario) =>
            {
                WebApplication host = Host(app => app.MapPost("/invoke", () => Results.Text("\"pong\"", "application/json")));
                try
                {
                    Uri address = new Uri(host.Urls.First());
                    CountingHandler counting = new CountingHandler(new HttpClientHandler());
                    using HttpClient given = new HttpClient(counting);
                    BamClient<TestInvocationService> client = new BamClient<TestInvocationService>(new HostBinding(address.Host, address.Port)) { HttpClient = given };
                    string reply = client.InvokeAsync<string>("Echo", "ping").GetAwaiter().GetResult();
                    return new CallerClientOutcome(reply, counting.Sent, ReferenceEquals(client.HttpClient, given));
                }
                finally
                {
                    Stop(host);
                }
            })
            .TheTest
            .ShouldPass<CallerClientOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the reply is the host's ({outcome.Reply})", outcome.Reply == "pong");
                because.ItsTrue($"the call went through the given client's handler ({outcome.Sent})", outcome.Sent == 1);
                because.ItsTrue("the client keeps the given HttpClient", outcome.SameClient);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static RedirectAttempt Invoke(Uri address, bool decorated, int sent)
    {
        ActorAuthRequestDecorator? decorator = decorated
            ? new ActorAuthRequestDecorator(
                new PrivateKeyProvider(new EccKeyPair().PrivateKey.Value),
                "alice",
                address,
                new ActorAuthRequestDecoratorOptions { Audience = "https://host.test" })
            : null;
        try
        {
            BamClient<TestInvocationService> client = new BamClient<TestInvocationService>(new HostBinding(address.Host, address.Port)) { RequestDecorator = decorator };
            try
            {
                string returned = client.InvokeAsync<string>("Echo", "ping").GetAwaiter().GetResult();
                return new RedirectAttempt(decorated, sent, 200, returned, string.Empty);
            }
            catch (BamInvocationException refused)
            {
                return new RedirectAttempt(decorated, sent, refused.StatusCode, null, refused.Message);
            }
        }
        finally
        {
            decorator?.Dispose();
        }
    }

    private static void MapToken(WebApplication app)
    {
        app.MapPost("/actor/token", () => Results.Text("{\"token\":\"t\",\"expiresUtc\":\"2999-01-01T00:00:00Z\"}", "application/json"));
    }

    private static Task Redirect(HttpContext context, int status, string location)
    {
        context.Response.StatusCode = status;
        context.Response.Headers.Location = location;
        return context.Response.WriteAsync(RedirectBody);
    }

    private static WebApplication Host(Action<WebApplication> map, X509Certificate2? certificate = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        if (certificate is null)
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
        }
        else
        {
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        }

        WebApplication app = builder.Build();
        map(app);
        app.StartAsync().GetAwaiter().GetResult();
        return app;
    }

    private static X509Certificate2 LoopbackCertificate()
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        // Re-loaded from PFX so the key is usable by the TLS stack on every platform.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
    }

    private static void Stop(WebApplication app)
    {
        app.StopAsync().GetAwaiter().GetResult();
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Names the thing under test in the test output.</summary>
    public sealed class RedirectingClient
    {
    }

    /// <summary>Counts what reaches a host: requests, body bytes and token or proof headers.</summary>
    private sealed class Collector
    {
        private int _requests;
        private long _bodyBytes;
        private int _carriedHeaders;

        public int Requests => Volatile.Read(ref _requests);

        public long BodyBytes => Interlocked.Read(ref _bodyBytes);

        public int CarriedHeaders => Volatile.Read(ref _carriedHeaders);

        public async Task Collect(HttpContext context)
        {
            Interlocked.Increment(ref _requests);
            foreach (string name in TokenAndProofHeaders)
            {
                if (context.Request.Headers.ContainsKey(name))
                {
                    Interlocked.Increment(ref _carriedHeaders);
                }
            }

            using MemoryStream body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body);
            Interlocked.Add(ref _bodyBytes, body.Length);
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(OtherHostReply);
        }
    }

    /// <summary>Counts the requests a caller's own handler sends.</summary>
    private sealed class CountingHandler : DelegatingHandler
    {
        private int _sent;

        public CountingHandler(HttpMessageHandler inner) : base(inner)
        {
        }

        public int Sent => Volatile.Read(ref _sent);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sent);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed record RedirectAttempt(bool Decorated, int Sent, int Status, string? Returned, string Message);

    private sealed record AnotherHostOutcome(IReadOnlyList<RedirectAttempt> Attempts, string OtherOrigin, int Requests, long BodyBytes, int CarriedHeaders);

    private sealed record SameHostOutcome(IReadOnlyList<RedirectAttempt> Attempts, int ElsewhereRequests);

    private sealed record AnyCallOutcome(int Status, string Content, string SessionRefusal, string OtherOrigin, int Requests, string SchemeRelativeContent, int NotModifiedStatus, string NotModifiedContent);

    private sealed record ResendOutcome(RedirectAttempt Attempt, string OtherOrigin, int Invoked, int Requests, long BodyBytes);

    private sealed record HttpsSessionOutcome(string Scheme, string? ClientSessionId, string? ServiceSessionId, int Sessions, int Secure);

    private sealed record SessionAnswer(string SessionId, string Nonce, string ServerPublicKey);

    private sealed record CallerClientOutcome(string Reply, int Sent, bool SameClient);
}
