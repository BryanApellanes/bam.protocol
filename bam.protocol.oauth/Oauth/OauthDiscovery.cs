using System.Net;
using System.Net.Http.Headers;

namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// Finds out how to get tokens for a protected resource, the way an MCP client does: call the resource with no token,
/// follow the <c>resource_metadata</c> its 401 names (RFC 9728), then read the authorization server's metadata
/// (RFC 8414).  Each document is checked against what led to it, so a resource can't send the client to an issuer
/// that doesn't claim to be the one it named.
/// </summary>
public sealed class OauthDiscovery
{
    private readonly HttpClient _http;

    /// <summary>Makes the discovery.</summary>
    /// <param name="http">The client to call with; no credentials are sent.</param>
    public OauthDiscovery(HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
    }

    /// <summary>Discovers the resource's metadata and its authorization server's.</summary>
    /// <param name="resource">The resource's URL, such as <c>https://dev.bambot.net/mcp</c>.</param>
    /// <param name="cancellationToken">Cancels the calls.</param>
    /// <returns>What a client needs to sign in.</returns>
    /// <exception cref="OauthClientException">A step didn't answer as the specs say it should.</exception>
    public async Task<OauthServerProfile> DiscoverAsync(Uri resource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        RequireSecure(resource, "The server");

        Uri metadataUri = await ResourceMetadataUriAsync(resource, cancellationToken).ConfigureAwait(false);
        OauthReply resourceReply = await OauthReply.SendAsync(_http, Get(metadataUri), cancellationToken).ConfigureAwait(false);
        if (!resourceReply.IsSuccess)
        {
            throw new OauthClientException($"{ServerText.Printable(metadataUri.AbsoluteUri)} answered {(int)resourceReply.Status} instead of the resource's metadata.", resourceReply.Status);
        }

        ProtectedResourceMetadata resourceMetadata = resourceReply.Read<ProtectedResourceMetadata>("resource metadata");
        if (!Uri.TryCreate(resourceMetadata.Resource, UriKind.Absolute, out Uri? named) || !SameResource(named, resource))
        {
            throw new OauthClientException($"The resource metadata names {ServerText.Printable(resourceMetadata.Resource ?? "no resource")}, not {resource}.");
        }

        string? issuer = resourceMetadata.AuthorizationServers?.FirstOrDefault();
        if (!Uri.TryCreate(issuer, UriKind.Absolute, out Uri? issuerUri))
        {
            throw new OauthClientException("The resource metadata names no authorization server.");
        }

        RequireSecure(issuerUri, "The authorization server", resource);
        Uri serverMetadataUri = ServerMetadataUri(issuerUri);
        OauthReply serverReply = await OauthReply.SendAsync(_http, Get(serverMetadataUri), cancellationToken).ConfigureAwait(false);
        if (!serverReply.IsSuccess)
        {
            throw new OauthClientException($"{ServerText.Printable(serverMetadataUri.AbsoluteUri)} answered {(int)serverReply.Status} instead of the authorization server's metadata.", serverReply.Status);
        }

        AuthorizationServerMetadata server = serverReply.Read<AuthorizationServerMetadata>("authorization server metadata");
        if (!string.Equals(server.Issuer, issuer, StringComparison.Ordinal))
        {
            throw new OauthClientException($"The authorization server's metadata names issuer {ServerText.Printable(server.Issuer ?? "(none)")}, not {ServerText.Printable(issuer)}.");
        }

        RequireEndpoint(server.AuthorizationEndpoint, "authorization_endpoint", resource);
        RequireEndpoint(server.TokenEndpoint, "token_endpoint", resource);
        if (!string.IsNullOrEmpty(server.RegistrationEndpoint))
        {
            RequireEndpoint(server.RegistrationEndpoint, "registration_endpoint", resource);
        }

        if (!string.IsNullOrEmpty(server.RevocationEndpoint))
        {
            RequireEndpoint(server.RevocationEndpoint, "revocation_endpoint", resource);
        }

        // MCP clients must refuse to go on when the server doesn't say it offers PKCE S256, absent included.
        if (server.CodeChallengeMethodsSupported is null || !server.CodeChallengeMethodsSupported.Contains(PkceChallenge.Method, StringComparer.Ordinal))
        {
            throw new OauthClientException("The authorization server doesn't say it offers PKCE S256, so it isn't used.");
        }

        return new OauthServerProfile(named, resourceMetadata, server);
    }

    /// <summary>
    /// Gets where an issuer's RFC 8414 metadata lives: <c>/.well-known/oauth-authorization-server</c> inserted between
    /// the host and the issuer's path.
    /// </summary>
    /// <param name="issuer">The issuer.</param>
    /// <returns>The metadata URI.</returns>
    public static Uri ServerMetadataUri(Uri issuer)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        string path = issuer.AbsolutePath.TrimEnd('/');
        return new Uri(issuer.GetLeftPart(UriPartial.Authority) + "/.well-known/oauth-authorization-server" + path);
    }

    /// <summary>
    /// Gets the RFC 9728 default metadata location for a resource: <c>/.well-known/oauth-protected-resource</c>
    /// inserted between the host and the resource's path.
    /// </summary>
    /// <param name="resource">The resource.</param>
    /// <returns>The metadata URI.</returns>
    public static Uri DefaultResourceMetadataUri(Uri resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        string path = resource.AbsolutePath.TrimEnd('/');
        return new Uri(resource.GetLeftPart(UriPartial.Authority) + "/.well-known/oauth-protected-resource" + path);
    }

    private async Task<Uri> ResourceMetadataUriAsync(Uri resource, CancellationToken cancellationToken)
    {
        HttpRequestMessage probe = new HttpRequestMessage(HttpMethod.Post, resource)
        {
            Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":0,\"method\":\"ping\"}", System.Text.Encoding.UTF8, "application/json")
        };
        probe.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        probe.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        OauthReply reply = await OauthReply.SendAsync(_http, probe, cancellationToken).ConfigureAwait(false);
        if (reply.Status != HttpStatusCode.Unauthorized)
        {
            throw new OauthClientException($"{resource} answered {(int)reply.Status} without a token, so it isn't asking for a sign-in.", reply.Status);
        }

        string? named = reply.ChallengeParameter("resource_metadata");
        if (named is null)
        {
            return DefaultResourceMetadataUri(resource);
        }

        if (!Uri.TryCreate(named, UriKind.Absolute, out Uri? metadataUri)
            || !string.Equals(metadataUri.GetLeftPart(UriPartial.Authority), resource.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
        {
            throw new OauthClientException($"{resource} named resource metadata on another host ({ServerText.Printable(named)}).");
        }

        return metadataUri;
    }

    private static HttpRequestMessage Get(Uri uri)
    {
        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private static bool SameResource(Uri named, Uri resource)
    {
        return string.Equals(named.GetLeftPart(UriPartial.Path).TrimEnd('/'), resource.GetLeftPart(UriPartial.Path).TrimEnd('/'), StringComparison.Ordinal);
    }

    private static void RequireEndpoint(string? endpoint, string name, Uri resource)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri))
        {
            throw new OauthClientException($"The authorization server's metadata has no usable {name}.");
        }

        RequireSecure(uri, $"The authorization server's {name}", resource);
    }

    private static void RequireSecure(Uri uri, string what, Uri? resource = null)
    {
        // Plain http is allowed on loopback only, and for a remote resource's servers not even there, so a remote
        // server's metadata can't point the client at local services.
        bool loopbackAllowed = resource is null || resource.IsLoopback;
        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback && loopbackAllowed))
        {
            throw new OauthClientException($"{what} ({ServerText.Printable(uri.AbsoluteUri)}) isn't https.");
        }
    }
}
