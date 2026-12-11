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
/// <see cref="RequestBodyLimit.BoundAsync"/> on a real Kestrel host that caps bodies per path (bam.protocol#216), once
/// with no actor authentication behind it and once ahead of it.
/// </summary>
public partial class ActorBodyLimitShould
{
    private const int EchoCap = 16 * 1024;

    private const int RegisterCap = 4 * 1024;

    [UnitTest]
    public void BoundEachPathAtItsOwnCapWithNoActorAuthenticationBehindIt()
    {
        // Actor authentication is off (Enabled defaults to false), so the 413s here are BoundAsync's own: this pins its
        // run-then-413 path, the one a host using the helper instead of actor auth relies on.
        BoundEachPath("with no actor authentication behind it", new ActorAuthenticationOptions { MaxRequestBodyBytes = 64 * 1024 });
    }

    [UnitTest]
    public void BoundEachPathAtItsOwnCapAheadOfActorAuthentication()
    {
        // Actor authentication runs after the helper with a larger 64 KiB cap: it keeps the helper's lower server limit
        // and the smaller cap wins (web's repro on the token route).
        BoundEachPath("ahead of actor authentication with a 64 KiB cap",
            new ActorAuthenticationOptions { Enabled = true, OpenEnrollment = true, ClientTokenAudience = Audience, MaxRequestBodyBytes = 64 * 1024 });
    }

    private static void BoundEachPath(string host, ActorAuthenticationOptions options)
    {
        When.A<ActorAuthenticationOptions>($"posts chunked and sized bodies around a 16 KiB echo cap and a 4 KiB typed-binding and token cap, set per path {host}",
            () => options,
            hostOptions => PerPathHostAsync(hostOptions, async client => new PerPathOutcome(
                await PostToAsync(client, "/echo", new byte[EchoCap - 2], chunked: true),
                await PostToAsync(client, "/echo", new byte[EchoCap], chunked: true),
                await PostToAsync(client, "/echo", new byte[EchoCap + 1], chunked: true),
                await PostToAsync(client, "/echo", new byte[EchoCap], chunked: false),
                await PostToAsync(client, "/echo", new byte[EchoCap + 1], chunked: false),
                await PostToAsync(client, "/register", Named(RegisterCap - 64), chunked: true),
                await PostToAsync(client, "/register", Named(RegisterCap * 2), chunked: true),
                await PostToAsync(client, "/actor/token", Named(RegisterCap * 2), chunked: true))).GetAwaiter().GetResult())
            .TheTest
            .ShouldPass<PerPathOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a chunked echo two bytes under its cap reaches the endpoint, which saw the server limit at the cap plus the chunked room ({outcome.EchoChunkedUnder})",
                    outcome.EchoChunkedUnder.Status == StatusCodes.Status200OK && outcome.EchoChunkedUnder.Body == $"read {EchoCap - 2} limit {EchoCap + ActorAuthenticationMiddleware.ChunkedFramingFloor}");
                because.ItsTrue($"so does a chunked echo exactly at its cap ({outcome.EchoChunkedAt})", outcome.EchoChunkedAt.Status == StatusCodes.Status200OK && outcome.EchoChunkedAt.Body.StartsWith($"read {EchoCap} ", StringComparison.Ordinal));
                because.ItsTrue($"a chunked echo one byte over its cap gets 413 with the fixed body ({outcome.EchoChunkedOver})", outcome.EchoChunkedOver.Status == StatusCodes.Status413PayloadTooLarge && outcome.EchoChunkedOver.Body == ActorAuthenticationMiddleware.BodyTooLargeMessage);
                because.ItsTrue($"a sized echo at its cap reaches the endpoint, with the server limit at the cap ({outcome.EchoSizedAt})", outcome.EchoSizedAt.Status == StatusCodes.Status200OK && outcome.EchoSizedAt.Body == $"read {EchoCap} limit {EchoCap}");
                because.ItsTrue($"a sized echo one byte over gets 413 before the endpoint runs ({outcome.EchoSizedOver})", outcome.EchoSizedOver.Status == StatusCodes.Status413PayloadTooLarge && outcome.EchoSizedOver.Body == ActorAuthenticationMiddleware.BodyTooLargeMessage);
                because.ItsTrue($"a typed body under its 4 KiB cap binds ({outcome.RegisterUnder})", outcome.RegisterUnder.Status == StatusCodes.Status200OK && outcome.RegisterUnder.Body.StartsWith("bound ", StringComparison.Ordinal));
                because.ItsTrue($"a chunked typed body at twice its cap gets 413 with the fixed body, not the binder's 400 ({outcome.RegisterOver})", outcome.RegisterOver.Status == StatusCodes.Status413PayloadTooLarge && outcome.RegisterOver.Body == ActorAuthenticationMiddleware.BodyTooLargeMessage);
                because.ItsTrue($"and so does a chunked actor-token body at twice its cap ({outcome.TokenOver})", outcome.TokenOver.Status == StatusCodes.Status413PayloadTooLarge && outcome.TokenOver.Body == ActorAuthenticationMiddleware.BodyTooLargeMessage);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseABodyCapOutOfRange()
    {
        When.A<ActorAuthenticationOptions>("bounds a request at a cap of 0, -1 and one byte over the 100 MiB ceiling, and at the ceiling",
            () => new ActorAuthenticationOptions(),
            _ => new CapRangeOutcome(
                BoundWith(0),
                BoundWith(-1),
                BoundWith(ActorAuthenticationOptions.MaximumRequestBodyBytesLimit + 1),
                BoundWith(ActorAuthenticationOptions.MaximumRequestBodyBytesLimit)))
            .TheTest
            .ShouldPass<CapRangeOutcome>((because, outcome) =>
            {
                because.ItsTrue($"0 is refused ({outcome.Zero})", outcome.Zero == nameof(ArgumentOutOfRangeException));
                because.ItsTrue($"-1 is refused ({outcome.Negative})", outcome.Negative == nameof(ArgumentOutOfRangeException));
                because.ItsTrue($"past the ceiling is refused ({outcome.OverCeiling})", outcome.OverCeiling == nameof(ArgumentOutOfRangeException));
                because.ItsTrue($"the ceiling itself runs the pipeline ({outcome.AtCeiling})", outcome.AtCeiling == "ran");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static string BoundWith(long cap)
    {
        DefaultHttpContext context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream();
        string result = "not run";
        try
        {
            RequestBodyLimit.BoundAsync(context, cap, _ =>
            {
                result = "ran";
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
            return result;
        }
        catch (Exception exception)
        {
            return exception.GetType().Name;
        }
    }

    /// <summary>A JSON object of exactly <paramref name="length"/> bytes. JSON, not zeros: a reader refuses zeros at the
    /// first byte, so it would never read far enough to reach the cap.</summary>
    private static byte[] Named(int length)
    {
        return Encoding.UTF8.GetBytes("{\"Name\":\"" + new string('a', length - 11) + "\"}");
    }

    private static async Task<HostAnswer> PostToAsync(HttpClient client, string path, byte[] body, bool chunked)
    {
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        if (chunked)
        {
            request.Headers.TransferEncodingChunked = true;
        }

        using HttpResponseMessage response = await client.SendAsync(request);
        return new HostAnswer((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<T> PerPathHostAsync<T>(ActorAuthenticationOptions options, Func<HttpClient, Task<T>> calls)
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
        // The host's own per-path caps, ahead of actor authentication, as bam.sites' actor demo sets them.
        app.Use((context, next) =>
        {
            PathString path = context.Request.Path;
            if (path.StartsWithSegments("/echo"))
            {
                return RequestBodyLimit.BoundAsync(context, EchoCap, next);
            }
            if (path.StartsWithSegments("/register") || path.StartsWithSegments("/actor/token"))
            {
                return RequestBodyLimit.BoundAsync(context, RegisterCap, next);
            }
            return next(context);
        });
        app.UseActorAuthentication();
        app.MapActorToken();
        app.MapPost("/echo", async (HttpContext context) =>
        {
            long? limit = context.Features.GetRequiredFeature<IHttpMaxRequestBodySizeFeature>().MaxRequestBodySize;
            MemoryStream copy = new MemoryStream();
            await context.Request.Body.CopyToAsync(copy);
            return Results.Text($"read {copy.Length} limit {limit}");
        }).WithMetadata(new AnonymousAccessAttribute());
        app.MapPost("/register", (NamedPayload payload) => Results.Text("bound " + payload.Name.Length)).WithMetadata(new AnonymousAccessAttribute());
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

    private sealed record PerPathOutcome(HostAnswer EchoChunkedUnder, HostAnswer EchoChunkedAt, HostAnswer EchoChunkedOver, HostAnswer EchoSizedAt, HostAnswer EchoSizedOver,
        HostAnswer RegisterUnder, HostAnswer RegisterOver, HostAnswer TokenOver);

    private sealed record CapRangeOutcome(string Zero, string Negative, string OverCeiling, string AtCeiling);
}
