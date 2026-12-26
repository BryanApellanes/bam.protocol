using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Bam.DependencyInjection;
using Bam.Protocol.Client.Mcp;
using Bam.Protocol.Client.Oauth;
using Bam.Protocol.Tests.Unit.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests;

/// <summary>The edges of the MCP client found by the review of bam.protocol#328.</summary>
[UnitTestMenu("MCP client hardening should", "mcph")]
public class McpClientHardeningShould : UnitTestMenuContainer
{
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] Scopes = { "mcp:read", "offline_access" };

    public McpClientHardeningShould(ServiceRegistry serviceRegistry) : base(serviceRegistry)
    {
    }

    [UnitTest]
    public void RefuseRedirectsAndAnswersFromElsewhere()
    {
        When.A<HardeningScenario>("refuses a redirecting token endpoint and an MCP answer from another address", (scenario) =>
            {
                Dictionary<string, string> results = new Dictionary<string, string>();
                McpWorld world = new McpWorld(new ManualClock(Start));
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(world, new FakeBrowser(world), key);
                    foreach (int status in new[] { 307, 302 })
                    {
                        world.TokenRedirectStatus = status;
                        results[status.ToString()] = Message(() => signedIn.Tokens.RefreshAsync(signedIn.First.RefreshToken!).GetAwaiter().GetResult());
                    }

                    world.TokenRedirectStatus = null;
                    world.McpAnswersFromElsewhere = true;
                    McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(signedIn.Session, world)), McpWorld.Resource);
                    results["mcp"] = Message(() => mcp.ListToolsAsync().GetAwaiter().GetResult());
                }

                return new ResultsOutcome(results);
            })
            .TheTest
            .ShouldPass<ResultsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a 307 from the token endpoint is refused ({outcome.Results["307"]})", outcome.Results["307"].Contains("redirect (307)", StringComparison.Ordinal));
                because.ItsTrue($"so is a 302 ({outcome.Results["302"]})", outcome.Results["302"].Contains("redirect (302)", StringComparison.Ordinal));
                because.ItsTrue($"an MCP answer that came from another address is refused ({outcome.Results["mcp"]})", outcome.Results["mcp"].Contains("another address", StringComparison.Ordinal));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepListeningPastIdleAndBrokenConnections()
    {
        When.A<HardeningScenario>("signs in although a connection sits idle and another resets before the callback", (scenario) =>
            {
                McpWorld world = new McpWorld(new ManualClock(Start));
                FakeBrowser browser = new FakeBrowser(world) { IdleConnectionFirst = true, ResetConnectionFirst = true };
                Stopwatch watch = Stopwatch.StartNew();
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    string result;
                    try
                    {
                        result = SignIn(world, browser, key).First.Scope;
                    }
                    catch (Exception ex)
                    {
                        result = ex.GetType().Name + ": " + ex.Message;
                    }
                    finally
                    {
                        browser.Held.ForEach(client => client.Dispose());
                    }

                    return new TimedOutcome(result, watch.Elapsed);
                }
            })
            .TheTest
            .ShouldPass<TimedOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the sign-in finishes ({outcome.Result})", outcome.Result == "mcp:read offline_access");
                because.ItsTrue($"without waiting out the idle connection ({outcome.Elapsed.TotalSeconds:0.0} s)", outcome.Elapsed < TimeSpan.FromSeconds(4));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseACallbackFromAnotherIssuer()
    {
        When.A<HardeningScenario>("checks iss on the callback (RFC 9207), before acting on an error", (scenario) =>
            {
                Dictionary<string, string> results = new Dictionary<string, string>();
                results["same"] = Attempt(new McpWorld(new ManualClock(Start)) { AdvertiseIss = true }, browser => browser.Iss = McpWorld.Issuer);
                results["other"] = Attempt(new McpWorld(new ManualClock(Start)), browser => browser.Iss = "https://evil.test");
                results["missing"] = Attempt(new McpWorld(new ManualClock(Start)) { AdvertiseIss = true }, browser => { });
                results["error"] = Attempt(new McpWorld(new ManualClock(Start)), browser => { browser.Iss = "https://evil.test"; browser.Error = "access_denied"; });
                return new ResultsOutcome(results);
            })
            .TheTest
            .ShouldPass<ResultsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the discovered issuer is accepted ({outcome.Results["same"]})", outcome.Results["same"] == "ok");
                because.ItsTrue($"another issuer is refused ({outcome.Results["other"]})", outcome.Results["other"].Contains("issuer https://evil.test", StringComparison.Ordinal));
                because.ItsTrue($"a missing iss is refused when the server says it sends one ({outcome.Results["missing"]})", outcome.Results["missing"].Contains("without naming its issuer", StringComparison.Ordinal));
                because.ItsTrue($"iss is checked before an error is believed ({outcome.Results["error"]})", outcome.Results["error"].Contains("issuer https://evil.test", StringComparison.Ordinal));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void GiveUpOnAStalledOrBrokenReply()
    {
        When.A<HardeningScenario>("puts a time limit on the body, not just the headers, and reports a cut-off reply", (scenario) =>
            {
                Dictionary<string, string> results = new Dictionary<string, string>();
                McpWorld world = new McpWorld(new ManualClock(Start));
                Stopwatch watch;
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(world, new FakeBrowser(world), key);
                    DpopTokenClient impatient = new DpopTokenClient(new HttpClient(world) { Timeout = TimeSpan.FromSeconds(1) }, signedIn.Profile, signedIn.ClientId, key, world.Clock);
                    world.StallTokenBody = true;
                    watch = Stopwatch.StartNew();
                    results["stalled"] = Message(() => impatient.RefreshAsync(signedIn.First.RefreshToken!).GetAwaiter().GetResult());
                    TimeSpan stalled = watch.Elapsed;
                    world.StallTokenBody = false;
                    world.CutTokenBody = true;
                    results["cut"] = Message(() => impatient.RefreshAsync(signedIn.First.RefreshToken!).GetAwaiter().GetResult());
                    world.CutTokenBody = false;

                    McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(signedIn.Session, world)), McpWorld.Resource) { RequestTimeout = TimeSpan.FromSeconds(1) };
                    world.StallMcpBody = true;
                    watch = Stopwatch.StartNew();
                    results["mcp"] = Message(() => mcp.ListToolsAsync().GetAwaiter().GetResult());
                    results["timing"] = (stalled < TimeSpan.FromSeconds(4) && watch.Elapsed < TimeSpan.FromSeconds(4)) ? "prompt" : $"slow {stalled.TotalSeconds:0.0}/{watch.Elapsed.TotalSeconds:0.0}";
                }

                return new ResultsOutcome(results);
            })
            .TheTest
            .ShouldPass<ResultsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a token reply that stalls mid-body times out as a sign-in error ({outcome.Results["stalled"]})", outcome.Results["stalled"].StartsWith("OauthClientException", StringComparison.Ordinal) && outcome.Results["stalled"].Contains("didn't answer in time", StringComparison.Ordinal));
                because.ItsTrue($"a reply cut off mid-body is reported ({outcome.Results["cut"]})", outcome.Results["cut"].StartsWith("OauthClientException", StringComparison.Ordinal) && outcome.Results["cut"].Contains("cut off", StringComparison.Ordinal));
                because.ItsTrue($"an MCP answer that stalls times out ({outcome.Results["mcp"]})", outcome.Results["mcp"].StartsWith("McpClientException", StringComparison.Ordinal) && outcome.Results["mcp"].Contains("didn't answer within", StringComparison.Ordinal));
                because.ItsTrue($"both within their limits ({outcome.Results["timing"]})", outcome.Results["timing"] == "prompt");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void LetAStartedRefreshFinishAndShareIt()
    {
        When.A<HardeningScenario>("refreshes once for concurrent callers and keeps a refresh whose caller gave up", (scenario) =>
            {
                ManualClock clock = new ManualClock(Start);
                McpWorld world = new McpWorld(clock);
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(world, new FakeBrowser(world), key);
                    clock.Advance(TimeSpan.FromSeconds(590));
                    world.RefreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (CancellationTokenSource giveUp = new CancellationTokenSource())
                    {
                        Task<string> first = signedIn.Session.GetAccessTokenAsync(giveUp.Token);
                        Task<string> second = signedIn.Session.GetAccessTokenAsync();
                        giveUp.Cancel();
                        bool firstCancelled = Catch(() => first.GetAwaiter().GetResult()) is OperationCanceledException;
                        world.RefreshGate.SetResult();
                        string secondToken = second.GetAwaiter().GetResult();
                        string third = signedIn.Session.GetAccessTokenAsync().GetAwaiter().GetResult();
                        return new RefreshOutcome(firstCancelled, world.Refreshes, world.PresentedRefreshTokens.Distinct().Count() == world.PresentedRefreshTokens.Count,
                            secondToken == third && secondToken != signedIn.First.AccessToken, signedIn.Session.Current.RefreshToken != signedIn.First.RefreshToken);
                    }
                }
            })
            .TheTest
            .ShouldPass<RefreshOutcome>((because, outcome) =>
            {
                because.ItsTrue("the caller that gave up stops waiting", outcome.FirstCancelled);
                because.ItsTrue($"one refresh serves every caller ({outcome.Refreshes})", outcome.Refreshes == 1);
                because.ItsTrue("no refresh token is presented twice", outcome.NoReuse);
                because.ItsTrue("the refreshed token is kept and handed out", outcome.Kept);
                because.ItsTrue("and so is the rotated refresh token", outcome.Rotated);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void StartANewSessionAfterOneEndsAndCloseIt()
    {
        When.A<HardeningScenario>("starts over without the dead session id after a 404, and sends DELETE on close", (scenario) =>
            {
                McpWorld world = new McpWorld(new ManualClock(Start));
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(world, new FakeBrowser(world), key);
                    McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(signedIn.Session, world)), McpWorld.Resource);
                    mcp.ListToolsAsync().GetAwaiter().GetResult();
                    world.EndSessions = true;
                    string ended = Message(() => mcp.ListToolsAsync().GetAwaiter().GetResult());
                    string? idAfterEnd = mcp.SessionId;
                    int tools = mcp.ListToolsAsync().GetAwaiter().GetResult().Count;
                    string? newId = mcp.SessionId;
                    mcp.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    string? idAfterClose = mcp.SessionId;
                    mcp.CloseAsync().GetAwaiter().GetResult();

                    McpHttpClient refusing = new McpHttpClient(new HttpClient(new DpopHttpHandler(signedIn.Session, world)), McpWorld.Resource);
                    refusing.ListToolsAsync().GetAwaiter().GetResult();
                    world.DeleteAnswer = HttpStatusCode.MethodNotAllowed;
                    string notAllowed = Message(() => { refusing.CloseAsync().GetAwaiter().GetResult(); return "closed"; });
                    return new SessionOutcome(ended, idAfterEnd, tools, newId, world.Initializations, string.Join(",", world.DeletedSessions), idAfterClose, notAllowed);
                }
            })
            .TheTest
            .ShouldPass<SessionOutcome>((because, outcome) =>
            {
                because.ItsTrue($"an ended session is reported ({outcome.Ended})", outcome.Ended.Contains("ended this session", StringComparison.Ordinal));
                because.ItsTrue("and its id is dropped", outcome.IdAfterEnd is null);
                because.ItsTrue($"the next call starts a new session without the old id ({outcome.NewId})", outcome.Tools == 2 && outcome.NewId == "session-2");
                because.ItsTrue($"closing sends DELETE with the session id, once ({outcome.Deleted})", outcome.Deleted == "session-2,session-3");
                because.ItsTrue("and forgets it", outcome.IdAfterClose is null);
                because.ItsTrue($"a server that doesn't allow DELETE is fine ({outcome.NotAllowed})", outcome.NotAllowed == "closed");
                because.ItsTrue($"three sessions were opened in all, one per start ({outcome.Initializations})", outcome.Initializations == 3);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReadPastServerRequestsAndKeepServerTextPrintable()
    {
        When.A<HardeningScenario>("skips the server's own requests in an event stream and strips control characters from its messages", (scenario) =>
            {
                McpWorld world = new McpWorld(new ManualClock(Start)) { AnswerWithEvents = true, ServerRequestsFirst = true };
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(world, new FakeBrowser(world), key);
                    McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(signedIn.Session, world)), McpWorld.Resource);
                    int tools = mcp.ListToolsAsync().GetAwaiter().GetResult().Count;
                    world.ServerRequestsFirst = false;
                    world.AnswerWithEvents = false;
                    string escaped = Message(() => mcp.CallToolAsync("escape", new JsonObject()).GetAwaiter().GetResult());
                    return new PrintableOutcome(tools, escaped, escaped.Any(c => char.IsControl(c) || c == '‮'));
                }
            })
            .TheTest
            .ShouldPass<PrintableOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the answer is found past a same-numbered server request and string ids ({outcome.Tools})", outcome.Tools == 2);
                because.ItsTrue($"the server's message is kept ({outcome.Message})", outcome.Message.Contains("owned", StringComparison.Ordinal));
                because.ItsTrue("without escape, bell or direction characters", !outcome.HasControl);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseWhatTheSpecSaysToRefuseAndSendTheResourceAsWritten()
    {
        When.A<HardeningScenario>("refuses absent PKCE, a remote server's loopback endpoint, a Bearer token and an unknown resource", (scenario) =>
            {
                Dictionary<string, string> results = new Dictionary<string, string>();
                results["pkce"] = Discover(new McpWorld(new ManualClock(Start)) { OmitPkceMethods = true });
                results["loopback"] = Discover(new McpWorld(new ManualClock(Start)) { TokenEndpointOverride = "http://127.0.0.1:9/token" });
                results["escapedEndpoint"] = Discover(new McpWorld(new ManualClock(Start)) { TokenEndpointOverride = "http://x.test/\u001b]0;t\u0007" });
                McpWorld junk = new McpWorld(new ManualClock(Start)) { AnswerWithEvents = true };
                McpWorld newline = new McpWorld(new ManualClock(Start)) { ProtocolVersionAnswer = "2025-11-25\nX-Evil: 1" };
                using (DpopProofSigner other = DpopProofSigner.Create())
                {
                    SignedIn junkSignedIn = SignIn(junk, new FakeBrowser(junk), other);
                    McpHttpClient junkClient = new McpHttpClient(new HttpClient(new DpopHttpHandler(junkSignedIn.Session, junk)), McpWorld.Resource);
                    junkClient.ListToolsAsync().GetAwaiter().GetResult();
                    junk.UnreadableEvents = McpHttpClient.MaxUnreadableEvents;
                    results["someJunk"] = junkClient.ListToolsAsync().GetAwaiter().GetResult().Count.ToString();
                    junk.UnreadableEvents = McpHttpClient.MaxUnreadableEvents + 1;
                    results["tooMuchJunk"] = Message(() => junkClient.ListToolsAsync().GetAwaiter().GetResult());

                    SignedIn newlineSignedIn = SignIn(newline, new FakeBrowser(newline), other);
                    results["newlineVersion"] = Message(() => new McpHttpClient(new HttpClient(new DpopHttpHandler(newlineSignedIn.Session, newline)), McpWorld.Resource).ListToolsAsync().GetAwaiter().GetResult());
                }

                results["escapedMetadata"] = Discover(new McpWorld(new ManualClock(Start)) { ResourceMetadataHint = "https://mcp.test/m\u001b]0;t\u0007" });
                results["target"] = Attempt(new McpWorld(new ManualClock(Start)) { MetadataResource = "https://mcp.test/mcp/" }, browser => { });

                McpWorld world = new McpWorld(new ManualClock(Start));
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(world, new FakeBrowser(world), key);
                    HttpClient bearer = new HttpClient(world);
                    bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", signedIn.First.AccessToken);
                    results["bearer"] = Message(() => new McpHttpClient(bearer, McpWorld.Resource).ListToolsAsync().GetAwaiter().GetResult());

                    OauthServerProfile root = signedIn.Profile with { ResourceMetadata = signedIn.Profile.ResourceMetadata with { Resource = "https://mcp.test" } };
                    Uri authorize = LoopbackSignIn.AuthorizationUri(root, "dyn_1", new Uri("http://127.0.0.1:1/callback"), Scopes, PkceChallenge.Create(), "state", key);
                    results["root"] = LoopbackRedirect.Query(authorize.PathAndQuery)["resource"];
                    PkceChallenge pkce = PkceChallenge.Create();
                    results["pkceText"] = pkce.ToString().Contains(pkce.Verifier, StringComparison.Ordinal) ? "shows the verifier" : "hidden";
                }

                return new ResultsOutcome(results);
            })
            .TheTest
            .ShouldPass<ResultsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a server that doesn't list PKCE methods is refused ({outcome.Results["pkce"]})", outcome.Results["pkce"].Contains("PKCE S256", StringComparison.Ordinal));
                because.ItsTrue($"a remote server's plain-http loopback endpoint is refused ({outcome.Results["loopback"]})", outcome.Results["loopback"].Contains("isn't https", StringComparison.Ordinal));
                because.ItsTrue($"an endpoint carrying an escape sequence is refused without it ({outcome.Results["escapedEndpoint"]})", outcome.Results["escapedEndpoint"].Contains("isn't https", StringComparison.Ordinal) && !outcome.Results["escapedEndpoint"].Any(char.IsControl));
                because.ItsTrue($"an event stream may carry up to the limit of events that aren't JSON ({outcome.Results["someJunk"]})", outcome.Results["someJunk"] == "2");
                because.ItsTrue($"and one more is given up on ({outcome.Results["tooMuchJunk"]})", outcome.Results["tooMuchJunk"].Contains("weren't JSON", StringComparison.Ordinal));
                because.ItsTrue($"a protocol version that can't go in a header is refused as an MCP error ({outcome.Results["newlineVersion"]})", outcome.Results["newlineVersion"].StartsWith("McpClientException", StringComparison.Ordinal) && outcome.Results["newlineVersion"].Contains("protocol version", StringComparison.Ordinal) && !outcome.Results["newlineVersion"].Any(char.IsControl));
                because.ItsTrue($"so is a metadata address that answers 404 ({outcome.Results["escapedMetadata"]})", outcome.Results["escapedMetadata"].Contains("answered 404", StringComparison.Ordinal) && !outcome.Results["escapedMetadata"].Any(char.IsControl));
                because.ItsTrue($"a resource the server doesn't know is reported ({outcome.Results["target"]})", outcome.Results["target"].Contains("invalid_target", StringComparison.Ordinal));
                because.ItsTrue($"a Bearer token is refused as a sign-in problem ({outcome.Results["bearer"]})", outcome.Results["bearer"].Contains("invalid_token", StringComparison.Ordinal));
                because.ItsTrue($"a resource at a host's root is sent as written ({outcome.Results["root"]})", outcome.Results["root"] == "https://mcp.test");
                because.ItsTrue($"a PKCE pair's text leaves out the verifier ({outcome.Results["pkceText"]})", outcome.Results["pkceText"] == "hidden");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheTokenGoodForALongCallAndOpenOneSession()
    {
        When.A<HardeningScenario>("refreshes before a tool call that could outlast its token, without refreshing on every call, opens one session for two first calls, and takes a large tool answer", (scenario) =>
            {
                Dictionary<string, string> results = new Dictionary<string, string>();
                ManualClock clock = new ManualClock(Start);
                McpWorld world = new McpWorld(clock);
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(world, new FakeBrowser(world), key);
                    McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(signedIn.Session, world)), McpWorld.Resource);
                    clock.Advance(TimeSpan.FromMinutes(7));
                    mcp.ListToolsAsync().GetAwaiter().GetResult();
                    results["listRefreshes"] = world.Refreshes.ToString();
                    McpToolResult approved = mcp.CallToolAsync("approval", new JsonObject()).GetAwaiter().GetResult();
                    results["approved"] = approved.Content.Single().Text ?? "(no text)";
                    results["callRefreshes"] = world.Refreshes.ToString();

                    // 2.5 minutes of token left: a longer lifetime is wished for but can't be had.
                    clock.Advance(TimeSpan.FromMinutes(3.5));
                    DpopTokenSession noRefresh = new DpopTokenSession(signedIn.Tokens, signedIn.Session.Current with { RefreshToken = null }, key, clock);
                    McpHttpClient withoutRefresh = new McpHttpClient(new HttpClient(new DpopHttpHandler(noRefresh, world)), McpWorld.Resource);
                    results["noRefreshCall"] = Message(() => withoutRefresh.CallToolAsync("directory_list", new JsonObject()).GetAwaiter().GetResult().Content.Single().Text ?? "(no text)");
                    results["cutOff"] = Message(() => withoutRefresh.CallToolAsync("approval", new JsonObject()).GetAwaiter().GetResult());
                    world.TokenRedirectStatus = 302;
                    int refreshesBefore = world.Refreshes;
                    results["endpointDown"] = Message(() => mcp.CallToolAsync("directory_list", new JsonObject()).GetAwaiter().GetResult().Content.Single().Text ?? "(no text)");

                    // 30 seconds left: inside the margin, both have to refuse.
                    clock.Advance(TimeSpan.FromMinutes(2));
                    results["noRefreshLate"] = Message(() => withoutRefresh.CallToolAsync("directory_list", new JsonObject()).GetAwaiter().GetResult().Content.Single().Text ?? "(no text)");
                    results["endpointDownLate"] = Message(() => mcp.CallToolAsync("directory_list", new JsonObject()).GetAwaiter().GetResult().Content.Single().Text ?? "(no text)");
                    world.TokenRedirectStatus = null;
                    results["refreshesWhileDown"] = (world.Refreshes - refreshesBefore).ToString();

                    results["big"] = mcp.CallToolAsync("big", new JsonObject()).GetAwaiter().GetResult().Content.Single().Text?.Length.ToString() ?? "(no text)";
                }

                McpWorld shortTokens = new McpWorld(new ManualClock(Start)) { TokenLifetimeSeconds = 180 };
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(shortTokens, new FakeBrowser(shortTokens), key);
                    McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(signedIn.Session, shortTokens)), McpWorld.Resource);
                    for (int call = 0; call < 3; call++)
                    {
                        mcp.CallToolAsync("directory_list", new JsonObject()).GetAwaiter().GetResult();
                    }

                    results["shortRefreshes"] = shortTokens.Refreshes.ToString();
                }

                McpWorld gated = new McpWorld(new ManualClock(Start));
                using (DpopProofSigner key = DpopProofSigner.Create())
                {
                    SignedIn signedIn = SignIn(gated, new FakeBrowser(gated), key);
                    McpHttpClient mcp = new McpHttpClient(new HttpClient(new DpopHttpHandler(signedIn.Session, gated)), McpWorld.Resource);
                    gated.InitializeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Task<IReadOnlyList<McpTool>> first = Task.Run(() => mcp.ListToolsAsync());
                    Task<IReadOnlyList<McpTool>> second = Task.Run(() => mcp.ListToolsAsync());
                    Thread.Sleep(200);
                    gated.InitializeGate.SetResult();
                    Task.WhenAll(first, second).GetAwaiter().GetResult();
                    results["initializations"] = gated.Initializations.ToString();
                }

                return new ResultsOutcome(results);
            })
            .TheTest
            .ShouldPass<ResultsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a quick call with 3 minutes of token left doesn't refresh ({outcome.Results["listRefreshes"]})", outcome.Results["listRefreshes"] == "0");
                because.ItsTrue($"a tool call that may run 5 minutes refreshes first ({outcome.Results["callRefreshes"]})", outcome.Results["callRefreshes"] == "1");
                because.ItsTrue($"so a 4-minute approval finishes ({outcome.Results["approved"]})", outcome.Results["approved"].StartsWith("approval", StringComparison.Ordinal));
                because.ItsTrue($"with no refresh token and 2.5 minutes left, a tool call still goes out ({outcome.Results["noRefreshCall"]})", outcome.Results["noRefreshCall"].StartsWith("directory_list", StringComparison.Ordinal));
                because.ItsTrue($"and the stand-in's gate cuts a 4-minute call off at the token's expiry ({outcome.Results["cutOff"]})", outcome.Results["cutOff"].Contains("cut off", StringComparison.Ordinal));
                because.ItsTrue($"with the token endpoint failing, a tool call uses the token held ({outcome.Results["endpointDown"]})", outcome.Results["endpointDown"].StartsWith("directory_list", StringComparison.Ordinal));
                because.ItsTrue($"inside the last minute, no refresh token is refused ({outcome.Results["noRefreshLate"]})", outcome.Results["noRefreshLate"].Contains("no refresh token", StringComparison.Ordinal));
                because.ItsTrue($"and so is a failing token endpoint ({outcome.Results["endpointDownLate"]})", outcome.Results["endpointDownLate"].Contains("redirect (302)", StringComparison.Ordinal));
                because.ItsTrue($"no refresh succeeded while the endpoint was down ({outcome.Results["refreshesWhileDown"]})", outcome.Results["refreshesWhileDown"] == "0");
                because.ItsTrue($"tokens shorter than the call's limit refresh once, not on every call ({outcome.Results["shortRefreshes"]})", outcome.Results["shortRefreshes"] == "1");
                because.ItsTrue($"two first calls open one session ({outcome.Results["initializations"]})", outcome.Results["initializations"] == "1");
                because.ItsTrue($"a tool answer over 256 KiB is taken ({outcome.Results["big"]})", outcome.Results["big"] == (300 * 1024).ToString());
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static SignedIn SignIn(McpWorld world, FakeBrowser browser, DpopProofSigner key)
    {
        HttpClient http = new HttpClient(world);
        OauthServerProfile profile = new OauthDiscovery(http).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult();
        using (LoopbackRedirect redirect = LoopbackRedirect.Start())
        {
            PublicClientRegistration registration = new PublicClientRegistrar(http).RegisterAsync(profile, "bam", redirect.Uri, Scopes).GetAwaiter().GetResult();
            LoopbackSignInResult result = new LoopbackSignIn(browser)
                .SignInAsync(redirect, profile, registration.ClientId!, Scopes, key, TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
            DpopTokenClient tokens = new DpopTokenClient(http, profile, registration.ClientId!, key, world.Clock);
            OauthTokens first = tokens.RedeemAsync(result.Code, result.Verifier, result.RedirectUri).GetAwaiter().GetResult();
            return new SignedIn(profile, registration.ClientId!, tokens, first, new DpopTokenSession(tokens, first, key, world.Clock));
        }
    }

    private static string Attempt(McpWorld world, Action<FakeBrowser> arrange)
    {
        FakeBrowser browser = new FakeBrowser(world);
        arrange(browser);
        using (DpopProofSigner key = DpopProofSigner.Create())
        {
            string message = Message(() => SignIn(world, browser, key));
            return message.StartsWith("SignedIn", StringComparison.Ordinal) ? "ok" : message;
        }
    }

    private static string Discover(McpWorld world)
    {
        return Message(() => new OauthDiscovery(new HttpClient(world)).DiscoverAsync(McpWorld.Resource).GetAwaiter().GetResult());
    }

    private static string Message<T>(Func<T> action)
    {
        try
        {
            return action()?.ToString() ?? "null";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + ": " + ex.Message;
        }
    }

    private static Exception? Catch(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    public sealed class HardeningScenario
    {
    }

    private sealed record SignedIn(OauthServerProfile Profile, string ClientId, DpopTokenClient Tokens, OauthTokens First, DpopTokenSession Session);

    private sealed record ResultsOutcome(Dictionary<string, string> Results);

    private sealed record TimedOutcome(string Result, TimeSpan Elapsed);

    private sealed record RefreshOutcome(bool FirstCancelled, int Refreshes, bool NoReuse, bool Kept, bool Rotated);

    private sealed record SessionOutcome(string Ended, string? IdAfterEnd, int Tools, string? NewId, int Initializations, string Deleted, string? IdAfterClose, string NotAllowed);

    private sealed record PrintableOutcome(int Tools, string Message, bool HasControl);
}
