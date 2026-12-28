using System.Net;
using System.Text.Json.Nodes;
using Bam.DependencyInjection;
using Bam.Protocol.Client.Mcp;
using Bam.Protocol.Client.Oauth;
using Bam.Protocol.Tests.Unit.Accounts;
using Bam.Protocol.Tests.Unit.Jose;
using Bam.Test;

namespace Bam.Protocol.Tests;

[UnitTestMenu("MCP client sign-in should", "mcpc")]
public class McpClientSignInShould : UnitTestMenuContainer
{
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] Scopes = { "mcp:read", "offline_access" };

    public McpClientSignInShould(ServiceRegistry serviceRegistry) : base(serviceRegistry)
    {
    }

    [UnitTest]
    public void RegisterSignInListToolsAndCallATool()
    {
        When.A<McpClientScenario>("discovers, registers, signs in through the browser and calls bambot's tools with DPoP (bambot#476)", (scenario) =>
            {
                McpWorld world = new McpWorld(new ManualClock(Start));
                FakeBrowser browser = new FakeBrowser(world);
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(world, browser, key);
                    McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(signedIn.Session, world)), McpWorld.Resource);
                    IReadOnlyList<McpTool> tools = mcp.ListToolsAsync().GetAwaiter().GetResult();
                    McpToolResult result = mcp.CallToolAsync("directory_list", McpHttpClient.ParseArguments(new[] { "path=notes" })).GetAwaiter().GetResult();
                    IReadOnlyDictionary<string, string> authorize = world.Authorizations.Single();
                    JsonObject registration = world.Registrations.Single();
                    List<ResourceCall> signedCalls = world.ResourceCalls.Skip(1).ToList();
                    return new FlowOutcome(
                        registration["token_endpoint_auth_method"]!.GetValue<string>(),
                        registration["dpop_bound_access_tokens"]!.GetValue<bool>(),
                        registration["redirect_uris"]![0]!.GetValue<string>(),
                        authorize["code_challenge_method"], authorize["resource"], authorize["dpop_jkt"] == key.Thumbprint, authorize["state"].Length >= 22,
                        world.LastJkt == key.Thumbprint, world.LastTokenResource,
                        string.Join(",", tools.Select(tool => tool.Name)),
                        result.IsError, result.Content.Single().Text,
                        signedCalls.All(call => call.Scheme == "DPoP" && call.HasProof),
                        // server/discover (refused by this 2025-11-25 stand-in) and initialize carry no session; every later call does.
                        signedCalls.Take(2).All(call => call.SessionId is null) && signedCalls.Skip(2).All(call => call.SessionId == "session-1"),
                        mcp.Server?.Name);
                }
            })
            .TheTest
            .ShouldPass<FlowOutcome>((because, outcome) =>
            {
                because.ItsTrue("it registers as a public client", outcome.AuthMethod == "none");
                because.ItsTrue("asking for DPoP-bound tokens", outcome.DpopBound);
                because.ItsTrue($"with a loopback redirect ({outcome.Redirect})", outcome.Redirect.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) && outcome.Redirect.EndsWith("/callback", StringComparison.Ordinal));
                because.ItsTrue("the sign-in uses PKCE S256", outcome.ChallengeMethod == "S256");
                because.ItsTrue("names the resource", outcome.AuthorizeResource == McpWorld.Resource.ToString());
                because.ItsTrue("binds the code to the key's thumbprint", outcome.JktSent);
                because.ItsTrue("and sends a random state", outcome.StateLongEnough);
                because.ItsTrue("the token is bound to the client's key", outcome.TokenBoundToKey);
                because.ItsTrue("for the resource", outcome.TokenResource == McpWorld.Resource.ToString());
                because.ItsTrue($"the tools are listed ({outcome.Tools})", outcome.Tools == "directory_list,file_read");
                because.ItsTrue($"the call returns the tool's text ({outcome.CallText})", !outcome.CallIsError && outcome.CallText == "directory_list notes");
                because.ItsTrue("every signed-in call carries a DPoP token and a proof", outcome.AllProved);
                because.ItsTrue("and the session id after initialize", outcome.SessionCarried);
                because.ItsTrue("the server's name is read", outcome.ServerName == "bambot");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefreshShortlyBeforeTheTokenExpiresAndKeepTheRotatedOne()
    {
        When.A<McpClientScenario>("refreshes within a minute of expiry, raising TokensChanged with the rotated refresh token", (scenario) =>
            {
                ManualClock clock = new ManualClock(Start);
                McpWorld world = new McpWorld(clock);
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(world, new FakeBrowser(world), key);
                    List<OauthTokens> changes = new List<OauthTokens>();
                    signedIn.Session.TokensChanged += (sender, args) => changes.Add(args.Tokens);
                    McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(signedIn.Session, world)), McpWorld.Resource);
                    mcp.ListToolsAsync().GetAwaiter().GetResult();
                    int refreshesBefore = world.Refreshes;
                    clock.Advance(TimeSpan.FromSeconds(545));
                    mcp.CallToolAsync("file_read", new JsonObject()).GetAwaiter().GetResult();
                    return new RefreshOutcome(refreshesBefore, world.Refreshes, changes.Count,
                        changes.Count == 1 && changes[0].RefreshToken != signedIn.First.RefreshToken,
                        signedIn.Session.Current.ExpiresAt > clock.GetUtcNow().AddMinutes(9));
                }
            })
            .TheTest
            .ShouldPass<RefreshOutcome>((because, outcome) =>
            {
                because.ItsTrue("no refresh while the token is fresh", outcome.RefreshesBefore == 0);
                because.ItsTrue("one refresh near expiry", outcome.RefreshesAfter == 1);
                because.ItsTrue("TokensChanged is raised once", outcome.Changes == 1);
                because.ItsTrue("with the rotated refresh token", outcome.Rotated);
                because.ItsTrue("and a fresh expiry", outcome.FreshExpiry);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AnswerANonceRequestOnceAtTheTokenEndpointAndTheResource()
    {
        When.A<McpClientScenario>("sends once more with the server's DPoP nonce, at the token endpoint and at /mcp", (scenario) =>
            {
                McpWorld world = new McpWorld(new ManualClock(Start)) { RequireTokenNonce = true, RequireResourceNonce = true };
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(world, new FakeBrowser(world), key);
                    int tokenRequests = world.TokenRequests;
                    McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(signedIn.Session, world)), McpWorld.Resource);
                    int before = world.ResourceCalls.Count;
                    IReadOnlyList<McpTool> tools = mcp.ListToolsAsync().GetAwaiter().GetResult();
                    int resourceCalls = world.ResourceCalls.Count - before;
                    return new NonceOutcome(tokenRequests, resourceCalls, tools.Count);
                }
            })
            .TheTest
            .ShouldPass<NonceOutcome>((because, outcome) =>
            {
                because.ItsTrue($"two token requests: asked, then with the nonce ({outcome.TokenRequests})", outcome.TokenRequests == 2);
                because.ItsTrue($"the first request (server/discover) asked once, and every later call reused the nonce ({outcome.ResourceCalls} calls for 4 messages: discover, initialize, initialized, tools/list)", outcome.ResourceCalls == 5);
                because.ItsTrue("and the tools were listed", outcome.Tools == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NotLoopWhenAServerKeepsAskingForANonce()
    {
        When.A<McpClientScenario>("gives up after one nonce retry when the server keeps asking", (scenario) =>
            {
                McpWorld world = new McpWorld(new ManualClock(Start)) { AlwaysAskForNonce = true };
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    OauthClientException? refused = Catch<OauthClientException>(() => SignIn(world, new FakeBrowser(world), key));
                    return new LoopOutcome(world.TokenRequests, refused?.Error);
                }
            })
            .TheTest
            .ShouldPass<LoopOutcome>((because, outcome) =>
            {
                because.ItsTrue($"exactly two token requests ({outcome.TokenRequests})", outcome.TokenRequests == 2);
                because.ItsTrue($"then it reports the refusal ({outcome.Error})", outcome.Error == "use_dpop_nonce");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseASignInThatComesBackWrong()
    {
        When.A<McpClientScenario>("refuses a changed state, reports an error sent back, and ignores other paths on the loopback", (scenario) =>
            {
                Dictionary<string, string> outcomes = new Dictionary<string, string>();
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    McpWorld world = new McpWorld(new ManualClock(Start));
                    outcomes["state"] = Catch<OauthClientException>(() => SignIn(world, new FakeBrowser(world) { StateOverride = "forged" }, key))?.Message ?? "no error";
                    outcomes["denied"] = Catch<OauthClientException>(() => SignIn(world, new FakeBrowser(world) { Error = "access_denied" }, key))?.Error ?? "no error";
                    SignedIn knocked = SignIn(world, new FakeBrowser(world) { KnockOnAnotherPathFirst = true }, key);
                    outcomes["knock"] = knocked.First.AccessToken.StartsWith("at-", StringComparison.Ordinal) ? "signed in" : "not signed in";
                    outcomes["timeout"] = Catch<OauthClientException>(() => SignIn(world, new FakeBrowser(world) { NeverReturns = true }, key, TimeSpan.FromMilliseconds(300)))?.Message ?? "no error";
                }

                return new WrongOutcome(outcomes);
            })
            .TheTest
            .ShouldPass<WrongOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a changed state is refused ({outcome.Results["state"]})", outcome.Results["state"].Contains("different state", StringComparison.Ordinal));
                because.ItsTrue($"an error sent back is reported with its code ({outcome.Results["denied"]})", outcome.Results["denied"] == "access_denied");
                because.ItsTrue("a request to another path doesn't end the wait", outcome.Results["knock"] == "signed in");
                because.ItsTrue($"a browser that never comes back times out ({outcome.Results["timeout"]})", outcome.Results["timeout"].Contains("didn't come back", StringComparison.Ordinal));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReportWhatTheServersRefuse()
    {
        When.A<McpClientScenario>("reports a scope refusal, a wrong key, a JSON-RPC error, a refused registration and a missing endpoint in plain words", (scenario) =>
            {
                Dictionary<string, string> results = new Dictionary<string, string>();
                ManualClock clock = new ManualClock(Start);
                McpWorld world = new McpWorld(clock);
                using (DpopProofSigner key = DpopProofSigner.Create())
                using (DpopProofSigner other = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(world, new FakeBrowser(world), key);
                    McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(signedIn.Session, world)), McpWorld.Resource);
                    McpClientException? scope = Catch<McpClientException>(() => mcp.CallToolAsync("file_write", new JsonObject()).GetAwaiter().GetResult());
                    results["scope"] = $"{(int?)scope?.Status} {scope?.Code} {scope?.Message}";
                    McpClientException? rpc = Catch<McpClientException>(() => mcp.CallToolAsync("missing", new JsonObject()).GetAwaiter().GetResult());
                    results["rpc"] = $"{rpc?.RpcCode} {rpc?.Message}";
                    results["toolError"] = mcp.CallToolAsync("broken", new JsonObject()).GetAwaiter().GetResult().IsError ? "isError" : "ok";

                    DpopTokenClient tokens = new DpopTokenClient(new HttpClient(world), signedIn.Profile, "dyn_x", other, clock);
                    DpopTokenSession wrongKey = new DpopTokenSession(tokens, signedIn.First, other, clock);
                    McpHttpClient stolen = new McpHttpClient(new HttpClient(new DpopHttpHandler(wrongKey, world)), McpWorld.Resource);
                    McpClientException? keyRefused = Catch<McpClientException>(() => stolen.ListToolsAsync().GetAwaiter().GetResult());
                    results["key"] = $"{(int?)keyRefused?.Status} {keyRefused?.Message}";

                    OauthClientException? registration = Catch<OauthClientException>(() => new PublicClientRegistrar(new HttpClient(world))
                        .RegisterAsync(signedIn.Profile, "bam", new Uri("http://127.0.0.1:5000/callback"), new[] { "mcp:admin" }).GetAwaiter().GetResult());
                    results["registration"] = $"{registration?.Error} {registration?.Message}";

                    world.AllowRegistration = false;
                    OauthServerProfile closed = new OauthDiscovery(new HttpClient(world)).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
                    OauthClientException? noEndpoint = Catch<OauthClientException>(() => new PublicClientRegistrar(new HttpClient(world))
                        .RegisterAsync(closed, "bam", new Uri("http://127.0.0.1:5000/callback"), Scopes).GetAwaiter().GetResult());
                    results["noRegistration"] = noEndpoint?.Message ?? "no error";

                    clock.Advance(TimeSpan.FromHours(1));
                    DpopTokenSession expired = new DpopTokenSession(tokens, signedIn.First with { RefreshToken = null }, key, clock);
                    OauthClientException? expiredError = Catch<OauthClientException>(() => expired.GetAccessTokenAsync().GetAwaiter().GetResult());
                    results["expired"] = expiredError?.Message ?? "no error";
                }

                return new RefusalOutcome(results);
            })
            .TheTest
            .ShouldPass<RefusalOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a scope refusal says 403 and why ({outcome.Results["scope"]})", outcome.Results["scope"].StartsWith("403 insufficient_scope", StringComparison.Ordinal) && outcome.Results["scope"].Contains("mcp:write", StringComparison.Ordinal));
                because.ItsTrue($"a JSON-RPC error carries its code ({outcome.Results["rpc"]})", outcome.Results["rpc"].StartsWith("-32602", StringComparison.Ordinal) && outcome.Results["rpc"].Contains("Unknown tool", StringComparison.Ordinal));
                because.ItsTrue("a tool that fails is an answer, not an exception", outcome.Results["toolError"] == "isError");
                because.ItsTrue($"a token used with another key is refused as a sign-in problem ({outcome.Results["key"]})", outcome.Results["key"].StartsWith("401", StringComparison.Ordinal) && outcome.Results["key"].Contains("invalid_token", StringComparison.Ordinal) && outcome.Results["key"].Contains("sign-in", StringComparison.Ordinal));
                because.ItsTrue($"a refused registration says why ({outcome.Results["registration"]})", outcome.Results["registration"].StartsWith("invalid_client_metadata", StringComparison.Ordinal) && outcome.Results["registration"].Contains("not offered", StringComparison.Ordinal));
                because.ItsTrue($"a server without registration says a client id must be set up ({outcome.Results["noRegistration"]})", outcome.Results["noRegistration"].Contains("ahead of time", StringComparison.Ordinal));
                because.ItsTrue($"an expired sign-in with no refresh token says sign in again ({outcome.Results["expired"]})", outcome.Results["expired"].Contains("Sign in again", StringComparison.Ordinal));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseDiscoveryThatDoesNotAddUp()
    {
        When.A<McpClientScenario>("refuses metadata naming another resource or issuer, metadata on another host, and a plain-http token endpoint", (scenario) =>
            {
                Dictionary<string, string> results = new Dictionary<string, string>();
                results["resource"] = Discover(new McpWorld(new ManualClock(Start)) { MetadataResource = "https://evil.test/mcp" });
                results["issuer"] = Discover(new McpWorld(new ManualClock(Start)) { MetadataIssuer = "https://evil.test" });
                results["host"] = Discover(new McpWorld(new ManualClock(Start)) { ResourceMetadataHint = "https://evil.test/.well-known/oauth-protected-resource/mcp" });
                results["http"] = Discover(new McpWorld(new ManualClock(Start)) { TokenEndpointOverride = "http://as.test/token" });
                results["good"] = Discover(new McpWorld(new ManualClock(Start)));
                results["serverMetadata"] = OauthDiscovery.ServerMetadataUri(new Uri("https://id.test/tenant/a")).ToString();
                return new RefusalOutcome(results);
            })
            .TheTest
            .ShouldPass<RefusalOutcome>((because, outcome) =>
            {
                because.ItsTrue($"another resource ({outcome.Results["resource"]})", outcome.Results["resource"].Contains("not https://mcp.test/mcp", StringComparison.Ordinal));
                because.ItsTrue($"another issuer ({outcome.Results["issuer"]})", outcome.Results["issuer"].Contains("not https://as.test", StringComparison.Ordinal));
                because.ItsTrue($"metadata on another host ({outcome.Results["host"]})", outcome.Results["host"].Contains("another host", StringComparison.Ordinal));
                because.ItsTrue($"a plain-http endpoint ({outcome.Results["http"]})", outcome.Results["http"].Contains("isn't https", StringComparison.Ordinal));
                because.ItsTrue($"good metadata passes ({outcome.Results["good"]})", outcome.Results["good"] == "ok");
                because.ItsTrue($"RFC 8414 inserts the well-known path before the issuer's path ({outcome.Results["serverMetadata"]})", outcome.Results["serverMetadata"] == "https://id.test/.well-known/oauth-authorization-server/tenant/a");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReadAnEventStreamAnswerAndCommandLineArguments()
    {
        When.A<McpClientScenario>("reads the response out of a server-sent-events answer and parses name=value arguments", (scenario) =>
            {
                McpWorld world = new McpWorld(new ManualClock(Start)) { AnswerWithEvents = true };
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(world, new FakeBrowser(world), key);
                    McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(signedIn.Session, world)), McpWorld.Resource);
                    int tools = mcp.ListToolsAsync().GetAwaiter().GetResult().Count;
                    JsonObject arguments = McpHttpClient.ParseArguments(new[] { "path=a b", "depth=2", "recursive=true", "filter={\"ext\":\"md\"}", "eq=x=y" });
                    ArgumentException? bad = Catch<ArgumentException>(() => McpHttpClient.ParseArguments(new[] { "=x" }));
                    string tokensText = signedIn.First.ToString();
                    string signInText = new LoopbackSignInResult("secret-code", "secret-verifier", new Uri("http://127.0.0.1:1/callback")).ToString();
                    return new ParseOutcome(tools, arguments.ToJsonString(), bad is not null,
                        !tokensText.Contains(signedIn.First.AccessToken, StringComparison.Ordinal) && !tokensText.Contains(signedIn.First.RefreshToken!, StringComparison.Ordinal),
                        !signInText.Contains("secret", StringComparison.Ordinal));
                }
            })
            .TheTest
            .ShouldPass<ParseOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the event-stream answer is read ({outcome.Tools} tools)", outcome.Tools == 2);
                because.ItsTrue($"arguments keep JSON values and strings ({outcome.Arguments})", outcome.Arguments == "{\"path\":\"a b\",\"depth\":2,\"recursive\":true,\"filter\":{\"ext\":\"md\"},\"eq\":\"x=y\"}");
                because.ItsTrue("an argument without a name is refused", outcome.RefusedNameless);
                because.ItsTrue("tokens never show in ToString", outcome.TokensHidden);
                because.ItsTrue("a sign-in's code and verifier never show in ToString", outcome.CodeHidden);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static SignedIn SignIn(McpWorld world, FakeBrowser browser, DpopProofSigner key, TimeSpan? timeout = null)
    {
        HttpClient http = new HttpClient(world);
        OauthServerProfile profile = new OauthDiscovery(http).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
        using (LoopbackRedirect redirect = LoopbackRedirect.Start())
        {
            PublicClientRegistration registration = new PublicClientRegistrar(http).RegisterAsync(profile, "bam", redirect.Uri, Scopes).GetAwaiter().GetResult();
            LoopbackSignInResult result = new LoopbackSignIn(browser)
                .SignInAsync(redirect, profile, registration.ClientId!, Scopes, key, timeout ?? TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
            DpopTokenClient tokens = new DpopTokenClient(http, profile, registration.ClientId!, key, world.Clock);
            OauthTokens first = tokens.RedeemAsync(result.Code, result.Verifier, result.RedirectUri).GetAwaiter().GetResult();
            return new SignedIn(profile, first, new DpopTokenSession(tokens, first, key, world.Clock));
        }
    }

    private static string Discover(McpWorld world)
    {
        OauthClientException? refused = Catch<OauthClientException>(() => new OauthDiscovery(new HttpClient(world)).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult());
        return refused?.Message ?? "ok";
    }

    private static TException? Catch<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
            return null;
        }
        catch (TException ex)
        {
            return ex;
        }
    }

    public sealed class McpClientScenario
    {
    }

    private sealed record SignedIn(OauthServerProfile Profile, OauthTokens First, DpopTokenSession Session);

    private sealed record FlowOutcome(string AuthMethod, bool DpopBound, string Redirect, string ChallengeMethod, string AuthorizeResource, bool JktSent, bool StateLongEnough,
        bool TokenBoundToKey, string? TokenResource, string Tools, bool CallIsError, string? CallText, bool AllProved, bool SessionCarried, string? ServerName);

    private sealed record RefreshOutcome(int RefreshesBefore, int RefreshesAfter, int Changes, bool Rotated, bool FreshExpiry);

    private sealed record NonceOutcome(int TokenRequests, int ResourceCalls, int Tools);

    private sealed record LoopOutcome(int TokenRequests, string? Error);

    private sealed record WrongOutcome(Dictionary<string, string> Results);

    private sealed record RefusalOutcome(Dictionary<string, string> Results);

    private sealed record ParseOutcome(int Tools, string Arguments, bool RefusedNameless, bool TokensHidden, bool CodeHidden);
}
