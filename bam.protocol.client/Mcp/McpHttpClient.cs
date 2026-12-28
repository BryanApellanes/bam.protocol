using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bam.Protocol.Client.Oauth;

namespace Bam.Protocol.Client.Mcp;

/// <summary>
/// A Model Context Protocol client over streamable HTTP: <c>tools/list</c> and <c>tools/call</c> as JSON-RPC posts,
/// accepting a JSON or a server-sent-events answer.  It asks for MCP 2026-07-28 first (<c>server/discover</c>, then
/// every request carries its protocol version and capabilities in <c>_meta</c>, with no session); a server that doesn't
/// know that revision gets the 2025-11-25 <c>initialize</c> handshake, and its <c>Mcp-Session-Id</c> is carried once it
/// hands one out.  Either way the client declares that it can show URL elicitations, so a tool call that needs an
/// approval comes back as an "input required" round (<see cref="CallToolRoundAsync"/>) or, from an older server, as an
/// <c>elicitation/create</c> request on the call's own event stream.  Authentication is the <see cref="HttpClient"/>'s business: give it a
/// <see cref="DpopHttpHandler"/> for a server like bambot's that wants DPoP-bound tokens.  Dispose it (or call
/// <see cref="CloseAsync"/>) when done, so the server can let go of the session: servers cap how many one caller holds.
/// Redirects are refused, and each request, body included, has a time limit.
/// </summary>
public sealed class McpHttpClient : IAsyncDisposable
{
    /// <summary>The most pages of tools read.</summary>
    public const int MaxToolPages = 100;

    /// <summary>The protocol revision asked for first: the first with multi round-trip ("input required") requests.</summary>
    public const string ProtocolVersion = "2026-07-28";

    /// <summary>The revision asked for in <c>initialize</c> when the server doesn't take <see cref="ProtocolVersion"/>.</summary>
    public const string FallbackProtocolVersion = "2025-11-25";

    /// <summary>The per-request metadata key naming the protocol version (2026-07-28).</summary>
    public const string ProtocolVersionMetaKey = "io.modelcontextprotocol/protocolVersion";

    /// <summary>The per-request metadata key carrying the client's capabilities (2026-07-28).</summary>
    public const string ClientCapabilitiesMetaKey = "io.modelcontextprotocol/clientCapabilities";

    /// <summary>The per-request metadata key carrying the client's name and version (2026-07-28).</summary>
    public const string ClientInfoMetaKey = "io.modelcontextprotocol/clientInfo";

    /// <summary>The metadata key a <c>server/discover</c> answer names the server under.</summary>
    public const string ServerInfoMetaKey = "io.modelcontextprotocol/serverInfo";

    /// <summary>The name the client gives itself in <c>initialize</c>.</summary>
    public const string ClientName = "bam";

    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly string _clientVersion;
    private readonly SemaphoreSlim _starting = new SemaphoreSlim(1, 1);
    private string? _sessionId;
    private string? _negotiatedVersion;
    private bool _stateless;
    private int _nextId;

    /// <summary>Makes the client.</summary>
    /// <param name="http">The client to post with, carrying whatever authentication the server needs.</param>
    /// <param name="endpoint">The server's MCP endpoint, such as <c>https://dev.bambot.net/mcp</c>.</param>
    /// <param name="clientVersion">The version the client reports.</param>
    public McpHttpClient(HttpClient http, Uri endpoint, string clientVersion = "1.0.0")
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(endpoint);
        _http = http;
        _endpoint = endpoint;
        _clientVersion = clientVersion;
    }

    /// <summary>How long a request other than a tool call may take, answer included.  Default 30 seconds.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a tool call may take, answer included.  Default 5 minutes.  Each request also asks its access token to
    /// last this long (see <see cref="DpopHttpHandler.MinimumTokenLifetime"/>); <see cref="Timeout.InfiniteTimeSpan"/>
    /// asks for as long as a token can last.
    /// </summary>
    public TimeSpan ToolCallTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The longest answer a tool call may send, in bytes (4 MiB unless set); a tool can return a file or a long
    /// listing.  Every other answer is held to <see cref="OauthReply.MaxBytes"/>.  An event stream may also carry at
    /// most <see cref="MaxUnreadableEvents"/> events that aren't JSON.
    /// </summary>
    public int MaxToolAnswerBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>How many events that aren't JSON an answer's event stream may carry before it's given up on.</summary>
    public const int MaxUnreadableEvents = 100;

    /// <summary>The MCP endpoint this client talks to; an approval link must be on its host.</summary>
    public Uri Endpoint => _endpoint;

    /// <summary>Whether to ask for <see cref="ProtocolVersion"/> first.  Default true; false goes straight to the 2025-11-25 handshake.</summary>
    public bool PreferLatestProtocol { get; init; } = true;

    /// <summary>Whether the server answered in 2026-07-28 or later, so a tool call can come back "input required".</summary>
    public bool TakesInputRounds => _negotiatedVersion is { Length: 10 } version && string.CompareOrdinal(version, ProtocolVersion) >= 0;

    /// <summary>The server's session id, once it has handed one out.</summary>
    public string? SessionId => _sessionId;

    /// <summary>The server's description of itself, once initialized.</summary>
    public McpServerInfo? Server { get; private set; }

    /// <summary>
    /// Opens the conversation: <c>server/discover</c> for 2026-07-28, which needs no session; a server that doesn't take
    /// that revision (an error, or an answer that doesn't list it) gets <c>initialize</c> then
    /// <c>notifications/initialized</c> for 2025-11-25.  A sign-in, permission or rate-limit refusal of the discovery isn't
    /// taken as an older server: it's thrown.
    /// </summary>
    /// <param name="cancellationToken">Cancels the calls.</param>
    /// <returns>The server's description of itself.</returns>
    /// <exception cref="McpClientException">The server refused or answered with something other than MCP.</exception>
    public async Task<McpServerInfo> InitializeAsync(CancellationToken cancellationToken = default)
    {
        // A new session always starts without the old one's id and version.
        ForgetSession();
        if (PreferLatestProtocol)
        {
            McpServerInfo? discovered = await DiscoverAsync(cancellationToken).ConfigureAwait(false);
            if (discovered is not null)
            {
                Server = discovered;
                return discovered;
            }
        }

        JsonObject parameters = new JsonObject
        {
            ["protocolVersion"] = FallbackProtocolVersion,
            ["capabilities"] = Capabilities(),
            ["clientInfo"] = ClientInfo()
        };
        JsonElement result = await CallAsync("initialize", parameters, cancellationToken).ConfigureAwait(false);
        string version = SendableVersion(Text(result, "protocolVersion") ?? FallbackProtocolVersion);
        JsonElement info = result.TryGetProperty("serverInfo", out JsonElement serverInfo) ? serverInfo : default;
        McpServerInfo server = new McpServerInfo(info.ValueKind == JsonValueKind.Object ? Text(info, "name") : null, info.ValueKind == JsonValueKind.Object ? Text(info, "version") : null, version);
        _negotiatedVersion = version;
        await NotifyAsync("notifications/initialized", cancellationToken).ConfigureAwait(false);
        // Set last: a call that sees Server skips the start, so the session has to be fully open by then.
        Server = server;
        return Server;
    }

    private async Task<McpServerInfo?> DiscoverAsync(CancellationToken cancellationToken)
    {
        _stateless = true;
        _negotiatedVersion = ProtocolVersion;
        JsonElement result;
        try
        {
            result = await CallAsync("server/discover", new JsonObject(), cancellationToken).ConfigureAwait(false);
        }
        catch (McpClientException ex) when (OlderServer(ex))
        {
            ForgetSession();
            return null;
        }
        catch
        {
            ForgetSession();
            throw;
        }

        bool takesLatest = result.TryGetProperty("supportedVersions", out JsonElement versions) && versions.ValueKind == JsonValueKind.Array
            && versions.EnumerateArray().Any(version => version.ValueKind == JsonValueKind.String && version.GetString() == ProtocolVersion);
        if (!takesLatest)
        {
            ForgetSession();
            return null;
        }

        JsonElement info = result.TryGetProperty("_meta", out JsonElement meta) && meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty(ServerInfoMetaKey, out JsonElement named) ? named : default;
        return new McpServerInfo(info.ValueKind == JsonValueKind.Object ? Text(info, "name") : null, info.ValueKind == JsonValueKind.Object ? Text(info, "version") : null, ProtocolVersion);
    }

    // A server that doesn't know server/discover answers with a JSON-RPC error, or refuses the request's shape (no
    // session, an unknown version header). A sign-in, permission, rate-limit or availability refusal is about the caller
    // or the moment, not the revision, and a server that couldn't be reached gives no answer at all.
    private static bool OlderServer(McpClientException ex)
    {
        if (ex.RpcCode is not null)
        {
            // An internal error is the server failing, not a server that doesn't know the method.
            return ex.RpcCode != -32603;
        }

        return ex.Status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotAcceptable
            or HttpStatusCode.UnsupportedMediaType or HttpStatusCode.Accepted;
    }

    private static string SendableVersion(string version)
    {
        if (version.Length > 64 || !version.All(c => c >= '!' && c <= '~'))
        {
            throw new McpClientException($"The server named a protocol version that can't be sent back ({ServerText.Printable(version)}).");
        }

        return version;
    }

    // The client can show URL elicitations (an approval page); it declares no form elicitation, sampling or roots.
    private static JsonObject Capabilities() => new JsonObject { ["elicitation"] = new JsonObject { ["url"] = new JsonObject() } };

    private JsonObject ClientInfo() => new JsonObject { ["name"] = ClientName, ["version"] = _clientVersion };

    /// <summary>Lists the tools the server offers this caller.</summary>
    /// <param name="cancellationToken">Cancels the calls.</param>
    /// <returns>The tools, across every page.</returns>
    public async Task<IReadOnlyList<McpTool>> ListToolsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        List<McpTool> tools = new List<McpTool>();
        string? cursor = null;
        for (int page = 0; ; page++)
        {
            if (page == MaxToolPages)
            {
                throw new McpClientException($"The server's tool list ran past {MaxToolPages} pages, so it was given up on.");
            }

            JsonObject parameters = new JsonObject();
            if (cursor is not null)
            {
                parameters["cursor"] = cursor;
            }

            JsonElement result = await CallAsync("tools/list", parameters, cancellationToken).ConfigureAwait(false);
            if (result.TryGetProperty("tools", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement tool in list.EnumerateArray())
                {
                    string? name = tool.ValueKind == JsonValueKind.Object ? Text(tool, "name") : null;
                    if (name is not null)
                    {
                        tools.Add(new McpTool(name, Text(tool, "description"), tool.TryGetProperty("inputSchema", out JsonElement schema) ? schema.Clone() : null));
                    }
                }
            }

            cursor = Text(result, "nextCursor");
            if (string.IsNullOrEmpty(cursor))
            {
                break;
            }
        }

        return tools;
    }

    /// <summary>
    /// Calls a tool once, with no answer to give to an approval.  A call that comes back "input required" (it needs an
    /// approval) is thrown as <see cref="McpClientException"/> with code <c>input_required</c>: use
    /// <see cref="McpToolCallRunner"/>, or <see cref="CallToolRoundAsync"/>, to carry it through.
    /// </summary>
    /// <param name="name">The tool's name.</param>
    /// <param name="arguments">The tool's arguments.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What the tool answered; <see cref="McpToolResult.IsError"/> says whether the tool itself failed.</returns>
    public async Task<McpToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken = default)
    {
        McpToolRound round = await CallToolRoundAsync(name, arguments, null, (link, token) => McpElicitationAction.Decline, cancellationToken).ConfigureAwait(false);
        return round.Result ?? throw new McpClientException($"The server needs input before {ServerText.Printable(name)} can run, such as an approval.", null, "input_required");
    }

    /// <summary>
    /// One round of a tool call: the call, or its retry with the server's request state exactly as received and the
    /// client's answers.  An "input required" answer (MCP 2026-07-28) comes back as <see cref="McpToolRound.InputRequired"/>,
    /// never as an error.  An older server that asks through <c>elicitation/create</c> on the call's event stream gets
    /// <paramref name="elicitation"/>'s answer for a URL elicitation, and <c>decline</c> for anything else.
    /// </summary>
    /// <param name="name">The tool's name.</param>
    /// <param name="arguments">The tool's arguments, the same on every round.</param>
    /// <param name="retry">The retry's state and answers, or null for the first round.</param>
    /// <param name="elicitation">Answers an older server's URL elicitation; null declines it.</param>
    /// <param name="cancellationToken">Cancels the round.</param>
    /// <returns>The tool's answer, or the "input required" answer.</returns>
    public Task<McpToolRound> CallToolRoundAsync(string name, JsonObject arguments, McpToolRetry? retry, Func<McpUrlElicitation, CancellationToken, McpElicitationAction>? elicitation, CancellationToken cancellationToken = default)
    {
        return CallToolRoundAsync(name, arguments, retry, elicitation, null, cancellationToken);
    }

    /// <summary>
    /// One round of a tool call, as <see cref="CallToolRoundAsync(string, JsonObject, McpToolRetry?, Func{McpUrlElicitation, CancellationToken, McpElicitationAction}?, CancellationToken)"/>,
    /// telling the caller the JSON-RPC id of its <c>tools/call</c> just before it is sent.  A caller that leaves a
    /// 2025-11-25 call unanswered names that id in <see cref="NotifyCancelledAsync"/>: the id is this round's own, never
    /// another call's on the same client.
    /// </summary>
    /// <param name="name">The tool's name.</param>
    /// <param name="arguments">The tool's arguments, the same on every round.</param>
    /// <param name="retry">The retry's state and answers, or null for the first round.</param>
    /// <param name="elicitation">Answers an older server's URL elicitation; null declines it.</param>
    /// <param name="sent">Given the request's id just before it is sent; null for none.</param>
    /// <param name="cancellationToken">Cancels the round.</param>
    /// <returns>The tool's answer, or the "input required" answer.</returns>
    public async Task<McpToolRound> CallToolRoundAsync(string name, JsonObject arguments, McpToolRetry? retry, Func<McpUrlElicitation, CancellationToken, McpElicitationAction>? elicitation, Action<int>? sent, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(arguments);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        JsonObject parameters = new JsonObject { ["name"] = name, ["arguments"] = arguments.DeepClone() };
        if (retry is not null)
        {
            if (retry.Answers.Count > 0)
            {
                JsonObject responses = new JsonObject();
                foreach (KeyValuePair<string, McpElicitationAction> answer in retry.Answers)
                {
                    responses[answer.Key] = new JsonObject { ["action"] = Wire(answer.Value) };
                }

                parameters["inputResponses"] = responses;
            }

            if (retry.RequestState is not null)
            {
                parameters["requestState"] = retry.RequestState;
            }
        }

        JsonElement result = await CallAsync("tools/call", parameters, cancellationToken, ToolCallTimeout, elicitation, sent).ConfigureAwait(false);
        if (string.Equals(Text(result, "resultType"), "input_required", StringComparison.Ordinal))
        {
            return new McpToolRound(null, InputRequired(result));
        }

        List<McpContent> content = new List<McpContent>();
        if (result.TryGetProperty("content", out JsonElement items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in items.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    content.Add(new McpContent(Text(item, "type") ?? "unknown", Text(item, "text")));
                }
            }
        }

        bool isError = result.TryGetProperty("isError", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;
        return new McpToolRound(new McpToolResult(isError, content), null);
    }

    /// <summary>The wire spelling of an elicitation answer.</summary>
    /// <param name="action">The answer.</param>
    /// <returns><c>accept</c>, <c>decline</c> or <c>cancel</c>.</returns>
    public static string Wire(McpElicitationAction action) => action switch
    {
        McpElicitationAction.Accept => "accept",
        McpElicitationAction.Decline => "decline",
        _ => "cancel"
    };

    private static McpInputRequired InputRequired(JsonElement result)
    {
        // The state is opaque: kept exactly as sent, and only a string is a state.
        string? state = result.TryGetProperty("requestState", out JsonElement stateValue) && stateValue.ValueKind == JsonValueKind.String ? stateValue.GetString() : null;
        List<McpUrlElicitation> links = new List<McpUrlElicitation>();
        List<string> others = new List<string>();
        if (result.TryGetProperty("inputRequests", out JsonElement requests) && requests.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty request in requests.EnumerateObject())
            {
                McpUrlElicitation? link = request.Value.ValueKind == JsonValueKind.Object && Text(request.Value, "method") == "elicitation/create"
                    && request.Value.TryGetProperty("params", out JsonElement linkParams)
                    ? UrlElicitation(request.Name, linkParams)
                    : null;
                if (link is null)
                {
                    others.Add(request.Name);
                }
                else
                {
                    links.Add(link);
                }
            }
        }

        if (state is null && links.Count == 0 && others.Count == 0)
        {
            throw new McpClientException("The server answered \"input required\" with neither input requests nor a request state.");
        }

        return new McpInputRequired(state, links, others);
    }

    private static McpUrlElicitation? UrlElicitation(string key, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object || Text(parameters, "mode") != "url")
        {
            return null;
        }

        string? url = Text(parameters, "url");
        return url is null ? null : new McpUrlElicitation(key, url, Text(parameters, "elicitationId"), Text(parameters, "message"));
    }

    /// <summary>
    /// Reads a tool argument written as <c>name=value</c> on a command line: a value that parses as JSON (a number,
    /// <c>true</c>, an object) is kept as JSON, anything else is a string.
    /// </summary>
    /// <param name="arguments">The arguments, each <c>name=value</c>.</param>
    /// <returns>The arguments object.</returns>
    /// <exception cref="ArgumentException">An argument has no <c>=</c> or no name.</exception>
    public static JsonObject ParseArguments(IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        JsonObject result = new JsonObject();
        foreach (string argument in arguments)
        {
            int equals = argument.IndexOf('=');
            if (equals <= 0)
            {
                throw new ArgumentException($"\"{argument}\" isn't name=value.", nameof(arguments));
            }

            string name = argument.Substring(0, equals);
            string value = argument.Substring(equals + 1);
            JsonNode? node;
            try
            {
                node = JsonNode.Parse(value);
            }
            catch (JsonException)
            {
                node = JsonValue.Create(value);
            }

            result[name] = node ?? JsonValue.Create(value);
        }

        return result;
    }

    /// <summary>
    /// Ends the session: sends <c>DELETE</c> with the session id, as the protocol asks of a client that no longer needs
    /// one.  A server that doesn't allow that (405) or has already let it go (404) is fine.  Nothing is sent when there's
    /// no session.  Afterwards the client starts a new session on its next call.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="McpClientException">The server couldn't be reached or refused otherwise.</exception>
    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        string? sessionId = _sessionId;
        string? version = _negotiatedVersion;
        ForgetSession();
        if (sessionId is null)
        {
            return;
        }

        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Delete, _endpoint);
        request.Headers.Add("Mcp-Session-Id", sessionId);
        if (version is not null)
        {
            request.Headers.Add("MCP-Protocol-Version", version);
        }

        OauthReply reply = (await SendAsync(request, RequestTimeout, cancellationToken).ConfigureAwait(false)).Reply;
        if (!reply.IsSuccess && reply.Status != HttpStatusCode.MethodNotAllowed && reply.Status != HttpStatusCode.NotFound)
        {
            throw Refused(reply, null);
        }
    }

    /// <summary>Ends the session (see <see cref="CloseAsync"/>), ignoring a failure: the server lets it go in time anyway.</summary>
    /// <returns>A task that completes when the session is closed.</returns>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await CloseAsync().ConfigureAwait(false);
        }
        catch (McpClientException)
        {
        }
    }

    private void ForgetSession()
    {
        _sessionId = null;
        _negotiatedVersion = null;
        _stateless = false;
        Server = null;
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (Server is not null)
        {
            return;
        }

        // Two first calls at once would open two sessions, and the first would never be closed.
        await _starting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Server is null)
            {
                await InitializeAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _starting.Release();
        }
    }

    private async Task<JsonElement> CallAsync(string method, JsonObject parameters, CancellationToken cancellationToken, TimeSpan? timeout = null, Func<McpUrlElicitation, CancellationToken, McpElicitationAction>? elicitation = null, Action<int>? sent = null)
    {
        int id = Interlocked.Increment(ref _nextId);
        sent?.Invoke(id);
        if (_stateless)
        {
            // 2026-07-28 has no session: every request says which revision it speaks and what the client can do.
            parameters["_meta"] = new JsonObject
            {
                [ProtocolVersionMetaKey] = ProtocolVersion,
                [ClientCapabilitiesMetaKey] = Capabilities(),
                [ClientInfoMetaKey] = ClientInfo()
            };
        }

        JsonObject message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters };
        int maxBytes = method == "tools/call" ? MaxToolAnswerBytes : OauthReply.MaxBytes;
        EventStreamReader reader = new EventStreamReader(this, id, method, elicitation);
        McpReply reply = await PostAsync(message, timeout ?? RequestTimeout, cancellationToken, maxBytes, reader).ConfigureAwait(false);
        if (reply.Status == HttpStatusCode.Accepted)
        {
            throw new McpClientException($"The server accepted {method} without answering it.", reply.Status);
        }

        JsonElement response = FindResponse(reply, id, method);
        if (response.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.Object)
        {
            int code = error.TryGetProperty("code", out JsonElement codeValue) && codeValue.ValueKind == JsonValueKind.Number && codeValue.TryGetInt32(out int number) ? number : 0;
            string? text = Text(error, "message");
            throw new McpClientException($"The server refused {method}: {(text is null ? "no reason given" : ServerText.Printable(text).TrimEnd('.'))}.", reply.Status, null, code);
        }

        if (!response.TryGetProperty("result", out JsonElement result) || result.ValueKind != JsonValueKind.Object)
        {
            throw new McpClientException($"The server's answer to {method} has no result.", reply.Status);
        }

        return result.Clone();
    }

    /// <summary>
    /// Tells the server the client has stopped waiting for a request (<c>notifications/cancelled</c>).  Stopping a held
    /// tool call on a 2025-11-25 session uses this: that revision has no request state, so a second <c>tools/call</c>
    /// would be a new call.
    /// </summary>
    /// <param name="requestId">The JSON-RPC id of the stopped request, as the round reported it when it was sent.</param>
    /// <param name="reason">Why, for the server's log.</param>
    /// <param name="cancellationToken">Cancels the notification.</param>
    /// <returns>A task that completes when the server has taken the notification.</returns>
    public async Task NotifyCancelledAsync(int requestId, string? reason, CancellationToken cancellationToken = default)
    {
        JsonObject parameters = new JsonObject { ["requestId"] = requestId };
        if (reason is not null)
        {
            parameters["reason"] = reason;
        }

        await NotifyAsync("notifications/cancelled", cancellationToken, parameters).ConfigureAwait(false);
    }

    private async Task NotifyAsync(string method, CancellationToken cancellationToken, JsonObject? parameters = null)
    {
        JsonObject message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null)
        {
            message["params"] = parameters;
        }

        await PostAsync(message, RequestTimeout, cancellationToken).ConfigureAwait(false);
    }

    private async Task<McpReply> PostAsync(JsonObject message, TimeSpan timeout, CancellationToken cancellationToken, int maxBytes = OauthReply.MaxBytes, EventStreamReader? reader = null)
    {
        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (_sessionId is not null)
        {
            request.Headers.Add("Mcp-Session-Id", _sessionId);
        }

        if (_negotiatedVersion is not null)
        {
            request.Headers.Add("MCP-Protocol-Version", _negotiatedVersion);
        }

        // 2026-07-28 servers route on these headers and refuse a request without Mcp-Method (-32020); older ones ignore them.
        string? method = message["method"] is JsonValue methodValue && methodValue.TryGetValue(out string? named) ? named : null;
        if (method is not null && HeaderSafe(method))
        {
            request.Headers.TryAddWithoutValidation("Mcp-Method", method);
            string? name = method == "tools/call" && message["params"]?["name"] is JsonValue nameValue && nameValue.TryGetValue(out string? tool) ? tool : null;
            if (name is not null && HeaderSafe(name))
            {
                request.Headers.TryAddWithoutValidation("Mcp-Name", name);
            }
        }

        string? sent = _sessionId;
        Sent answer = await SendAsync(request, timeout, cancellationToken, maxBytes, reader).ConfigureAwait(false);
        OauthReply reply = answer.Reply;
        if (!reply.IsSuccess)
        {
            if (reply.Status == HttpStatusCode.NotFound && sent is not null)
            {
                // The session has ended; the next call has to start a new one, without this id.  Another call may have
                // started a new session meanwhile, and that one is kept.
                if (string.Equals(_sessionId, sent, StringComparison.Ordinal))
                {
                    ForgetSession();
                }

                throw new McpClientException("The server has ended this session (404). Call again to start a new one.", reply.Status, "session_ended");
            }

            throw Refused(reply, answer.RetryAfter);
        }

        return new McpReply(reply.Status, reply.Body, reply.ContentType);
    }

    private async Task<Sent> SendAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken cancellationToken, int maxBytes = OauthReply.MaxBytes, EventStreamReader? reader = null)
    {
        // bambot stops a request when its access token expires, so the token should outlast the call; a call with no
        // limit asks for as long as a token can last.
        request.Options.Set(DpopHttpHandler.MinimumTokenLifetime, timeout == Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : timeout);

        using (CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            if (timeout != Timeout.InfiniteTimeSpan)
            {
                deadline.CancelAfter(timeout);
            }

            try
            {
                using (request)
                using (HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false))
                {
                    string? redirected = ServerText.Redirected(response, _endpoint);
                    if (redirected is not null)
                    {
                        throw new McpClientException($"{_endpoint.GetLeftPart(UriPartial.Authority)} {redirected}.", response.StatusCode);
                    }

                    string? sessionId = response.Headers.TryGetValues("Mcp-Session-Id", out IEnumerable<string>? values) ? values.FirstOrDefault() : null;
                    if (response.IsSuccessStatusCode && sessionId is not null && sessionId.Length <= 256 && sessionId.All(c => c >= '!' && c <= '~'))
                    {
                        _sessionId = sessionId;
                    }

                    string? mediaType = response.Content.Headers.ContentType?.MediaType;
                    string text;
                    if (reader is not null && response.IsSuccessStatusCode && string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
                    {
                        // Read as it arrives: an older server asks for an elicitation on this stream and waits for the
                        // answer before it sends the result, so the stream can't be read to its end first.
                        using (Stream stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false))
                        {
                            text = await reader.ReadAsync(stream, maxBytes, response.StatusCode, deadline.Token).ConfigureAwait(false);
                        }

                        mediaType = "application/json";
                    }
                    else
                    {
                        byte[]? body = await BoundedResponseReader.ReadAsync(response, maxBytes, deadline.Token).ConfigureAwait(false);
                        if (body is null)
                        {
                            throw new McpClientException($"The server sent an answer longer than {maxBytes} bytes.", response.StatusCode);
                        }

                        text = Encoding.UTF8.GetString(body);
                    }

                    OauthReply reply = new OauthReply(response.StatusCode, text, mediaType,
                        response.Headers.WwwAuthenticate.Count == 0 ? null : string.Join(", ", response.Headers.WwwAuthenticate.Select(challenge => challenge.ToString())), null);
                    return new Sent(reply, RetryAfter(response));
                }
            }
            catch (HttpRequestException ex)
            {
                throw new McpClientException($"Couldn't reach {_endpoint.GetLeftPart(UriPartial.Authority)}: {ServerText.Printable(ex.Message)}", ex);
            }
            catch (IOException ex)
            {
                throw new McpClientException($"{_endpoint.GetLeftPart(UriPartial.Authority)}'s answer was cut off: {ServerText.Printable(ex.Message)}", ex);
            }
            catch (OauthClientException ex)
            {
                // From a DpopHttpHandler: the sign-in couldn't be renewed.
                throw new McpClientException(ex.Message, ex);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new McpClientException($"{_endpoint.GetLeftPart(UriPartial.Authority)} didn't answer within {Describe(timeout)}.", ex);
            }
        }
    }

    private static string Describe(TimeSpan timeout) => timeout.TotalSeconds < 120 ? $"{timeout.TotalSeconds:0.#} seconds" : $"{timeout.TotalMinutes:0.#} minutes";

    // Retry-After as seconds or a date, held to a day so a hostile value can't stall a client.
    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? header = response.Headers.RetryAfter;
        TimeSpan? delay = header?.Delta ?? (header?.Date is DateTimeOffset date ? date - DateTimeOffset.UtcNow : null);
        if (delay is not TimeSpan value)
        {
            return null;
        }

        return value < TimeSpan.Zero ? TimeSpan.Zero : value > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : value;
    }

    private static McpClientException Refused(OauthReply reply, TimeSpan? retryAfter)
    {
        string? code = reply.ErrorCode;
        string? described = reply.ErrorDescription;
        string message = reply.Status switch
        {
            HttpStatusCode.Unauthorized => $"The server wants a sign-in ({ServerText.Printable(reply.ChallengeParameter("error") ?? code ?? "unauthorized")}): {described ?? "sign in again"}.",
            HttpStatusCode.Forbidden => $"The server refused this caller ({code ?? "forbidden"}): {described ?? "not allowed"}.",
            HttpStatusCode.NotFound => "The server has no MCP endpoint there (404), or the session it handed out has ended.",
            _ => $"The server answered {(int)reply.Status} ({code ?? "no error code"}): {described ?? "no reason given"}."
        };
        return new McpClientException(message, reply.Status, code) { RetryAfter = retryAfter };
    }

    private static JsonElement FindResponse(McpReply reply, int id, string method)
    {
        IEnumerable<string> messages = string.Equals(reply.ContentType, "text/event-stream", StringComparison.OrdinalIgnoreCase)
            ? EventData(reply.Body)
            : new[] { reply.Body };
        int unreadable = 0;
        foreach (string text in messages)
        {
            JsonElement root;
            try
            {
                using (JsonDocument document = JsonDocument.Parse(text))
                {
                    root = document.RootElement.Clone();
                }
            }
            catch (JsonException)
            {
                if (++unreadable > MaxUnreadableEvents)
                {
                    throw new McpClientException($"The server's answer to {method} carried more than {MaxUnreadableEvents} events that weren't JSON, so it was given up on.", reply.Status);
                }

                continue;
            }

            // A server may send its own requests and notifications before the answer; those carry a method and are skipped.
            if (IsResponse(root, id))
            {
                return root;
            }
        }

        throw new McpClientException($"The server's answer to {method} wasn't a JSON-RPC response to it.", reply.Status);
    }

    // The data of each server-sent event: the "data:" lines of an event joined with newlines (HTML Living Standard 9.2.6).
    private static IEnumerable<string> EventData(string stream)
    {
        StringBuilder data = new StringBuilder();
        foreach (string raw in stream.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.Length == 0)
            {
                if (data.Length > 0)
                {
                    yield return data.ToString();
                    data.Clear();
                }

                continue;
            }

            if (raw.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                {
                    data.Append('\n');
                }

                data.Append(raw.Substring(5).TrimStart(' '));
            }
        }

        if (data.Length > 0)
        {
            yield return data.ToString();
        }
    }

    private static string? Text(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private sealed record McpReply(HttpStatusCode Status, string Body, string? ContentType);

    private sealed record Sent(OauthReply Reply, TimeSpan? RetryAfter);

    private static bool HeaderSafe(string value) => value.Length is > 0 and <= 256 && value.All(c => c >= '!' && c <= '~');

    // Reads a request's event stream as it arrives: returns the JSON-RPC response to the request, answers an older
    // server's elicitation/create on the way, and refuses any other server request.  The bytes read are capped.
    private sealed class EventStreamReader
    {
        private readonly McpHttpClient _owner;
        private readonly int _id;
        private readonly string _method;
        private readonly Func<McpUrlElicitation, CancellationToken, McpElicitationAction>? _elicitation;

        public EventStreamReader(McpHttpClient owner, int id, string method, Func<McpUrlElicitation, CancellationToken, McpElicitationAction>? elicitation)
        {
            _owner = owner;
            _id = id;
            _method = method;
            _elicitation = elicitation;
        }

        public async Task<string> ReadAsync(Stream stream, int maxBytes, HttpStatusCode status, CancellationToken cancellationToken)
        {
            using (StreamReader lines = new StreamReader(new CappedStream(stream, maxBytes), Encoding.UTF8))
            {
                StringBuilder data = new StringBuilder();
                int unreadable = 0;
                while (true)
                {
                    string? line;
                    try
                    {
                        line = await lines.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (InvalidDataException)
                    {
                        throw new McpClientException($"The server sent an answer longer than {maxBytes} bytes.", status);
                    }

                    if (line is null || line.Length == 0)
                    {
                        if (data.Length > 0)
                        {
                            string text = data.ToString();
                            data.Clear();
                            JsonElement? root = Parse(text);
                            if (root is null)
                            {
                                if (++unreadable > MaxUnreadableEvents)
                                {
                                    throw new McpClientException($"The server's answer to {_method} carried more than {MaxUnreadableEvents} events that weren't JSON, so it was given up on.", status);
                                }
                            }
                            else if (IsResponse(root.Value, _id))
                            {
                                return text;
                            }
                            else if (root.Value.ValueKind == JsonValueKind.Object && root.Value.TryGetProperty("method", out JsonElement method)
                                && root.Value.TryGetProperty("id", out JsonElement requestId))
                            {
                                await AnswerAsync(method.ValueKind == JsonValueKind.String ? method.GetString() : null, requestId, root.Value, cancellationToken).ConfigureAwait(false);
                            }
                        }

                        if (line is null)
                        {
                            throw new McpClientException($"The server's answer to {_method} wasn't a JSON-RPC response to it.", status);
                        }

                        continue;
                    }

                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        if (data.Length > 0)
                        {
                            data.Append('\n');
                        }

                        data.Append(line.Substring(5).TrimStart(' '));
                    }
                }
            }
        }

        // Only an elicitation is answered: it's what an older server holds the call for. Other server requests (sampling,
        // roots) are skipped, as before, since this client declares neither.
        private async Task AnswerAsync(string? method, JsonElement requestId, JsonElement request, CancellationToken cancellationToken)
        {
            if (method != "elicitation/create")
            {
                return;
            }

            McpUrlElicitation? link = request.TryGetProperty("params", out JsonElement parameters) ? UrlElicitation(McpToolCallRunner.ApprovalKey, parameters) : null;
            McpElicitationAction action = link is not null && _elicitation is not null ? _elicitation(link, cancellationToken) : McpElicitationAction.Decline;
            JsonObject message = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(requestId.GetRawText()),
                ["result"] = new JsonObject { ["action"] = Wire(action) }
            };
            await _owner.PostAsync(message, _owner.RequestTimeout, cancellationToken).ConfigureAwait(false);
        }

        private static JsonElement? Parse(string text)
        {
            try
            {
                using (JsonDocument document = JsonDocument.Parse(text))
                {
                    return document.RootElement.Clone();
                }
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    private static bool IsResponse(JsonElement root, int id)
    {
        return root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("method", out _)
            && root.TryGetProperty("id", out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && number == id;
    }

    // Counts the bytes read through it and fails past the cap, so an endless event stream can't be buffered.
    private sealed class CappedStream : Stream
    {
        private readonly Stream _inner;
        private readonly int _cap;
        private long _read;

        public CappedStream(Stream inner, int cap)
        {
            _inner = inner;
            _cap = cap;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Count(_inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Count(await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Count(await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Count(int read)
        {
            _read += read;
            if (_read > _cap)
            {
                throw new InvalidDataException("The answer ran past its cap.");
            }

            return read;
        }
    }
}
