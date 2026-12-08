using System.Text;
using Bam.Encryption;
using Bam.Protocol.Data;
using Bam.Protocol.Profile;
using Bam.Protocol.Server;
using Bam.Test;
using Bam.UserAccounts;
using Bam.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bam.Protocol.AspNetCore.Tests;

/// <summary>
/// The body limit through real endpoints and through the request-proof evaluator on its own (bam.protocol#175 review).
/// </summary>
public partial class ActorBodyLimitShould
{
    private const string Audience = "https://host.test";

    private static readonly DateTimeOffset ProofTime = new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public void AnswerAnOversizedBodyToATypedMinimalApiEndpointWith413()
    {
        When.A<ActorAuthenticationOptions>("gets an anonymous request with a 64 KiB JSON body and no Content-Length, for an endpoint that binds a typed body",
            () => Bounded,
            options =>
            {
                ServiceProvider services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
                RequestDelegate endpoint = RequestDelegateFactory.Create((NamedPayload payload) => Results.Text("bound " + payload.Name), new RequestDelegateFactoryOptions { ServiceProvider = services }).RequestDelegate;
                CountingStream source = new CountingStream(Encoding.UTF8.GetBytes("{\"Name\":\"" + new string('a', 64 * 1024) + "\"}"));
                DefaultHttpContext context = Requests.WithEndpoint(new AnonymousAccessAttribute());
                context.RequestServices = services;
                context.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
                context.Request.Method = "POST";
                context.Request.ContentType = "application/json";
                context.Request.Body = source;
                context.Response.Body = new MemoryStream();
                ActorAuthenticationMiddleware middleware = new ActorAuthenticationMiddleware(endpoint, options);
                middleware.InvokeAsync(context, Verifier(out _), new AnonymousActorProvider(), Everyone).GetAwaiter().GetResult();
                context.Response.Body.Position = 0;
                return new BodyOutcome(true, context.Response.StatusCode, source.BytesRead, new StreamReader(context.Response.Body).ReadToEnd());
            })
            .TheTest
            .ShouldPass<BodyOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the binder's 400 became 413 ({outcome.StatusCode})", outcome.StatusCode == StatusCodes.Status413PayloadTooLarge);
                because.ItsTrue($"with the fixed body ({outcome.ResponseBody})", outcome.ResponseBody == ActorAuthenticationMiddleware.BodyTooLargeMessage);
                because.ItsTrue($"at most one byte past the limit was taken ({outcome.SourceBytesRead} of {Limit})", outcome.SourceBytesRead <= Limit + 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ApplyTheRegisteredLimitOnARealHost()
    {
        When.A<ActorAuthenticationOptions>("is registered with a 16 KiB limit through AddActorAuthentication and UseActorAuthentication, and /actor/token gets an oversized body declared, an oversized body chunked, and a small one",
            () => new ActorAuthenticationOptions { Enabled = true, OpenEnrollment = true, ClientTokenAudience = Audience, MaxRequestBodyBytes = Limit },
            options => HostAsync(options, async client =>
            {
                HostAnswer declared = await PostAsync(client, new byte[Limit + 1], chunked: false);
                HostAnswer chunked = await PostAsync(client, new byte[64 * 1024], chunked: true);
                HostAnswer small = await PostAsync(client, Encoding.UTF8.GetBytes("{\"ClientToken\":\"not-a-token\"}"), chunked: false);
                return new HostOutcome(declared, chunked, small);
            }).GetAwaiter().GetResult())
            .TheTest
            .ShouldPass<HostOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a declared length of limit + 1 gets 413 ({outcome.Declared})", outcome.Declared.Status == 413 && outcome.Declared.Body == ActorAuthenticationMiddleware.BodyTooLargeMessage);
                because.ItsTrue($"a chunked body over the limit gets 413 ({outcome.Chunked})", outcome.Chunked.Status == 413 && outcome.Chunked.Body == ActorAuthenticationMiddleware.BodyTooLargeMessage);
                because.ItsTrue($"a small body is not refused for size ({outcome.Small})", outcome.Small.Status != 413);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void BoundTheProofDigestWithoutTheMiddleware()
    {
        EccKeyPair pair = TestKeys.NewEcc();

        When.A<RequestProofEvaluator>("evaluates signed requests with no middleware in front: at the limit, over it unsized, over it declared, over it already buffered, and over it buffered upstream with no limit",
            () => Evaluators.Create(new FixedClock(ProofTime), Bounded),
            evaluator =>
            {
                byte[] atLimit = Enumerable.Range(0, (int)Limit).Select(i => (byte)(i % 251)).ToArray();
                DefaultHttpContext fits = Signed(pair, atLimit);
                CountingStream fitsSource = new CountingStream(atLimit);
                fits.Request.Body = fitsSource;
                fits.Request.ContentLength = null;
                RequestProofResult fitsResult = evaluator.EvaluateAsync(fits.Request, pair.PublicPem).GetAwaiter().GetResult();
                bool rereads = ReadAllAsync(fits.Request.Body).GetAwaiter().GetResult().SequenceEqual(atLimit);

                byte[] over = new byte[64 * 1024];
                DefaultHttpContext unsized = Signed(pair, over);
                CountingStream unsizedSource = new CountingStream(over);
                unsized.Request.Body = unsizedSource;
                unsized.Request.ContentLength = null;
                RequestProofResult unsizedResult = evaluator.EvaluateAsync(unsized.Request, pair.PublicPem).GetAwaiter().GetResult();

                DefaultHttpContext declared = Signed(pair, over);
                CountingStream declaredSource = new CountingStream(over);
                declared.Request.Body = declaredSource;
                declared.Request.ContentLength = over.Length;
                RequestProofResult declaredResult = evaluator.EvaluateAsync(declared.Request, pair.PublicPem).GetAwaiter().GetResult();

                DefaultHttpContext buffered = Signed(pair, over);
                buffered.Request.ContentLength = null;
                RequestProofResult bufferedResult = evaluator.EvaluateAsync(buffered.Request, pair.PublicPem).GetAwaiter().GetResult();

                // Buffered upstream with a plain EnableBuffering() and nothing read yet: its Length is 0, so only the
                // bounded read can stop it.
                DefaultHttpContext upstream = Signed(pair, over);
                CountingStream upstreamSource = new CountingStream(over);
                upstream.Request.Body = upstreamSource;
                upstream.Request.ContentLength = null;
                upstream.Request.EnableBuffering();
                RequestProofResult upstreamResult = evaluator.EvaluateAsync(upstream.Request, pair.PublicPem).GetAwaiter().GetResult();

                return new EvaluatorOutcome(fitsResult.Success, rereads, unsizedResult.Success, unsizedResult.Reason, unsizedSource.BytesRead, declaredResult.Success, declaredSource.BytesRead, bufferedResult.Success, upstreamResult.Success, upstreamResult.Reason, upstreamSource.BytesRead,
                    new[] { unsizedResult.Failure, declaredResult.Failure, bufferedResult.Failure, upstreamResult.Failure });
            })
            .TheTest
            .ShouldPass<EvaluatorOutcome>((because, outcome) =>
            {
                because.ItsTrue("a body at the limit verifies", outcome.FitsVerifies);
                because.ItsTrue("it can be read again after the digest", outcome.FitsRereads);
                because.ItsTrue($"an unsized body over the limit fails the proof ({outcome.UnsizedReason})", !outcome.UnsizedVerifies && (outcome.UnsizedReason ?? string.Empty).Contains("larger than", StringComparison.Ordinal));
                because.ItsTrue($"after at most one byte past the limit ({outcome.UnsizedBytesRead} of {Limit})", outcome.UnsizedBytesRead <= Limit + 1);
                because.ItsTrue("a declared length over the limit fails the proof", !outcome.DeclaredVerifies);
                because.ItsTrue($"without reading the body ({outcome.DeclaredBytesRead})", outcome.DeclaredBytesRead == 0);
                because.ItsTrue("an already-buffered body over the limit fails the proof", !outcome.BufferedVerifies);
                because.ItsTrue($"a body buffered upstream with no limit, nothing read yet, fails the proof ({outcome.UpstreamReason})", !outcome.UpstreamVerifies && (outcome.UpstreamReason ?? string.Empty).Contains("larger than", StringComparison.Ordinal));
                because.ItsTrue($"after at most one byte past the limit ({outcome.UpstreamBytesRead} of {Limit})", outcome.UpstreamBytesRead <= Limit + 1);
                because.ItsTrue($"every over-limit failure is BodyTooLarge, not Invalid ({string.Join(", ", outcome.OverLimitFailures)})", outcome.OverLimitFailures.All(failure => failure == RequestProofFailure.BodyTooLarge));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AnswerAnOversizedSignedBodyOnAProofRouteWith413()
    {
        // bam.protocol#176 (bam.sites#67, bamgateway#120): with no declared length, the proof filter meets the size first.
        // It used to answer 401, which started the response, so the middleware could no longer turn it into 413.
        EccKeyPair pair = TestKeys.NewEcc();
        FakeKeySetResolver resolver = new FakeKeySetResolver().Add(TestKeys.KeySet("alice", pair));
        string token = TestKeys.ClientToken(pair, "alice");
        IActorTokenVerifier verifier = new SignedActorTokenVerifier(resolver, new ActorAuthenticationOptions());

        When.A<RequestProofEndpointFilter>("runs behind the middleware on a proof-gated route, for a signed chunked body over the limit and one at the limit",
            () => new RequestProofEndpointFilter(Evaluators.Create(new FixedClock(ProofTime), Bounded), Bounded),
            filter =>
            {
                byte[] over = new byte[64 * 1024];
                byte[] atLimit = Enumerable.Range(0, (int)Limit).Select(i => (byte)(i % 251)).ToArray();
                PipelineAnswer oversized = ThroughPipelineAsync(filter, verifier, token, pair, over).GetAwaiter().GetResult();
                PipelineAnswer fits = ThroughPipelineAsync(filter, verifier, token, pair, atLimit).GetAwaiter().GetResult();
                RequestProofResult tooLarge = RequestProofResult.Failed("too large", RequestProofFailure.BodyTooLarge);
                return new ProofRouteOutcome(oversized, fits, RequestProofRefusal.StatusCodeOf(tooLarge), tooLarge.IsRetryable);
            })
            .TheTest
            .ShouldPass<ProofRouteOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a signed chunked body over the limit gets 413 ({outcome.Oversized})", outcome.Oversized.Status == StatusCodes.Status413PayloadTooLarge);
                because.ItsTrue($"with the middleware's fixed body ({outcome.Oversized.Body})", outcome.Oversized.Body == ActorAuthenticationMiddleware.BodyTooLargeMessage);
                because.ItsTrue("without reaching the handler", !outcome.Oversized.Handled);
                because.ItsTrue($"a signed body at the limit still reaches the handler ({outcome.Fits})", outcome.Fits.Handled && outcome.Fits.Status == StatusCodes.Status200OK);
                because.ItsTrue($"BodyTooLarge maps to 413 ({outcome.MappedStatus})", outcome.MappedStatus == StatusCodes.Status413PayloadTooLarge);
                because.ItsTrue("and is not retryable: the client must send less, not sign again", !outcome.Retryable);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    /// <summary>
    /// Runs the middleware with the proof filter behind it, the way <c>RequireActorAccess</c> wires them, and writes the
    /// filter's refusal the way the endpoint would.
    /// </summary>
    private static async Task<PipelineAnswer> ThroughPipelineAsync(RequestProofEndpointFilter filter, IActorTokenVerifier verifier, string token, EccKeyPair pair, byte[] body)
    {
        DefaultHttpContext context = Signed(pair, body);
        context.RequestServices = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        context.Request.Headers[Headers.Authorization] = "Bearer " + token;
        context.Request.Body = new CountingStream(body);
        context.Request.ContentLength = null;
        context.Response.Body = new MemoryStream();
        bool handled = false;
        ActorAuthenticationMiddleware middleware = new ActorAuthenticationMiddleware(async http =>
        {
            object? result = await filter.InvokeAsync(new DefaultEndpointFilterInvocationContext(http), _ =>
            {
                handled = true;
                return ValueTask.FromResult<object?>(Results.Ok());
            });
            if (result is IResult answer)
            {
                await answer.ExecuteAsync(http);
            }
        }, Bounded);
        await middleware.InvokeAsync(context, verifier, new AnonymousActorProvider(), Everyone);
        context.Response.Body.Position = 0;
        string responseBody = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return new PipelineAnswer(context.Response.StatusCode, responseBody, handled);
    }

    private static DefaultHttpContext Signed(EccKeyPair pair, byte[] body)
    {
        return Requests.WithEndpoint().At("POST", "/actor-api/hello").WithBodyBytes(body).Proved(pair, ProofTime);
    }

    private static async Task<HostAnswer> PostAsync(HttpClient client, byte[] body, bool chunked)
    {
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, "/actor/token") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        if (chunked)
        {
            request.Headers.TransferEncodingChunked = true;
        }

        using HttpResponseMessage response = await client.SendAsync(request);
        return new HostAnswer((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<T> HostAsync<T>(ActorAuthenticationOptions options, Func<HttpClient, Task<T>> calls)
    {
        InMemoryNamedKeyStorage storage = new InMemoryNamedKeyStorage();
        storage.SaveNamedKey(options.ServerKeyName, TestKeys.PairPem(TestKeys.NewEcc()));

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IPublicKeySetResolver>(new FakeKeySetResolver());
        builder.Services.AddSingleton<IPublicKeySetRegistrar>(new FakeKeySetRegistrar());
        builder.Services.AddSingleton<IAccountConfirmation>(new FakeAccountConfirmation(Array.Empty<byte>()));
        builder.Services.AddSingleton<INamedKeyStorage>(storage);
        builder.Services.AddActorAuthentication(options);
        WebApplication app = builder.Build();
        app.UseRouting();
        app.UseActorAuthentication();
        app.MapActorToken();
        await app.StartAsync();
        try
        {
            using HttpClient client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            return await calls(client);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    /// <summary>Tells the binder the request has a body, as a server does for a chunked request.</summary>
    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    /// <summary>A typed body for the minimal-API binding test.</summary>
    public sealed record NamedPayload(string Name);

    private sealed record HostAnswer(int Status, string Body);

    private sealed record HostOutcome(HostAnswer Declared, HostAnswer Chunked, HostAnswer Small);

    private sealed record EvaluatorOutcome(bool FitsVerifies, bool FitsRereads, bool UnsizedVerifies, string? UnsizedReason, long UnsizedBytesRead, bool DeclaredVerifies, long DeclaredBytesRead, bool BufferedVerifies, bool UpstreamVerifies, string? UpstreamReason, long UpstreamBytesRead, RequestProofFailure[] OverLimitFailures);

    private sealed record PipelineAnswer(int Status, string Body, bool Handled);

    private sealed record ProofRouteOutcome(PipelineAnswer Oversized, PipelineAnswer Fits, int MappedStatus, bool Retryable);
}
