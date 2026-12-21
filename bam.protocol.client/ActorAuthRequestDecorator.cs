using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Bam.Encryption;
using Bam.Protocol.Server;

namespace Bam.Protocol.Client;

/// <summary>
/// Makes a <see cref="BamClient"/> request acceptable to a host protected by actor authentication
/// (<c>spec/actor-auth.md</c>): it sends the server token as <c>Authorization: Bearer</c> and a request proof
/// signed with the actor's ECC key. It gets the server token from the host's token endpoint with a short
/// client-signed token, keeps it until shortly before it expires, and gets a new one after a <c>401</c>.
/// <para>
/// It is for a host that issues server tokens. A host in client-signed-only mode has no token endpoint.
/// </para>
/// <para>
/// It sends its credentials only to the origin (scheme, host and port) it was built for, and refuses a
/// request to any other, so a token for one host never reaches another or goes out over plain HTTP when
/// the host was given as HTTPS. It is not for a client with a <see cref="BamClient.SessionState"/>: it
/// replaces the session's <c>Authorization</c> and body signature headers, and actor authentication does not
/// cover the native session.
/// </para>
/// </summary>
public sealed class ActorAuthRequestDecorator : IBamClientRequestDecorator, IDisposable
{
    private static readonly TimeSpan MaxClientTokenLifetime = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

    private readonly IPrivateKeyProvider _eccKey;
    private readonly string _handle;
    private readonly Uri _host;
    private readonly string? _proofAudience;
    private readonly Uri _tokenEndpoint;
    private readonly ActorAuthRequestDecoratorOptions _options;
    private readonly HttpClient _tokenClient;
    private readonly bool _ownsTokenClient;
    private readonly SemaphoreSlim _tokenGate = new SemaphoreSlim(1, 1);
    private ServerToken? _token;

    /// <summary>Creates the decorator for one actor and one host.</summary>
    /// <param name="eccKey">The actor's ECC private key, the one whose public half the host has registered.</param>
    /// <param name="handle">The actor's key-set handle.</param>
    /// <param name="host">
    /// The host's base address; the token endpoint is resolved against it. Every decorated request must go to
    /// this origin (scheme, host and port).
    /// </param>
    /// <param name="options">The settings; null takes the defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The client-token lifetime is not between zero and five minutes, the renewal margin is negative, or the proof
    /// version is not 1 or 2.
    /// </exception>
    /// <exception cref="ArgumentException">The proof version is 2 and the audience is not an origin.</exception>
    public ActorAuthRequestDecorator(IPrivateKeyProvider eccKey, string handle, Uri host, ActorAuthRequestDecoratorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(eccKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        ArgumentNullException.ThrowIfNull(host);
        if (!host.IsAbsoluteUri)
        {
            throw new ArgumentException("The host address must be absolute.", nameof(host));
        }

        _eccKey = eccKey;
        _handle = handle;
        _host = host;
        _options = options ?? new ActorAuthRequestDecoratorOptions();
        if (_options.ClientTokenLifetime <= TimeSpan.Zero || _options.ClientTokenLifetime > MaxClientTokenLifetime)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                _options.ClientTokenLifetime,
                "The client-token lifetime must be more than zero and at most five minutes; hosts refuse a longer one by default.");
        }

        if (_options.RenewBefore < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), _options.RenewBefore, "The renewal margin cannot be negative.");
        }

        if (!CanonicalRequest.KnownVersions.Contains(_options.ProofVersion))
        {
            throw new ArgumentOutOfRangeException(nameof(options), _options.ProofVersion, "The proof version must be 1 or 2.");
        }

        if (_options.ProofVersion == 2)
        {
            string audience = _options.ProofAudience ?? DefaultAudience(host);
            if (!CanonicalRequest.TryCanonicalOrigin(audience, out _proofAudience))
            {
                throw new ArgumentException("A version 2 proof needs an audience that is an origin (for example https://www.bamapps.net); set ProofAudience to the host's configured RequestProofAudience (or the RequestProofAudiences entry this client calls it by).", nameof(options));
            }
        }

        _tokenEndpoint = new Uri(host, _options.TokenPath);
        if (Uri.Compare(_tokenEndpoint, _host, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0)
        {
            // An absolute or scheme-relative TokenPath would send the signed client token to another origin.
            throw new ArgumentException(
                $"The token path resolves to '{Origin(_tokenEndpoint)}', not this host's origin '{Origin(_host)}'. Give a path on the host.",
                nameof(options));
        }

        _ownsTokenClient = _options.TokenClient is null;
        // The client this class makes does not follow redirects: a 307 or 308 would resend the signed client token
        // to whatever origin the Location header names (bam.protocol#132).
        _tokenClient = _options.TokenClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
    }

    /// <summary>
    /// The origin of the host address, written as a version 2 audience must be: an internationalised host in its
    /// <c>xn--</c> form (<see cref="Uri.GetLeftPart"/> would keep it in Unicode), an IPv6 address in brackets, and no
    /// user information or default port.
    /// </summary>
    private static string DefaultAudience(Uri host)
    {
        string name = host.HostNameType == UriHostNameType.IPv6 ? host.Host : host.IdnHost;
        return host.IsDefaultPort
            ? host.Scheme + "://" + name
            : host.Scheme + "://" + name + ":" + host.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public async Task DecorateAsync(HttpRequestMessage request, byte[] body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(body);
        if (request.RequestUri is null)
        {
            throw new ArgumentException("The request has no URI to sign.", nameof(request));
        }

        // Checked before a token is fetched, so nothing is sent to the wrong origin, not even a token request.
        if (!request.RequestUri.IsAbsoluteUri
            || Uri.Compare(request.RequestUri, _host, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0)
        {
            throw new InvalidOperationException(
                $"The request goes to '{Origin(request.RequestUri)}' but this decorator was built for '{Origin(_host)}'. Point the client and the decorator at the same origin.");
        }

        ServerToken token = await GetTokenAsync(cancellationToken).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        RequestProofSigner
            .Sign(_eccKey, request.Method.Method, request.RequestUri, body, _options.Clock.GetUtcNow(), _options.ProofAlgorithm, _options.ProofVersion, _proofAudience)
            .ApplyTo(request);
    }

    /// <summary>
    /// After a <c>401</c>, forgets the server token the request carried, so the resend gets a new one. A host
    /// refuses a token at once after a key rotation or a revocation, and does not say why, so every
    /// <c>401</c> is treated this way.
    /// </summary>
    /// <param name="sent">The request that was sent.</param>
    /// <param name="response">The answer.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>True when the answer was a <c>401</c>.</returns>
    public async Task<bool> ShouldResendAsync(HttpRequestMessage sent, HttpResponseMessage response, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sent);
        ArgumentNullException.ThrowIfNull(response);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return false;
        }

        string? carried = sent.Headers.Authorization?.Parameter;
        await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another request may already have replaced the refused token; keep the newer one.
            if (_token is not null && string.Equals(_token.Value, carried, StringComparison.Ordinal))
            {
                _token = null;
            }
        }
        finally
        {
            _tokenGate.Release();
        }

        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _tokenGate.Dispose();
        if (_ownsTokenClient)
        {
            _tokenClient.Dispose();
        }
    }

    private async Task<ServerToken> GetTokenAsync(CancellationToken cancellationToken)
    {
        await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DateTimeOffset now = _options.Clock.GetUtcNow();
            if (_token is not null && now < _token.ExpiresUtc - _options.RenewBefore)
            {
                return _token;
            }

            _token = await RequestTokenAsync(now, cancellationToken).ConfigureAwait(false);
            return _token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private async Task<ServerToken> RequestTokenAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        BamJwtToken clientToken = new BamJwtToken(Guid.NewGuid().ToString("N"), _handle, _options.ClientTokenIssuer, _options.ClientTokenLifetime)
        {
            IssuedAt = now,
            Expiry = now + _options.ClientTokenLifetime,
            Audience = _options.Audience,
        };
        string requestJson = JsonSerializer.Serialize(new TokenRequest(clientToken.Encode(_eccKey.GetPrivateKey())));
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, _tokenEndpoint)
        {
            Content = new StringContent(requestJson, Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage response = await _tokenClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (status >= 300 && status < 400)
        {
            // Following it would send the signed client token somewhere other than the configured host.
            string target = response.Headers.Location is null
                ? "no location"
                : response.Headers.Location.IsAbsoluteUri ? $"'{Origin(response.Headers.Location)}'" : "a path on the host";
            throw new ActorAuthException(
                $"The host's token endpoint answered with a redirect ({status}) to {target}. The client token is not sent on; configure the host address the token endpoint answers on.",
                status);
        }

        if (!response.IsSuccessStatusCode)
        {
            // The host does not say which of its checks failed, and the body may not be JSON.
            throw new ActorAuthException(
                $"The host refused to issue a token for '{_handle}' ({(int)response.StatusCode}). Check the handle is registered with this key, the audience, and the clock.",
                (int)response.StatusCode);
        }

        string answerJson = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        TokenAnswer? answer;
        try
        {
            answer = JsonSerializer.Deserialize<TokenAnswer>(answerJson, JsonOptions);
        }
        catch (JsonException malformed)
        {
            throw new ActorAuthException("The host's token answer was not the expected JSON.", (int)response.StatusCode, malformed);
        }

        if (answer is null || string.IsNullOrWhiteSpace(answer.Token))
        {
            throw new ActorAuthException("The host's token answer carried no token.", (int)response.StatusCode);
        }

        if (answer.ExpiresUtc is null || answer.ExpiresUtc.Value == default)
        {
            // Without an expiry the token can't be renewed on time; a host whose JSON settings rename
            // expiresUtc answers this way.
            throw new ActorAuthException("The host's token answer carried no expiresUtc.", (int)response.StatusCode);
        }

        if (answer.ExpiresUtc.Value <= now)
        {
            // An already-expired token is useless, and keeping one would ask again on every call; a host whose clock
            // is far behind answers this way.
            throw new ActorAuthException(
                $"The host's token answer expired at {answer.ExpiresUtc.Value:O}, at or before the request time {now:O}. Check the host's clock.",
                (int)response.StatusCode);
        }

        return new ServerToken(answer.Token, answer.ExpiresUtc.Value);
    }

    private static string Origin(Uri uri)
    {
        // Scheme, host and port only: GetLeftPart(Authority) would keep any user:password@ a Location header carried.
        return uri.IsAbsoluteUri ? uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) : uri.ToString();
    }

    private sealed record ServerToken(string Value, DateTimeOffset ExpiresUtc);

    private sealed record TokenRequest(string ClientToken);

    private sealed record TokenAnswer(string? Token, DateTimeOffset? ExpiresUtc);
}
