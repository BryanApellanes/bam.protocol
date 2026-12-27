using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Bam.Encryption.DeviceKeys;

namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// Gets DPoP-bound tokens from an authorization server's token endpoint (RFC 6749, RFC 9449): swaps a sign-in's code
/// for tokens and refreshes them, each request carrying a proof from the client's key.  When the server asks for a
/// DPoP nonce it sends once more with the nonce, never more, so a server that keeps asking can't loop it.
/// </summary>
/// <remarks>
/// The <see cref="HttpClient"/>'s <see cref="HttpClient.Timeout"/> bounds each proof's signature as well as each request,
/// so a key store that never answers fails the call rather than holding it, whether it returns a task that never
/// finishes or blocks the thread it signs on.  The signature runs on the thread pool for that reason: a store that has
/// to show a prompt on the UI thread switches to it itself.  A store that blocks for good keeps its pool thread; the
/// call still fails on time.  A key that can't sign (the signer throws <see cref="CryptographicException"/>, as
/// <see cref="IDpopProofSigner.ProofAsync"/> says) surfaces as an <see cref="OauthClientException"/> whose inner
/// exception is the signer's (a device key's <see cref="DeviceKeySigningException"/>, for example).
/// </remarks>
public sealed class DpopTokenClient
{
    /// <summary>The RFC 7009 <c>token_type_hint</c> for a refresh token.</summary>
    public const string RefreshTokenHint = "refresh_token";

    /// <summary>The RFC 7009 <c>token_type_hint</c> for an access token.</summary>
    public const string AccessTokenHint = "access_token";

    private readonly HttpClient _http;
    private readonly OauthServerProfile _server;
    private readonly string _clientId;
    private readonly IDpopProofSigner _key;
    private readonly TimeProvider _clock;
    private string? _nonce;

    /// <summary>Makes the client.</summary>
    /// <param name="http">The client to call with.</param>
    /// <param name="server">The authorization server and resource, from <see cref="OauthDiscovery"/>.</param>
    /// <param name="clientId">The client id.</param>
    /// <param name="key">The key tokens are bound to: an in-memory <see cref="DpopProofSigner"/> or a device key's
    /// <see cref="DeviceKeyDpopProofSigner"/>.</param>
    /// <param name="clock">The clock proofs and expiries are stamped with.</param>
    public DpopTokenClient(HttpClient http, OauthServerProfile server, string clientId, IDpopProofSigner key, TimeProvider clock)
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
    /// <exception cref="OauthClientException">The server refused, or answered with something other than a DPoP token, or the key
    /// couldn't sign the proof (refused, failed or didn't answer in time; the signer's exception is the inner one).</exception>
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
            ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["client_id"] = _clientId,
            ["resource"] = _server.ResourceIdentifier
        }, null, cancellationToken);
    }

    /// <summary>Swaps a refresh token for new tokens.  The server may rotate the refresh token; keep the one returned.</summary>
    /// <param name="refreshToken">The refresh token.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The new tokens; their refresh token is the old one when the server didn't send a new one.</returns>
    /// <exception cref="OauthClientException">The server refused (<c>invalid_grant</c> means sign in again), or the key couldn't
    /// sign the proof (refused, failed or didn't answer in time; the signer's exception is the inner one).</exception>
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
        OauthReply reply = await OauthReply.SendAsync(_http, await BuildAsync(form, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        if (reply.AsksForNonce)
        {
            _nonce = reply.DpopNonce;
            reply = await OauthReply.SendAsync(_http, await BuildAsync(form, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// Asks the authorization server to revoke a token (RFC 7009), as signing out does.  The server answers the same
    /// whether or not it knew the token, so success says only that the request was taken.
    /// </summary>
    /// <remarks>
    /// Revoking the refresh token stops the sign-in being renewed.  It doesn't stop an access token already issued: a
    /// resource that checks tokens itself, without asking the authorization server on each call, accepts one until it
    /// expires.  Every request needs a proof from the DPoP key as well, so deleting the key is what makes those tokens
    /// useless; signing out does both.
    /// </remarks>
    /// <param name="token">The refresh or access token to revoke.</param>
    /// <param name="tokenTypeHint">The token's type, <c>refresh_token</c> or <c>access_token</c>, or null to leave it to the server.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the server has taken the request.</returns>
    /// <exception cref="ArgumentException"><paramref name="tokenTypeHint"/> is neither of the two RFC 7009 types.</exception>
    /// <exception cref="OauthClientException">The server offers no revocation endpoint, couldn't be reached, or refused.</exception>
    public async Task RevokeAsync(string token, string? tokenTypeHint = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        if (tokenTypeHint is not null && tokenTypeHint != RefreshTokenHint && tokenTypeHint != AccessTokenHint)
        {
            throw new ArgumentException($"A token type hint is {RefreshTokenHint} or {AccessTokenHint}.", nameof(tokenTypeHint));
        }

        Uri endpoint = _server.RevocationEndpoint ?? throw new OauthClientException($"{ServerText.Printable(_server.Server.Issuer)} doesn't offer a revocation endpoint, so the token can't be revoked there.");
        Dictionary<string, string> form = new Dictionary<string, string> { ["token"] = token };
        if (tokenTypeHint is not null)
        {
            form["token_type_hint"] = tokenTypeHint;
        }

        form["client_id"] = _clientId;
        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        OauthReply reply = await OauthReply.SendAsync(_http, request, cancellationToken).ConfigureAwait(false);
        if (!reply.IsSuccess)
        {
            throw new OauthClientException($"The revocation endpoint refused ({(int)reply.Status} {reply.ErrorCode ?? "no error code"}): {reply.ErrorDescription ?? "no reason given"}.", reply.Status, reply.ErrorCode);
        }
    }

    /// <summary>
    /// Asks a signer for a proof, within <paramref name="limit"/> when it isn't infinite, and turns a signing failure
    /// into an <see cref="OauthClientException"/> with the signer's exception as the inner one.  A cancelled
    /// <paramref name="cancellationToken"/> still surfaces as <see cref="OperationCanceledException"/>.
    /// </summary>
    internal static async Task<string> ProofAsync(IDpopProofSigner key, string method, Uri uri, DateTimeOffset now, string? accessToken, string? nonce, TimeSpan limit, CancellationToken cancellationToken)
    {
        using (CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            if (limit != Timeout.InfiniteTimeSpan)
            {
                deadline.CancelAfter(limit);
            }

            // Task.Run, so a signer that does its work before returning a task (one that signs on the calling thread) is
            // bounded too; WaitAsync, so a signer that doesn't watch the token is.
            Task<string> signing = Task.Run(() => key.ProofAsync(method, uri, now, accessToken, nonce, deadline.Token), deadline.Token);
            try
            {
                return await signing.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                Observe(signing);
                throw new OauthClientException($"The key didn't sign the request within {limit.TotalSeconds:0.#} seconds. Try again, or sign in again if it keeps failing.", ex);
            }
            catch (OperationCanceledException)
            {
                Observe(signing);
                throw;
            }
            catch (DeviceKeySigningException ex)
            {
                throw new OauthClientException($"The device key couldn't sign the request ({ex.Error.Category}). Sign in again.", ex);
            }
            catch (CryptographicException ex)
            {
                throw new OauthClientException("The key couldn't sign the request. Sign in again.", ex);
            }
        }
    }

    /// <summary>Observes a signature that was given up on, so its later failure isn't reported as unobserved.</summary>
    private static void Observe(Task<string> signing)
    {
        signing.ContinueWith(static finished => finished.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task<HttpRequestMessage> BuildAsync(Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        string proof = await ProofAsync(_key, "POST", _server.TokenEndpoint, _clock.GetUtcNow(), null, _nonce, _http.Timeout, cancellationToken).ConfigureAwait(false);
        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, _server.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(form)
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Add("DPoP", proof);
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
