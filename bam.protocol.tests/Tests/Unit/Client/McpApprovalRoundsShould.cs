using System.Text.Json.Nodes;
using Bam.DependencyInjection;
using Bam.Protocol.Client.Mcp;
using Bam.Protocol.Tests.Unit.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests;

/// <summary>
/// The MCP client carries a tool call through an approval (bam.protocol#363): MCP 2026-07-28 "input required" rounds, the
/// 2025-11-25 <c>elicitation/create</c> form, the link shown once and only when it's on the server's own host, the state
/// sent back unchanged, 429 back-off, Ctrl+C sending cancel once, and each ending read once.
/// </summary>
[UnitTestMenu("MCP approval rounds should", "mcpa")]
public class McpApprovalRoundsShould : UnitTestMenuContainer
{
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    public McpApprovalRoundsShould(ServiceRegistry serviceRegistry) : base(serviceRegistry)
    {
    }

    [UnitTest]
    public void ShowTheLinkOnceThenRetryWithTheStateUntilTheCallRuns()
    {
        When.A<RoundsScenario>("asks for 2026-07-28 with URL elicitation, shows the link once, and retries with the state alone until the call runs", (scenario) =>
            {
                StandInApprovalServer server = new StandInApprovalServer { StateOnlyRounds = 3 };
                RecordingPresenter presenter = new RecordingPresenter();
                McpToolCallOutcome outcome = Runner(server, presenter).CallAsync("t", new JsonObject { ["path"] = "x" }).GetAwaiter().GetResult();
                StandInApprovalServer repeating = new StandInApprovalServer { StateOnlyRounds = 4, LinkEveryRound = true };
                RecordingPresenter repeatingPresenter = new RecordingPresenter();
                Runner(repeating, repeatingPresenter).CallAsync("t", new JsonObject()).GetAwaiter().GetResult();
                JsonObject first = server.ToolCalls[0];
                return new LinkRoundsOutcome(outcome, presenter, server.Methods.ToList(), server.ToolCalls.Select(call => call["requestState"]?.GetValue<string>()).ToList(),
                    server.ToolCalls.Select(call => call["inputResponses"]?.ToJsonString()).ToList(),
                    first["_meta"]?["io.modelcontextprotocol/protocolVersion"]?.GetValue<string>(), first["_meta"]?["io.modelcontextprotocol/clientCapabilities"]?.ToJsonString(),
                    server.ToolCallHeaders[0].GetValueOrDefault("MCP-Protocol-Version"), server.ToolCallHeaders[0].GetValueOrDefault("Mcp-Method"), server.ToolCallHeaders[0].GetValueOrDefault("Mcp-Name"),
                    server.ToolCalls.All(call => call["arguments"]?.ToJsonString() == "{\"path\":\"x\"}"), server.Runs, server.State, repeatingPresenter.Links.Count, repeating.ToolCalls.Count);
            })
            .TheTest
            .ShouldPass<LinkRoundsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"it asks for 2026-07-28 with server/discover and never opens a session ({string.Join(",", outcome.Methods)})", outcome.Methods.First() == "server/discover" && !outcome.Methods.Contains("initialize"));
                because.ItsTrue($"each request names 2026-07-28 in _meta ({outcome.MetaVersion}) and the header ({outcome.HeaderVersion})", outcome.MetaVersion == "2026-07-28" && outcome.HeaderVersion == "2026-07-28");
                because.ItsTrue($"and routes on Mcp-Method and Mcp-Name ({outcome.HeaderMethod} {outcome.HeaderName})", outcome.HeaderMethod == "tools/call" && outcome.HeaderName == "t");
                because.ItsTrue($"and declares URL elicitation ({outcome.Capabilities})", outcome.Capabilities == "{\"elicitation\":{\"url\":{}}}");
                because.ItsTrue($"the link is shown once ({outcome.Presenter.Links.Count})", outcome.Presenter.Links.Count == 1 && outcome.Presenter.Links[0] == "https://mcp.test/approvals/a-1");
                because.ItsTrue($"even when every round sends it again ({outcome.RepeatedLinks} shown over {outcome.RepeatedPosts} rounds)", outcome.RepeatedLinks == 1 && outcome.RepeatedPosts == 6);
                because.ItsTrue($"it took the link round, three state-only rounds and the result ({outcome.Outcome.Rounds})", outcome.Outcome.Rounds == 5 && outcome.States.Count == 5);
                because.ItsTrue("the first call carries no state", outcome.States[0] is null);
                because.ItsTrue($"every retry sends the state exactly as received ({string.Join(" | ", outcome.States.Skip(1))})", outcome.States.Skip(1).All(state => state == outcome.SentState));
                because.ItsTrue($"the retry after the link answers accept, and later retries carry the state alone ({string.Join(" | ", outcome.Answers)})",
                    outcome.Answers[1] == "{\"approval\":{\"action\":\"accept\"}}" && outcome.Answers[0] is null && outcome.Answers.Skip(2).All(answer => answer is null));
                because.ItsTrue("every round sends the same arguments", outcome.SameArguments);
                because.ItsTrue($"the call ran once and its result came back ({outcome.Outcome.Ending})", outcome.Runs == 1 && outcome.Outcome.Ending == McpCallEnding.Ran && outcome.Outcome.Result.Content.Single().Text == "ran");
                because.ItsTrue("no owner notice for a call with a link", outcome.Presenter.OwnerNotices == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ReadEachEndingOnceAndNeverCallAgain()
    {
        When.A<RoundsScenario>("reads denied, declined, timed out, restarted, already ran, sign-in ended and not waiting from the server's answer, and sends nothing after", (scenario) =>
            {
                Dictionary<string, string> endings = new Dictionary<string, string>
                {
                    [StandInApprovalServer.Denied] = nameof(McpCallEnding.Denied),
                    [StandInApprovalServer.Declined] = nameof(McpCallEnding.Declined),
                    [StandInApprovalServer.TimedOut] = nameof(McpCallEnding.TimedOut),
                    [StandInApprovalServer.Restarted] = nameof(McpCallEnding.Restarted),
                    [StandInApprovalServer.AlreadyRanText] = nameof(McpCallEnding.AlreadyRan),
                    [StandInApprovalServer.SignInEnded] = nameof(McpCallEnding.SignInEnded),
                    [StandInApprovalServer.NotWaiting] = nameof(McpCallEnding.NotWaiting)
                };
                List<EndingRow> rows = new List<EndingRow>();
                foreach (KeyValuePair<string, string> ending in endings)
                {
                    StandInApprovalServer server = new StandInApprovalServer { StateOnlyRounds = 1, Ending = ending.Key };
                    McpToolCallOutcome outcome = Runner(server, new RecordingPresenter()).CallAsync("t", new JsonObject()).GetAwaiter().GetResult();
                    rows.Add(new EndingRow(ending.Value, outcome.Ending.ToString(), outcome.IsRefused, server.ToolCalls.Count, server.Runs));
                }

                return new EndingsOutcome(rows);
            })
            .TheTest
            .ShouldPass<EndingsOutcome>((because, outcome) =>
            {
                foreach (EndingRow row in outcome.Rows)
                {
                    because.ItsTrue($"{row.Expected} is read as {row.Read}", row.Read == row.Expected);
                    because.ItsTrue($"{row.Expected} is a refusal", row.Refused);
                    because.ItsTrue($"{row.Expected} ends after the link round, one state-only round and the ending ({row.Posts} posts)", row.Posts == 3);
                    because.ItsTrue($"{row.Expected} never ran the tool", row.Runs == 0);
                }
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseALinkOffTheServersHost()
    {
        When.A<RoundsScenario>("neither shows nor opens a link that isn't https on the MCP server's own host, declines it, and stops", (scenario) =>
            {
                string[] bad = { "http://mcp.test/approvals/a-1", "https://evil.test/approvals/a-1", "https://mcp.test.evil.test/approvals/a-1", "https://user@mcp.test/approvals/a-1",
                    "https://mcp.test:8443/approvals/a-1", "javascript:alert(1)", "https://mcp.test/approvals/a-1\u001b[0m", "/approvals/a-1" };
                List<RefusedRow> rows = new List<RefusedRow>();
                foreach (string link in bad)
                {
                    foreach (bool latest in new[] { true, false })
                    {
                        StandInApprovalServer server = new StandInApprovalServer { Link = link, Latest = latest };
                        RecordingPresenter presenter = new RecordingPresenter();
                        string error = Message(() => Runner(server, presenter).CallAsync("t", new JsonObject()).GetAwaiter().GetResult());
                        rows.Add(new RefusedRow(link + (latest ? " (2026-07-28)" : " (2025-11-25)"), presenter.Links.Count, presenter.Refused.Count, error,
                            server.RetryAnswers.Concat(server.ElicitationAnswers).ToList(), server.Runs));
                    }
                }

                Uri endpoint = StandInApprovalServer.Endpoint;
                bool goodAccepted = McpApprovalLink.Check(endpoint, "https://MCP.test/approvals/a-1")?.AbsoluteUri == "https://mcp.test/approvals/a-1";
                return new RefusedOutcome(rows, goodAccepted);
            })
            .TheTest
            .ShouldPass<RefusedOutcome>((because, outcome) =>
            {
                because.ItsTrue("an https link on the server's host (any case) is a link", outcome.GoodAccepted);
                foreach (RefusedRow row in outcome.Rows)
                {
                    because.ItsTrue($"{row.Link} is never shown", row.Shown == 0);
                    because.ItsTrue($"{row.Link} is refused once ({row.Refused})", row.Refused == 1);
                    because.ItsTrue($"{row.Link} stops the call with a reason ({row.Error})", row.Error.Contains("isn't an https link on its own host", StringComparison.Ordinal));
                    because.ItsTrue($"{row.Link} is declined, never accepted ({string.Join(",", row.Answers)})", row.Answers.Contains("decline") && !row.Answers.Contains("accept"));
                    because.ItsTrue($"{row.Link} ran nothing", row.Runs == 0);
                }
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SendCancelOnceWhenStopped()
    {
        When.A<RoundsScenario>("sends cancel once, with the state as received, when the person stops a call that waits (2026-07-28 and 2025-11-25)", (scenario) =>
            {
                List<CancelRow> rows = new List<CancelRow>();
                foreach (bool latest in new[] { true, false })
                {
                    StandInApprovalServer server = new StandInApprovalServer { Latest = latest, StateOnlyRounds = -1, Hold = TimeSpan.FromSeconds(30), HoldLegacyForever = true };
                    using (CancellationTokenSource stop = new CancellationTokenSource())
                    {
                        RecordingPresenter presenter = new RecordingPresenter { OnLink = () => stop.CancelAfter(TimeSpan.FromMilliseconds(300)) };
                        McpHttpClient client = new McpHttpClient(new HttpClient(server), StandInApprovalServer.Endpoint) { PreferLatestProtocol = latest, ToolCallTimeout = TimeSpan.FromSeconds(20) };
                        McpToolCallRunner runner = new McpToolCallRunner(client, presenter, TimeProvider.System) { Delay = (delay, token) => Task.CompletedTask, MaxWait = TimeSpan.FromSeconds(20) };
                        string thrown = "nothing";
                        try
                        {
                            runner.CallAsync("t", new JsonObject(), stop.Token).GetAwaiter().GetResult();
                        }
                        catch (Exception ex)
                        {
                            thrown = ex.GetType().Name;
                        }

                        string? lastState = server.ToolCalls.Last()["requestState"]?.GetValue<string>();
                        rows.Add(new CancelRow(latest ? "2026-07-28" : "2025-11-25", thrown, presenter.Cancellings, server.RetryAnswers.Count(answer => answer == "cancel"),
                            latest ? lastState == server.State : lastState is null, server.Runs));
                    }
                }

                return new CancelOutcome(rows);
            })
            .TheTest
            .ShouldPass<CancelOutcome>((because, outcome) =>
            {
                foreach (CancelRow row in outcome.Rows)
                {
                    because.ItsTrue($"{row.Version}: the wait ends as cancelled ({row.Thrown})", row.Thrown.Contains("Cancel", StringComparison.Ordinal));
                    because.ItsTrue($"{row.Version}: the person is told once ({row.Notices})", row.Notices == 1);
                    because.ItsTrue($"{row.Version}: cancel is sent once ({row.CancelsSent})", row.CancelsSent == 1);
                    because.ItsTrue($"{row.Version}: with the state as received (or none, for a call held without one)", row.StateKept);
                    because.ItsTrue($"{row.Version}: nothing ran", row.Runs == 0);
                }
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void WaitForTheOwnerWithoutALink()
    {
        When.A<RoundsScenario>("shows no link for a production call, says it waits for the owner, and keeps retrying with the state", (scenario) =>
            {
                StandInApprovalServer server = new StandInApprovalServer { Production = true, StateOnlyRounds = 3 };
                RecordingPresenter presenter = new RecordingPresenter();
                McpToolCallOutcome outcome = Runner(server, presenter).CallAsync("t", new JsonObject()).GetAwaiter().GetResult();
                return new OwnerOutcome(presenter.Links.Count, presenter.OwnerNotices, outcome.Ending.ToString(), server.ToolCalls.Skip(1).All(call => call["requestState"]?.GetValue<string>() == server.State), server.RetryAnswers.Count);
            })
            .TheTest
            .ShouldPass<OwnerOutcome>((because, outcome) =>
            {
                because.ItsTrue("no link is shown", outcome.Links == 0);
                because.ItsTrue($"it says once that it waits for the owner ({outcome.OwnerNotices})", outcome.OwnerNotices == 1);
                because.ItsTrue("every retry carries the state", outcome.StateEveryRetry);
                because.ItsTrue($"and no answer, since nothing was asked ({outcome.Answers})", outcome.Answers == 0);
                because.ItsTrue($"the call ends when the owner approves ({outcome.Ending})", outcome.Ending == nameof(McpCallEnding.Ran));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void WorkWithAnOlderServer()
    {
        When.A<RoundsScenario>("falls back to 2025-11-25 when server/discover is refused, and answers its elicitation/create on the call's stream", (scenario) =>
            {
                List<OlderRow> rows = new List<OlderRow>();
                foreach (System.Net.HttpStatusCode? refusal in new System.Net.HttpStatusCode?[] { null, System.Net.HttpStatusCode.BadRequest })
                {
                    StandInApprovalServer server = new StandInApprovalServer { Latest = false, DiscoverRefusedWith = refusal };
                    RecordingPresenter presenter = new RecordingPresenter();
                    McpHttpClient client = new McpHttpClient(new HttpClient(server), StandInApprovalServer.Endpoint);
                    McpToolCallRunner runner = new McpToolCallRunner(client, presenter, TimeProvider.System) { Delay = (delay, token) => Task.CompletedTask };
                    McpToolCallOutcome outcome = runner.CallAsync("t", new JsonObject()).GetAwaiter().GetResult();
                    McpToolCallOutcome again = runner.CallAsync("t", new JsonObject()).GetAwaiter().GetResult();
                    rows.Add(new OlderRow(refusal?.ToString() ?? "a JSON-RPC error", string.Join(",", server.Methods.Distinct()), server.Initialize?["protocolVersion"]?.GetValue<string>(),
                        server.Initialize?["capabilities"]?.ToJsonString(), client.TakesInputRounds, presenter.Links.Count, string.Join(",", server.ElicitationAnswers), outcome.Ending.ToString(),
                        again.Ending.ToString(), server.Runs));
                }

                return new OlderOutcome(rows);
            })
            .TheTest
            .ShouldPass<OlderOutcome>((because, outcome) =>
            {
                foreach (OlderRow row in outcome.Rows)
                {
                    because.ItsTrue($"discovery refused with {row.Refusal} falls back to initialize ({row.Methods})", row.Methods.StartsWith("server/discover,initialize,notifications/initialized", StringComparison.Ordinal));
                    because.ItsTrue($"asking for 2025-11-25 ({row.Version}) and URL elicitation ({row.Capabilities})", row.Version == "2025-11-25" && row.Capabilities == "{\"elicitation\":{\"url\":{}}}");
                    because.ItsTrue("and doesn't expect input-required rounds", !row.TakesRounds);
                    because.ItsTrue($"the elicitation's link is shown ({row.Links} for two calls)", row.Links == 2);
                    because.ItsTrue($"and answered accept ({row.Answers})", row.Answers == "accept,accept");
                    because.ItsTrue($"the approved call runs ({row.Ending})", row.Ending == nameof(McpCallEnding.Ran));
                    because.ItsTrue($"a second call is told it already ran, and isn't run again ({row.Again}, {row.Runs} run)", row.Again == nameof(McpCallEnding.AlreadyRan) && row.Runs == 1);
                }
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void BackOffWhenTheServerSays429WhileWaiting()
    {
        When.A<RoundsScenario>("waits Retry-After and retries with the same state after a 429 during the wait, but not on the first call", (scenario) =>
            {
                StandInApprovalServer server = new StandInApprovalServer { StateOnlyRounds = 2, TooManyOn = new HashSet<int> { 3, 4 } };
                RecordingPresenter presenter = new RecordingPresenter();
                List<TimeSpan> delays = new List<TimeSpan>();
                McpHttpClient client = new McpHttpClient(new HttpClient(server), StandInApprovalServer.Endpoint);
                McpToolCallRunner runner = new McpToolCallRunner(client, presenter, TimeProvider.System) { Delay = (delay, token) => { delays.Add(delay); return Task.CompletedTask; } };
                McpToolCallOutcome outcome = runner.CallAsync("t", new JsonObject()).GetAwaiter().GetResult();
                List<string?> statesAfter = server.ToolCalls.Skip(2).Select(call => call["requestState"]?.GetValue<string>()).ToList();

                StandInApprovalServer first = new StandInApprovalServer { TooManyOn = new HashSet<int> { 1 } };
                RecordingPresenter firstPresenter = new RecordingPresenter();
                string firstError = Message(() => Runner(first, firstPresenter).CallAsync("t", new JsonObject()).GetAwaiter().GetResult());
                return new BackOffOutcome(outcome.Ending.ToString(), presenter.BackOffs, delays.Where(delay => delay == TimeSpan.FromSeconds(2)).Count(), statesAfter.All(state => state == server.State),
                    server.Runs, firstError, firstPresenter.BackOffs.Count);
            })
            .TheTest
            .ShouldPass<BackOffOutcome>((because, outcome) =>
            {
                because.ItsTrue($"two 429s during the wait are backed off from ({outcome.BackOffs.Count})", outcome.BackOffs.Count == 2 && outcome.BackOffs.All(delay => delay == TimeSpan.FromSeconds(2)));
                because.ItsTrue($"for Retry-After each time ({outcome.TwoSecondDelays})", outcome.TwoSecondDelays == 2);
                because.ItsTrue("each retry keeps the state", outcome.StateKept);
                because.ItsTrue($"and the call still runs, once ({outcome.Ending})", outcome.Ending == nameof(McpCallEnding.Ran) && outcome.Runs == 1);
                because.ItsTrue($"a 429 on the first call is a refusal ({outcome.FirstError})", outcome.FirstError.Contains("429", StringComparison.Ordinal) && outcome.FirstBackOffs == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void StopWaitingAtItsBoundsAndSayStillWaitingNowAndThen()
    {
        When.A<RoundsScenario>("stops after the round limit or the longest wait, cancels the approval once, and says it's still waiting only now and then", (scenario) =>
            {
                StandInApprovalServer rounds = new StandInApprovalServer { StateOnlyRounds = -1 };
                RecordingPresenter roundsPresenter = new RecordingPresenter();
                McpToolCallRunner byRounds = new McpToolCallRunner(new McpHttpClient(new HttpClient(rounds), StandInApprovalServer.Endpoint), roundsPresenter, TimeProvider.System)
                {
                    MaxRounds = 10,
                    Delay = (delay, token) => Task.CompletedTask
                };
                string roundsError = Message(() => byRounds.CallAsync("t", new JsonObject()).GetAwaiter().GetResult());

                StandInApprovalServer time = new StandInApprovalServer { StateOnlyRounds = -1 };
                ManualClock clock = new ManualClock(Start);
                RecordingPresenter timePresenter = new RecordingPresenter();
                McpToolCallRunner byTime = new McpToolCallRunner(new McpHttpClient(new HttpClient(new AdvancingHandler(time, clock, TimeSpan.FromSeconds(45))), StandInApprovalServer.Endpoint), timePresenter, clock)
                {
                    Delay = (delay, token) => Task.CompletedTask
                };
                string timeError = Message(() => byTime.CallAsync("t", new JsonObject()).GetAwaiter().GetResult());
                return new BoundsOutcome(roundsError, rounds.ToolCalls.Count, rounds.RetryAnswers.Count(answer => answer == "cancel"), timeError, time.ToolCalls.Count,
                    time.RetryAnswers.Count(answer => answer == "cancel"), timePresenter.StillWaitingNotices);
            })
            .TheTest
            .ShouldPass<BoundsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the round limit stops the wait ({outcome.RoundsError})", outcome.RoundsError.Contains("Stopped waiting for approval", StringComparison.Ordinal) && outcome.RoundsError.Contains("10 requests", StringComparison.Ordinal));
                because.ItsTrue($"after ten rounds and one cancel ({outcome.RoundsPosts} posts, {outcome.RoundsCancels} cancel)", outcome.RoundsPosts == 11 && outcome.RoundsCancels == 1);
                because.ItsTrue($"the longest wait stops it too ({outcome.TimeError})", outcome.TimeError.Contains("Stopped waiting for approval after 6", StringComparison.Ordinal));
                because.ItsTrue($"at 45-second rounds that's nine rounds and a cancel ({outcome.TimePosts} posts, {outcome.TimeCancels} cancel)", outcome.TimePosts == 9 && outcome.TimeCancels == 1);
                because.ItsTrue($"and it said it was still waiting once a minute or more apart, not every round ({string.Join(",", outcome.Notices.Select(notice => (int)notice.TotalSeconds))})",
                    outcome.Notices.Select(notice => (int)notice.TotalSeconds).SequenceEqual(new[] { 90, 180, 270 }));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static McpToolCallRunner Runner(StandInApprovalServer server, RecordingPresenter presenter)
    {
        McpHttpClient client = new McpHttpClient(new HttpClient(server), StandInApprovalServer.Endpoint) ;
        return new McpToolCallRunner(client, presenter, TimeProvider.System) { Delay = (delay, token) => Task.CompletedTask };
    }

    private static string Message(Func<McpToolCallOutcome> action)
    {
        try
        {
            return "no error: " + action().Ending;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public sealed class RoundsScenario
    {
    }

    /// <summary>Records what the person would see.</summary>
    internal sealed class RecordingPresenter : IMcpApprovalPresenter
    {
        public List<string> Links { get; } = new List<string>();

        public List<string> Refused { get; } = new List<string>();

        public List<TimeSpan> BackOffs { get; } = new List<TimeSpan>();

        public List<TimeSpan> StillWaitingNotices { get; } = new List<TimeSpan>();

        public int OwnerNotices { get; private set; }

        public int Cancellings { get; private set; }

        public Action? OnLink { get; init; }

        public void ShowLink(Uri link, string? message)
        {
            Links.Add(link.AbsoluteUri);
            OnLink?.Invoke();
        }

        public void RefuseLink(string url) => Refused.Add(url);

        public void WaitForOwner() => OwnerNotices++;

        public void StillWaiting(TimeSpan waited) => StillWaitingNotices.Add(waited);

        public void BackOff(TimeSpan delay) => BackOffs.Add(delay);

        public void Cancelling() => Cancellings++;
    }

    // Moves a manual clock on by one hold for each tool call, as if the server held every round.
    private sealed class AdvancingHandler : DelegatingHandler
    {
        private readonly ManualClock _clock;
        private readonly TimeSpan _step;

        public AdvancingHandler(HttpMessageHandler inner, ManualClock clock, TimeSpan step) : base(inner)
        {
            _clock = clock;
            _step = step;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            if (body.Contains("\"tools/call\"", StringComparison.Ordinal))
            {
                _clock.Advance(_step);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed record LinkRoundsOutcome(McpToolCallOutcome Outcome, RecordingPresenter Presenter, List<string> Methods, List<string?> States, List<string?> Answers, string? MetaVersion,
        string? Capabilities, string? HeaderVersion, string? HeaderMethod, string? HeaderName, bool SameArguments, int Runs, string SentState, int RepeatedLinks, int RepeatedPosts);

    private sealed record EndingRow(string Expected, string Read, bool Refused, int Posts, int Runs);

    private sealed record EndingsOutcome(List<EndingRow> Rows);

    private sealed record RefusedRow(string Link, int Shown, int Refused, string Error, List<string> Answers, int Runs);

    private sealed record RefusedOutcome(List<RefusedRow> Rows, bool GoodAccepted);

    private sealed record CancelRow(string Version, string Thrown, int Notices, int CancelsSent, bool StateKept, int Runs);

    private sealed record CancelOutcome(List<CancelRow> Rows);

    private sealed record OwnerOutcome(int Links, int OwnerNotices, string Ending, bool StateEveryRetry, int Answers);

    private sealed record OlderRow(string Refusal, string Methods, string? Version, string? Capabilities, bool TakesRounds, int Links, string Answers, string Ending, string Again, int Runs);

    private sealed record OlderOutcome(List<OlderRow> Rows);

    private sealed record BackOffOutcome(string Ending, List<TimeSpan> BackOffs, int TwoSecondDelays, bool StateKept, int Runs, string FirstError, int FirstBackOffs);

    private sealed record BoundsOutcome(string RoundsError, int RoundsPosts, int RoundsCancels, string TimeError, int TimePosts, int TimeCancels, List<TimeSpan> Notices);
}
