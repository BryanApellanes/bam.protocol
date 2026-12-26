using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Bam.Protocol.Client.Oauth;

/// <summary>Opens a URL in the person's browser.</summary>
public interface IBrowserLauncher
{
    /// <summary>Opens the URL.</summary>
    /// <param name="uri">The URL.</param>
    void Open(Uri uri);
}

/// <summary>Opens a URL with the operating system's default browser.</summary>
public sealed class SystemBrowserLauncher : IBrowserLauncher
{
    /// <inheritdoc />
    public void Open(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            throw new ArgumentException("Only http and https URLs are opened.", nameof(uri));
        }

        if (OperatingSystem.IsWindows())
        {
            using (Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }))
            {
            }
        }
        else
        {
            ProcessStartInfo start = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false };
            start.ArgumentList.Add(uri.AbsoluteUri);
            using (Process.Start(start))
            {
            }
        }
    }
}

/// <summary>What a finished sign-in hands to <see cref="DpopTokenClient.RedeemAsync"/>.</summary>
/// <param name="Code">The authorization code.</param>
/// <param name="Verifier">The PKCE verifier.</param>
/// <param name="RedirectUri">The redirect URI the sign-in used.</param>
public sealed record LoopbackSignInResult(string Code, string Verifier, Uri RedirectUri)
{
    /// <summary>A description safe to show, without the code or the verifier.</summary>
    /// <returns>The description.</returns>
    public override string ToString() => $"LoopbackSignInResult {{ RedirectUri = {RedirectUri} }}";
}

/// <summary>
/// Signs a person in through their browser with the authorization code flow (RFC 6749 section 4.1, RFC 8252): PKCE
/// S256, a random <c>state</c>, the resource indicator (RFC 8707) and the DPoP key's thumbprint (<c>dpop_jkt</c>), and
/// a loopback redirect.  The person signs in on the authorization server's own page; the client never sees their
/// credentials.
/// </summary>
public sealed class LoopbackSignIn
{
    /// <summary>How long a sign-in waits for the browser by default.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private readonly IBrowserLauncher _browser;

    /// <summary>Makes the sign-in.</summary>
    /// <param name="browser">Opens the authorization URL.</param>
    public LoopbackSignIn(IBrowserLauncher browser)
    {
        ArgumentNullException.ThrowIfNull(browser);
        _browser = browser;
    }

    /// <summary>
    /// Shown the authorization URL before the browser is opened, so a person whose browser can't be opened (a headless
    /// machine, say) can open it themselves; the sign-in keeps waiting either way.
    /// </summary>
    public Action<Uri>? ShowAuthorizationUri { get; init; }

    /// <summary>Builds the authorization URL for a sign-in.</summary>
    /// <param name="server">The authorization server and resource.</param>
    /// <param name="clientId">The client id.</param>
    /// <param name="redirectUri">The loopback redirect.</param>
    /// <param name="scopes">The scopes asked for.</param>
    /// <param name="pkce">The sign-in's PKCE pair.</param>
    /// <param name="state">The sign-in's state.</param>
    /// <param name="key">The key tokens will be bound to.</param>
    /// <returns>The URL.</returns>
    public static Uri AuthorizationUri(OauthServerProfile server, string clientId, Uri redirectUri, IEnumerable<string> scopes, PkceChallenge pkce, string state, DpopProofSigner key)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(pkce);
        ArgumentNullException.ThrowIfNull(key);
        List<KeyValuePair<string, string>> query = new List<KeyValuePair<string, string>>
        {
            new KeyValuePair<string, string>("response_type", "code"),
            new KeyValuePair<string, string>("client_id", clientId),
            new KeyValuePair<string, string>("redirect_uri", redirectUri.ToString()),
            new KeyValuePair<string, string>("scope", string.Join(' ', scopes)),
            new KeyValuePair<string, string>("state", state),
            new KeyValuePair<string, string>("code_challenge", pkce.Challenge),
            new KeyValuePair<string, string>("code_challenge_method", PkceChallenge.Method),
            new KeyValuePair<string, string>("resource", server.ResourceIdentifier),
            new KeyValuePair<string, string>("dpop_jkt", key.Thumbprint)
        };
        string encoded = string.Join('&', query.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
        UriBuilder builder = new UriBuilder(server.AuthorizationEndpoint);
        builder.Query = string.IsNullOrEmpty(builder.Query) ? encoded : builder.Query.TrimStart('?') + "&" + encoded;
        return builder.Uri;
    }

    /// <summary>Signs the person in and returns the code to redeem.</summary>
    /// <param name="redirect">The started loopback listener.</param>
    /// <param name="server">The authorization server and resource.</param>
    /// <param name="clientId">The client id.</param>
    /// <param name="scopes">The scopes asked for.</param>
    /// <param name="key">The key tokens will be bound to.</param>
    /// <param name="timeout">How long to wait for the browser.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The code, the verifier and the redirect URI.</returns>
    /// <exception cref="OauthClientException">The server sent an error back, the state didn't match, there was no code, or the wait timed out.</exception>
    public async Task<LoopbackSignInResult> SignInAsync(LoopbackRedirect redirect, OauthServerProfile server, string clientId, IEnumerable<string> scopes, DpopProofSigner key, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(redirect);
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        PkceChallenge pkce = PkceChallenge.Create();
        string state = PkceChallenge.NewState();
        Uri authorize = AuthorizationUri(server, clientId, redirect.Uri, scopes, pkce, state, key);

        using (CancellationTokenSource waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            waiting.CancelAfter(timeout);
            Task<IReadOnlyDictionary<string, string>> callback = redirect.WaitAsync(waiting.Token);
            ShowAuthorizationUri?.Invoke(authorize);
            try
            {
                _browser.Open(authorize);
            }
            catch (Exception ex) when (ShowAuthorizationUri is not null && ex is not OperationCanceledException)
            {
                // The address was shown; the person can open it themselves while the listener waits.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                waiting.Cancel();
                throw new OauthClientException($"Couldn't open a browser ({ServerText.Printable(ex.Message)}). Open this address yourself: {ServerText.Printable(authorize.AbsoluteUri)}", ex);
            }

            IReadOnlyDictionary<string, string> query;
            try
            {
                query = await callback.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new OauthClientException($"The browser didn't come back within {(timeout.TotalSeconds < 60 ? $"{timeout.TotalSeconds:0.#} seconds" : $"{timeout.TotalMinutes:0.#} minutes")}. If the sign-in page showed an error, that's why. Run the sign-in again.");
            }

            if (!query.TryGetValue("state", out string? returned)
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(returned), Encoding.ASCII.GetBytes(state)))
            {
                throw new OauthClientException("The sign-in came back with a different state, so it was refused. Run the sign-in again.");
            }

            // RFC 9207: the issuer named on the way back must be the one discovered, which stops a mix-up where another
            // server's code is sent here.  Checked before acting on anything else the callback says.
            if (query.TryGetValue("iss", out string? iss))
            {
                if (!string.Equals(iss, server.Server.Issuer, StringComparison.Ordinal))
                {
                    throw new OauthClientException($"The sign-in came back from issuer {ServerText.Printable(iss)}, not {ServerText.Printable(server.Server.Issuer)}, so it was refused.");
                }
            }
            else if (server.Server.AuthorizationResponseIssParameterSupported)
            {
                throw new OauthClientException($"The sign-in came back without naming its issuer, which {ServerText.Printable(server.Server.Issuer)} says it always does, so it was refused.");
            }

            if (query.TryGetValue("error", out string? error))
            {
                string description = query.TryGetValue("error_description", out string? text) ? ServerText.Printable(text).TrimEnd('.') : "no reason given";
                throw new OauthClientException($"The sign-in was refused ({ServerText.Printable(error)}): {description}.", null, ServerText.Printable(error));
            }

            if (!query.TryGetValue("code", out string? code) || string.IsNullOrEmpty(code))
            {
                throw new OauthClientException("The sign-in came back without a code.");
            }

            return new LoopbackSignInResult(code, pkce.Verifier, redirect.Uri);
        }
    }
}
