namespace Bam.Protocol.Client.Oauth;

/// <summary>
/// Holds a signed-in client's tokens and hands out a current access token, refreshing it shortly before it expires.
/// Raises <see cref="TokensChanged"/> after each refresh so the caller can store a rotated refresh token.
/// </summary>
public sealed class DpopTokenSession
{
    /// <summary>How long before expiry a token is refreshed.</summary>
    public static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(60);

    private readonly DpopTokenClient _tokens;
    private readonly TimeProvider _clock;
    private readonly object _gate = new object();
    private Task<OauthTokens>? _refresh;
    private OauthTokens _current;
    private TimeSpan? _lifetime;

    /// <summary>Makes the session.</summary>
    /// <param name="tokens">The token client that refreshes.</param>
    /// <param name="current">The tokens from the sign-in, or from storage.</param>
    /// <param name="key">The key the tokens are bound to; requests are proved with it.</param>
    /// <param name="clock">The clock expiries are checked against.</param>
    public DpopTokenSession(DpopTokenClient tokens, OauthTokens current, IDpopProofSigner key, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(clock);
        _tokens = tokens;
        _current = current;
        Key = key;
        _clock = clock;
    }

    /// <summary>Raised after the tokens are refreshed, with the new ones.</summary>
    public event EventHandler<OauthTokensChangedEventArgs>? TokensChanged;

    /// <summary>The key the tokens are bound to.</summary>
    public IDpopProofSigner Key { get; }

    /// <summary>The clock proofs are stamped with.</summary>
    public TimeProvider Clock => _clock;

    /// <summary>The tokens held now.</summary>
    public OauthTokens Current => _current;

    /// <summary>
    /// Gets an access token that won't expire within <see cref="RefreshMargin"/>, refreshing when needed.  Only one refresh
    /// runs at a time, and callers that need one share it.  A started refresh always finishes and its tokens are kept:
    /// <paramref name="cancellationToken"/> stops only this caller's wait, because abandoning a refresh the server has
    /// already rotated would leave the old refresh token, and presenting a spent one again ends the whole sign-in.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting for a refresh.</param>
    /// <returns>The access token.</returns>
    /// <exception cref="OauthClientException">The token is expiring and there's no refresh token, or the refresh was refused.</exception>
    public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default) => GetAccessTokenAsync(TimeSpan.Zero, cancellationToken);

    /// <summary>
    /// Gets an access token that stays good for at least <paramref name="minimumLifetime"/>, refreshing first when the
    /// current one won't.  A resource such as bambot's <c>/mcp</c> stops a request when its token expires, so a call
    /// that may run for minutes asks for that long.  When the server's tokens are shorter than that, it gets as much
    /// as a fresh token has, and doesn't refresh on every call.
    /// </summary>
    /// <param name="minimumLifetime">
    /// How long the token should stay good.  Only <see cref="RefreshMargin"/> is required: a token with more than that
    /// left is still used when it can't be renewed (no refresh token, or the refresh failed).
    /// </param>
    /// <param name="cancellationToken">Stops this caller waiting; a refresh already started still finishes and is kept.</param>
    /// <returns>The access token.</returns>
    /// <exception cref="OauthClientException">The token is within <see cref="RefreshMargin"/> of expiring and can't be refreshed.</exception>
    public async Task<string> GetAccessTokenAsync(TimeSpan minimumLifetime, CancellationToken cancellationToken)
    {
        Task<OauthTokens> refresh;
        OauthTokens held;
        lock (_gate)
        {
            held = _current;
            if (!NeedsRefresh(held, minimumLifetime))
            {
                return held.AccessToken;
            }

            if (held.RefreshToken is null)
            {
                // A longer lifetime is a wish; only the margin is a must.
                if (!NeedsRefresh(held, TimeSpan.Zero))
                {
                    return held.AccessToken;
                }

                throw new OauthClientException("The sign-in has expired and there's no refresh token. Sign in again.");
            }

            if (_refresh is null || _refresh.IsCompleted)
            {
                _refresh = RefreshAsync(_current.RefreshToken);
            }

            refresh = _refresh;
        }

        try
        {
            OauthTokens refreshed = await refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
            return refreshed.AccessToken;
        }
        catch (OauthClientException) when (!NeedsRefresh(held, TimeSpan.Zero))
        {
            // The refresh failed, but the token held is still good beyond the margin: use it rather than refuse the call.
            return held.AccessToken;
        }
    }

    /// <summary>
    /// Revokes the sign-in at the authorization server (RFC 7009), as signing out does: the refresh token when there is
    /// one, since that ends the grant and its access tokens with it, and otherwise the access token.  The caller still
    /// forgets the tokens and deletes the key itself, even when this fails (offline, say).
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the server has taken the request.</returns>
    /// <exception cref="OauthClientException">The server offers no revocation endpoint, couldn't be reached, or refused.</exception>
    public Task RevokeAsync(CancellationToken cancellationToken = default)
    {
        OauthTokens held;
        lock (_gate)
        {
            held = _current;
        }

        return held.RefreshToken is not null
            ? _tokens.RevokeAsync(held.RefreshToken, DpopTokenClient.RefreshTokenHint, cancellationToken)
            : _tokens.RevokeAsync(held.AccessToken, DpopTokenClient.AccessTokenHint, cancellationToken);
    }

    private async Task<OauthTokens> RefreshAsync(string refreshToken)
    {
        await Task.Yield();
        OauthTokens refreshed;
        try
        {
            // Not cancellable by a caller; the token client's own time limit bounds it.
            refreshed = await _tokens.RefreshAsync(refreshToken, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OauthClientException ex) when (ex.Error == "invalid_grant")
        {
            throw new OauthClientException("The sign-in can't be renewed any more (the refresh token was refused). Sign in again.", ex.Status, ex.Error);
        }

        lock (_gate)
        {
            _current = refreshed;
            _lifetime = refreshed.ExpiresAt - _clock.GetUtcNow();
        }

        TokensChanged?.Invoke(this, new OauthTokensChangedEventArgs(refreshed));
        return refreshed;
    }

    private bool NeedsRefresh(OauthTokens tokens, TimeSpan minimumLifetime)
    {
        TimeSpan wanted = minimumLifetime;
        if (_lifetime is TimeSpan lifetime && wanted > lifetime - RefreshMargin)
        {
            // A fresh token can't last that long; asking for more than it gives would refresh on every call.
            wanted = lifetime - RefreshMargin;
        }

        return tokens.ExpiresAt - _clock.GetUtcNow() <= (wanted > RefreshMargin ? wanted : RefreshMargin);
    }
}

/// <summary>The tokens a <see cref="DpopTokenSession"/> holds after a refresh.</summary>
public sealed class OauthTokensChangedEventArgs : EventArgs
{
    /// <summary>Makes the arguments.</summary>
    /// <param name="tokens">The new tokens.</param>
    public OauthTokensChangedEventArgs(OauthTokens tokens)
    {
        Tokens = tokens;
    }

    /// <summary>The new tokens.</summary>
    public OauthTokens Tokens { get; }
}
