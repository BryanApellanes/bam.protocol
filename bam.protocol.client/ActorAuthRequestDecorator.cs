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
/// </summary>
public sealed class ActorAuthRequestDecorator : IBamClientRequestDecorator, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

    private readonly IPrivateKeyProvider _eccKey;
    private readonly string _handle;
    private readonly Uri _tokenEndpoint;
    private readonly ActorAuthRequestDecoratorOptions _options;
    private readonly HttpClient _tokenClient;
    private readonly bool _ownsTokenClient;
    private readonly SemaphoreSlim _tokenGate = new SemaphoreSlim(1, 1);
    private ServerToken? _token;

    /// <summary>Creates the decorator for one actor and one host.</summary>
    /// <param name="eccKey">The actor's ECC private key, the one whose public half the host has registered.</param>
    /// <param name="handle">The actor's key-set handle.</param>
    /// <param name="host">The host's base address; the token endpoint is resolved against it.</param>
    /// <param name="options">The settings; null takes the defaults.</param>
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
        _options = options ?? new ActorAuthRequestDecoratorOptions();
        _tokenEndpoint = new Uri(host, _options.TokenPath);
        _ownsTokenClient = _options.TokenClient is null;
        _tokenClient = _options.TokenClient ?? new HttpClient();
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

        ServerToken token = await GetTokenAsync(cancellationToken).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        RequestProofSigner
            .Sign(_eccKey, request.Method.Method, request.RequestUri, body, _options.Clock.GetUtcNow(), _options.ProofAlgorithm)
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

        return new ServerToken(answer.Token, answer.ExpiresUtc);
    }

    private sealed record ServerToken(string Value, DateTimeOffset ExpiresUtc);

    private sealed record TokenRequest(string ClientToken);

    private sealed record TokenAnswer(string? Token, DateTimeOffset ExpiresUtc);
}
