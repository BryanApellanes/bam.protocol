using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Bam.Protocol.Client.Mcp;

/// <summary>
/// What a person sees while a tool call waits for an approval.  <see cref="McpToolCallRunner"/> calls it; a CLI prints,
/// opens a browser, or both.  Every link handed to it has passed <see cref="McpApprovalLink.Check"/>; every text is the
/// server's, unsanitised, so print it through a sanitiser.
/// </summary>
public interface IMcpApprovalPresenter
{
    /// <summary>
    /// The server sent a link for the person to open: called once for each different link, up to
    /// <see cref="McpToolCallRunner.MaxLinks"/> per call.  Only a link shown here is ever answered <c>accept</c>.
    /// </summary>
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

    /// <summary>
    /// The tool reported an error: it ran and failed, it was refused for a reason that isn't an approval's ending, or the
    /// answer doesn't have the shape of an approval's ending.  It may have had effects.
    /// </summary>
    Failed,

    /// <summary>The approval was denied, or the call was refused before it could be put to anyone; it didn't run.</summary>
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
    private static readonly TimeSpan MatchLimit = TimeSpan.FromSeconds(1);

    // bambot's approval endings (McpToolBridge): each is the whole answer, one line, naming the tool in quotes.
    private static readonly Regex DidntRun = new Regex(@"\A'(?<tool>[^'\r\n]{1,256})' didn't run: (?<how>[^\r\n]+)\z", RegexOptions.CultureInvariant, MatchLimit);
    private static readonly Regex AlreadyRanSentence = new Regex(@"\AThis approved call to '(?<tool>[^'\r\n]{1,256})' already ran\. Call again to ask for a new approval\.\z", RegexOptions.CultureInvariant, MatchLimit);
    private static readonly Regex SignInEndedSentence = new Regex(@"\AYour sign-in ended before '(?<tool>[^'\r\n]{1,256})' ran\. Nothing ran; sign in again and call with the same arguments\.\z", RegexOptions.CultureInvariant, MatchLimit);
    private static readonly Regex StillWaitingSentence = new Regex(@"\A'(?<tool>[^'\r\n]{1,256})' (is still waiting for your approval at [^\r\n]{1,2048}|is waiting for the owner's approval)\. Nothing has run; call again (later )?with the same arguments\.\z", RegexOptions.CultureInvariant, MatchLimit);
    private const string NotWaitingSentence = "That approval isn't waiting any more: it ended (bambot may have restarted), or it isn't for this call. Call again to ask for a new approval.";

    /// <summary>Whether the call ended without the tool running and answering.</summary>
    public bool IsRefused => Ending != McpCallEnding.Ran;

    /// <summary>
    /// Reads how a call ended from the server's answer.  An answer is read as an approval's ending only when the call waited
    /// for an approval and the answer has the server's refusal shape (<c>'tool' didn't run: ...</c>, or one of the fixed
    /// already-ran, sign-in-ended, not-waiting and still-waiting sentences).  Any other error is <see cref="McpCallEnding.Failed"/>:
    /// a tool's own "access denied" or "timed out" is the tool's error, not an approval's.
    /// </summary>
    /// <param name="result">The answer.</param>
    /// <param name="waitedForApproval">Whether the call waited for an approval (it was sent a link or an "input required" answer).</param>
    /// <param name="tool">The tool that was called; when given, a sentence naming another tool isn't this call's ending.</param>
    /// <returns>The ending.</returns>
    public static McpCallEnding EndingOf(McpToolResult result, bool waitedForApproval, string? tool = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.IsError)
        {
            return McpCallEnding.Ran;
        }

        if (!waitedForApproval || result.Content.Count != 1)
        {
            return McpCallEnding.Failed;
        }

        string text = (result.Content[0].Text ?? string.Empty).Trim();
        try
        {
            Match refused = DidntRun.Match(text);
            if (refused.Success)
            {
                return Names(refused, tool) ? How(refused.Groups["how"].Value) : McpCallEnding.Failed;
            }

            if (Names(AlreadyRanSentence.Match(text), tool))
            {
                return McpCallEnding.AlreadyRan;
            }

            if (Names(SignInEndedSentence.Match(text), tool))
            {
                return McpCallEnding.SignInEnded;
            }

            if (string.Equals(text, NotWaitingSentence, StringComparison.Ordinal))
            {
                return McpCallEnding.NotWaiting;
            }

            if (Names(StillWaitingSentence.Match(text), tool))
            {
                return McpCallEnding.StillWaiting;
            }
        }
        catch (RegexMatchTimeoutException)
        {
        }

        return McpCallEnding.Failed;
    }

    /// <summary>
    /// Whether the answer is one of the server's fixed sentences for a call still held for an approval ("is still waiting
    /// for your approval at ...", "is waiting for the owner's approval").  A 2025-11-25 production call is held without a
    /// link, so the client only learns it waited from this answer.
    /// </summary>
    /// <param name="result">The answer.</param>
    /// <param name="tool">The tool that was called; the sentence must name it.</param>
    /// <returns>True for an error answer that is exactly one of those sentences.</returns>
    internal static bool IsWaitingSentence(McpToolResult result, string? tool)
    {
        if (!result.IsError || result.Content.Count != 1)
        {
            return false;
        }

        try
        {
            return Names(StillWaitingSentence.Match((result.Content[0].Text ?? string.Empty).Trim()), tool);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    // A match whose quoted tool is the one called (any tool when none was given).
    private static bool Names(Match match, string? tool) => match.Success && (tool is null || string.Equals(match.Groups["tool"].Value, tool, StringComparison.Ordinal));

    // The reason after "didn't run:"; every one of them means nothing ran.
    private static McpCallEnding How(string how)
    {
        if (how.StartsWith("nobody answered in time", StringComparison.Ordinal))
        {
            return McpCallEnding.TimedOut;
        }

        if (how.StartsWith("it was declined in your client", StringComparison.Ordinal))
        {
            return McpCallEnding.Declined;
        }

        if (how.StartsWith("it was approved, but not called again in time", StringComparison.Ordinal))
        {
            return McpCallEnding.Lapsed;
        }

        if (how.Contains("stopped before it was answered", StringComparison.Ordinal))
        {
            return McpCallEnding.Restarted;
        }

        // "it was denied", refused by the approval policy, or couldn't be put to anyone.
        return McpCallEnding.Denied;
    }
}

/// <summary>
/// Carries a tool call through an approval (MCP 2026-07-28 "input required" rounds, or the 2025-11-25
/// <c>elicitation/create</c> form): shows each approval link once, retries with the server's request state exactly as
/// received until the call ends, backs off when the server says 429, and when the person stops the command tells the
/// server once so the approval ends.  A call that has ended is never sent again, and on a 2025-11-25 session the tool
/// call is never sent a second time: that revision has no request state, so a second <c>tools/call</c> is a new call.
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

    /// <summary>The most requests one call may take.</summary>
    public int MaxRounds { get; init; } = DefaultMaxRounds;

    /// <summary>
    /// How long a call may wait for an approval before the runner stops, back-offs included: past the server's own approval
    /// time (bambot's is 5 minutes), so the server ends the approval first.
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

    /// <summary>
    /// The most different links one call shows.  A link past it is declined and the call stops, so a server can't keep
    /// the person opening pages.
    /// </summary>
    public int MaxLinks { get; init; } = 3;

    /// <summary>How long the cancel sent when the person stops the command may take.</summary>
    public TimeSpan CancelTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Waits between rounds; tests replace it.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; }

    /// <summary>Calls a tool and carries it through any approval to its end.</summary>
    /// <param name="name">The tool's name.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="cancellationToken">
    /// Stops the wait.  A call waiting for an approval then tells the server once: on 2026-07-28 a retry answering
    /// <c>cancel</c>.  On 2025-11-25, whenever the runner leaves its own sent <c>tools/call</c> unanswered (stopped,
    /// timed out or failed, with or without a link), it sends <c>notifications/cancelled</c> for that call's id, once.
    /// </param>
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
                McpToolRound? round = null;
                McpClientException? slowDown = null;
                try
                {
                    round = await _client.CallToolRoundAsync(name, arguments, retry, (link, token) => AnswerElicitation(state, link), id => state.PendingId = id, cancellationToken).ConfigureAwait(false);
                    state.PendingId = null;
                }
                catch (McpClientException ex) when (_client.TakesInputRounds && retry is not null && state.Waiting && SlowDown(ex) && !state.LinkRefused && !state.TooManyLinks)
                {
                    // Only a 2026-07-28 retry carries the state; on 2025-11-25 a second call would be a new call, so the 429 is thrown.
                    state.PendingId = null;
                    slowDown = ex;
                }

                if (slowDown is not null)
                {
                    await BackOffAsync(name, arguments, state, slowDown, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                state.Rounds++;
                if (state.LinkRefused)
                {
                    throw RefusedLink();
                }

                if (state.TooManyLinks)
                {
                    throw TooManyLinks();
                }

                if (round!.IsComplete)
                {
                    McpToolResult result = round.Result!;

                    // It waited when a link was shown or an "input required" answer came (Waiting), or, on 2025-11-25,
                    // when a call held without a link (a production call, waiting for the owner) ends with one of the
                    // server's fixed waiting sentences.  Nothing else turns a tool's error into an approval's ending.
                    bool heldForApproval = state.Waiting || (!_client.TakesInputRounds && McpToolCallOutcome.IsWaitingSentence(result, name));
                    return new McpToolCallOutcome(result, McpToolCallOutcome.EndingOf(result, heldForApproval, name), state.Rounds);
                }

                if (!_client.TakesInputRounds)
                {
                    throw new McpClientException("The server asked for another round on a 2025-11-25 session, where a second call would be a new call, so bam didn't send one.");
                }

                state.BackOffs = 0;
                state.Waiting = true;
                McpInputRequired input = round.InputRequired!;
                state.RequestState = input.RequestState;
                if (input.Links.Count > 0 || input.OtherRequests.Count > 0)
                {
                    state.Keys = input.Links.Select(link => link.Key).Concat(input.OtherRequests).Distinct(StringComparer.Ordinal).ToList();
                }

                if (input.OtherRequests.Count > 0)
                {
                    await CancelAsync(name, arguments, state, McpElicitationAction.Decline).ConfigureAwait(false);
                    throw new McpClientException("The server asked for input bam can't give (only an approval link is supported), so the call was declined.");
                }

                Dictionary<string, McpElicitationAction> answers = new Dictionary<string, McpElicitationAction>(StringComparer.Ordinal);
                foreach (McpUrlElicitation link in input.Links)
                {
                    if (AnswerElicitation(state, link) == McpElicitationAction.Decline)
                    {
                        await CancelAsync(name, arguments, state, McpElicitationAction.Decline).ConfigureAwait(false);
                        throw state.LinkRefused ? RefusedLink() : TooManyLinks();
                    }

                    // Accept only for a link that has been shown (AnswerElicitation shows it or declines).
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
                    throw await StopWaitingAsync(name, arguments, state, null).ConfigureAwait(false);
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && (state.Waiting || state.LinkShown || OlderCallUnanswered(state)))
        {
            _presenter.Cancelling();
            await CancelAsync(name, arguments, state, McpElicitationAction.Cancel).ConfigureAwait(false);
            throw;
        }
        catch (Exception) when (OlderCallUnanswered(state))
        {
            // A 2025-11-25 call left with no answer (a timeout, a 429 on the elicitation's answer, a broken stream): the
            // server is told, as the spec asks on a timeout, since a dropped connection isn't a cancel there.
            await CancelAsync(name, arguments, state, McpElicitationAction.Cancel).ConfigureAwait(false);
            throw;
        }
    }

    // A 2025-11-25 tools/call this runner sent and is leaving without its answer.
    private bool OlderCallUnanswered(CallState state) => !_client.TakesInputRounds && state.PendingId is not null && !state.CancelSent;

    // A 429 during the wait: back off for Retry-After, capped to the wait that's left, and stop (with the one cancel) when
    // the wait or the back-offs run out.
    private async Task BackOffAsync(string name, JsonObject arguments, CallState state, McpClientException slowDown, CancellationToken cancellationToken)
    {
        TimeSpan left = MaxWait - (_clock.GetUtcNow() - state.Started);
        if (state.BackOffs >= MaxBackOffs || left <= TimeSpan.Zero)
        {
            throw await StopWaitingAsync(name, arguments, state, slowDown).ConfigureAwait(false);
        }

        state.BackOffs++;
        TimeSpan delay = slowDown.RetryAfter ?? TimeSpan.FromSeconds(5);
        delay = delay < MinimumRoundInterval ? MinimumRoundInterval : delay > MaxBackOff ? MaxBackOff : delay;
        delay = delay > left ? left : delay;
        _presenter.BackOff(delay);
        await Delay(delay, cancellationToken).ConfigureAwait(false);
        if (_clock.GetUtcNow() - state.Started >= MaxWait)
        {
            throw await StopWaitingAsync(name, arguments, state, slowDown).ConfigureAwait(false);
        }
    }

    private async Task<McpClientException> StopWaitingAsync(string name, JsonObject arguments, CallState state, McpClientException? slowDown)
    {
        await CancelAsync(name, arguments, state, McpElicitationAction.Cancel).ConfigureAwait(false);
        TimeSpan waited = _clock.GetUtcNow() - state.Started;
        string why = slowDown is null ? string.Empty : $" (the server kept asking bam to slow down: {state.BackOffs} back-offs)";
        string message = $"Stopped waiting for approval after {Describe(waited)} and {state.Rounds} requests{why}, and asked the server to cancel the approval.";
        return slowDown is null ? new McpClientException(message) : new McpClientException(message, slowDown);
    }

    private McpElicitationAction AnswerElicitation(CallState state, McpUrlElicitation link)
    {
        state.Waiting = true;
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

        if (state.Shown.Contains(checkedLink.AbsoluteUri))
        {
            return McpElicitationAction.Accept;
        }

        if (state.Shown.Count >= MaxLinks)
        {
            // Never accept a link the person wasn't shown.
            state.TooManyLinks = true;
            return McpElicitationAction.Decline;
        }

        state.Shown.Add(checkedLink.AbsoluteUri);
        _presenter.ShowLink(checkedLink, link.Message);
        return McpElicitationAction.Accept;
    }

    // Sent once, under its own time limit, never the cancelled token; a failure is ignored (the approval still ends by its
    // own time).  On 2026-07-28: a retry with the state as received, answering each input request the server last made.  On
    // 2025-11-25 the held request was already left; the server is told with notifications/cancelled for its id, never a
    // second tools/call.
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
                if (_client.TakesInputRounds)
                {
                    IReadOnlyList<string> keys = state.Keys.Count > 0 ? state.Keys : new[] { ApprovalKey };
                    Dictionary<string, McpElicitationAction> answers = keys.ToDictionary(key => key, key => action, StringComparer.Ordinal);
                    await _client.CallToolRoundAsync(name, arguments, new McpToolRetry(state.RequestState, answers), (link, token) => McpElicitationAction.Cancel, limit.Token).ConfigureAwait(false);
                }
                else if (state.PendingId is int requestId)
                {
                    // This call's own id, as its round reported it: never another call's on the same client.
                    await _client.NotifyCancelledAsync(requestId, "The client stopped waiting for this call.", limit.Token).ConfigureAwait(false);
                }
            }
            catch (McpClientException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private static McpClientException RefusedLink()
    {
        return new McpClientException("The server sent an approval address that isn't an https link on its own host, so it wasn't opened and the call was declined. Nothing ran.");
    }

    private McpClientException TooManyLinks()
    {
        return new McpClientException($"The server sent more than {MaxLinks} different approval links for one call, so the call was declined rather than open another page.");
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

        // The id of this call's tools/call while it is sent and not yet answered.
        public int? PendingId { get; set; }

        public IReadOnlyList<string> Keys { get; set; } = Array.Empty<string>();

        public List<string> Shown { get; } = new List<string>();

        public int Rounds { get; set; }

        public int BackOffs { get; set; }

        public bool Waiting { get; set; }

        public bool LinkShown => Shown.Count > 0;

        public bool LinkRefused { get; set; }

        public bool TooManyLinks { get; set; }

        public bool OwnerNoticeGiven { get; set; }

        public bool CancelSent { get; set; }
    }
}
