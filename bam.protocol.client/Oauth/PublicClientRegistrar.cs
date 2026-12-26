using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// Registers a public client with an authorization server (RFC 7591): no secret, PKCE, DPoP-bound tokens and a
/// loopback redirect (RFC 8252), the way a native app or a CLI registers itself.
/// </summary>
public sealed class PublicClientRegistrar
{
    private readonly HttpClient _http;

    /// <summary>Makes the registrar.</summary>
    /// <param name="http">The client to call with.</param>
    public PublicClientRegistrar(HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
    }

    /// <summary>Registers a client.</summary>
    /// <param name="server">The authorization server, from <see cref="OauthDiscovery"/>.</param>
    /// <param name="clientName">The name the sign-in page shows.</param>
    /// <param name="redirectUri">The loopback redirect, with a port; the server matches it on any port later.</param>
    /// <param name="scopes">The scopes the client will ask for.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The registration, carrying the client id.</returns>
    /// <exception cref="OauthClientException">The server doesn't allow registration, or refused this one.</exception>
    public async Task<PublicClientRegistration> RegisterAsync(OauthServerProfile server, string clientName, Uri redirectUri, IEnumerable<string> scopes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientName);
        ArgumentNullException.ThrowIfNull(redirectUri);
        ArgumentNullException.ThrowIfNull(scopes);
        Uri endpoint = server.RegistrationEndpoint
            ?? throw new OauthClientException("The authorization server doesn't let clients register themselves, so a client id has to be set up for this client ahead of time.");

        PublicClientRegistrationRequest body = new PublicClientRegistrationRequest
        {
            ClientName = clientName,
            RedirectUris = new[] { redirectUri.ToString() },
            Scope = string.Join(' ', scopes)
        };
        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        OauthReply reply = await OauthReply.SendAsync(_http, request, cancellationToken).ConfigureAwait(false);
        if (!reply.IsSuccess)
        {
            throw new OauthClientException($"The authorization server refused the registration ({(int)reply.Status} {reply.ErrorCode ?? "no error code"}): {reply.ErrorDescription ?? "no reason given"}.", reply.Status, reply.ErrorCode);
        }

        PublicClientRegistration registration = reply.Read<PublicClientRegistration>("registration reply");
        if (string.IsNullOrEmpty(registration.ClientId))
        {
            throw new OauthClientException("The registration reply has no client_id.", reply.Status);
        }

        return registration;
    }
}

/// <summary>An RFC 7591 registration request for a public, DPoP-bound client.</summary>
public sealed record PublicClientRegistrationRequest
{
    /// <summary>The name the sign-in page shows.</summary>
    [JsonPropertyName("client_name")] public required string ClientName { get; init; }

    /// <summary>The redirect URIs.</summary>
    [JsonPropertyName("redirect_uris")] public required IReadOnlyList<string> RedirectUris { get; init; }

    /// <summary>The scopes the client will ask for, space-separated.</summary>
    [JsonPropertyName("scope")] public required string Scope { get; init; }

    /// <summary>Always <c>none</c>: a public client holds no secret.</summary>
    [JsonPropertyName("token_endpoint_auth_method")] public string TokenEndpointAuthMethod { get; init; } = "none";

    /// <summary>The grants the client uses.</summary>
    [JsonPropertyName("grant_types")] public IReadOnlyList<string> GrantTypes { get; init; } = new[] { "authorization_code", "refresh_token" };

    /// <summary>The response types the client uses.</summary>
    [JsonPropertyName("response_types")] public IReadOnlyList<string> ResponseTypes { get; init; } = new[] { "code" };

    /// <summary>Always true: every token the client gets is bound to its DPoP key (RFC 9449 section 5.2).</summary>
    [JsonPropertyName("dpop_bound_access_tokens")] public bool DpopBoundAccessTokens { get; init; } = true;
}

/// <summary>What an authorization server answers to a registration.</summary>
public sealed record PublicClientRegistration
{
    /// <summary>The client id to sign in with.</summary>
    [JsonPropertyName("client_id")] public string? ClientId { get; init; }

    /// <summary>The scopes the server granted, space-separated.</summary>
    [JsonPropertyName("scope")] public string? Scope { get; init; }

    /// <summary>When the client id expires, in seconds since 1970, or 0 for never.</summary>
    [JsonPropertyName("client_id_expires_at")] public long ClientIdExpiresAt { get; init; }
}
