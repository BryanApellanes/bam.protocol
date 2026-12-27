using System.Net;
using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Client.Mcp;
using Bam.Protocol.Client.Oauth;
using Bam.Protocol.Tests.Unit.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests;

/// <summary>
/// A native app's sign-in (bam.protocol#344): back through an <c>https</c> app link, with its tokens bound to a device key,
/// and revoked at sign-out.
/// </summary>
[UnitTestMenu("App-link sign-in should", Selector = "alsi")]
public class AppLinkSignInShould : UnitTestMenuContainer
{
    private const string ClientId = "connectd-android-dev";
    private const string Scope = "dpop.connectd.dev";
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly Uri AppLink = new Uri("https://dev.connectd.io/app/signed-in");
    private static readonly string[] Scopes = { "openid", "social", "offline_access" };

    [UnitTest]
    public void SignInWithADeviceKeyCallTheResourceAndRevokeAtSignOut()
    {
        When.A<string>("signs in through an app link with a device key, calls the resource with DPoP, then revokes and deletes the key", () => "phone", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start));
            HttpClient http = new HttpClient(world);
            using InMemoryDeviceKeyStore store = new InMemoryDeviceKeyStore();
            DeviceKeyDpopProofSigner key = DeviceKeyDpopProofSigner.CreateAsync(store, Scope, DeviceKeyProtection.Software).GetAwaiter().GetResult().Value!;
            OauthServerProfile profile = new OauthDiscovery(http).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
            AppLinkBrowser browser = new AppLinkBrowser(world);
            AppLinkSignIn signIn = new AppLinkSignIn(browser, AppLink);
            browser.SignIn = signIn;
            AppLinkSignInResult result = signIn.SignInAsync(profile, ClientId, Scopes, key, TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
            DpopTokenClient tokens = new DpopTokenClient(http, profile, ClientId, key, world.Clock);
            OauthTokens first = tokens.RedeemAsync(result.Code, result.Verifier, result.RedirectUri).GetAwaiter().GetResult();
            DpopTokenSession session = new DpopTokenSession(tokens, first, key, world.Clock);
            McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(session, world)), McpWorld.Resource);
            int tools = mcp.ListToolsAsync().GetAwaiter().GetResult().Count;
            bool allProved = world.ResourceCalls.Skip(1).All(call => call.Scheme == "DPoP" && call.HasProof);
            IReadOnlyDictionary<string, string> authorize = world.Authorizations.Single();

            session.RevokeAsync().GetAwaiter().GetResult();
            IReadOnlyDictionary<string, string> revocation = world.Revocations.Single();
            string afterRevoke = Refused(() => tokens.RefreshAsync(first.RefreshToken!).GetAwaiter().GetResult());
            bool deleted = store.DeleteAsync(key.KeyId).GetAwaiter().GetResult().Value;
            return new PhoneOutcome(authorize["redirect_uri"], authorize["dpop_jkt"] == key.Thumbprint, world.LastJkt == key.Thumbprint, tools, allProved,
                revocation.GetValueOrDefault("token") == first.RefreshToken, revocation.GetValueOrDefault("token_type_hint"), revocation.GetValueOrDefault("client_id"),
                afterRevoke, deleted, result.ToString().Contains(result.Code, StringComparison.Ordinal));
        })
        .TheTest
        .ShouldPass<PhoneOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the sign-in names the app link as its redirect ({outcome.Redirect})", outcome.Redirect == AppLink.ToString());
            because.ItsTrue("binds the code to the device key's thumbprint", outcome.JktSent);
            because.ItsTrue("the token is bound to the device key", outcome.TokenBoundToDeviceKey);
            because.ItsTrue($"the resource answers calls proved by the device key ({outcome.Tools} tools)", outcome.Tools == 2 && outcome.AllProved);
            because.ItsTrue("signing out revokes the refresh token", outcome.RevokedRefreshToken);
            because.ItsTrue($"with its type ({outcome.Hint}) and the client id ({outcome.RevokingClient})", outcome.Hint == "refresh_token" && outcome.RevokingClient == ClientId);
            because.ItsTrue($"after which the refresh token is refused ({outcome.AfterRevoke})", outcome.AfterRevoke == "invalid_grant");
            because.ItsTrue("and exactly that key is deleted", outcome.KeyDeleted);
            because.ItsTrue("the result's description leaves the code out", !outcome.CodeShown);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void IgnoreAReturnItDidNotStart()
    {
        When.A<string>("offers a waiting sign-in links with another state, address, scheme or host, then its own, then its own again", () => "returns", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start));
            OauthServerProfile profile = new OauthDiscovery(new HttpClient(world)).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
            AppLinkBrowser browser = new AppLinkBrowser(world) { Deliver = false };
            AppLinkSignIn signIn = new AppLinkSignIn(browser, AppLink);
            bool beforeAnySignIn = signIn.TryComplete(new Uri(AppLink + "?code=early&state=early"));
            using DpopProofSigner key = DpopProofSigner.Create();
            Task<AppLinkSignInResult> waiting = signIn.SignInAsync(profile, ClientId, Scopes, key, TimeSpan.FromSeconds(20));
            string state = LoopbackRedirect.Query(browser.Opened!.Query)["state"];
            string code = world.Authorize(LoopbackRedirect.Query(browser.Opened.Query));
            string tail = $"?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}";
            Dictionary<string, bool> ignored = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["another sign-in's state"] = !signIn.TryComplete(new Uri($"{AppLink}?code={Uri.EscapeDataString(code)}&state=someone-elses")),
                ["no state"] = !signIn.TryComplete(new Uri($"{AppLink}?code={Uri.EscapeDataString(code)}")),
                ["the website's own sign-in path"] = !signIn.TryComplete(new Uri("https://dev.connectd.io/signin-whoiam" + tail)),
                ["a path that only starts with the app link"] = !signIn.TryComplete(new Uri(AppLink + "/more" + tail)),
                ["http"] = !signIn.TryComplete(new Uri("http://dev.connectd.io/app/signed-in" + tail)),
                ["another host"] = !signIn.TryComplete(new Uri("https://evil.test/app/signed-in" + tail)),
                ["another port"] = !signIn.TryComplete(new Uri("https://dev.connectd.io:8443/app/signed-in" + tail)),
                ["user info"] = !signIn.TryComplete(new Uri("https://someone@dev.connectd.io/app/signed-in" + tail)),
                ["nothing"] = !signIn.TryComplete(null),
            };
            bool stillWaiting = signIn.IsWaiting && !waiting.IsCompleted;
            bool completed = signIn.TryComplete(new Uri(AppLink + tail));
            AppLinkSignInResult result = waiting.GetAwaiter().GetResult();
            bool replayed = signIn.TryComplete(new Uri(AppLink + tail));
            return new IgnoreOutcome(beforeAnySignIn, ignored, stillWaiting, completed, result.Code == code, replayed, signIn.IsWaiting);
        })
        .TheTest
        .ShouldPass<IgnoreOutcome>((because, outcome) =>
        {
            because.ItsTrue("a link with no sign-in waiting is ignored", !outcome.BeforeAnySignIn);
            List<string> taken = outcome.Ignored.Where(pair => !pair.Value).Select(pair => pair.Key).ToList();
            because.ItsTrue($"every link the sign-in didn't start is ignored (taken: {string.Join(", ", taken)})", taken.Count == 0);
            because.ItsTrue("and the sign-in keeps waiting", outcome.StillWaiting);
            because.ItsTrue("its own link completes it", outcome.Completed && outcome.GotTheCode);
            because.ItsTrue("the same link again is ignored, since its state is spent", !outcome.Replayed);
            because.ItsTrue("and nothing is left waiting", !outcome.WaitingAfter);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void FailItsOwnSignInOnAnErrorAnotherIssuerASecondSignInOrTimeout()
    {
        When.A<string>("returns an error and another issuer with the sign-in's own state, starts a second sign-in, and never returns", () => "failures", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start));
            OauthServerProfile profile = new OauthDiscovery(new HttpClient(world)).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
            using DpopProofSigner key = DpopProofSigner.Create();
            Dictionary<string, string> results = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["error"] = Refused(() => Run(world, profile, key, new AppLinkBrowser(world) { Error = "access_denied" }, TimeSpan.FromSeconds(20))),
                ["another issuer"] = Refused(() => Run(world, profile, key, new AppLinkBrowser(world) { Iss = "https://evil.test" }, TimeSpan.FromSeconds(20))),
                ["timeout"] = Refused(() => Run(world, profile, key, new AppLinkBrowser(world) { Deliver = false }, TimeSpan.FromMilliseconds(200))),
            };

            AppLinkBrowser quiet = new AppLinkBrowser(world) { Deliver = false };
            AppLinkSignIn signIn = new AppLinkSignIn(quiet, AppLink);
            Task<AppLinkSignInResult> first = signIn.SignInAsync(profile, ClientId, Scopes, key, TimeSpan.FromSeconds(20));
            string firstState = LoopbackRedirect.Query(quiet.Opened!.Query)["state"];
            Task<AppLinkSignInResult> second = signIn.SignInAsync(profile, ClientId, Scopes, key, TimeSpan.FromSeconds(20));
            results["first of two"] = Refused(() => first.GetAwaiter().GetResult());
            bool firstStateIgnored = !signIn.TryComplete(new Uri($"{AppLink}?code=c&state={Uri.EscapeDataString(firstState)}"));
            string secondState = LoopbackRedirect.Query(quiet.Opened!.Query)["state"];
            string code = world.Authorize(LoopbackRedirect.Query(quiet.Opened.Query));
            signIn.TryComplete(new Uri($"{AppLink}?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(secondState)}"));
            bool secondSignedIn = second.GetAwaiter().GetResult().Code == code;
            return new FailureOutcome(results, firstStateIgnored, secondSignedIn);
        })
        .TheTest
        .ShouldPass<FailureOutcome>((because, outcome) =>
        {
            because.ItsTrue($"an error with its own state fails the sign-in ({outcome.Results["error"]})", outcome.Results["error"] == "access_denied");
            because.ItsTrue($"so does another issuer ({outcome.Results["another issuer"]})", outcome.Results["another issuer"] == "refused");
            because.ItsTrue($"and no return in time ({outcome.Results["timeout"]})", outcome.Results["timeout"] == "refused");
            because.ItsTrue($"a second sign-in ends the first ({outcome.Results["first of two"]})", outcome.Results["first of two"] == "refused");
            because.ItsTrue("whose state no longer completes anything", outcome.FirstStateIgnored);
            because.ItsTrue("while the second signs in", outcome.SecondSignedIn);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseRedirectsThatArentAppLinks()
    {
        When.A<string>("makes app-link sign-ins for loopback, http, an IP address, a query, a fragment and user info", () => "redirects", (_) =>
        {
            AppLinkBrowser browser = new AppLinkBrowser(new McpWorld(new ManualClock(Start)));
            Dictionary<string, bool> refused = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["loopback"] = Throws(() => new AppLinkSignIn(browser, new Uri("https://127.0.0.1/app/signed-in"))),
                ["localhost"] = Throws(() => new AppLinkSignIn(browser, new Uri("https://localhost/app/signed-in"))),
                ["http"] = Throws(() => new AppLinkSignIn(browser, new Uri("http://dev.connectd.io/app/signed-in"))),
                ["an IP address"] = Throws(() => new AppLinkSignIn(browser, new Uri("https://203.0.113.7/app/signed-in"))),
                ["a query"] = Throws(() => new AppLinkSignIn(browser, new Uri("https://dev.connectd.io/app/signed-in?x=1"))),
                ["a fragment"] = Throws(() => new AppLinkSignIn(browser, new Uri("https://dev.connectd.io/app/signed-in#x"))),
                ["user info"] = Throws(() => new AppLinkSignIn(browser, new Uri("https://a@dev.connectd.io/app/signed-in"))),
                ["a custom scheme"] = Throws(() => new AppLinkSignIn(browser, new Uri("io.connectd.app:/signed-in"))),
            };
            return refused;
        })
        .TheTest
        .ShouldPass<Dictionary<string, bool>>((because, refused) =>
        {
            List<string> accepted = refused.Where(pair => !pair.Value).Select(pair => pair.Key).ToList();
            because.ItsTrue($"each is refused (accepted: {string.Join(", ", accepted)})", accepted.Count == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RevokeOnlyWhereTheServerSaysAndReportARefusal()
    {
        When.A<string>("revokes with no revocation endpoint, a refusing one, a bad hint, an http one, and a session holding only an access token", () => "revocation", (_) =>
        {
            Dictionary<string, string> results = new Dictionary<string, string>(StringComparer.Ordinal);
            using DpopProofSigner key = DpopProofSigner.Create();

            McpWorld none = new McpWorld(new ManualClock(Start)) { AllowRevocation = false };
            results["no endpoint"] = Refused(() => Tokens(none, key).RevokeAsync("rt-1").GetAwaiter().GetResult());

            McpWorld busy = new McpWorld(new ManualClock(Start)) { RevokeAnswer = HttpStatusCode.ServiceUnavailable };
            results["a refusal"] = Refused(() => Tokens(busy, key).RevokeAsync("rt-1").GetAwaiter().GetResult());

            McpWorld world = new McpWorld(new ManualClock(Start));
            DpopTokenClient tokens = Tokens(world, key);
            results["a bad hint"] = Throws(() => tokens.RevokeAsync("rt-1", "id_token").GetAwaiter().GetResult()) ? "argument" : "sent";

            McpWorld plain = new McpWorld(new ManualClock(Start)) { RevokeEndpointOverride = "http://as.test/revoke" };
            results["an http endpoint"] = Refused(() => new OauthDiscovery(new HttpClient(plain)).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult());

            OauthTokens accessOnly = world.Issue(key.Thumbprint, "openid social", TimeSpan.FromMinutes(10)) with { RefreshToken = null };
            new DpopTokenSession(tokens, accessOnly, key, world.Clock).RevokeAsync().GetAwaiter().GetResult();
            IReadOnlyDictionary<string, string> revoked = world.Revocations.Single();
            return new RevocationOutcome(results, revoked.GetValueOrDefault("token") == accessOnly.AccessToken, revoked.GetValueOrDefault("token_type_hint"), busy.Revocations.Count, none.Revocations.Count);
        })
        .TheTest
        .ShouldPass<RevocationOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a server with no revocation endpoint is reported, not called ({outcome.Results["no endpoint"]}, {outcome.CallsWithoutEndpoint} calls)", outcome.Results["no endpoint"] == "refused" && outcome.CallsWithoutEndpoint == 0);
            because.ItsTrue($"a refusal is reported ({outcome.Results["a refusal"]}, {outcome.RefusedCalls} call)", outcome.Results["a refusal"] == "temporarily_unavailable" && outcome.RefusedCalls == 1);
            because.ItsTrue($"a hint that isn't an RFC 7009 type isn't sent ({outcome.Results["a bad hint"]})", outcome.Results["a bad hint"] == "argument");
            because.ItsTrue($"discovery refuses a revocation endpoint that isn't https ({outcome.Results["an http endpoint"]})", outcome.Results["an http endpoint"] == "refused");
            because.ItsTrue($"a session with no refresh token revokes its access token ({outcome.AccessHint})", outcome.RevokedAccessToken && outcome.AccessHint == "access_token");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static AppLinkSignInResult Run(McpWorld world, OauthServerProfile profile, IDpopProofSigner key, AppLinkBrowser browser, TimeSpan timeout)
    {
        AppLinkSignIn signIn = new AppLinkSignIn(browser, AppLink);
        browser.SignIn = signIn;
        return signIn.SignInAsync(profile, ClientId, Scopes, key, timeout).GetAwaiter().GetResult();
    }

    private static DpopTokenClient Tokens(McpWorld world, IDpopProofSigner key)
    {
        HttpClient http = new HttpClient(world);
        OauthServerProfile profile = new OauthDiscovery(http).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
        return new DpopTokenClient(http, profile, ClientId, key, world.Clock);
    }

    /// <summary>The OAuth error code of the refusal, "refused" when it had none, or "ok" when nothing was refused.</summary>
    private static string Refused(Action action)
    {
        try
        {
            action();
            return "ok";
        }
        catch (OauthClientException ex)
        {
            return ex.Error ?? "refused";
        }
    }

    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    /// <summary>
    /// The phone's browser: plays the authorization server's page and, as the operating system would, hands the app link
    /// back to the app.
    /// </summary>
    private sealed class AppLinkBrowser : IBrowserLauncher
    {
        private readonly McpWorld _world;

        public AppLinkBrowser(McpWorld world)
        {
            _world = world;
        }

        public AppLinkSignIn? SignIn { get; set; }

        public bool Deliver { get; init; } = true;

        public string? Error { get; init; }

        public string? Iss { get; init; }

        public Uri? Opened { get; private set; }

        public void Open(Uri uri)
        {
            Opened = uri;
            if (!Deliver)
            {
                return;
            }

            IReadOnlyDictionary<string, string> query = LoopbackRedirect.Query(uri.Query);
            string code = _world.Authorize(query);
            string back = Error is null
                ? $"{query["redirect_uri"]}?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(query["state"])}"
                : $"{query["redirect_uri"]}?error={Uri.EscapeDataString(Error)}&error_description=The+person+said+no&state={Uri.EscapeDataString(query["state"])}";
            if (Iss is not null)
            {
                back += "&iss=" + Uri.EscapeDataString(Iss);
            }

            SignIn!.TryComplete(new Uri(back));
        }
    }

    private sealed record PhoneOutcome(string Redirect, bool JktSent, bool TokenBoundToDeviceKey, int Tools, bool AllProved, bool RevokedRefreshToken, string? Hint, string? RevokingClient,
        string AfterRevoke, bool KeyDeleted, bool CodeShown);

    private sealed record IgnoreOutcome(bool BeforeAnySignIn, Dictionary<string, bool> Ignored, bool StillWaiting, bool Completed, bool GotTheCode, bool Replayed, bool WaitingAfter);

    private sealed record FailureOutcome(Dictionary<string, string> Results, bool FirstStateIgnored, bool SecondSignedIn);

    private sealed record RevocationOutcome(Dictionary<string, string> Results, bool RevokedAccessToken, string? AccessHint, int RefusedCalls, int CallsWithoutEndpoint);
}
