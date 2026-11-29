using Bam.DependencyInjection;
using Bam.Encryption;
using Bam.Protocol.Client;
using Bam.Protocol.Data;
using Bam.Protocol.Profile;
using Bam.Server;
using Bam.Test;
using Bam.UserAccounts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bam.Protocol.AspNetCore.Tests;

/// <summary>
/// The client's <see cref="ActorAuthRequestDecorator"/> against a real host: the adapter in its default mode
/// (server token bound to the actor's key, plus a request proof) with <c>/invoke</c> mapped, on Kestrel.
/// </summary>
[UnitTestMenu("ActorAuthRequestDecorator roundtrip Should", Selector = "aarr")]
public class ActorAuthRequestDecoratorRoundtripShould : UnitTestMenuContainer
{
    private const string Audience = "https://host.test";

    [UnitTest]
    public void InvokeAProtectedServiceThroughTheTypedClient()
    {
        When.A<RoundtripClient>("calls /invoke on a running host through BamClient<T> with and without the decorator",
            (scenario) =>
            {
                EccKeyPair alice = TestKeys.NewEcc();
                EccKeyPair stranger = TestKeys.NewEcc();
                ActorAuthenticationOptions options = new ActorAuthenticationOptions
                {
                    Enabled = true,
                    OpenEnrollment = true,
                    EnrolledActorAccess = BamAccess.Execute,
                    ClientTokenAudience = Audience,
                };
                InMemoryNamedKeyStorage storage = new InMemoryNamedKeyStorage();
                storage.SaveNamedKey(options.ServerKeyName, TestKeys.PairPem(TestKeys.NewEcc()));
                ServiceRegistry registry = new ServiceRegistry();
                registry.For<TestInvocationService>().Use<TestInvocationService>();

                WebApplicationBuilder builder = WebApplication.CreateBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Services.AddSingleton<IPublicKeySetResolver>(new FakeKeySetResolver().Add(TestKeys.KeySet("alice", alice)));
                builder.Services.AddSingleton<IPublicKeySetRegistrar>(new FakeKeySetRegistrar());
                builder.Services.AddSingleton<IAccountConfirmation>(new FakeAccountConfirmation(Array.Empty<byte>()));
                builder.Services.AddSingleton<INamedKeyStorage>(storage);
                builder.Services.AddActorAuthentication(options);
                builder.Services.AddBamInvocation(registry, new BamInvocationOptions { InvocableTypes = new[] { typeof(TestInvocationService) } });
                WebApplication app = builder.Build();
                app.UseRouting();
                app.UseActorAuthentication();
                app.MapActorToken();
                app.MapBamInvocation();
                app.StartAsync().GetAwaiter().GetResult();
                try
                {
                    Uri address = new Uri(app.Urls.First());
                    HostBinding host = new HostBinding(address.Host, address.Port);

                    using ActorAuthRequestDecorator asAlice = Decorator(alice, address, Audience);
                    BamClient<TestInvocationService> client = new BamClient<TestInvocationService>(host) { RequestDecorator = asAlice };
                    // The typed client can only build an invocation of a static method today
                    // (bam.protocol#65), so Ping goes through InvokeAsync and the instance methods are
                    // sent as the same envelope through the client's request path.
                    string ping = client.InvokeAsync<string>("Ping").GetAwaiter().GetResult();
                    string echo = Post(client, Invocations.Envelope<TestInvocationService>("Echo", Invocations.Args(("text", "over http"))));
                    string whoAmI = Post(client, Invocations.Envelope<TestInvocationService>("WhoAmI"));
                    string again = Post(client, Invocations.Envelope<TestInvocationService>("Echo", Invocations.Args(("text", "again"))));

                    BamClient<TestInvocationService> bare = new BamClient<TestInvocationService>(host);
                    int bareStatus = StatusOf(() => bare.InvokeAsync<string>("Ping").GetAwaiter().GetResult());

                    using ActorAuthRequestDecorator asStranger = Decorator(stranger, address, Audience);
                    BamClient<TestInvocationService> forged = new BamClient<TestInvocationService>(host) { RequestDecorator = asStranger };
                    int strangerStatus = TokenStatusOf(() => forged.InvokeAsync<string>("Ping").GetAwaiter().GetResult());

                    using ActorAuthRequestDecorator elsewhere = Decorator(alice, address, "https://elsewhere.test");
                    BamClient<TestInvocationService> misdirected = new BamClient<TestInvocationService>(host) { RequestDecorator = elsewhere };
                    int audienceStatus = TokenStatusOf(() => misdirected.InvokeAsync<string>("Ping").GetAwaiter().GetResult());

                    return new RoundtripOutcome(ping, echo, whoAmI, again, bareStatus, strangerStatus, audienceStatus);
                }
                finally
                {
                    app.StopAsync().GetAwaiter().GetResult();
                    app.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            })
            .TheTest
            .ShouldPass<RoundtripOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the typed client invokes the service ({outcome.Ping})", outcome.Ping == "pong");
                because.ItsTrue($"a request with arguments is proved over its body ({outcome.Echo})", outcome.Echo == "200:\"Echo: over http\"");
                because.ItsTrue($"the service sees the actor the host verified ({outcome.WhoAmI})", outcome.WhoAmI.StartsWith("200:\"alice@", StringComparison.Ordinal));
                because.ItsTrue($"a later request is accepted on the kept token with a new proof ({outcome.Again})", outcome.Again == "200:\"Echo: again\"");
                because.ItsTrue($"a client with no decorator is refused with 401 ({outcome.BareStatus})", outcome.BareStatus == 401);
                because.ItsTrue($"a key the host does not know gets no token ({outcome.StrangerTokenStatus})", outcome.StrangerTokenStatus == 401);
                because.ItsTrue($"another audience gets no token ({outcome.WrongAudienceTokenStatus})", outcome.WrongAudienceTokenStatus == 401);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static ActorAuthRequestDecorator Decorator(EccKeyPair pair, Uri host, string audience)
    {
        return new ActorAuthRequestDecorator(
            new PrivateKeyProvider(pair.PrivateKey.Value),
            "alice",
            host,
            new ActorAuthRequestDecoratorOptions { Audience = audience });
    }

    private static string Post(BamClient client, string envelope)
    {
        IBamClientRequest request = client.CreateRequestBuilder(BamClientProtocols.Http)
            .Path("/invoke")
            .HttpMethod(HttpMethods.POST)
            .Content(envelope)
            .Build();
        IBamClientResponse response = client.ReceiveResponseAsync(request).GetAwaiter().GetResult();
        return response.StatusCode + ":" + response.Content;
    }

    private static int StatusOf(Action call)
    {
        try
        {
            call();
            return 200;
        }
        catch (BamInvocationException refused)
        {
            return refused.StatusCode;
        }
    }

    private static int TokenStatusOf(Action call)
    {
        try
        {
            call();
            return 200;
        }
        catch (ActorAuthException refused)
        {
            return refused.StatusCode;
        }
    }

    /// <summary>Names the thing under test in the test output.</summary>
    public sealed class RoundtripClient
    {
    }

    private sealed record RoundtripOutcome(string Ping, string Echo, string WhoAmI, string Again, int BareStatus, int StrangerTokenStatus, int WrongAudienceTokenStatus);
}
