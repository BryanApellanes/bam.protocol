using System.Text.Json.Serialization;

namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// A protected resource's metadata (RFC 9728): what a resource server publishes at
/// <c>/.well-known/oauth-protected-resource/...</c> so a client can find who issues its tokens.
/// </summary>
public sealed record ProtectedResourceMetadata
{
    /// <summary>The resource's identifier, the URI a token's audience names.</summary>
    [JsonPropertyName("resource")] public string? Resource { get; init; }

    /// <summary>The issuers of the authorization servers that issue tokens for the resource.</summary>
    [JsonPropertyName("authorization_servers")] public IReadOnlyList<string>? AuthorizationServers { get; init; }

    /// <summary>The scopes the resource understands.</summary>
    [JsonPropertyName("scopes_supported")] public IReadOnlyList<string>? ScopesSupported { get; init; }

    /// <summary>The DPoP signing algorithms the resource accepts.</summary>
    [JsonPropertyName("dpop_signing_alg_values_supported")] public IReadOnlyList<string>? DpopSigningAlgValuesSupported { get; init; }

    /// <summary>Whether the resource only accepts DPoP-bound access tokens.</summary>
    [JsonPropertyName("dpop_bound_access_tokens_required")] public bool DpopBoundAccessTokensRequired { get; init; }

    /// <summary>The resource's human-readable name.</summary>
    [JsonPropertyName("resource_name")] public string? ResourceName { get; init; }
}

/// <summary>
/// An authorization server's metadata (RFC 8414): its endpoints and what it supports.
/// </summary>
public sealed record AuthorizationServerMetadata
{
    /// <summary>The server's issuer identifier.</summary>
    [JsonPropertyName("issuer")] public string? Issuer { get; init; }

    /// <summary>Where the person is sent to sign in.</summary>
    [JsonPropertyName("authorization_endpoint")] public string? AuthorizationEndpoint { get; init; }

    /// <summary>Where codes and refresh tokens are exchanged for access tokens.</summary>
    [JsonPropertyName("token_endpoint")] public string? TokenEndpoint { get; init; }

    /// <summary>Where a client registers itself (RFC 7591), when the server allows it.</summary>
    [JsonPropertyName("registration_endpoint")] public string? RegistrationEndpoint { get; init; }

    /// <summary>Where a client revokes a token (RFC 7009), when the server offers it.</summary>
    [JsonPropertyName("revocation_endpoint")] public string? RevocationEndpoint { get; init; }

    /// <summary>Whether the server sends <c>iss</c> back with the authorization response (RFC 9207).</summary>
    [JsonPropertyName("authorization_response_iss_parameter_supported")] public bool AuthorizationResponseIssParameterSupported { get; init; }

    /// <summary>The PKCE challenge methods the server accepts.</summary>
    [JsonPropertyName("code_challenge_methods_supported")] public IReadOnlyList<string>? CodeChallengeMethodsSupported { get; init; }

    /// <summary>The DPoP signing algorithms the server accepts.</summary>
    [JsonPropertyName("dpop_signing_alg_values_supported")] public IReadOnlyList<string>? DpopSigningAlgValuesSupported { get; init; }
}

/// <summary>
/// What a client needs to know to get tokens for a protected resource: the resource's metadata and its authorization
/// server's, both checked by <see cref="OauthDiscovery"/>.
/// </summary>
/// <param name="Resource">The resource's identifier, as its metadata names it.</param>
/// <param name="ResourceMetadata">The resource's metadata.</param>
/// <param name="Server">The authorization server's metadata.</param>
public sealed record OauthServerProfile(Uri Resource, ProtectedResourceMetadata ResourceMetadata, AuthorizationServerMetadata Server)
{
    /// <summary>The token endpoint.</summary>
    public Uri TokenEndpoint => new Uri(Server.TokenEndpoint!);

    /// <summary>The authorization endpoint.</summary>
    public Uri AuthorizationEndpoint => new Uri(Server.AuthorizationEndpoint!);

    /// <summary>
    /// The resource identifier exactly as the resource's metadata wrote it, sent as <c>resource</c> (RFC 8707).  Servers
    /// look resources up by their exact text, and <see cref="Uri.ToString"/> would add a slash to a host's root.
    /// </summary>
    public string ResourceIdentifier => ResourceMetadata.Resource ?? Resource.ToString();

    /// <summary>The registration endpoint, or null when the server doesn't let clients register themselves.</summary>
    public Uri? RegistrationEndpoint => string.IsNullOrEmpty(Server.RegistrationEndpoint) ? null : new Uri(Server.RegistrationEndpoint);

    /// <summary>The revocation endpoint (RFC 7009), or null when the server doesn't offer one.</summary>
    public Uri? RevocationEndpoint => string.IsNullOrEmpty(Server.RevocationEndpoint) ? null : new Uri(Server.RevocationEndpoint);
}
