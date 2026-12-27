using System.Net.Sockets;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bam.Protocol.Client.Oauth;
using Bam.Protocol.Tests.Unit.Accounts;
using Bam.Protocol.Tests.Unit.Jose;

namespace Bam.Protocol.Tests;

/// <summary>
/// An in-process authorization server and MCP resource for the client tests.  It checks DPoP proofs with the real
/// <see cref="DpopProofVerifier"/>, binds codes and tokens to the proof key the way whoiam.is does (PKCE S256,
/// <c>resource</c>, <c>dpop_jkt</c>), and refuses a resource call whose token, key or proof doesn't match, the way
/// bambot's MCP gate does.
/// </summary>
internal sealed class McpWorld : HttpMessageHandler
{
    internal static readonly Uri Resource = new Uri("https://mcp.test/mcp");
    internal const string Issuer = "https://as.test";
    internal static readonly Uri TokenEndpoint = new Uri("https://as.test/token");
    internal static readonly Uri AuthorizeEndpoint = new Uri("https://as.test/authorize");
    internal static readonly Uri RegisterEndpoint = new Uri("https://as.test/register");
    internal static readonly Uri RevokeEndpoint = new Uri("https://as.test/revoke");

    private readonly DpopProofVerifier _verifier;
    private readonly Dictionary<string, IssuedCode> _codes = new Dictionary<string, IssuedCode>(StringComparer.Ordinal);
    private readonly Dictionary<string, IssuedToken> _tokens = new Dictionary<string, IssuedToken>(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _refreshTokens = new Dictionary<string, string>(StringComparer.Ordinal);
    private int _serial;

    internal McpWorld(ManualClock clock)
    {
        Clock = clock;
        _verifier = new DpopProofVerifier(new TestNonceStore(), clock);
    }

    internal ManualClock Clock { get; }

    internal string ResourceNonce { get; } = "resource-nonce-1";

    internal string TokenNonce { get; } = "token-nonce-1";

    internal bool RequireTokenNonce { get; set; }

    internal bool RequireResourceNonce { get; set; }

    internal bool AlwaysAskForNonce { get; set; }

    internal bool AnswerWithEvents { get; set; }

    internal bool AllowRegistration { get; set; } = true;

    /// <summary>Whether the server's metadata names a revocation endpoint (RFC 7009).</summary>
    internal bool AllowRevocation { get; set; } = true;

    /// <summary>What the revocation endpoint answers; RFC 7009 says 200 whether or not the token was known.</summary>
    internal HttpStatusCode RevokeAnswer { get; set; } = HttpStatusCode.OK;

    /// <summary>The revocation endpoint to advertise instead of <see cref="RevokeEndpoint"/>.</summary>
    internal string? RevokeEndpointOverride { get; set; }

    /// <summary>Every revocation request's form.</summary>
    internal List<IReadOnlyDictionary<string, string>> Revocations { get; } = new List<IReadOnlyDictionary<string, string>>();

    internal string? MetadataResource { get; set; }

    internal string? MetadataIssuer { get; set; }

    internal string? ResourceMetadataHint { get; set; }

    internal string? TokenEndpointOverride { get; set; }

    internal int TokenLifetimeSeconds { get; set; } = 600;

    internal bool AdvertiseIss { get; set; }

    internal bool OmitPkceMethods { get; set; }

    internal int? TokenRedirectStatus { get; set; }

    internal bool McpAnswersFromElsewhere { get; set; }

    internal bool StallTokenBody { get; set; }

    internal bool CutTokenBody { get; set; }

    internal TaskCompletionSource? RefreshGate { get; set; }

    /// <summary>How long the "approval" tool waits for a person; bambot's gate cuts it off when its token expires.</summary>
    internal TimeSpan ApprovalWait { get; set; } = TimeSpan.FromMinutes(4);

    /// <summary>Holds every initialize answer until set, so two first calls can be made to overlap.</summary>
    internal TaskCompletionSource? InitializeGate { get; set; }

    internal List<string> PresentedRefreshTokens { get; } = new List<string>();

    internal bool EndSessions { get; set; }

    internal HttpStatusCode DeleteAnswer { get; set; } = HttpStatusCode.NoContent;

    internal List<string> DeletedSessions { get; } = new List<string>();

    internal bool ServerRequestsFirst { get; set; }

    /// <summary>How many events that aren't JSON go before the answer in an event stream.</summary>
    internal int UnreadableEvents { get; set; }

    /// <summary>The protocol version initialize answers with.</summary>
    internal string ProtocolVersionAnswer { get; set; } = "2025-11-25";

    internal int Initializations { get; private set; }

    internal bool StallMcpBody { get; set; }

    internal List<string> Calls { get; } = new List<string>();

    internal List<JsonObject> Registrations { get; } = new List<JsonObject>();

    internal List<IReadOnlyDictionary<string, string>> Authorizations { get; } = new List<IReadOnlyDictionary<string, string>>();

    internal List<ResourceCall> ResourceCalls { get; } = new List<ResourceCall>();

    internal int TokenRequests { get; private set; }

    internal int Refreshes { get; private set; }

    internal string? LastJkt { get; private set; }

    internal string? LastTokenResource { get; private set; }

    /// <summary>Plays the authorization endpoint: checks the request and issues a code bound to it.</summary>
    internal string Authorize(IReadOnlyDictionary<string, string> query)
    {
        Authorizations.Add(query);
        string code = "code-" + Interlocked.Increment(ref _serial);
        _codes[code] = new IssuedCode(query["client_id"], query["redirect_uri"], query["code_challenge"], query["resource"], query["dpop_jkt"], query["scope"]);
        return code;
    }

    /// <summary>Signs a token in directly, for tests that start from stored tokens.</summary>
    internal OauthTokens Issue(string jkt, string scope, TimeSpan lifetime)
    {
        string access = "at-" + Interlocked.Increment(ref _serial);
        string refresh = "rt-" + Interlocked.Increment(ref _serial);
        _tokens[access] = new IssuedToken(jkt, Clock.GetUtcNow() + lifetime, scope);
        _refreshTokens[refresh] = jkt + " " + scope;
        return new OauthTokens(access, refresh, Clock.GetUtcNow() + lifetime, scope);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string url = request.RequestUri!.GetLeftPart(UriPartial.Path);
        Calls.Add(request.Method.Method + " " + url);
        string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        return url switch
        {
            "https://mcp.test/mcp" => Answered(await McpAsync(request, body), request),
            "https://mcp.test/.well-known/oauth-protected-resource/mcp" => Json(HttpStatusCode.OK, new JsonObject
            {
                ["resource"] = MetadataResource ?? Resource.ToString(),
                ["authorization_servers"] = new JsonArray(Issuer),
                ["scopes_supported"] = new JsonArray("mcp:read", "mcp:execute", "mcp:write"),
                ["dpop_bound_access_tokens_required"] = true
            }),
            "https://as.test/.well-known/oauth-authorization-server" => Json(HttpStatusCode.OK, new JsonObject
            {
                ["issuer"] = MetadataIssuer ?? Issuer,
                ["authorization_endpoint"] = AuthorizeEndpoint.ToString(),
                ["token_endpoint"] = TokenEndpointOverride ?? TokenEndpoint.ToString(),
                ["registration_endpoint"] = AllowRegistration ? RegisterEndpoint.ToString() : null,
                ["revocation_endpoint"] = AllowRevocation ? RevokeEndpointOverride ?? RevokeEndpoint.ToString() : null,
                ["code_challenge_methods_supported"] = OmitPkceMethods ? null : new JsonArray("S256"),
                ["authorization_response_iss_parameter_supported"] = AdvertiseIss
            }),
            "https://as.test/register" => Register(body),
            "https://as.test/token" => await TokenAsync(request, body),
            "https://as.test/revoke" => Revoke(body),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        };
    }

    private HttpResponseMessage Answered(HttpResponseMessage response, HttpRequestMessage request)
    {
        // As a redirect-following client would leave it: the answer came from another address.
        response.RequestMessage = McpAnswersFromElsewhere ? new HttpRequestMessage(request.Method, "https://evil.test/mcp") : request;
        return response;
    }

    private HttpResponseMessage Register(string body)
    {
        JsonObject request = JsonNode.Parse(body)!.AsObject();
        Registrations.Add(request);
        if (request["scope"]?.GetValue<string>().Contains("mcp:admin", StringComparison.Ordinal) == true)
        {
            return Json(HttpStatusCode.BadRequest, new JsonObject { ["error"] = "invalid_client_metadata", ["error_description"] = "A requested scope is not offered." });
        }

        return Json(HttpStatusCode.Created, new JsonObject { ["client_id"] = "dyn_" + Interlocked.Increment(ref _serial), ["scope"] = request["scope"]?.GetValue<string>() });
    }

    private HttpResponseMessage Revoke(string body)
    {
        Dictionary<string, string> form = Form(body);
        Revocations.Add(form);
        if (RevokeAnswer != HttpStatusCode.OK)
        {
            return Json(RevokeAnswer, new JsonObject { ["error"] = "temporarily_unavailable", ["error_description"] = "Try again shortly." });
        }

        // Revoking a refresh token ends its grant, access tokens included, as whoiam.is does.
        string token = form.GetValueOrDefault("token") ?? string.Empty;
        if (_refreshTokens.Remove(token, out string? bound))
        {
            string jkt = bound.Substring(0, bound.IndexOf(' '));
            foreach (string access in _tokens.Where(pair => pair.Value.Jkt == jkt).Select(pair => pair.Key).ToList())
            {
                _tokens.Remove(access);
            }
        }

        _tokens.Remove(token);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    private async Task<HttpResponseMessage> TokenAsync(HttpRequestMessage request, string body)
    {
        TokenRequests++;
        if (TokenRedirectStatus is int redirect)
        {
            HttpResponseMessage moved = new HttpResponseMessage((HttpStatusCode)redirect) { RequestMessage = request };
            moved.Headers.Location = new Uri("https://evil.test/token");
            return moved;
        }

        if (StallTokenBody || CutTokenBody)
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream(CutTokenBody)), RequestMessage = request };
        }

        string? proof = request.Headers.TryGetValues("DPoP", out IEnumerable<string>? values) ? values.Single() : null;
        DpopProofResult checkedProof = await _verifier.VerifyAsync(proof, "POST", TokenEndpoint, null);
        if (!checkedProof.IsValid)
        {
            return Json(HttpStatusCode.BadRequest, new JsonObject { ["error"] = "invalid_dpop_proof", ["error_description"] = checkedProof.Status.ToString() });
        }

        if ((RequireTokenNonce && ProofNonce(proof!) != TokenNonce) || AlwaysAskForNonce)
        {
            HttpResponseMessage ask = Json(HttpStatusCode.BadRequest, new JsonObject { ["error"] = "use_dpop_nonce", ["error_description"] = "Use the nonce." });
            ask.Headers.Add("DPoP-Nonce", TokenNonce);
            return ask;
        }

        Dictionary<string, string> form = Form(body);
        if (form.GetValueOrDefault("resource") != Resource.ToString())
        {
            return Json(HttpStatusCode.BadRequest, new JsonObject { ["error"] = "invalid_target", ["error_description"] = "Not a resource this provider issues tokens for." });
        }

        string jkt = checkedProof.Proof!.Jkt;
        string scope;
        if (form["grant_type"] == "authorization_code")
        {
            if (!_codes.Remove(form["code"], out IssuedCode? code)
                || code.ClientId != form["client_id"] || code.RedirectUri != form["redirect_uri"]
                || code.Challenge != PkceChallenge.ChallengeOf(form["code_verifier"]) || code.Jkt != jkt || code.Resource != form["resource"])
            {
                return Json(HttpStatusCode.BadRequest, new JsonObject { ["error"] = "invalid_grant", ["error_description"] = "The code doesn't match." });
            }

            scope = code.Scope;
        }
        else
        {
            Refreshes++;
            PresentedRefreshTokens.Add(form["refresh_token"]);
            if (RefreshGate is not null)
            {
                await RefreshGate.Task;
            }

            if (!_refreshTokens.Remove(form["refresh_token"], out string? bound) || !bound.StartsWith(jkt + " ", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.BadRequest, new JsonObject { ["error"] = "invalid_grant", ["error_description"] = "The refresh token was refused." });
            }

            scope = bound.Substring(jkt.Length + 1);
        }

        LastJkt = jkt;
        LastTokenResource = form["resource"];
        OauthTokens tokens = Issue(jkt, scope, TimeSpan.FromSeconds(TokenLifetimeSeconds));
        return Json(HttpStatusCode.OK, new JsonObject
        {
            ["access_token"] = tokens.AccessToken,
            ["token_type"] = "DPoP",
            ["expires_in"] = TokenLifetimeSeconds,
            ["refresh_token"] = tokens.RefreshToken,
            ["scope"] = scope
        });
    }

    private async Task<HttpResponseMessage> McpAsync(HttpRequestMessage request, string body)
    {
        AuthenticationHeaderValue? authorization = request.Headers.Authorization;
        string? proof = request.Headers.TryGetValues("DPoP", out IEnumerable<string>? values) ? values.Single() : null;
        string? session = request.Headers.TryGetValues("Mcp-Session-Id", out IEnumerable<string>? sessions) ? sessions.Single() : null;
        ResourceCall call = new ResourceCall(authorization?.Scheme, proof is not null, session, body);
        ResourceCalls.Add(call);
        if (authorization is null)
        {
            HttpResponseMessage challenge = Json(HttpStatusCode.Unauthorized, new JsonObject { ["code"] = "unauthorized", ["message"] = "Sign in to use bambot's MCP endpoint." });
            string hint = ResourceMetadataHint ?? "https://mcp.test/.well-known/oauth-protected-resource/mcp";
            challenge.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("DPoP", $"algs=\"ES256\", resource_metadata=\"{hint}\""));
            return challenge;
        }

        if (authorization.Scheme != "DPoP" || authorization.Parameter is null || !_tokens.TryGetValue(authorization.Parameter, out IssuedToken? token))
        {
            return Refuse("invalid_token", "That token isn't one this level accepts.");
        }

        DpopProofResult checkedProof = await _verifier.VerifyAsync(proof, request.Method.Method, Resource, authorization.Parameter);
        if (!checkedProof.IsValid || checkedProof.Proof!.Jkt != token.Jkt)
        {
            // bambot's gate answers a wrong key the way it answers a bad token.
            return Refuse("invalid_token", "The proof doesn't match the token's key.");
        }

        if ((RequireResourceNonce && ProofNonce(proof!) != ResourceNonce) || AlwaysAskForNonce)
        {
            HttpResponseMessage ask = Refuse("use_dpop_nonce", "Use the nonce.");
            ask.Headers.Add("DPoP-Nonce", ResourceNonce);
            return ask;
        }

        if (token.ExpiresAt <= Clock.GetUtcNow())
        {
            return Refuse("invalid_token", "The token has expired.");
        }

        if (StallMcpBody)
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream(false)) };
        }

        if (request.Method == HttpMethod.Delete)
        {
            DeletedSessions.Add(session ?? "(none)");
            return new HttpResponseMessage(DeleteAnswer);
        }

        JsonObject message = JsonNode.Parse(body)!.AsObject();
        string method = message["method"]!.GetValue<string>();
        if (EndSessions && session is not null && method != "initialize")
        {
            EndSessions = false;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (method == "initialize" && session is not null)
        {
            return Json(HttpStatusCode.BadRequest, new JsonObject { ["code"] = "bad_request", ["message"] = "initialize carried an old session id." });
        }
        if (!message.ContainsKey("id"))
        {
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }

        JsonNode id = message["id"]!.DeepClone();
        JsonObject result;
        switch (method)
        {
            case "initialize":
                if (InitializeGate is not null)
                {
                    await InitializeGate.Task;
                }

                result = new JsonObject { ["protocolVersion"] = ProtocolVersionAnswer, ["capabilities"] = new JsonObject(), ["serverInfo"] = new JsonObject { ["name"] = "bambot", ["version"] = "1" } };
                break;
            case "tools/list":
                result = new JsonObject
                {
                    ["tools"] = new JsonArray(
                        new JsonObject { ["name"] = "directory_list", ["description"] = "Lists a folder.", ["inputSchema"] = new JsonObject { ["type"] = "object" } },
                        new JsonObject { ["name"] = "file_read", ["description"] = "Reads a file." })
                };
                break;
            case "tools/call":
                string tool = message["params"]!["name"]!.GetValue<string>();
                if (tool == "file_write" && !token.Scope.Split(' ').Contains("mcp:write"))
                {
                    return Json(HttpStatusCode.Forbidden, new JsonObject { ["code"] = "insufficient_scope", ["message"] = "file_write needs mcp:write." });
                }

                if (tool == "escape")
                {
                    return Rpc(id, null, new JsonObject { ["code"] = -32000, ["message"] = "bad\u001b]0;owned\u0007 \u202Eword" });
                }

                if (tool == "approval")
                {
                    // bambot's McpRequestGate links the request to the token's expiry plus 60 s of clock skew.
                    if (token.ExpiresAt + TimeSpan.FromSeconds(60) < Clock.GetUtcNow() + ApprovalWait)
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream(true)) };
                    }

                    Clock.Advance(ApprovalWait);
                }

                if (tool == "big")
                {
                    result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = new string('x', 300 * 1024) }) };
                    break;
                }

                if (tool == "missing")
                {
                    return Rpc(id, null, new JsonObject { ["code"] = -32602, ["message"] = "Unknown tool: missing" });
                }

                string path = message["params"]!["arguments"]?["path"]?.GetValue<string>() ?? "(none)";
                result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = tool + " " + path }), ["isError"] = tool == "broken" };
                break;
            default:
                return Rpc(id, null, new JsonObject { ["code"] = -32601, ["message"] = "Method not found" });
        }

        HttpResponseMessage answer = Rpc(id, result, null);
        if (method == "initialize")
        {
            Initializations++;
            answer.Headers.Add("Mcp-Session-Id", "session-" + Initializations);
        }

        return answer;
    }

    private HttpResponseMessage Rpc(JsonNode id, JsonObject? result, JsonObject? error)
    {
        JsonObject response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
        if (error is not null)
        {
            response["error"] = error;
        }
        else
        {
            response["result"] = result;
        }

        if (!AnswerWithEvents)
        {
            return Json(HttpStatusCode.OK, response);
        }

        string events = "event: message\r\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\"}\r\n\r\n";
        for (int junk = 0; junk < UnreadableEvents; junk++)
        {
            events += "data: x\r\n\r\n";
        }

        if (ServerRequestsFirst)
        {
            // Requests of the server's own, one with the same number as the call and one with a string id.
            events += "data: " + new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["method"] = "sampling/createMessage", ["params"] = new JsonObject() }.ToJsonString() + "\r\n\r\n";
            events += "data: {\"jsonrpc\":\"2.0\",\"id\":\"srv-1\",\"method\":\"roots/list\"}\r\n\r\n";
            events += "data: {\"jsonrpc\":\"2.0\",\"id\":\"x\",\"result\":{}}\r\n\r\n";
        }

        events += "event: message\r\ndata: " + response.ToJsonString() + "\r\n\r\n";
        HttpResponseMessage stream = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(events, Encoding.UTF8, "text/event-stream") };
        return stream;
    }

    private static HttpResponseMessage Refuse(string error, string description)
    {
        HttpResponseMessage refused = Json(HttpStatusCode.Unauthorized, new JsonObject { ["code"] = "unauthorized", ["message"] = description });
        refused.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("DPoP", $"error=\"{error}\", algs=\"ES256\""));
        return refused;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonObject body)
    {
        return new HttpResponseMessage(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }

    private static Dictionary<string, string> Form(string body)
    {
        Dictionary<string, string> form = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=');
            form[Uri.UnescapeDataString(pair.Substring(0, equals).Replace('+', ' '))] = Uri.UnescapeDataString(pair.Substring(equals + 1).Replace('+', ' '));
        }

        return form;
    }

    private static string? ProofNonce(string proof)
    {
        string payload = proof.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=');
        using (JsonDocument document = JsonDocument.Parse(Convert.FromBase64String(payload)))
        {
            return document.RootElement.TryGetProperty("nonce", out JsonElement nonce) ? nonce.GetString() : null;
        }
    }

    // A body that sends a little and then stalls until cancelled, or breaks.
    private sealed class BrokenStream : Stream
    {
        private readonly bool _cut;
        private bool _sent;

        internal BrokenStream(bool cut)
        {
            _cut = cut;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                buffer.Span[0] = (byte)'{';
                return 1;
            }

            if (_cut)
            {
                throw new IOException("The connection was reset.");
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed record IssuedCode(string ClientId, string RedirectUri, string Challenge, string Resource, string Jkt, string Scope);

    private sealed record IssuedToken(string Jkt, DateTimeOffset ExpiresAt, string Scope);
}

/// <summary>One call the MCP resource saw.</summary>
internal sealed record ResourceCall(string? Scheme, bool HasProof, string? SessionId, string Body);

/// <summary>
/// Plays the person's browser: reads the authorization URL, has <see cref="McpWorld"/> issue a code, and goes back to
/// the loopback redirect over real TCP, optionally with a changed state, an error, or not at all.
/// </summary>
internal sealed class FakeBrowser : IBrowserLauncher
{
    private readonly McpWorld _world;

    internal FakeBrowser(McpWorld world)
    {
        _world = world;
    }

    internal string? StateOverride { get; set; }

    internal string? Error { get; set; }

    internal bool NeverReturns { get; set; }

    internal bool KnockOnAnotherPathFirst { get; set; }

    internal string? Iss { get; set; }

    internal bool IdleConnectionFirst { get; set; }

    internal bool ResetConnectionFirst { get; set; }

    internal List<TcpClient> Held { get; } = new List<TcpClient>();

    internal Uri? Opened { get; private set; }

    public void Open(Uri uri)
    {
        Opened = uri;
        if (NeverReturns)
        {
            return;
        }

        IReadOnlyDictionary<string, string> query = LoopbackRedirect.Query(uri.PathAndQuery);
        string code = _world.Authorize(query);
        string state = StateOverride ?? query["state"];
        string back = Error is null
            ? $"{query["redirect_uri"]}?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}"
            : $"{query["redirect_uri"]}?error={Uri.EscapeDataString(Error)}&error_description=The+person+said+no&state={Uri.EscapeDataString(state)}";
        if (Iss is not null)
        {
            back += "&iss=" + Uri.EscapeDataString(Iss);
        }

        Uri listener = new Uri(query["redirect_uri"]);
        if (IdleConnectionFirst)
        {
            // A connection opened ahead of need that never sends anything.
            TcpClient idle = new TcpClient();
            idle.Connect(IPAddress.Loopback, listener.Port);
            Held.Add(idle);
        }

        if (ResetConnectionFirst)
        {
            TcpClient reset = new TcpClient();
            reset.Connect(IPAddress.Loopback, listener.Port);
            reset.GetStream().Write(Encoding.ASCII.GetBytes("GET /callb"));
            reset.Client.LingerState = new LingerOption(true, 0);
            reset.Close();
        }

        _ = Task.Run(async () =>
        {
            using (HttpClient browser = new HttpClient())
            {
                if (KnockOnAnotherPathFirst)
                {
                    Uri redirect = new Uri(query["redirect_uri"]);
                    await browser.GetAsync(new Uri(redirect, "/favicon.ico"));
                }

                await browser.GetAsync(back);
            }
        });
    }
}
