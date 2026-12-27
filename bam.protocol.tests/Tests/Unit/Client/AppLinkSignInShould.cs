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

    [UnitTest]
    public void SayWhatBecameOfEachLink()
    {
        When.A<string>("offers links before a sign-in, to another address, with an earlier sign-in's state, its own, and its own again", () => "outcomes", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start));
            OauthServerProfile profile = new OauthDiscovery(new HttpClient(world)).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
            AppLinkBrowser browser = new AppLinkBrowser(world) { Deliver = false };
            AppLinkSignIn signIn = new AppLinkSignIn(browser, AppLink);
            using DpopProofSigner key = DpopProofSigner.Create();
            Dictionary<string, AppLinkReturnOutcome> outcomes = new Dictionary<string, AppLinkReturnOutcome>(StringComparer.Ordinal)
            {
                ["before any sign-in"] = signIn.Offer(new Uri(AppLink + "?code=c&state=s")),
            };
            Task<AppLinkSignInResult> first = signIn.SignInAsync(profile, ClientId, Scopes, key, TimeSpan.FromSeconds(20));
            string firstState = LoopbackRedirect.Query(browser.Opened!.Query)["state"];
            Task<AppLinkSignInResult> second = signIn.SignInAsync(profile, ClientId, Scopes, key, TimeSpan.FromSeconds(20));
            Refused(() => first.GetAwaiter().GetResult());
            string secondState = LoopbackRedirect.Query(browser.Opened!.Query)["state"];
            string code = world.Authorize(LoopbackRedirect.Query(browser.Opened.Query));
            string own = $"{AppLink}?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(secondState)}";
            outcomes["another address"] = signIn.Offer(new Uri("https://dev.connectd.io/somewhere-else?code=c&state=" + Uri.EscapeDataString(secondState)));
            outcomes["the earlier sign-in's link"] = signIn.Offer(new Uri($"{AppLink}?code=c&state={Uri.EscapeDataString(firstState)}"));
            bool stillWaiting = signIn.IsWaiting && !second.IsCompleted;
            outcomes["its own link"] = signIn.Offer(new Uri(own));
            bool signedIn = second.GetAwaiter().GetResult().Code == code;
            outcomes["its own link again"] = signIn.Offer(new Uri(own));
            return new OfferOutcome(outcomes, stillWaiting, signedIn);
        })
        .TheTest
        .ShouldPass<OfferOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a link with no sign-in waiting says so ({outcome.Outcomes["before any sign-in"]})", outcome.Outcomes["before any sign-in"] == AppLinkReturnOutcome.NothingWaiting);
            because.ItsTrue($"a link to another address isn't a return ({outcome.Outcomes["another address"]})", outcome.Outcomes["another address"] == AppLinkReturnOutcome.NotTheRedirect);
            because.ItsTrue($"an earlier sign-in's link is out of date ({outcome.Outcomes["the earlier sign-in's link"]})", outcome.Outcomes["the earlier sign-in's link"] == AppLinkReturnOutcome.OtherState);
            because.ItsTrue("and leaves the waiting sign-in waiting", outcome.StillWaiting);
            because.ItsTrue($"its own link completes it ({outcome.Outcomes["its own link"]})", outcome.Outcomes["its own link"] == AppLinkReturnOutcome.Completed && outcome.SignedIn);
            because.ItsTrue($"and again finds nothing waiting ({outcome.Outcomes["its own link again"]})", outcome.Outcomes["its own link again"] == AppLinkReturnOutcome.NothingWaiting);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void StartNothingWhenAlreadyCancelled()
    {
        When.A<string>("starts a sign-in, then another with a token that's already cancelled", () => "cancelled", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start));
            OauthServerProfile profile = new OauthDiscovery(new HttpClient(world)).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
            AppLinkBrowser browser = new AppLinkBrowser(world) { Deliver = false };
            AppLinkSignIn signIn = new AppLinkSignIn(browser, AppLink);
            using DpopProofSigner key = DpopProofSigner.Create();
            Task<AppLinkSignInResult> waiting = signIn.SignInAsync(profile, ClientId, Scopes, key, TimeSpan.FromSeconds(20));
            Uri firstOpened = browser.Opened!;
            bool cancelled;
            using (CancellationTokenSource cancel = new CancellationTokenSource())
            {
                cancel.Cancel();
                try
                {
                    signIn.SignInAsync(profile, ClientId, Scopes, key, TimeSpan.FromSeconds(20), cancel.Token).GetAwaiter().GetResult();
                    cancelled = false;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
            }

            bool stillWaiting = signIn.IsWaiting && !waiting.IsCompleted;
            int opens = browser.Opens;
            IReadOnlyDictionary<string, string> query = LoopbackRedirect.Query(firstOpened.Query);
            string code = world.Authorize(query);
            bool completed = signIn.TryComplete(new Uri($"{AppLink}?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(query["state"])}"));
            bool signedIn = completed && waiting.GetAwaiter().GetResult().Code == code;
            return new CancelledOutcome(cancelled, opens, stillWaiting, signedIn);
        })
        .TheTest
        .ShouldPass<CancelledOutcome>((because, outcome) =>
        {
            because.ItsTrue("a token that's already cancelled cancels the sign-in", outcome.Cancelled);
            because.ItsTrue($"without opening the browser ({outcome.Opens} opens)", outcome.Opens == 1);
            because.ItsTrue("or ending the sign-in already waiting", outcome.StillWaiting);
            because.ItsTrue("which still completes", outcome.SignedIn);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void MatchAnInternationalHostInEitherFormAndSendAnEscapedPathEscaped()
    {
        When.A<string>("makes app-link sign-ins for a non-ASCII host, its xn-- form, and a path with an escape, and signs in through the last", () => "addresses", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start));
            HttpClient http = new HttpClient(world);
            OauthServerProfile profile = new OauthDiscovery(http).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
            AppLinkBrowser browser = new AppLinkBrowser(world);
            bool unicodeRefused = Throws(() => new AppLinkSignIn(browser, new Uri("https://b\u00fccher.example/app/signed-in")));
            AppLinkSignIn ascii = new AppLinkSignIn(browser, new Uri("https://xn--bcher-kva.example/app/signed-in"));
            AppLinkReturnOutcome asciiLink = ascii.Offer(new Uri("https://xn--bcher-kva.example/app/signed-in?code=c&state=s"));
            AppLinkReturnOutcome unicodeLink = ascii.Offer(new Uri("https://b\u00fccher.example/app/signed-in?code=c&state=s"));

            Uri escaped = new Uri("https://dev.connectd.io/app%20x/signed-in");
            using DpopProofSigner key = DpopProofSigner.Create();
            AppLinkSignIn signIn = new AppLinkSignIn(browser, escaped);
            browser.SignIn = signIn;
            AppLinkSignInResult result = signIn.SignInAsync(profile, ClientId, Scopes, key, TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
            string sent = world.Authorizations.Single()["redirect_uri"];
            string redeemed = Refused(() => new DpopTokenClient(http, profile, ClientId, key, world.Clock).RedeemAsync(result.Code, result.Verifier, result.RedirectUri).GetAwaiter().GetResult());
            return new AddressOutcome(unicodeRefused, asciiLink, unicodeLink, sent, redeemed);
        })
        .TheTest
        .ShouldPass<AddressOutcome>((because, outcome) =>
        {
            because.ItsTrue("a host that isn't ASCII is refused, since it would be sent in one form and returned in another", outcome.UnicodeRefused);
            because.ItsTrue($"its xn-- form is accepted and a link to it is a return ({outcome.AsciiLink})", outcome.AsciiLink == AppLinkReturnOutcome.NothingWaiting);
            because.ItsTrue($"as is a link that names the host in Unicode ({outcome.UnicodeLink})", outcome.UnicodeLink == AppLinkReturnOutcome.NothingWaiting);
            because.ItsTrue($"a path with an escape is sent escaped ({outcome.Sent})", outcome.Sent == "https://dev.connectd.io/app%20x/signed-in");
            because.ItsTrue($"and its code redeems with the same redirect ({outcome.Redeemed})", outcome.Redeemed == "ok");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void IgnoreALinkWhoseHostCantBeConvertedToAscii()
    {
        When.A<string>("offers links whose hosts .NET parses but can't convert to ASCII while a sign-in waits, then its own link", () => "odd hosts", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start));
            OauthServerProfile profile = new OauthDiscovery(new HttpClient(world)).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
            AppLinkBrowser browser = new AppLinkBrowser(world) { Deliver = false };
            AppLinkSignIn signIn = new AppLinkSignIn(browser, AppLink);
            using DpopProofSigner key = DpopProofSigner.Create();
            Task<AppLinkSignInResult> waiting = signIn.SignInAsync(profile, ClientId, Scopes, key, TimeSpan.FromSeconds(20));
            IReadOnlyDictionary<string, string> query = LoopbackRedirect.Query(browser.Opened!.Query);
            string state = Uri.EscapeDataString(query["state"]);
            string[] hosts = { "ü-.example", "xn--ü.example", "a‍.example", "͸.example" };
            Dictionary<string, string> outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
            int unconvertible = 0;
            foreach (string host in hosts)
            {
                if (!Uri.TryCreate($"https://{host}/app/signed-in?code=c&state={state}", UriKind.Absolute, out Uri? link))
                {
                    continue;
                }

                try
                {
                    _ = link.IdnHost;
                }
                catch (UriFormatException)
                {
                    unconvertible++;
                }

                try
                {
                    outcomes[host] = $"{signIn.Offer(link)}/{signIn.TryComplete(link)}";
                }
                catch (Exception ex)
                {
                    outcomes[host] = "threw " + ex.GetType().Name;
                }
            }

            bool stillWaiting = signIn.IsWaiting && !waiting.IsCompleted;
            string code = world.Authorize(query);
            AppLinkReturnOutcome own = signIn.Offer(new Uri($"{AppLink}?code={Uri.EscapeDataString(code)}&state={state}"));
            bool signedIn = own == AppLinkReturnOutcome.Completed && waiting.GetAwaiter().GetResult().Code == code;
            return new OddHostOutcome(outcomes, unconvertible, stillWaiting, signedIn);
        })
        .TheTest
        .ShouldPass<OddHostOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the links parse and their hosts can't be converted, so the case is real ({outcome.Unconvertible} of {outcome.Outcomes.Count})", outcome.Unconvertible > 0);
            List<string> wrong = outcome.Outcomes.Where(pair => pair.Value != $"{AppLinkReturnOutcome.NotTheRedirect}/False").Select(pair => $"{pair.Key}={pair.Value}").ToList();
            because.ItsTrue($"each is ignored as not the redirect, not thrown ({string.Join(", ", wrong)})", wrong.Count == 0);
            because.ItsTrue("the waiting sign-in keeps waiting", outcome.StillWaiting);
            because.ItsTrue("and still completes with its own link", outcome.SignedIn);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void LeaveTheAddressOutWhenTheBrowserWontOpen()
    {
        When.A<string>("starts an app-link sign-in whose browser can't be opened, with no ShowAuthorizationUri", () => "no browser", (_) =>
        {
            McpWorld world = new McpWorld(new ManualClock(Start));
            OauthServerProfile profile = new OauthDiscovery(new HttpClient(world)).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
            AppLinkSignIn signIn = new AppLinkSignIn(new BrokenBrowser(), AppLink);
            using DpopProofSigner key = DpopProofSigner.Create();
            string message;
            try
            {
                signIn.SignInAsync(profile, ClientId, Scopes, key, TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
                message = "ok";
            }
            catch (OauthClientException ex)
            {
                message = ex.Message;
            }

            return new NoBrowserOutcome(message, signIn.IsWaiting);
        })
        .TheTest
        .ShouldPass<NoBrowserOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the sign-in fails and says the browser couldn't be opened ({outcome.Message})", outcome.Message.StartsWith("Couldn't open a browser", StringComparison.Ordinal));
            because.ItsTrue("without the address or its state, which no longer leads anywhere", !outcome.Message.Contains("state=", StringComparison.Ordinal) && !outcome.Message.Contains("http", StringComparison.OrdinalIgnoreCase));
            because.ItsTrue("and nothing is left waiting", !outcome.Waiting);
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

        public int Opens { get; private set; }

        public void Open(Uri uri)
        {
            Opened = uri;
            Opens++;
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

    /// <summary>A browser that can't be opened.</summary>
    private sealed class BrokenBrowser : IBrowserLauncher
    {
        public void Open(Uri uri)
        {
            throw new InvalidOperationException("No browser is installed.");
        }
    }

    private sealed record OddHostOutcome(Dictionary<string, string> Outcomes, int Unconvertible, bool StillWaiting, bool SignedIn);

    private sealed record NoBrowserOutcome(string Message, bool Waiting);

    private sealed record PhoneOutcome(string Redirect, bool JktSent, bool TokenBoundToDeviceKey, int Tools, bool AllProved, bool RevokedRefreshToken, string? Hint, string? RevokingClient,
        string AfterRevoke, bool KeyDeleted, bool CodeShown);

    private sealed record IgnoreOutcome(bool BeforeAnySignIn, Dictionary<string, bool> Ignored, bool StillWaiting, bool Completed, bool GotTheCode, bool Replayed, bool WaitingAfter);

    private sealed record FailureOutcome(Dictionary<string, string> Results, bool FirstStateIgnored, bool SecondSignedIn);

    private sealed record OfferOutcome(Dictionary<string, AppLinkReturnOutcome> Outcomes, bool StillWaiting, bool SignedIn);

    private sealed record CancelledOutcome(bool Cancelled, int Opens, bool StillWaiting, bool SignedIn);

    private sealed record AddressOutcome(bool UnicodeRefused, AppLinkReturnOutcome AsciiLink, AppLinkReturnOutcome UnicodeLink, string Sent, string Redeemed);

    private sealed record RevocationOutcome(Dictionary<string, string> Results, bool RevokedAccessToken, string? AccessHint, int RefusedCalls, int CallsWithoutEndpoint);
}
