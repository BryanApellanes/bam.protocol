using System.Net;
using System.Text.Json.Nodes;

namespace Bam.Protocol.Client.Mcp;

/// <summary>
/// What a person sees while a tool call waits for an approval.  <see cref="McpToolCallRunner"/> calls it; a CLI prints,
/// opens a browser, or both.  Every link handed to it has passed <see cref="McpApprovalLink.Check"/>; every text is the
/// server's, unsanitised, so print it through a sanitiser.
/// </summary>
public interface IMcpApprovalPresenter
{
    /// <summary>The server sent a link for the person to open; called at most once per call.</summary>
    /// <param name="link">The checked link: https, on the MCP server's own host.</param>
    /// <param name="message">The server's message for the person, unsanitised, or null.</param>
    void ShowLink(Uri link, string? message);

    /// <summary>The server sent an address that isn't a link this client opens; the call stops.</summary>
    /// <param name="url">The address as sent, unsanitised.</param>
    void RefuseLink(string url);

    /// <summary>The call waits for an approval that isn't the person's to give (a production call waits for the owner).</summary>
    void WaitForOwner();

    /// <summary>The call is still waiting; called now and then, not once per round.</summary>
    /// <param name="waited">How long it has waited.</param>
    void StillWaiting(TimeSpan waited);

    /// <summary>The server asked the client to slow down (429); the approval keeps waiting.</summary>
    /// <param name="delay">How long the client waits before retrying.</param>
    void BackOff(TimeSpan delay);

    /// <summary>The person stopped the command while it waited; the client tells the server to cancel the approval.</summary>
    void Cancelling();
}

/// <summary>How a tool call ended, read from the server's answer.  The wording of the answer isn't a contract, so only its kind is read.</summary>
public enum McpCallEnding
{
    /// <summary>The tool ran and answered.</summary>
    Ran,

    /// <summary>The tool ran, or was refused for a reason that isn't an approval's ending, and reported an error.</summary>
    Failed,

    /// <summary>The approval was denied.</summary>
    Denied,

    /// <summary>The approval was declined or cancelled in the client.</summary>
    Declined,

    /// <summary>Nobody answered the approval in time.</summary>
    TimedOut,

    /// <summary>The approval ended because the server stopped or restarted.</summary>
    Restarted,

    /// <summary>The call was approved, but not called again in time.</summary>
    Lapsed,

    /// <summary>This approved call already ran; it isn't run again.</summary>
    AlreadyRan,

    /// <summary>The sign-in ended before the approved call ran; sign in again and call with the same arguments.</summary>
    SignInEnded,

    /// <summary>The approval the call named isn't waiting any more (ended, or the server restarted).</summary>
    NotWaiting,

    /// <summary>The server stopped holding the call while the approval still waits.</summary>
    StillWaiting
}

/// <summary>A tool call carried to its end.</summary>
/// <param name="Result">The server's last answer.</param>
/// <param name="Ending">How the call ended.</param>
/// <param name="Rounds">How many requests the call took, retries included.</param>
public sealed record McpToolCallOutcome(McpToolResult Result, McpCallEnding Ending, int Rounds)
{
    /// <summary>Whether the call ended without the tool running and answering.</summary>
    public bool IsRefused => Ending != McpCallEnding.Ran;

    /// <summary>Reads how a call ended from the server's answer: by its kind, not its exact wording.</summary>
    /// <param name="result">The answer.</param>
    /// <returns>The ending.</returns>
    public static McpCallEnding EndingOf(McpToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.IsError)
        {
            return McpCallEnding.Ran;
        }

        string text = string.Join("\n", result.Content.Select(content => content.Text ?? string.Empty));
        if (Has(text, "already ran"))
        {
            return McpCallEnding.AlreadyRan;
        }

        if (Has(text, "sign-in ended") || Has(text, "sign in again"))
        {
            return McpCallEnding.SignInEnded;
        }

        if (Has(text, "isn't waiting any more") || Has(text, "is not waiting any more"))
        {
            return McpCallEnding.NotWaiting;
        }

        if (Has(text, "still waiting") || Has(text, "waiting for the owner"))
        {
            return McpCallEnding.StillWaiting;
        }

        if (Has(text, "not called again in time"))
        {
            return McpCallEnding.Lapsed;
        }

        if (Has(text, "answered in time") || Has(text, "timed out"))
        {
            return McpCallEnding.TimedOut;
        }

        if (Has(text, "stopped before") || Has(text, "restart"))
        {
            return McpCallEnding.Restarted;
        }

        if (Has(text, "declined") || Has(text, "cancelled"))
        {
            return McpCallEnding.Declined;
        }

        if (Has(text, "denied"))
        {
            return McpCallEnding.Denied;
        }

        return McpCallEnding.Failed;
    }

    private static bool Has(string text, string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Carries a tool call through an approval (MCP 2026-07-28 "input required" rounds, or the 2025-11-25
/// <c>elicitation/create</c> form): shows the approval link once, retries with the server's request state exactly as
/// received until the call ends, backs off when the server says 429, and when the person stops the command sends
/// <c>cancel</c> once so the approval ends.  A call that has ended is never sent again.
/// </summary>
public sealed class McpToolCallRunner
{
    /// <summary>The most requests one call may take before the runner stops waiting.</summary>
    public const int DefaultMaxRounds = 100;

    /// <summary>The key bambot sends its approval page under, used to cancel when no key has been seen.</summary>
    public const string ApprovalKey = "approval";

    private readonly McpHttpClient _client;
    private readonly IMcpApprovalPresenter _presenter;
    private readonly TimeProvider _clock;

    /// <summary>Makes the runner.</summary>
    /// <param name="client">The MCP client.</param>
    /// <param name="presenter">What the person sees.</param>
    /// <param name="clock">Times the wait.</param>
    public McpToolCallRunner(McpHttpClient client, IMcpApprovalPresenter presenter, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(presenter);
        ArgumentNullException.ThrowIfNull(clock);
        _client = client;
        _presenter = presenter;
        _clock = clock;
        Delay = (delay, cancellationToken) => Task.Delay(delay, _clock, cancellationToken);
    }

    /// <summary>The most requests one call may take; at least 10.</summary>
    public int MaxRounds { get; init; } = DefaultMaxRounds;

    /// <summary>
    /// How long a call may wait for an approval before the runner stops: past the server's own approval time (bambot's is
    /// 5 minutes), so the server ends the approval first.
    /// </summary>
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromMinutes(6);

    /// <summary>How often a "still waiting" notice is given.</summary>
    public TimeSpan StillWaitingEvery { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The shortest time between two rounds, so a server that answers at once isn't hammered.</summary>
    public TimeSpan MinimumRoundInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest back-off after a 429, whatever <c>Retry-After</c> says.</summary>
    public TimeSpan MaxBackOff { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The most 429s in a row a call backs off from before it gives up.</summary>
    public int MaxBackOffs { get; init; } = 20;

    /// <summary>How long the cancel sent when the person stops the command may take.</summary>
    public TimeSpan CancelTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Waits between rounds; tests replace it.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; }

    /// <summary>Calls a tool and carries it through any approval to its end.</summary>
    /// <param name="name">The tool's name.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="cancellationToken">Stops the wait; a call waiting for an approval then sends <c>cancel</c> once.</param>
    /// <returns>How the call ended.</returns>
    /// <exception cref="McpClientException">The server refused, sent a link this client won't open, or the wait ran past its bounds.</exception>
    /// <exception cref="OperationCanceledException">The person stopped the command.</exception>
    public async Task<McpToolCallOutcome> CallAsync(string name, JsonObject arguments, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(arguments);
        CallState state = new CallState(_clock.GetUtcNow());
        McpToolRetry? retry = null;
        try
        {
            while (true)
            {
                DateTimeOffset sent = _clock.GetUtcNow();
                McpToolRound round;
                try
                {
                    round = await _client.CallToolRoundAsync(name, arguments, retry, (link, token) => AnswerElicitation(state, link), cancellationToken).ConfigureAwait(false);
                }
                catch (McpClientException ex) when (state.Waiting && SlowDown(ex) && state.BackOffs < MaxBackOffs && !state.LinkRefused)
                {
                    // Held retries count against the per-person rate limit: the approval keeps waiting, so wait and retry.
                    state.BackOffs++;
                    TimeSpan delay = ex.RetryAfter ?? TimeSpan.FromSeconds(5);
                    delay = delay < MinimumRoundInterval ? MinimumRoundInterval : delay > MaxBackOff ? MaxBackOff : delay;
                    _presenter.BackOff(delay);
                    await Delay(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                state.Rounds++;
                if (state.LinkRefused)
                {
                    throw RefusedLink(state);
                }

                if (round.IsComplete)
                {
                    McpToolResult result = round.Result!;
                    return new McpToolCallOutcome(result, McpToolCallOutcome.EndingOf(result), state.Rounds);
                }

                state.BackOffs = 0;
                state.Waiting = true;
                McpInputRequired input = round.InputRequired!;
                state.RequestState = input.RequestState;
                if (input.OtherRequests.Count > 0)
                {
                    await CancelAsync(name, arguments, state, McpElicitationAction.Decline).ConfigureAwait(false);
                    throw new McpClientException("The server asked for input bam can't give (only an approval link is supported), so the call was declined. Nothing ran here.");
                }

                Dictionary<string, McpElicitationAction> answers = new Dictionary<string, McpElicitationAction>(StringComparer.Ordinal);
                foreach (McpUrlElicitation link in input.Links)
                {
                    if (AnswerElicitation(state, link) == McpElicitationAction.Decline)
                    {
                        await CancelAsync(name, arguments, state, McpElicitationAction.Decline).ConfigureAwait(false);
                        throw RefusedLink(state);
                    }

                    answers[link.Key] = McpElicitationAction.Accept;
                }

                if (input.Links.Count == 0 && !state.LinkShown && !state.OwnerNoticeGiven)
                {
                    // No link for this call: it waits for someone else's approval (bambot sends production calls to the owner).
                    state.OwnerNoticeGiven = true;
                    _presenter.WaitForOwner();
                }

                DateTimeOffset now = _clock.GetUtcNow();
                TimeSpan waited = now - state.Started;
                if (state.Rounds >= MaxRounds || waited >= MaxWait)
                {
                    await CancelAsync(name, arguments, state, McpElicitationAction.Cancel).ConfigureAwait(false);
                    throw new McpClientException($"Stopped waiting for approval after {Describe(waited)} and {state.Rounds} requests, and asked the server to cancel it. Nothing ran.");
                }

                if (now - state.LastNotice >= StillWaitingEvery)
                {
                    state.LastNotice = now;
                    _presenter.StillWaiting(waited);
                }

                TimeSpan took = now - sent;
                if (took < MinimumRoundInterval)
                {
                    await Delay(MinimumRoundInterval - took, cancellationToken).ConfigureAwait(false);
                }

                // The state exactly as received; an answer only when this round asked for one.
                retry = new McpToolRetry(state.RequestState, answers);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && (state.Waiting || state.LinkShown))
        {
            _presenter.Cancelling();
            await CancelAsync(name, arguments, state, McpElicitationAction.Cancel).ConfigureAwait(false);
            throw;
        }
    }

    private McpElicitationAction AnswerElicitation(CallState state, McpUrlElicitation link)
    {
        state.Waiting = true;
        state.Key = link.Key;
        Uri? checkedLink = McpApprovalLink.Check(_client.Endpoint, link.Url);
        if (checkedLink is null)
        {
            if (!state.LinkRefused)
            {
                state.LinkRefused = true;
                _presenter.RefuseLink(link.Url);
            }

            return McpElicitationAction.Decline;
        }

        if (!state.LinkShown)
        {
            state.LinkShown = true;
            _presenter.ShowLink(checkedLink, link.Message);
        }

        return McpElicitationAction.Accept;
    }

    // Sent once: a retry with the state as received and the answer, so the approval ends rather than lingering. Its own
    // time limit, never the cancelled token; a failure is ignored (the approval still ends by its own time).
    private async Task CancelAsync(string name, JsonObject arguments, CallState state, McpElicitationAction action)
    {
        if (state.CancelSent)
        {
            return;
        }

        state.CancelSent = true;
        using (CancellationTokenSource limit = new CancellationTokenSource(CancelTimeout))
        {
            try
            {
                await _client.CallToolRoundAsync(name, arguments, McpToolRetry.Answering(state.RequestState, state.Key ?? ApprovalKey, action), (link, token) => McpElicitationAction.Cancel, limit.Token).ConfigureAwait(false);
            }
            catch (McpClientException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private static McpClientException RefusedLink(CallState state)
    {
        return new McpClientException("The server sent an approval address that isn't an https link on its own host, so it wasn't opened and the call was declined. Nothing ran.");
    }

    private static bool SlowDown(McpClientException ex)
    {
        return ex.Status == HttpStatusCode.TooManyRequests && (ex.Code is null || ex.Code == "too_many_requests");
    }

    private static string Describe(TimeSpan waited) => waited.TotalSeconds < 120 ? $"{waited.TotalSeconds:0} seconds" : $"{waited.TotalMinutes:0.#} minutes";

    private sealed class CallState
    {
        public CallState(DateTimeOffset started)
        {
            Started = started;
            LastNotice = started;
        }

        public DateTimeOffset Started { get; }

        public DateTimeOffset LastNotice { get; set; }

        public string? RequestState { get; set; }

        public string? Key { get; set; }

        public int Rounds { get; set; }

        public int BackOffs { get; set; }

        public bool Waiting { get; set; }

        public bool LinkShown { get; set; }

        public bool LinkRefused { get; set; }

        public bool OwnerNoticeGiven { get; set; }

        public bool CancelSent { get; set; }
    }
}
