using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bam.Protocol.Client.Oauth;

namespace Bam.Protocol.Client.Mcp;

/// <summary>
/// A Model Context Protocol client over streamable HTTP: <c>initialize</c>, <c>tools/list</c> and <c>tools/call</c> as
/// JSON-RPC posts, accepting a JSON or a server-sent-events answer, and carrying the server's <c>Mcp-Session-Id</c>
/// once it hands one out.  Authentication is the <see cref="HttpClient"/>'s business: give it a
/// <see cref="DpopHttpHandler"/> for a server like bambot's that wants DPoP-bound tokens.  Dispose it (or call
/// <see cref="CloseAsync"/>) when done, so the server can let go of the session: servers cap how many one caller holds.
/// Redirects are refused, and each request, body included, has a time limit.
/// </summary>
public sealed class McpHttpClient : IAsyncDisposable
{
    /// <summary>The most pages of tools read.</summary>
    public const int MaxToolPages = 100;

    /// <summary>The protocol revision asked for.</summary>
    public const string ProtocolVersion = "2025-11-25";

    /// <summary>The name the client gives itself in <c>initialize</c>.</summary>
    public const string ClientName = "bam";

    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly string _clientVersion;
    private readonly SemaphoreSlim _starting = new SemaphoreSlim(1, 1);
    private string? _sessionId;
    private string? _negotiatedVersion;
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

    /// <summary>The server's session id, once it has handed one out.</summary>
    public string? SessionId => _sessionId;

    /// <summary>The server's description of itself, once initialized.</summary>
    public McpServerInfo? Server { get; private set; }

    /// <summary>Opens the session: <c>initialize</c>, then <c>notifications/initialized</c>.</summary>
    /// <param name="cancellationToken">Cancels the calls.</param>
    /// <returns>The server's description of itself.</returns>
    /// <exception cref="McpClientException">The server refused or answered with something other than MCP.</exception>
    public async Task<McpServerInfo> InitializeAsync(CancellationToken cancellationToken = default)
    {
        // A new session always starts without the old one's id and version.
        ForgetSession();
        JsonObject parameters = new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = ClientName, ["version"] = _clientVersion }
        };
        JsonElement result = await CallAsync("initialize", parameters, cancellationToken).ConfigureAwait(false);
        string version = Text(result, "protocolVersion") ?? ProtocolVersion;
        if (version.Length > 64 || !version.All(c => c >= '!' && c <= '~'))
        {
            throw new McpClientException($"The server named a protocol version that can't be sent back ({ServerText.Printable(version)}).");
        }

        JsonElement info = result.TryGetProperty("serverInfo", out JsonElement serverInfo) ? serverInfo : default;
        McpServerInfo server = new McpServerInfo(info.ValueKind == JsonValueKind.Object ? Text(info, "name") : null, info.ValueKind == JsonValueKind.Object ? Text(info, "version") : null, version);
        _negotiatedVersion = version;
        await NotifyAsync("notifications/initialized", cancellationToken).ConfigureAwait(false);
        // Set last: a call that sees Server skips the start, so the session has to be fully open by then.
        Server = server;
        return Server;
    }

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

    /// <summary>Calls a tool.</summary>
    /// <param name="name">The tool's name.</param>
    /// <param name="arguments">The tool's arguments.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What the tool answered; <see cref="McpToolResult.IsError"/> says whether the tool itself failed.</returns>
    public async Task<McpToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(arguments);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        JsonObject parameters = new JsonObject { ["name"] = name, ["arguments"] = arguments.DeepClone() };
        JsonElement result = await CallAsync("tools/call", parameters, cancellationToken, ToolCallTimeout).ConfigureAwait(false);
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
        return new McpToolResult(isError, content);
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

        OauthReply reply = await SendAsync(request, RequestTimeout, cancellationToken).ConfigureAwait(false);
        if (!reply.IsSuccess && reply.Status != HttpStatusCode.MethodNotAllowed && reply.Status != HttpStatusCode.NotFound)
        {
            throw Refused(reply);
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

    private async Task<JsonElement> CallAsync(string method, JsonObject parameters, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        int id = Interlocked.Increment(ref _nextId);
        JsonObject message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters };
        int maxBytes = method == "tools/call" ? MaxToolAnswerBytes : OauthReply.MaxBytes;
        McpReply reply = await PostAsync(message, timeout ?? RequestTimeout, cancellationToken, maxBytes).ConfigureAwait(false);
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

    private async Task NotifyAsync(string method, CancellationToken cancellationToken)
    {
        JsonObject message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        await PostAsync(message, RequestTimeout, cancellationToken).ConfigureAwait(false);
    }

    private async Task<McpReply> PostAsync(JsonObject message, TimeSpan timeout, CancellationToken cancellationToken, int maxBytes = OauthReply.MaxBytes)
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

        string? sent = _sessionId;
        OauthReply reply = await SendAsync(request, timeout, cancellationToken, maxBytes).ConfigureAwait(false);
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

            throw Refused(reply);
        }

        return new McpReply(reply.Status, reply.Body, reply.ContentType);
    }

    private async Task<OauthReply> SendAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken cancellationToken, int maxBytes = OauthReply.MaxBytes)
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

                    byte[]? body = await BoundedResponseReader.ReadAsync(response, maxBytes, deadline.Token).ConfigureAwait(false);
                    if (body is null)
                    {
                        throw new McpClientException($"The server sent an answer longer than {maxBytes} bytes.", response.StatusCode);
                    }

                    string? sessionId = response.Headers.TryGetValues("Mcp-Session-Id", out IEnumerable<string>? values) ? values.FirstOrDefault() : null;
                    if (response.IsSuccessStatusCode && sessionId is not null && sessionId.Length <= 256 && sessionId.All(c => c >= '!' && c <= '~'))
                    {
                        _sessionId = sessionId;
                    }

                    return new OauthReply(response.StatusCode, Encoding.UTF8.GetString(body), response.Content.Headers.ContentType?.MediaType,
                        response.Headers.WwwAuthenticate.Count == 0 ? null : string.Join(", ", response.Headers.WwwAuthenticate.Select(challenge => challenge.ToString())), null);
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

    private static McpClientException Refused(OauthReply reply)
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
        return new McpClientException(message, reply.Status, code);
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
            if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("method", out _)
                && root.TryGetProperty("id", out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && number == id)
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
}
