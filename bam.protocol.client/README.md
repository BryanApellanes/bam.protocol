# bam.protocol.client

Client-side implementation of the Bam Framework protocol for HTTP, TCP, and UDP communication with Bam servers.

## Overview

`bam.protocol.client` provides the concrete client implementations that communicate with Bam protocol servers. The central class, `BamClient`, supports three transport protocols -- HTTP, TCP, and UDP -- each with its own request builder and request type. Clients use a fluent builder pattern (`BamClientRequestBuilder`) to construct requests and then send them via `ReceiveResponseAsync`, which dispatches to the appropriate transport handler based on request type.

The project includes a typed variant `BamClient<T>` that adds RPC-style method invocation over HTTP, serializing `MethodInvocationRequest` payloads and deserializing typed responses. `BamServiceClient` extends `BamClient` with session establishment capabilities, creating ECC key pairs and exchanging public keys with the server via `ClientSessionManager`.

Security is handled by `ClientSessionState`, which manages the ECDH-derived AES session key with memory protection via `ProtectedAesKeyUsageContext`, and `ClientRequestSecurityProvider`, which encrypts request bodies, signs them with ECC, computes HMAC nonce hashes, and attaches JWT authorization tokens to outgoing requests.

## Key Classes

| Class / Interface | Description |
|---|---|
| `BamClient` | Core client supporting HTTP, TCP, and UDP transports with pluggable request builders and response handlers. |
| `BamClient<T>` | Generic typed client that adds `Invoke<TR>` / `InvokeAsync<TR>` for RPC-style method invocation over HTTP. |
| `BamServiceClient` | Extends `BamClient` with `StartSession` to establish authenticated sessions with a server. |
| `IBamClientRequestDecorator` | A hook on `BamClient`'s HTTP path: sees each request after its body is serialized, and each answer; may ask for one resend. Absent by default. |
| `ActorAuthRequestDecorator` | Sends the server token and a request proof so a host protected by `bam.protocol.aspnetcore` accepts the call; gets and renews the token itself. |
| `IBamServiceClient` | Interface for service clients that can start sessions. |
| `BamClientRequestBuilder` | Abstract fluent builder for constructing `IBamClientRequest` instances (base address, path, query string, method, content). |
| `HttpBamClientRequestBuilder` | Builds `HttpClientRequest` instances targeting the HTTP port (default 8080). |
| `TcpBamClientRequestBuilder` | Builds `TcpClientRequest` instances targeting the TCP port (default 8413) with POST method. |
| `UdpBamClientRequestBuilder` | Builds `UdpClientRequest` instances targeting the UDP port (default 8414). |
| `HttpClientRequest` | HTTP-specific client request implementation. |
| `TcpClientRequest` | TCP-specific client request using `BAM/2.0` protocol format. |
| `UdpClientRequest` | UDP-specific client request using `BAM/2.0` protocol format. |
| `BamClientResponse` | Response wrapper that handles both `HttpResponseMessage` responses and raw `BAM/2.0` text responses. |
| `BamClientResponse<T>` | Typed response variant for deserialized content. |
| `ClientKeySet` | Client-side key set with RSA/ECC key pairs, asymmetric/symmetric encryption, and AES key derivation from ECDH. |
| `ClientSessionManager` | Manages session lifecycle: sends `StartSessionRequest` to server, parses `StartSessionResponse`, creates `ClientSessionState`. |
| `ClientSessionState` | Disposable session state holding session ID, nonce, server public key, and client key pair with protected AES key access. |
| `ClientRequestSecurityProvider` | Encrypts request bodies (AES), signs them (ECC), computes HMAC nonce hashes, and attaches Bearer JWT tokens. |
| `BamInvocationException` | Exception thrown when a remote method invocation returns a non-200 status code. |

## Dependencies

### Project References
- `bam.protocol` -- Core protocol interfaces and types (`IBamClient`, `IBamClientRequest`, `HostBinding`, etc.)
- `bam.protocol.data` -- Data types for client sessions and key sets (`ClientKeySetData`, `ProcessDescriptorData`)
- `bam.protocol.server` -- Server types needed for `BamHostBinding`, `BamServer` port constants

### Package References
None.

## Usage Examples

### Creating a client and making an HTTP request
```csharp
using Bam.Protocol.Client;
using Bam.Data.Objects;

// Create a client with default addresses (HTTP:8080, TCP:8413, UDP:8414)
BamClient client = new BamClient(new JsonObjectDataEncoder());

// Build and send an HTTP GET request
IBamClientRequest request = client.CreateHttpRequest("/api/status");
IBamClientResponse response = await client.ReceiveResponseAsync(request);
Console.WriteLine($"Status: {response.StatusCode}, Body: {response.Content}");
```

### Using the typed client for RPC invocation
```csharp
using Bam.Protocol.Client;
using Bam.Server;

// Create a typed client targeting a specific service
BamClient<OrderService> client = new BamClient<OrderService>(new HostBinding("myserver.local", 8080));

// Invoke a remote method and get a typed result
OrderResult result = await client.InvokeAsync<OrderResult>("ProcessOrder", orderId, quantity);
```

### Establishing a secure session
```csharp
using Bam.Protocol.Client;

BamServiceClient client = new BamServiceClient(new JsonObjectDataEncoder(), new HostBinding("myserver.local", 8080));

// Start a session (exchanges ECC public keys, receives nonce + session ID)
StartSessionResponse session = client.StartSession("myserver.local", 8080);

// Or use the session manager directly for full state management
ClientSessionManager sessionManager = new ClientSessionManager(httpClient, hostBinding);
IClientSessionState state = await sessionManager.StartSessionAsync();

// All subsequent requests will be encrypted with the derived session key
client.SessionState = state;
IBamClientRequest request = client.CreateHttpRequest("/api/secure-endpoint");
IBamClientResponse response = await client.ReceiveResponseAsync(request);
```

### Building requests with the fluent API
```csharp
using Bam.Protocol.Client;

BamClient client = new BamClient(new JsonObjectDataEncoder());

IBamClientRequest request = client.CreateRequestBuilder(BamClientProtocols.Http)
    .BaseAddress(new HostBinding("api.example.com", 443))
    .Path("/v2/orders")
    .HttpMethod(HttpMethods.POST)
    .Content(new { OrderId = "12345", Quantity = 5 })
    .Build();
```

### Redirects and the address a client is given

A client doesn't resend a call's body to, or accept a reply from, an address it wasn't sent to.

- The `HttpClient` that `BamClient`, `BamClient<T>` and `BamServiceClient` make for themselves
  (`BamClient.CreateDefaultHttpClient()`) doesn't follow redirects.
- A redirect (any 3xx except 304 Not Modified) is refused, never followed and never a success.
  `ReceiveResponseAsync` returns it with its 3xx status and a refusal as its content; `InvokeAsync` throws
  `BamInvocationException` with that status; `EstablishSessionAsync` throws `BamProtocolException`, and
  `BamServiceClient.StartSession`, which blocks on the call, throws an `AggregateException` wrapping it. The
  refusal names the status and the origin (scheme, host and port) of the `Location` header only, resolved
  against the address asked, never the answer's body.
- Give the client the address that answers the call. For a public site that's the `www` address
  (`www.example.test`), not the bare domain, which only redirects to `www`.
- For an HTTPS host set `Ssl = true` on the `HostBinding`: starting a session and every other HTTP call use
  `https` then. `BamServiceClient.StartSession(host, port)` uses plain HTTP; call
  `StartSession(host, port, ssl: true)` for an HTTPS host.
- An `HttpClient` you set on `BamClient.HttpClient` is used as given, and its redirect handling is your
  responsibility. To keep the same guarantee, build it with
  `new HttpClientHandler { AllowAutoRedirect = false }`, or start from `BamClient.CreateDefaultHttpClient()`.

## Known Gaps / Not Yet Implemented

- **TODO in `BamClient.ReceiveResponseAsync`** -- Contains a comment referencing legacy streaming client/server implementations from `Bam.Net` for improved request type dispatch. The current implementation dispatches by concrete request type, which works but could be more extensible.
- **`ClientKeySetDataManager.cs` is excluded from compilation** -- The `.csproj` explicitly removes this file via `<Compile Remove="ClientKeySetDataManager.cs">`, suggesting it is a planned but incomplete feature for managing persisted client key sets.
- **UDP responses are fire-and-forget** -- `SendUdpAsync` returns a hardcoded `"UDP_SENT"` response string with no actual response reception, by design for broadcast/event scenarios but limiting for request/response patterns.

## Calling a host protected by actor authentication

A host that uses `bam.protocol.aspnetcore` in its default mode wants two things on every call: a
server token as `Authorization: Bearer`, and a request proof signed with the actor's ECC key
(`spec/actor-auth.md`). `ActorAuthRequestDecorator` supplies both. Set it on the client's
`RequestDecorator` and call as usual:

```csharp
ActorAuthRequestDecorator actorAuth = new ActorAuthRequestDecorator(
    eccKey,                                   // IPrivateKeyProvider: the key the host has registered for the handle
    "ada",                                    // the actor's key-set handle
    new Uri("https://www.example.test"),      // the host
    new ActorAuthRequestDecoratorOptions { Audience = "https://www.example.test" });

BamClient<OrderService> client = new BamClient<OrderService>(new HostBinding("www.example.test", 443) { Ssl = true })
{
    RequestDecorator = actorAuth,
};
```

- It asks the host's `/actor/token` for a server token with a short client-signed token, keeps the
  server token until a minute before it expires, and gets a new one after any `401`, resending that
  request once.
- When the host issues no token it throws `ActorAuthException` with the host's status. The host does
  not say which check failed: the handle, the key, the audience or the clock.
- `Audience` is something the host's operator tells you, usually the host's public origin.
- The decorator and the client must name the same origin: scheme, host and port. A request to any
  other origin throws `InvalidOperationException` before a token is fetched, so a token for one host
  never reaches another, and a token fetched over HTTPS never goes out over plain HTTP. Set
  `Ssl = true` on the `HostBinding` for an HTTPS host.
- It is not for a client with a `SessionState`: it replaces the session's `Authorization` and body
  signature headers, and actor authentication does not cover the native session.
- The client does not dispose the decorator. Whoever makes it disposes it; it owns the token client
  it made when `TokenClient` was not set.
- It applies to the HTTP path only, and to hosts that issue server tokens. A client with no
  decorator sends exactly what it sent before.
- It does not register the actor. Enrol first with `ActorEnrollmentClient` (below).

## Enrolling an actor

`ActorEnrollmentClient` (namespace `Bam.Protocol.Client.Enrollment`, bam.protocol#117) registers an actor's key set
with a host and confirms it. `ActorKeys` generates the RSA and ECC pairs and keeps them in an `INamedKeyStorage`.

```csharp
FileNamedKeyStorage storage = new FileNamedKeyStorage(Path.Combine(BamProfile.Path, "actors"));
using ActorKeys keys = ActorKeys.Load(storage, "ada") ?? ActorKeys.Generate();
keys.Save(storage, "ada");

using ActorEnrollmentClient enrollment = new ActorEnrollmentClient(new Uri("https://www.example.test"));
string handle = await enrollment.EnrollAsync("ada", keys);   // /actor/register, /actor/challenge, /actor/confirm

using ActorAuthRequestDecorator actorAuth = new ActorAuthRequestDecorator(keys.EccPrivateKey(), handle, new Uri("https://www.example.test"));
```

- **Keys.** A handle is 1 to 64 ASCII letters, digits, `.`, `_` or `-`, starting with a letter or digit (bam.protocol#158's pattern); anything else is refused. `Save` keeps the keys as `actor-<handle>-<digest>-rsa` and `-ecc`, where the digest is the first 16 hex digits of the SHA-256 of the exact handle, so handles that differ only in case never share a file on a case-insensitive file system (`RsaKeyName` and `EccKeyName` give the names). `Load` returns null when either is missing. Neither private key leaves `ActorKeys` except as the `IPrivateKeyProvider` from `EccPrivateKey()`. `EccFingerprint` is the key's canonical fingerprint (`PublicKeyFingerprint.Of`, 64 lower-case hex digits). `Generate` makes 4096-bit RSA by default, which can take several seconds, and refuses anything under 2048.
- **Confirmation.** `ConfirmAsync` signs the challenge the way the host verifies it: SHA512WITHRSA over the UTF-8 of the challenge's base64 text. The base64 step matters: the same RSA key authorises key-set rotation, and signing the base64 text, never the host's bytes, means no challenge can come back as a rotation signature. A test pins this.
- **Handles.** `RegisterAsync` refuses an answer that names a handle other than the one it sent, so keys are only ever confirmed and saved under the handle you asked for.
- **Refusals.** A refusal throws `ActorEnrollmentException` with the step, the status, the host's messages and any `Retry-After` (a `429` from a full key store). The host doesn't say why it refused, and neither does the exception. A body that isn't a refusal body (the spec's "answers before the handler") gives no messages.
- **Redirects.** These are refused, not followed. With a supplied `HttpClient` that follows redirects, an answer that came from anywhere other than the address the step was sent to is refused too.
- **Path base.** By default the endpoints are at `/actor/*` on the host's origin. For a host served under a path base, set `ActorEnrollmentClientOptions.EnrollmentPath`, which is resolved against the host's origin: for `https://gateway.test/app/`, `app/actor/` or `/app/actor/`. A path that resolves to another origin is refused, and so is a host address with a user name or password.
- **Admission.** Registering and confirming don't grant access by themselves. The host's operator, or a policy such as admitting confirmed actors, admits the handle.

## Signing in with OAuth and calling an MCP server

`Bam.Protocol.Client.Oauth` and `Bam.Protocol.Client.Mcp` (bambot#476) let a CLI or an agent sign a person in with a whoiam.is-style authorization server and call a Model Context Protocol server that wants DPoP-bound tokens, such as bambot's `/mcp`. They use `DpopProofSigner` for the key and the proofs, and no third-party package.

| Class | What it does |
|-------|--------------|
| `OauthDiscovery` | Calls the resource with no token, follows the `resource_metadata` its 401 names (RFC 9728), then reads the authorization server's metadata (RFC 8414). It refuses metadata that names another resource or issuer, metadata on another host, a server that doesn't list PKCE S256, and endpoints that aren't https (http is allowed on loopback only, and only for a loopback resource). |
| `PublicClientRegistrar` | Registers a public client (RFC 7591): `token_endpoint_auth_method: none`, DPoP-bound tokens, and a loopback redirect. |
| `LoopbackRedirect` / `LoopbackSignIn` | Run the authorization code flow through the person's browser (RFC 8252). They send PKCE S256, a random `state`, `resource` (RFC 8707) and `dpop_jkt`, and wait for the browser on `http://127.0.0.1:<free port>/callback`. The listener serves each connection on its own with a 5-second read limit, so an idle or broken connection can't hold up the callback. A changed `state`, an `iss` other than the discovered issuer (RFC 9207, required when the server advertises it), an error sent back, a missing code or a timeout throws. `ShowAuthorizationUri` shows the address for a machine with no browser. |
| `DpopTokenClient` | Swaps the code for tokens and refreshes them, with a DPoP proof on each request. It retries once with the server's `DPoP-Nonce` when asked, never more. |
| `DpopTokenSession` | Holds the tokens and refreshes them a minute before they expire, or earlier when a request asks for a token that lasts longer (`DpopHttpHandler.MinimumTokenLifetime`): bambot stops a request when its token expires. A longer lifetime is only a wish: a token with more than a minute left is still used when there's no refresh token or the refresh fails. One refresh runs at a time and is shared. A started refresh always finishes and is kept, even if its caller gives up, because presenting a rotated-away refresh token again ends the sign-in. It raises `TokensChanged` so the caller can store a rotated refresh token. |
| `DpopHttpHandler` | A `DelegatingHandler` that adds `Authorization: DPoP <token>` and a fresh proof (with `ath`) to every request, and answers a resource's nonce request once. |
| `McpHttpClient` | Streamable HTTP MCP: `server/discover` for 2026-07-28 (falling back to `initialize` on 2025-11-25), `tools/list` (every page) and `tools/call`, one round at a time through `CallToolRoundAsync`. It accepts a JSON or an event-stream answer, carries `Mcp-Session-Id` and `MCP-Protocol-Version`, and reports 401, 403 and JSON-RPC errors in plain words through `McpClientException`. In an event stream it answers an `elicitation/create` (a URL one through the caller, any other with `decline`) and skips the server's other requests. A round can report its `tools/call` id as it sends it, and `NotifyCancelledAsync` sends `notifications/cancelled` for that id. After a 404 for an ended session it drops the id and starts a new session on the next call. Dispose it (`await using`) or call `CloseAsync` to send `DELETE` so the server can let go of the session (servers cap sessions per caller). `RequestTimeout` (30 s) and `ToolCallTimeout` (5 min) cover the whole answer, and each request asks its token to last that long. A tool call's answer may be up to `MaxToolAnswerBytes` (4 MiB); an event stream may carry at most `MaxUnreadableEvents` events that aren't JSON. Two first calls at once open one session. |
| `McpToolCallRunner` | Carries a tool call through an approval: shows each different https link on the server's own host once (up to `MaxLinks`, 3), retries with the request state exactly as received, backs off on a 429 within `MaxWait` (6 min), and when stopped tells the server once: a retry answering `cancel` on 2026-07-28; on 2025-11-25, where a call is never sent twice, `notifications/cancelled` for its own call whenever it leaves that call unanswered (stopped, timed out or failed). It reads an approval's ending only from the server's refusal shape; any other error is `McpCallEnding.Failed`. What the person sees goes through `IMcpApprovalPresenter`. |

```csharp
HttpClient http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
OauthServerProfile server = await new OauthDiscovery(http).DiscoverAsync(new Uri("https://dev.bambot.net/mcp"));
string[] scopes = { "mcp:read", "offline_access" };
using DpopProofSigner key = DpopProofSigner.Create();
using LoopbackRedirect redirect = LoopbackRedirect.Start();
PublicClientRegistration client = await new PublicClientRegistrar(http).RegisterAsync(server, "bam", redirect.Uri, scopes);
LoopbackSignInResult signIn = await new LoopbackSignIn(new SystemBrowserLauncher())
    .SignInAsync(redirect, server, client.ClientId!, scopes, key, LoopbackSignIn.DefaultTimeout);
DpopTokenClient tokens = new DpopTokenClient(http, server, client.ClientId!, key, TimeProvider.System);
OauthTokens first = await tokens.RedeemAsync(signIn.Code, signIn.Verifier, signIn.RedirectUri);
DpopTokenSession session = new DpopTokenSession(tokens, first, key, TimeProvider.System);

HttpClient mcpHttp = new HttpClient(new DpopHttpHandler(session, new HttpClientHandler { AllowAutoRedirect = false })) { Timeout = Timeout.InfiniteTimeSpan };
await using McpHttpClient mcp = new McpHttpClient(mcpHttp, server.Resource);
IReadOnlyList<McpTool> tools = await mcp.ListToolsAsync();
McpToolResult listing = await mcp.CallToolAsync("directory_list", McpHttpClient.ParseArguments(new[] { "path=." }));
```

- **Secrets.** The key (`DpopProofSigner.ToPkcs8`), the access token and the refresh token are secrets. Keep them in protected storage, never print them. `OauthTokens` and `LoopbackSignInResult` leave them out of `ToString`.
- **Replies.** Every OAuth reply and every MCP answer other than a tool call's is read up to `OauthReply.MaxBytes` (256 KiB), and a longer one is refused. `HttpClient.Timeout` covers the whole OAuth reply, body included; a stalled or cut-off reply throws `OauthClientException`.
- **Redirects.** Never follow them: a redirect could carry a code, a refresh token or a tool's arguments to another host. Give every `HttpClient` `AllowAutoRedirect = false`. A 3xx, or an answer from another address than the one asked, is refused either way.
- **Server text.** Error messages built from what a server sent have control characters removed (`ServerText.Printable`), so a hostile server can't send terminal escapes. Strip them from tool output too before printing it.
- **Redirect ports.** whoiam.is matches a loopback redirect on any port (RFC 8252 section 7.3), so a client registered once with one port can sign in later on another.
