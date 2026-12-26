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
/// <see cref="DpopHttpHandler"/> for a server like bambot's that wants DPoP-bound tokens.
/// </summary>
public sealed class McpHttpClient
{
    /// <summary>The protocol revision asked for.</summary>
    public const string ProtocolVersion = "2025-11-25";

    /// <summary>The name the client gives itself in <c>initialize</c>.</summary>
    public const string ClientName = "bam";

    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly string _clientVersion;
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
        JsonObject parameters = new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = ClientName, ["version"] = _clientVersion }
        };
        JsonElement result = await CallAsync("initialize", parameters, cancellationToken).ConfigureAwait(false);
        string version = Text(result, "protocolVersion") ?? ProtocolVersion;
        JsonElement info = result.TryGetProperty("serverInfo", out JsonElement serverInfo) ? serverInfo : default;
        Server = new McpServerInfo(info.ValueKind == JsonValueKind.Object ? Text(info, "name") : null, info.ValueKind == JsonValueKind.Object ? Text(info, "version") : null, version);
        _negotiatedVersion = version;
        await NotifyAsync("notifications/initialized", cancellationToken).ConfigureAwait(false);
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
        for (int page = 0; page < 100; page++)
        {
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
        JsonElement result = await CallAsync("tools/call", parameters, cancellationToken).ConfigureAwait(false);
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

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (Server is null)
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<JsonElement> CallAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        int id = Interlocked.Increment(ref _nextId);
        JsonObject message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters };
        McpReply reply = await PostAsync(message, cancellationToken).ConfigureAwait(false);
        if (reply.Status == HttpStatusCode.Accepted)
        {
            throw new McpClientException($"The server accepted {method} without answering it.", reply.Status);
        }

        JsonElement response = FindResponse(reply, id, method);
        if (response.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.Object)
        {
            int code = error.TryGetProperty("code", out JsonElement codeValue) && codeValue.TryGetInt32(out int number) ? number : 0;
            throw new McpClientException($"The server refused {method}: {Text(error, "message")?.TrimEnd('.') ?? "no reason given"}.", reply.Status, null, code);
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
        await PostAsync(message, cancellationToken).ConfigureAwait(false);
    }

    private async Task<McpReply> PostAsync(JsonObject message, CancellationToken cancellationToken)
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

        string? sessionId;
        OauthReply reply;
        try
        {
            using (request)
            using (HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                byte[]? body = await BoundedResponseReader.ReadAsync(response, OauthReply.MaxBytes, cancellationToken).ConfigureAwait(false);
                if (body is null)
                {
                    throw new McpClientException($"The server sent an answer longer than {OauthReply.MaxBytes} bytes.", response.StatusCode);
                }

                sessionId = response.Headers.TryGetValues("Mcp-Session-Id", out IEnumerable<string>? values) ? values.FirstOrDefault() : null;
                reply = new OauthReply(response.StatusCode, Encoding.UTF8.GetString(body), response.Content.Headers.ContentType?.MediaType,
                    response.Headers.WwwAuthenticate.Count == 0 ? null : string.Join(", ", response.Headers.WwwAuthenticate.Select(challenge => challenge.ToString())), null);
            }
        }
        catch (HttpRequestException ex)
        {
            throw new McpClientException($"Couldn't reach {_endpoint.GetLeftPart(UriPartial.Authority)}: {ex.Message}", ex);
        }

        if (!reply.IsSuccess)
        {
            throw Refused(reply);
        }

        if (sessionId is not null && sessionId.Length <= 256 && sessionId.All(c => c >= '!' && c <= '~'))
        {
            _sessionId = sessionId;
        }

        return new McpReply(reply.Status, reply.Body, reply.ContentType);
    }

    private static McpClientException Refused(OauthReply reply)
    {
        string? code = reply.ErrorCode;
        string? described = reply.ErrorDescription;
        string message = reply.Status switch
        {
            HttpStatusCode.Unauthorized => $"The server wants a sign-in ({reply.ChallengeParameter("error") ?? code ?? "unauthorized"}): {described ?? "sign in again"}.",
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
                continue;
            }

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out JsonElement value) && value.TryGetInt32(out int number) && number == id)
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
