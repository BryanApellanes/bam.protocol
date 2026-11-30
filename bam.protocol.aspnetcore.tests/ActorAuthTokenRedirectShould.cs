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
/// The token client the <see cref="ActorAuthRequestDecorator"/> makes for itself, against real hosts: a token endpoint
/// that redirects to another origin must not get the signed client token sent on (bam.protocol#132).
/// </summary>
[UnitTestMenu("ActorAuth token redirect Should", Selector = "atrs")]
public class ActorAuthTokenRedirectShould
{
    [UnitTest]
    public void NotFollowARedirectToAnotherOrigin()
    {
        When.A<TokenRedirectClient>("refuses a 307 or 308 from the token endpoint, and the other origin never hears from it", (scenario) =>
            {
                int collected = 0;
                WebApplication collector = Host(app => app.MapPost("/actor/token", () =>
                {
                    Interlocked.Increment(ref collected);
                    return Results.Text("{\"token\":\"t\",\"expiresUtc\":\"2999-01-01T00:00:00Z\"}", "application/json");
                }));
                try
                {
                    string collectorAddress = collector.Urls.First();
                    List<int> statuses = new List<int>();
                    foreach (bool permanent in new[] { false, true })
                    {
                        WebApplication redirecting = Host(app => app.MapPost("/actor/token", () =>
                            Results.Redirect(collectorAddress + "/actor/token", permanent, preserveMethod: true)));
                        try
                        {
                            Uri address = new Uri(redirecting.Urls.First());
                            using ActorAuthRequestDecorator decorator = new ActorAuthRequestDecorator(
                                new PrivateKeyProvider(new EccKeyPair().PrivateKey.Value),
                                "alice",
                                address,
                                new ActorAuthRequestDecoratorOptions { Audience = "https://host.test" });
                            BamClient<TestInvocationService> client = new BamClient<TestInvocationService>(new HostBinding(address.Host, address.Port)) { RequestDecorator = decorator };
                            try
                            {
                                client.InvokeAsync<string>("Ping").GetAwaiter().GetResult();
                                statuses.Add(200);
                            }
                            catch (ActorAuthException refused)
                            {
                                statuses.Add(refused.StatusCode);
                            }
                        }
                        finally
                        {
                            Stop(redirecting);
                        }
                    }

                    return new TokenRedirectOutcome(statuses, Volatile.Read(ref collected));
                }
                finally
                {
                    Stop(collector);
                }
            })
            .TheTest
            .ShouldPass<TokenRedirectOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the 307 and the 308 are refused ({string.Join(", ", outcome.Statuses)})", outcome.Statuses.SequenceEqual(new[] { 307, 308 }));
                because.ItsTrue($"the other origin got no token request ({outcome.Collected})", outcome.Collected == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static WebApplication Host(Action<WebApplication> map)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        WebApplication app = builder.Build();
        map(app);
        app.StartAsync().GetAwaiter().GetResult();
        return app;
    }

    private static void Stop(WebApplication app)
    {
        app.StopAsync().GetAwaiter().GetResult();
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Names the thing under test in the test output.</summary>
    public sealed class TokenRedirectClient
    {
    }

    private sealed record TokenRedirectOutcome(IReadOnlyList<int> Statuses, int Collected);
}
