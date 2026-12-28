using System.Text.Json.Nodes;
using Bam.DependencyInjection;
using Bam.Protocol.Client.Mcp;
using Bam.Protocol.Tests.Unit.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests;

/// <summary>
/// The MCP client carries a tool call through an approval (bam.protocol#363): MCP 2026-07-28 "input required" rounds, the
/// 2025-11-25 <c>elicitation/create</c> form, the link shown once and only when it's on the server's own host, the state
/// sent back unchanged, 429 back-off within the longest wait, Ctrl+C telling the server once (a retry on 2026-07-28,
/// <c>notifications/cancelled</c> on 2025-11-25, never a second call there), each different link shown up to a limit, and
/// each ending read once, only in the server's refusal shape.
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
                    [StandInApprovalServer.NotWaiting] = nameof(McpCallEnding.NotWaiting),
                    ["'t' didn't run: it was approved, but not called again in time. Nothing ran."] = nameof(McpCallEnding.Lapsed),
                    ["'t' is still waiting for your approval at https://mcp.test/approvals/a-1. Nothing has run; call again with the same arguments."] = nameof(McpCallEnding.StillWaiting),
                    ["'t' is waiting for the owner's approval. Nothing has run; call again later with the same arguments."] = nameof(McpCallEnding.StillWaiting)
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
                        rows.Add(new CancelRow(latest ? "2026-07-28" : "2025-11-25", latest, thrown, presenter.Cancellings, server.RetryAnswers.Count(answer => answer == "cancel"),
                            server.Cancelled.ToList(), server.ToolCallIds.ToList(), latest ? lastState == server.State : lastState is null, server.Runs));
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
                    because.ItsTrue($"{row.Version}: with the state as received (or none, for a call held without one)", row.StateKept);
                    because.ItsTrue($"{row.Version}: nothing ran", row.Runs == 0);
                    if (row.Latest)
                    {
                        because.ItsTrue($"{row.Version}: cancel is sent once, as a retry with the state ({row.CancelRetries})", row.CancelRetries == 1);
                        because.ItsTrue($"{row.Version}: and no notifications/cancelled ({row.Cancelled.Count})", row.Cancelled.Count == 0);
                    }
                    else
                    {
                        because.ItsTrue($"{row.Version}: the tool is called exactly once, never again to cancel ({row.ToolCallIds.Count} calls)", row.ToolCallIds.Count == 1 && row.CancelRetries == 0);
                        because.ItsTrue($"{row.Version}: the held request is named once by notifications/cancelled ({string.Join(",", row.Cancelled)} for {string.Join(",", row.ToolCallIds)})",
                            row.Cancelled.Count == 1 && row.Cancelled[0] == row.ToolCallIds[0]);
                    }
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

    [UnitTest]
    public void ReadOnlyTheServersRefusalsAsAnApprovalsEnding()
    {
        When.A<RoundsScenario>("reads a tool's own error as Failed, with or without an approval, and an approval's ending only in the server's refusal shape", (scenario) =>
            {
                List<EndingRow> rows = new List<EndingRow>();
                string[] toolErrors = { "Access to the path is denied.", "Permission denied", "access denied", "Service restart failed", "The operation timed out.", "The tool timed out or was cancelled from inside",
                    "Request cancelled by the user; it was declined upstream.", "'t' didn't run: it was denied. Nothing ran.\nand then some", "'other' didn't run: it was denied. Nothing ran.",
                    "This approved call to 'other' already ran. Call again to ask for a new approval." };
                foreach (string text in toolErrors)
                {
                    // No approval: the tool answered at once.
                    StandInApprovalServer plain = new StandInApprovalServer { NeedsApproval = false, Ending = text };
                    McpToolCallOutcome direct = Runner(plain, new RecordingPresenter()).CallAsync("t", new JsonObject()).GetAwaiter().GetResult();
                    rows.Add(new EndingRow("no approval: " + text, direct.Ending.ToString(), direct.IsRefused, plain.ToolCalls.Count, plain.Runs));

                    // Approved, then the tool ran and failed.
                    StandInApprovalServer approved = new StandInApprovalServer { StateOnlyRounds = 1, Ending = text };
                    McpToolCallOutcome afterApproval = Runner(approved, new RecordingPresenter()).CallAsync("t", new JsonObject()).GetAwaiter().GetResult();
                    rows.Add(new EndingRow("after approval: " + text, afterApproval.Ending.ToString(), afterApproval.IsRefused, approved.ToolCalls.Count, approved.Runs));
                }

                StandInApprovalServer refusalWithoutWait = new StandInApprovalServer { NeedsApproval = false, Ending = StandInApprovalServer.Denied };
                McpToolCallOutcome unwaited = Runner(refusalWithoutWait, new RecordingPresenter()).CallAsync("t", new JsonObject()).GetAwaiter().GetResult();

                // A 2025-11-25 production call is held with no link: the server's fixed waiting sentence is still an owner wait.
                StandInApprovalServer ownerHeld = new StandInApprovalServer { Latest = false, Production = true, Ending = "'t' is waiting for the owner's approval. Nothing has run; call again later with the same arguments." };
                McpToolCallOutcome owner = Runner(ownerHeld, new RecordingPresenter()).CallAsync("t", new JsonObject()).GetAwaiter().GetResult();
                StandInApprovalServer ownerDenied = new StandInApprovalServer { Latest = false, Production = true, Ending = "Access to the path is denied." };
                McpToolCallOutcome ownerError = Runner(ownerDenied, new RecordingPresenter()).CallAsync("t", new JsonObject()).GetAwaiter().GetResult();
                StandInApprovalServer plainWaiting = new StandInApprovalServer { Latest = false, NeedsApproval = false, Ending = StandInApprovalServer.Denied };
                McpToolCallOutcome olderRefusal = Runner(plainWaiting, new RecordingPresenter()).CallAsync("t", new JsonObject()).GetAwaiter().GetResult();
                return new ToolErrorsOutcome(rows, unwaited.Ending.ToString(), owner.Ending.ToString(), ownerHeld.ToolCalls.Count, ownerError.Ending.ToString(), olderRefusal.Ending.ToString());
            })
            .TheTest
            .ShouldPass<ToolErrorsOutcome>((because, outcome) =>
            {
                foreach (EndingRow row in outcome.Rows)
                {
                    because.ItsTrue($"{row.Expected} is the tool's error, Failed ({row.Read})", row.Read == nameof(McpCallEnding.Failed));
                    because.ItsTrue($"{row.Expected} is sent once and not again ({row.Posts} posts)", row.Posts == (row.Expected.StartsWith("no approval", StringComparison.Ordinal) ? 1 : 3));
                }

                because.ItsTrue($"even a refusal's words, on a call that never waited for an approval, are Failed ({outcome.Unwaited})", outcome.Unwaited == nameof(McpCallEnding.Failed));
                because.ItsTrue($"a 2025-11-25 production call held for the owner ends as still waiting, not as the tool's error ({outcome.OlderOwner}, {outcome.OlderOwnerCalls} call)",
                    outcome.OlderOwner == nameof(McpCallEnding.StillWaiting) && outcome.OlderOwnerCalls == 1);
                because.ItsTrue($"an access-denied error on the same server is still Failed ({outcome.OlderOwnerError})", outcome.OlderOwnerError == nameof(McpCallEnding.Failed));
                because.ItsTrue($"and so is a refusal's other wording there, with no wait ({outcome.OlderRefusal})", outcome.OlderRefusal == nameof(McpCallEnding.Failed));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NeverCallAgainOnAnOlderServer()
    {
        When.A<RoundsScenario>("never sends a second tools/call on a 2025-11-25 session: a 429 on the elicitation's answer is thrown, not retried", (scenario) =>
            {
                StandInApprovalServer server = new StandInApprovalServer { Latest = false, TooManyOnElicitationAnswer = true };
                RecordingPresenter presenter = new RecordingPresenter();
                string error = Message(() => Runner(server, presenter).CallAsync("t", new JsonObject()).GetAwaiter().GetResult());
                return new OlderOnceOutcome(error, server.ToolCalls.Count, presenter.BackOffs.Count, server.Runs, server.RetryAnswers.Count);
            })
            .TheTest
            .ShouldPass<OlderOnceOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the 429 is thrown ({outcome.Error})", outcome.Error.Contains("429", StringComparison.Ordinal) || outcome.Error.Contains("many requests", StringComparison.OrdinalIgnoreCase));
                because.ItsTrue($"the tool is called exactly once ({outcome.ToolCalls})", outcome.ToolCalls == 1);
                because.ItsTrue($"with no back-off and no retry answer ({outcome.BackOffs}, {outcome.RetryAnswers})", outcome.BackOffs == 0 && outcome.RetryAnswers == 0);
                because.ItsTrue($"and at most one run ({outcome.Runs})", outcome.Runs <= 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepBackOffsWithinTheLongestWait()
    {
        When.A<RoundsScenario>("caps each back-off to the wait that's left, stops at the longest wait or the last back-off, and sends the one cancel", (scenario) =>
            {
                HashSet<int> always = new HashSet<int>(Enumerable.Range(3, 100));
                StandInApprovalServer slow = new StandInApprovalServer { StateOnlyRounds = -1, TooManyOn = always, RetryAfterSeconds = 60 };
                ManualClock clock = new ManualClock(Start);
                RecordingPresenter slowPresenter = new RecordingPresenter();
                List<TimeSpan> delays = new List<TimeSpan>();
                McpToolCallRunner byTime = new McpToolCallRunner(new McpHttpClient(new HttpClient(slow), StandInApprovalServer.Endpoint), slowPresenter, clock)
                {
                    Delay = (delay, token) => { delays.Add(delay); clock.Advance(delay); return Task.CompletedTask; }
                };
                string timeError = Message(() => byTime.CallAsync("t", new JsonObject()).GetAwaiter().GetResult());
                TimeSpan waited = clock.GetUtcNow() - Start;

                StandInApprovalServer few = new StandInApprovalServer { StateOnlyRounds = -1, TooManyOn = always };
                RecordingPresenter fewPresenter = new RecordingPresenter();
                McpToolCallRunner byCount = new McpToolCallRunner(new McpHttpClient(new HttpClient(few), StandInApprovalServer.Endpoint), fewPresenter, new ManualClock(Start))
                {
                    MaxBackOffs = 3,
                    Delay = (delay, token) => Task.CompletedTask
                };
                string countError = Message(() => byCount.CallAsync("t", new JsonObject()).GetAwaiter().GetResult());
                return new BackOffBoundsOutcome(timeError, slowPresenter.BackOffs, waited, slow.RetryAnswers.Count(answer => answer == "cancel"), slow.Runs,
                    countError, fewPresenter.BackOffs.Count, few.RetryAnswers.Count(answer => answer == "cancel"), few.ToolCalls.Count);
            })
            .TheTest
            .ShouldPass<BackOffBoundsOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the longest wait stops the back-offs ({outcome.TimeError})", outcome.TimeError.Contains("Stopped waiting for approval after 6 minutes", StringComparison.Ordinal));
                because.ItsTrue($"at six minutes, not later ({outcome.Waited})", outcome.Waited == TimeSpan.FromMinutes(6));
                because.ItsTrue($"the last back-off is cut to the time left ({string.Join(",", outcome.BackOffs.Select(delay => (int)delay.TotalSeconds))})",
                    outcome.BackOffs.Select(delay => (int)delay.TotalSeconds).SequenceEqual(new[] { 60, 60, 60, 60, 60, 58 }));
                because.ItsTrue($"and one cancel is sent ({outcome.TimeCancels})", outcome.TimeCancels == 1 && outcome.TimeRuns == 0);
                because.ItsTrue($"running out of back-offs stops it too ({outcome.CountError})", outcome.CountError.Contains("Stopped waiting for approval", StringComparison.Ordinal) && outcome.CountError.Contains("slow down", StringComparison.Ordinal));
                because.ItsTrue($"after three back-offs ({outcome.CountBackOffs})", outcome.CountBackOffs == 3);
                because.ItsTrue($"with one cancel ({outcome.CountCancels} of {outcome.CountPosts} posts)", outcome.CountCancels == 1 && outcome.CountPosts == 2 + 4 + 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ShowEachDifferentLinkUpToALimitAndAcceptOnlyWhatWasShown()
    {
        When.A<RoundsScenario>("shows a second, different link (same round or later), declines past the limit, and never answers accept for a link it didn't show", (scenario) =>
            {
                StandInApprovalServer twoAtOnce = new StandInApprovalServer { StateOnlyRounds = 1, RoundLinks = new List<List<string>> { new List<string> { "https://mcp.test/a/1", "https://mcp.test/a/2" } } };
                RecordingPresenter twoAtOncePresenter = new RecordingPresenter();
                McpToolCallOutcome twoAtOnceOutcome = Runner(twoAtOnce, twoAtOncePresenter).CallAsync("t", new JsonObject()).GetAwaiter().GetResult();

                StandInApprovalServer changed = new StandInApprovalServer
                {
                    StateOnlyRounds = 2,
                    RoundLinks = new List<List<string>> { new List<string> { "https://mcp.test/a/1" }, new List<string> { "https://mcp.test/a/1" }, new List<string> { "https://mcp.test/a/2" } }
                };
                RecordingPresenter changedPresenter = new RecordingPresenter();
                McpToolCallOutcome changedOutcome = Runner(changed, changedPresenter).CallAsync("t", new JsonObject()).GetAwaiter().GetResult();

                StandInApprovalServer many = new StandInApprovalServer
                {
                    StateOnlyRounds = -1,
                    RoundLinks = Enumerable.Range(1, 6).Select(n => new List<string> { "https://mcp.test/a/" + n }).ToList()
                };
                RecordingPresenter manyPresenter = new RecordingPresenter();
                string manyError = Message(() => Runner(many, manyPresenter).CallAsync("t", new JsonObject()).GetAwaiter().GetResult());

                StandInApprovalServer older = new StandInApprovalServer { Latest = false, RoundLinks = new List<List<string>> { new List<string> { "https://mcp.test/a/1", "https://mcp.test/a/2" } } };
                RecordingPresenter olderPresenter = new RecordingPresenter();
                McpToolCallOutcome olderOutcome = Runner(older, olderPresenter).CallAsync("t", new JsonObject()).GetAwaiter().GetResult();

                return new LinksOutcome(twoAtOncePresenter.Links, twoAtOnce.RetryAnswersByKey[1], twoAtOnceOutcome.Ending.ToString(),
                    changedPresenter.Links, changed.RetryAnswersByKey.Select(answers => string.Join(",", answers.Select(answer => answer.Key + "=" + answer.Value))).ToList(), changedOutcome.Ending.ToString(),
                    manyPresenter.Links, manyError, many.RetryAnswersByKey.Last(), many.ToolCalls.Count, many.Runs,
                    olderPresenter.Links, older.ElicitationAnswers.ToList(), olderOutcome.Ending.ToString(), older.ToolCalls.Count);
            })
            .TheTest
            .ShouldPass<LinksOutcome>((because, outcome) =>
            {
                because.ItsTrue($"two links in one round are both shown ({string.Join(",", outcome.TwoAtOnceShown)})", outcome.TwoAtOnceShown.SequenceEqual(new[] { "https://mcp.test/a/1", "https://mcp.test/a/2" }));
                because.ItsTrue($"and both answered accept ({string.Join(",", outcome.TwoAtOnceAnswers.Select(answer => answer.Key + "=" + answer.Value))})",
                    outcome.TwoAtOnceAnswers.Count == 2 && outcome.TwoAtOnceAnswers["approval"] == "accept" && outcome.TwoAtOnceAnswers["approval-2"] == "accept");
                because.ItsTrue($"and the call runs ({outcome.TwoAtOnceEnding})", outcome.TwoAtOnceEnding == nameof(McpCallEnding.Ran));
                because.ItsTrue($"a link that changes in a later round is shown too, the repeat isn't ({string.Join(",", outcome.ChangedShown)})", outcome.ChangedShown.SequenceEqual(new[] { "https://mcp.test/a/1", "https://mcp.test/a/2" }));
                because.ItsTrue($"each round's link is answered accept only after it was shown ({string.Join(" | ", outcome.ChangedAnswers)})",
                    outcome.ChangedAnswers.Count == 4 && outcome.ChangedAnswers[1] == "approval=accept" && outcome.ChangedAnswers[2] == "approval=accept" && outcome.ChangedAnswers[3] == "approval=accept");
                because.ItsTrue($"and the call runs ({outcome.ChangedEnding})", outcome.ChangedEnding == nameof(McpCallEnding.Ran));
                because.ItsTrue($"no more than three different links are shown ({outcome.ManyShown.Count})", outcome.ManyShown.Count == 3);
                because.ItsTrue($"the fourth is declined, never accepted ({string.Join(",", outcome.ManyLastAnswers.Select(answer => answer.Key + "=" + answer.Value))})",
                    outcome.ManyLastAnswers.Values.All(answer => answer == "decline") && outcome.ManyLastAnswers.Count == 1);
                because.ItsTrue($"and the call stops with a reason ({outcome.ManyError})", outcome.ManyError.Contains("more than 3 different approval links", StringComparison.Ordinal));
                because.ItsTrue($"after the four link rounds and the decline ({outcome.ManyPosts} posts), nothing ran", outcome.ManyPosts == 5 && outcome.ManyRuns == 0);
                because.ItsTrue($"a 2025-11-25 server's two elicitations are both shown ({string.Join(",", outcome.OlderShown)})", outcome.OlderShown.Count == 2);
                because.ItsTrue($"and accepted on the one call ({string.Join(",", outcome.OlderAnswers)}, {outcome.OlderPosts} call)", outcome.OlderAnswers.SequenceEqual(new[] { "accept", "accept" }) && outcome.OlderPosts == 1);
                because.ItsTrue($"and the call runs ({outcome.OlderEnding})", outcome.OlderEnding == nameof(McpCallEnding.Ran));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void CancelItsOwnOlderCallWheneverItLeavesItUnanswered()
    {
        When.A<RoundsScenario>("on 2025-11-25 sends notifications/cancelled once, for its own tools/call, whenever it leaves that call unanswered, and nothing for an answered call", (scenario) =>
            {
                List<OwnCancelRow> rows = new List<OwnCancelRow>();

                // 1. Stopped after a link was shown (the round-2 control row).
                StandInApprovalServer linked = new StandInApprovalServer { Latest = false, HoldLegacyForever = true };
                using (CancellationTokenSource stop = new CancellationTokenSource())
                {
                    RecordingPresenter presenter = new RecordingPresenter { OnLink = () => stop.CancelAfter(TimeSpan.FromMilliseconds(300)) };
                    string thrown = Thrown(() => OlderRunner(linked, presenter).CallAsync("t", new JsonObject(), stop.Token));
                    rows.Add(new OwnCancelRow("stopped after a link was shown", thrown, linked.ToolCallIds.ToList(), linked.Cancelled.ToList(), new List<int>(), presenter.Cancellings, linked.Runs));
                }

                // 2. Two calls on one client, the first stopped: the cancel names the first call, not the newest.
                StandInApprovalServer shared = new StandInApprovalServer { Latest = false, Production = true, HoldLegacyForever = true };
                McpHttpClient client = new McpHttpClient(new HttpClient(shared), StandInApprovalServer.Endpoint) { PreferLatestProtocol = false, ToolCallTimeout = TimeSpan.FromSeconds(30) };
                using (CancellationTokenSource first = new CancellationTokenSource())
                using (CancellationTokenSource second = new CancellationTokenSource())
                {
                    RecordingPresenter presenter = new RecordingPresenter();
                    Task<McpToolCallOutcome> one = OlderRunner(client, presenter).CallAsync("t", new JsonObject { ["n"] = 1 }, first.Token);
                    WaitFor(() => shared.ToolCallIds.Count == 1);
                    Task<McpToolCallOutcome> two = OlderRunner(client, new RecordingPresenter()).CallAsync("t", new JsonObject { ["n"] = 2 }, second.Token);
                    WaitFor(() => shared.ToolCallIds.Count == 2);
                    first.Cancel();
                    string thrown = Thrown(() => one);
                    List<int> afterFirst = shared.Cancelled.ToList();
                    second.Cancel();
                    Thrown(() => two);
                    rows.Add(new OwnCancelRow("two calls on one client, the first stopped", thrown, shared.ToolCallIds.ToList(), afterFirst, shared.Cancelled.ToList(), presenter.Cancellings, shared.Runs));
                }

                // 3. A production call held with no link, stopped.
                StandInApprovalServer production = new StandInApprovalServer { Latest = false, Production = true, HoldLegacyForever = true };
                using (CancellationTokenSource stop = new CancellationTokenSource())
                {
                    RecordingPresenter presenter = new RecordingPresenter();
                    Task<McpToolCallOutcome> held = OlderRunner(production, presenter).CallAsync("t", new JsonObject(), stop.Token);
                    WaitFor(() => production.ToolCallIds.Count == 1);
                    stop.Cancel();
                    string thrown = Thrown(() => held);
                    rows.Add(new OwnCancelRow("a production call held with no link, stopped", thrown, production.ToolCallIds.ToList(), production.Cancelled.ToList(), new List<int>(), presenter.Cancellings, production.Runs));
                }

                // 4. A link shown, then the request timed out.
                StandInApprovalServer slow = new StandInApprovalServer { Latest = false, HoldLegacyForever = true };
                RecordingPresenter slowPresenter = new RecordingPresenter();
                McpHttpClient slowClient = new McpHttpClient(new HttpClient(slow), StandInApprovalServer.Endpoint) { PreferLatestProtocol = false, ToolCallTimeout = TimeSpan.FromSeconds(1) };
                string timedOut = Thrown(() => OlderRunner(slowClient, slowPresenter).CallAsync("t", new JsonObject()));
                rows.Add(new OwnCancelRow("a link shown, then the request timed out", timedOut, slow.ToolCallIds.ToList(), slow.Cancelled.ToList(), new List<int>(), slowPresenter.Cancellings, slow.Runs));

                // 5. A link shown, then a 429 on the accept.
                StandInApprovalServer limited = new StandInApprovalServer { Latest = false, TooManyOnElicitationAnswer = true };
                RecordingPresenter limitedPresenter = new RecordingPresenter();
                string refused = Thrown(() => OlderRunner(limited, limitedPresenter).CallAsync("t", new JsonObject()));
                rows.Add(new OwnCancelRow("a link shown, then a 429 on the accept", refused, limited.ToolCallIds.ToList(), limited.Cancelled.ToList(), new List<int>(), limitedPresenter.Cancellings, limited.Runs));

                // An answered call: nothing is sent.
                StandInApprovalServer answered = new StandInApprovalServer { Latest = false };
                RecordingPresenter answeredPresenter = new RecordingPresenter();
                string ran = Thrown(() => OlderRunner(answered, answeredPresenter).CallAsync("t", new JsonObject()));
                return new OwnCancelOutcome(rows, ran, answered.Cancelled.Count, answered.Runs);
            })
            .TheTest
            .ShouldPass<OwnCancelOutcome>((because, outcome) =>
            {
                foreach (OwnCancelRow row in outcome.Rows)
                {
                    because.ItsTrue($"{row.Case}: the call ends without an answer ({row.Thrown})", row.Thrown != "nothing");
                    because.ItsTrue($"{row.Case}: one notifications/cancelled, for its own call ({string.Join(",", row.Cancelled)} for {string.Join(",", row.ToolCallIds)})",
                        row.Cancelled.Count == 1 && row.Cancelled[0] == row.ToolCallIds[0]);
                    because.ItsTrue($"{row.Case}: never a second tools/call for the call ({row.ToolCallIds.Count})", row.ToolCallIds.Count == (row.Case.StartsWith("two calls", StringComparison.Ordinal) ? 2 : 1));
                    because.ItsTrue($"{row.Case}: nothing ran ({row.Runs})", row.Runs == 0);
                }

                OwnCancelRow shared = outcome.Rows.Single(row => row.Case.StartsWith("two calls", StringComparison.Ordinal));
                because.ItsTrue($"stopping the second call later names the second call ({string.Join(",", shared.CancelledAtEnd)})", shared.CancelledAtEnd.SequenceEqual(shared.ToolCallIds));
                because.ItsTrue("a stop tells the person once, link or not",
                    outcome.Rows.Where(row => row.Case.Contains("stopped", StringComparison.Ordinal)).All(row => row.Cancellings == 1));
                because.ItsTrue($"an answered call sends nothing ({outcome.AnsweredCancels}) and runs ({outcome.Answered}, {outcome.AnsweredRuns})", outcome.AnsweredCancels == 0 && outcome.AnsweredRuns == 1 && outcome.Answered == "nothing");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static McpToolCallRunner OlderRunner(StandInApprovalServer server, RecordingPresenter presenter)
    {
        return OlderRunner(new McpHttpClient(new HttpClient(server), StandInApprovalServer.Endpoint) { PreferLatestProtocol = false, ToolCallTimeout = TimeSpan.FromSeconds(30) }, presenter);
    }

    private static McpToolCallRunner OlderRunner(McpHttpClient client, RecordingPresenter presenter)
    {
        return new McpToolCallRunner(client, presenter, TimeProvider.System) { Delay = (delay, token) => Task.CompletedTask, MaxWait = TimeSpan.FromSeconds(30) };
    }

    private static string Thrown(Func<Task<McpToolCallOutcome>> call)
    {
        try
        {
            call().GetAwaiter().GetResult();
            return "nothing";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + ": " + ex.Message;
        }
    }

    private static void WaitFor(Func<bool> condition)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(15);
        while (!condition() && DateTime.UtcNow < until)
        {
            Thread.Sleep(20);
        }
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

    private sealed record CancelRow(string Version, bool Latest, string Thrown, int Notices, int CancelRetries, List<int> Cancelled, List<int> ToolCallIds, bool StateKept, int Runs);

    private sealed record CancelOutcome(List<CancelRow> Rows);

    private sealed record OwnerOutcome(int Links, int OwnerNotices, string Ending, bool StateEveryRetry, int Answers);

    private sealed record OlderRow(string Refusal, string Methods, string? Version, string? Capabilities, bool TakesRounds, int Links, string Answers, string Ending, string Again, int Runs);

    private sealed record OlderOutcome(List<OlderRow> Rows);

    private sealed record BackOffOutcome(string Ending, List<TimeSpan> BackOffs, int TwoSecondDelays, bool StateKept, int Runs, string FirstError, int FirstBackOffs);

    private sealed record OwnCancelRow(string Case, string Thrown, List<int> ToolCallIds, List<int> Cancelled, List<int> CancelledAtEnd, int Cancellings, int Runs);

    private sealed record OwnCancelOutcome(List<OwnCancelRow> Rows, string Answered, int AnsweredCancels, int AnsweredRuns);

    private sealed record ToolErrorsOutcome(List<EndingRow> Rows, string Unwaited, string OlderOwner, int OlderOwnerCalls, string OlderOwnerError, string OlderRefusal);

    private sealed record OlderOnceOutcome(string Error, int ToolCalls, int BackOffs, int Runs, int RetryAnswers);

    private sealed record BackOffBoundsOutcome(string TimeError, List<TimeSpan> BackOffs, TimeSpan Waited, int TimeCancels, int TimeRuns, string CountError, int CountBackOffs, int CountCancels, int CountPosts);

    private sealed record LinksOutcome(List<string> TwoAtOnceShown, Dictionary<string, string> TwoAtOnceAnswers, string TwoAtOnceEnding, List<string> ChangedShown, List<string> ChangedAnswers, string ChangedEnding,
        List<string> ManyShown, string ManyError, Dictionary<string, string> ManyLastAnswers, int ManyPosts, int ManyRuns, List<string> OlderShown, List<string> OlderAnswers, string OlderEnding, int OlderPosts);

    private sealed record BoundsOutcome(string RoundsError, int RoundsPosts, int RoundsCancels, string TimeError, int TimePosts, int TimeCancels, List<TimeSpan> Notices);
}
