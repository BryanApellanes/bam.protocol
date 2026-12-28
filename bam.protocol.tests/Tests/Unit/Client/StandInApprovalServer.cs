using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Bam.Protocol.Tests;

/// <summary>
/// A stand-in for bambot's <c>/mcp</c> approval path (bambot#506/#524), on the wire shapes the MCP C# SDK 2.5.0 uses:
/// <c>server/discover</c> and per-request <c>_meta</c> for 2026-07-28, "input required" answers carrying the approval link
/// once and then the request state alone, and for a 2025-11-25 server the <c>initialize</c> handshake and an
/// <c>elicitation/create</c> request on the call's own event stream.  No sign-in: the client is given a plain HttpClient.
/// </summary>
internal sealed class StandInApprovalServer : HttpMessageHandler
{
    internal static readonly Uri Endpoint = new Uri("https://mcp.test/mcp");

    internal const string Ran = "ran";
    internal const string Denied = "'t' didn't run: it was denied. Nothing ran.";
    internal const string Declined = "'t' didn't run: it was declined in your client. Nothing ran.";
    internal const string TimedOut = "'t' didn't run: nobody answered in time. Nothing ran.";
    internal const string Restarted = "'t' didn't run: bambot stopped before it was answered. Nothing ran.";
    internal const string AlreadyRanText = "This approved call to 't' already ran. Call again to ask for a new approval.";
    internal const string SignInEnded = "Your sign-in ended before 't' ran. Nothing ran; sign in again and call with the same arguments.";
    internal const string NotWaiting = "That approval isn't waiting any more: it ended (bambot may have restarted), or it isn't for this call. Call again to ask for a new approval.";

    private readonly object _lock = new object();
    private TaskCompletionSource<string>? _elicitationAnswer;
    private int _inputAnswers;

    /// <summary>Whether the server speaks 2026-07-28; false plays a 2025-11-25 server that refuses <c>server/discover</c>.</summary>
    internal bool Latest { get; init; } = true;

    /// <summary>How an older server refuses <c>server/discover</c>: a JSON-RPC error (default) or an HTTP status.</summary>
    internal HttpStatusCode? DiscoverRefusedWith { get; init; }

    /// <summary>The approval link sent; null with <see cref="Production"/>.</summary>
    internal string Link { get; init; } = "https://mcp.test/approvals/a-1";

    /// <summary>A production call: no link is ever sent, it waits for the owner.</summary>
    internal bool Production { get; init; }

    /// <summary>The state sent with every "input required" answer: deliberately awkward, to show it comes back unchanged.</summary>
    internal string State { get; init; } = "st/1+=\"q\" ü \\u0041";

    /// <summary>How many state-only answers come before the ending; -1 never ends.</summary>
    internal int StateOnlyRounds { get; init; } = 2;

    /// <summary>The ending: <see cref="Ran"/> runs the tool; any other text is a refusal.</summary>
    internal string Ending { get; init; } = Ran;

    /// <summary>Sends the link again on every answer, to show the client shows it once.</summary>
    internal bool LinkEveryRound { get; init; }

    /// <summary>The 1-based tool-call posts answered 429 <c>too_many_requests</c>.</summary>
    internal HashSet<int> TooManyOn { get; init; } = new HashSet<int>();

    /// <summary>The <c>Retry-After</c> sent with a 429, in seconds.</summary>
    internal int RetryAfterSeconds { get; init; } = 2;

    /// <summary>How long a state-only answer is held, as bambot holds a round.</summary>
    internal TimeSpan Hold { get; init; } = TimeSpan.Zero;

    /// <summary>A 2025-11-25 call is held after the elicitation is answered until the request is cancelled.</summary>
    internal bool HoldLegacyForever { get; init; }

    /// <summary>Whether a call needs an approval; false answers the first call with <see cref="Ending"/>, as a tool with no approval.</summary>
    internal bool NeedsApproval { get; init; } = true;

    /// <summary>
    /// The links sent on each "input required" answer, by answer (0 is the first), under the keys <c>approval</c>,
    /// <c>approval-2</c> and so on; an answer past the list falls back to <see cref="Link"/> and <see cref="LinkEveryRound"/>.
    /// On 2025-11-25 the first entry is sent as one <c>elicitation/create</c> per link.
    /// </summary>
    internal List<List<string>> RoundLinks { get; init; } = new List<List<string>>();

    /// <summary>Answers the client's answer to an <c>elicitation/create</c> with 429, as a rate limit would.</summary>
    internal bool TooManyOnElicitationAnswer { get; init; }

    /// <summary>The request ids named by <c>notifications/cancelled</c>, in order.</summary>
    internal List<int> Cancelled { get; } = new List<int>();

    /// <summary>The JSON-RPC id of each tool-call post, in order.</summary>
    internal List<int> ToolCallIds { get; } = new List<int>();

    /// <summary>The tool-call params as received, in order.</summary>
    internal List<JsonObject> ToolCalls { get; } = new List<JsonObject>();

    /// <summary>The headers of each tool-call post, by name, in order.</summary>
    internal List<Dictionary<string, string>> ToolCallHeaders { get; } = new List<Dictionary<string, string>>();

    /// <summary>The methods posted, in order.</summary>
    internal List<string> Methods { get; } = new List<string>();

    /// <summary>The <c>initialize</c> params, when one came.</summary>
    internal JsonObject? Initialize { get; private set; }

    /// <summary>Answers given to an <c>elicitation/create</c>, in order.</summary>
    internal List<string> ElicitationAnswers { get; } = new List<string>();

    /// <summary>Every answer carried by each tool-call post, by key, in order (empty for a post with none).</summary>
    internal List<Dictionary<string, string>> RetryAnswersByKey => ToolCalls.Select(call => (call["inputResponses"] as JsonObject)?.ToDictionary(answer => answer.Key, answer => answer.Value?["action"]?.GetValue<string>() ?? "none") ?? new Dictionary<string, string>()).ToList();

    /// <summary>Answers (accept, decline, cancel) carried by tool-call retries under <c>approval</c>, in order.</summary>
    internal List<string> RetryAnswers => ToolCalls.Select(call => call["inputResponses"]?["approval"]?["action"]?.GetValue<string>()).Where(action => action is not null).Select(action => action!).ToList();

    /// <summary>How many times the tool ran.</summary>
    internal int Runs { get; private set; }

    private int _waitingRounds;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Delete)
        {
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        string body = await request.Content!.ReadAsStringAsync(cancellationToken);
        JsonObject message = JsonNode.Parse(body)!.AsObject();
        if (!message.ContainsKey("method"))
        {
            // The client's answer to an elicitation/create.
            string action = message["result"]?["action"]?.GetValue<string>() ?? "none";
            lock (_lock)
            {
                ElicitationAnswers.Add(action);
            }

            if (TooManyOnElicitationAnswer)
            {
                HttpResponseMessage slow = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"code\":\"too_many_requests\",\"message\":\"Too many requests; wait and try again.\"}", Encoding.UTF8, "application/json") };
                slow.Headers.Add("Retry-After", "2");
                return slow;
            }

            _elicitationAnswer?.TrySetResult(action);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }

        string method = message["method"]!.GetValue<string>();
        lock (_lock)
        {
            Methods.Add(method);
        }

        if (!message.ContainsKey("id"))
        {
            if (method == "notifications/cancelled" && message["params"]?["requestId"] is JsonValue cancelled && cancelled.TryGetValue(out int cancelledId))
            {
                lock (_lock)
                {
                    Cancelled.Add(cancelledId);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }

        JsonNode id = message["id"]!.DeepClone();
        JsonObject parameters = message["params"] as JsonObject ?? new JsonObject();
        switch (method)
        {
            case "server/discover":
                if (!Latest)
                {
                    return DiscoverRefusedWith is HttpStatusCode status
                        ? new HttpResponseMessage(status)
                        : Json(Error(id, -32601, "Method not found: server/discover"));
                }

                return Json(Result(id, new JsonObject
                {
                    ["supportedVersions"] = new JsonArray("2026-07-28"),
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["resultType"] = "complete",
                    ["_meta"] = new JsonObject { ["io.modelcontextprotocol/serverInfo"] = new JsonObject { ["name"] = "bambot", ["version"] = "5" } }
                }), true);
            case "initialize":
                Initialize = parameters;
                HttpResponseMessage initialized = Json(Result(id, new JsonObject { ["protocolVersion"] = "2025-11-25", ["capabilities"] = new JsonObject(), ["serverInfo"] = new JsonObject { ["name"] = "bambot" } }), true);
                initialized.Headers.Add("Mcp-Session-Id", "s-1");
                return initialized;
            case "tools/list":
                return Json(Result(id, new JsonObject { ["tools"] = new JsonArray(new JsonObject { ["name"] = "t" }) }));
            case "tools/call":
                return await ToolCallAsync(request, id, parameters, cancellationToken);
            default:
                return Json(Error(id, -32601, "Method not found"));
        }
    }

    private async Task<HttpResponseMessage> ToolCallAsync(HttpRequestMessage request, JsonNode id, JsonObject parameters, CancellationToken cancellationToken)
    {
        int post;
        lock (_lock)
        {
            ToolCalls.Add((JsonObject)parameters.DeepClone());
            ToolCallIds.Add(id.GetValue<int>());
            ToolCallHeaders.Add(request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase));
            post = ToolCalls.Count;
        }

        if (TooManyOn.Contains(post))
        {
            HttpResponseMessage slow = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"code\":\"too_many_requests\",\"message\":\"Too many requests; wait and try again.\"}", Encoding.UTF8, "application/json") };
            slow.Headers.Add("Retry-After", RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return slow;
        }

        if (!NeedsApproval)
        {
            return Json(Result(id, Conclude()), true);
        }

        if (!Latest)
        {
            // 2025-11-25 has no inputResponses or requestState: a real older server ignores them, so every call is a new call.
            return Legacy(id, cancellationToken);
        }

        bool declined = parameters["inputResponses"] is JsonObject responses
            && responses.Any(answer => answer.Value?["action"]?.GetValue<string>() is "decline" or "cancel");
        if (declined)
        {
            return Json(Result(id, ToolText(Declined, true)), true);
        }

        string? state = parameters["requestState"]?.GetValue<string>();
        if (state is null)
        {
            return Json(Result(id, InputRequired(!Production)), true);
        }

        if (!string.Equals(state, State, StringComparison.Ordinal))
        {
            return Json(Result(id, ToolText(NotWaiting, true)), true);
        }

        int waited = Interlocked.Increment(ref _waitingRounds);
        if (StateOnlyRounds < 0 || waited <= StateOnlyRounds)
        {
            if (Hold > TimeSpan.Zero)
            {
                await Task.Delay(Hold, cancellationToken);
            }

            return Json(Result(id, InputRequired(LinkEveryRound && !Production)), true);
        }

        return Json(Result(id, Conclude()), true);
    }

    private JsonObject Conclude()
    {
        if (Ending != Ran)
        {
            return ToolText(Ending, true);
        }

        lock (_lock)
        {
            if (Runs > 0)
            {
                return ToolText(AlreadyRanText, true);
            }

            Runs++;
        }

        return ToolText(Ran, false);
    }

    private HttpResponseMessage Legacy(JsonNode id, CancellationToken cancellationToken)
    {
        Channel<string> events = Channel.CreateUnbounded<string>();
        _ = Task.Run(async () =>
        {
            try
            {
                if (!Production)
                {
                    await events.Writer.WriteAsync("event: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/message\",\"params\":{}}\n\n");
                    List<string> links = RoundLinks.Count > 0 ? RoundLinks[0] : new List<string> { Link };
                    for (int i = 0; i < links.Count; i++)
                    {
                        _elicitationAnswer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                        JsonObject elicit = new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = 7 + i,
                            ["method"] = "elicitation/create",
                            ["params"] = new JsonObject { ["mode"] = "url", ["elicitationId"] = "a-" + (i + 1), ["url"] = links[i], ["message"] = "Approve or deny: t" }
                        };
                        await events.Writer.WriteAsync("event: message\ndata: " + elicit.ToJsonString() + "\n\n");
                        string answer = await _elicitationAnswer.Task.WaitAsync(cancellationToken);
                        if (answer != "accept")
                        {
                            await events.Writer.WriteAsync("event: message\ndata: " + Result(id, ToolText(Declined, true)).ToJsonString() + "\n\n");
                            return;
                        }
                    }
                }

                if (HoldLegacyForever)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                await events.Writer.WriteAsync("event: message\ndata: " + Result(id, Conclude()).ToJsonString() + "\n\n");
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                events.Writer.TryComplete();
            }
        });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new ChannelStream(events.Reader)) { Headers = { { "Content-Type", "text/event-stream" } } } };
    }

    private JsonObject InputRequired(bool withLink)
    {
        int answer = Interlocked.Increment(ref _inputAnswers) - 1;
        List<string> links = answer < RoundLinks.Count ? RoundLinks[answer] : withLink ? new List<string> { Link } : new List<string>();
        if (Production)
        {
            links = new List<string>();
        }

        JsonObject result = new JsonObject { ["requestState"] = State, ["resultType"] = "input_required" };
        if (links.Count > 0)
        {
            JsonObject requests = new JsonObject();
            for (int i = 0; i < links.Count; i++)
            {
                requests[i == 0 ? "approval" : "approval-" + (i + 1)] = new JsonObject
                {
                    ["method"] = "elicitation/create",
                    ["params"] = new JsonObject { ["mode"] = "url", ["elicitationId"] = "a-" + (i + 1), ["url"] = links[i], ["message"] = "Approve or deny: t \u001b[31mred‮" }
                };
            }

            result["inputRequests"] = requests;
        }

        return result;
    }

    private static JsonObject ToolText(string text, bool isError) => new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), ["isError"] = isError, ["resultType"] = "complete" };

    private static JsonObject Result(JsonNode id, JsonObject result) => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };

    private static JsonObject Error(JsonNode id, int code, string text) => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = text } };

    private static HttpResponseMessage Json(JsonObject body, bool asEvents = false)
    {
        return asEvents
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("event: message\ndata: " + body.ToJsonString() + "\n\n", Encoding.UTF8, "text/event-stream") }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }

    private sealed class ChannelStream : Stream
    {
        private readonly ChannelReader<string> _reader;
        private byte[] _pending = Array.Empty<byte>();
        private int _offset;

        public ChannelStream(ChannelReader<string> reader)
        {
            _reader = reader;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset >= _pending.Length)
            {
                if (!await _reader.WaitToReadAsync(cancellationToken) || !_reader.TryRead(out string? next))
                {
                    return 0;
                }

                _pending = Encoding.UTF8.GetBytes(next);
                _offset = 0;
            }

            int n = Math.Min(buffer.Length, _pending.Length - _offset);
            _pending.AsMemory(_offset, n).CopyTo(buffer);
            _offset += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
