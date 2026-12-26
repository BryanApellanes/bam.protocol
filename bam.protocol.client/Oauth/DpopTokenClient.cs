using System.Net.Http.Headers;
using System.Text.Json.Serialization;

namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// Gets DPoP-bound tokens from an authorization server's token endpoint (RFC 6749, RFC 9449): swaps a sign-in's code
/// for tokens and refreshes them, each request carrying a proof from the client's key.  When the server asks for a
/// DPoP nonce it sends once more with the nonce, never more, so a server that keeps asking can't loop it.
/// </summary>
public sealed class DpopTokenClient
{
    private readonly HttpClient _http;
    private readonly OauthServerProfile _server;
    private readonly string _clientId;
    private readonly DpopProofSigner _key;
    private readonly TimeProvider _clock;
    private string? _nonce;

    /// <summary>Makes the client.</summary>
    /// <param name="http">The client to call with.</param>
    /// <param name="server">The authorization server and resource, from <see cref="OauthDiscovery"/>.</param>
    /// <param name="clientId">The client id.</param>
    /// <param name="key">The key tokens are bound to.</param>
    /// <param name="clock">The clock proofs and expiries are stamped with.</param>
    public DpopTokenClient(HttpClient http, OauthServerProfile server, string clientId, DpopProofSigner key, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(clock);
        _http = http;
        _server = server;
        _clientId = clientId;
        _key = key;
        _clock = clock;
    }

    /// <summary>Swaps a sign-in's code for tokens.</summary>
    /// <param name="code">The code the redirect carried.</param>
    /// <param name="verifier">The sign-in's PKCE verifier.</param>
    /// <param name="redirectUri">The redirect URI the sign-in used, exactly.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The tokens.</returns>
    /// <exception cref="OauthClientException">The server refused, or answered with something other than a DPoP token.</exception>
    public Task<OauthTokens> RedeemAsync(string code, string verifier, Uri redirectUri, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentException.ThrowIfNullOrEmpty(verifier);
        ArgumentNullException.ThrowIfNull(redirectUri);
        return RequestAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirectUri.ToString(),
            ["client_id"] = _clientId,
            ["resource"] = _server.ResourceIdentifier
        }, null, cancellationToken);
    }

    /// <summary>Swaps a refresh token for new tokens.  The server may rotate the refresh token; keep the one returned.</summary>
    /// <param name="refreshToken">The refresh token.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The new tokens; their refresh token is the old one when the server didn't send a new one.</returns>
    /// <exception cref="OauthClientException">The server refused (<c>invalid_grant</c> means sign in again).</exception>
    public Task<OauthTokens> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);
        return RequestAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = _clientId,
            ["resource"] = _server.ResourceIdentifier
        }, refreshToken, cancellationToken);
    }

    private async Task<OauthTokens> RequestAsync(Dictionary<string, string> form, string? refreshToken, CancellationToken cancellationToken)
    {
        OauthReply reply = await OauthReply.SendAsync(_http, Build(form), cancellationToken).ConfigureAwait(false);
        if (reply.AsksForNonce)
        {
            _nonce = reply.DpopNonce;
            reply = await OauthReply.SendAsync(_http, Build(form), cancellationToken).ConfigureAwait(false);
        }

        if (reply.DpopNonce is not null)
        {
            _nonce = reply.DpopNonce;
        }

        if (!reply.IsSuccess)
        {
            throw new OauthClientException($"The token endpoint refused ({(int)reply.Status} {reply.ErrorCode ?? "no error code"}): {reply.ErrorDescription ?? "no reason given"}.", reply.Status, reply.ErrorCode);
        }

        TokenReply token = reply.Read<TokenReply>("token reply");
        if (string.IsNullOrEmpty(token.AccessToken) || !string.Equals(token.TokenType, "DPoP", StringComparison.OrdinalIgnoreCase))
        {
            throw new OauthClientException("The token reply wasn't a DPoP-bound access token.", reply.Status);
        }

        // A year is far longer than any access token lives; anything past it is refused rather than overflowing.
        if (token.ExpiresIn <= 0 || token.ExpiresIn > 366L * 24 * 60 * 60)
        {
            throw new OauthClientException("The token reply has no usable expiry.", reply.Status);
        }

        string scope = token.Scope ?? form.GetValueOrDefault("scope") ?? string.Empty;
        return new OauthTokens(token.AccessToken, token.RefreshToken ?? refreshToken, _clock.GetUtcNow().AddSeconds(token.ExpiresIn), scope);
    }

    private HttpRequestMessage Build(Dictionary<string, string> form)
    {
        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, _server.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(form)
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Add("DPoP", _key.Proof("POST", _server.TokenEndpoint, _clock.GetUtcNow(), null, _nonce));
        return request;
    }

    private sealed record TokenReply
    {
        [JsonPropertyName("access_token")] public string? AccessToken { get; init; }

        [JsonPropertyName("token_type")] public string? TokenType { get; init; }

        [JsonPropertyName("expires_in")] public long ExpiresIn { get; init; }

        [JsonPropertyName("refresh_token")] public string? RefreshToken { get; init; }

        [JsonPropertyName("scope")] public string? Scope { get; init; }
    }
}
