using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bam.Protocol.AspNetCore;

namespace Bam.Protocol.Client.Enrollment;

/// <summary>
/// Enrolls an actor with a host (bam.protocol#117): registers its key set at <c>/actor/register</c>, then proves it
/// holds the RSA key at <c>/actor/challenge</c> and <c>/actor/confirm</c> (spec/actor-auth.md). Once the host admits
/// the handle, <see cref="ActorAuthRequestDecorator"/> gets and renews its server tokens; this client doesn't.
/// </summary>
/// <remarks>
/// <para>
/// It talks only to the host it was built for, and it refuses a redirect instead of following it. Its own
/// <see cref="HttpClient"/> doesn't follow redirects. With a supplied one, a <c>3xx</c> answer is refused, and so is an
/// answer that came from anywhere other than the address the step was sent to, which is what a client that follows
/// redirects returns.
/// </para>
/// <para>
/// Each step must finish, body included, within the <see cref="HttpClient"/>'s <see cref="HttpClient.Timeout"/>; one that
/// doesn't throws <see cref="TimeoutException"/>. Bodies are read only up to 64 KiB.
/// </para>
/// </remarks>
public sealed class ActorEnrollmentClient : IDisposable
{
    private static readonly JsonSerializerOptions ReadOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

    // An enrollment answer or refusal is a few hundred bytes; nothing past this is read, whatever the client.
    private const int MaxResponseBodyBytes = 64 * 1024;

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Uri _registerEndpoint;
    private readonly Uri _challengeEndpoint;
    private readonly Uri _confirmEndpoint;

    /// <summary>Creates the client for one host.</summary>
    /// <param name="host">The host's address. The enrollment endpoints are found from it with <paramref name="options"/>.</param>
    /// <param name="httpClient">The client to send with; null makes one that doesn't follow redirects.</param>
    /// <param name="options">Settings; null uses the defaults (endpoints at <c>/actor/*</c> on the host's origin).</param>
    /// <exception cref="ArgumentException">
    /// The address isn't an absolute http or https address, carries a user name or password, or the enrollment path
    /// resolves to another origin.
    /// </exception>
    public ActorEnrollmentClient(Uri host, HttpClient? httpClient = null, ActorEnrollmentClientOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.IsAbsoluteUri || (host.Scheme != Uri.UriSchemeHttps && host.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("The host address must be an absolute http or https address.", nameof(host));
        }

        if (!string.IsNullOrEmpty(host.UserInfo))
        {
            throw new ArgumentException("The host address must not carry a user name or password.", nameof(host));
        }

        Host = new Uri(host.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped));
        string enrollmentPath = (options ?? new ActorEnrollmentClientOptions()).EnrollmentPath;
        if (string.IsNullOrWhiteSpace(enrollmentPath))
        {
            throw new ArgumentException("The enrollment path must not be empty.", nameof(options));
        }

        Uri enrollmentBase = new Uri(Host, enrollmentPath.EndsWith('/') ? enrollmentPath : enrollmentPath + "/");
        if (Uri.Compare(enrollmentBase, Host, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0
            || !string.IsNullOrEmpty(enrollmentBase.UserInfo))
        {
            // An absolute or scheme-relative path would send the actor's keys and signature to another origin.
            throw new ArgumentException("The enrollment path must resolve to a path on the host's own origin.", nameof(options));
        }

        _registerEndpoint = new Uri(enrollmentBase, "register");
        _challengeEndpoint = new Uri(enrollmentBase, "challenge");
        _confirmEndpoint = new Uri(enrollmentBase, "confirm");
        _ownsHttp = httpClient == null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
    }

    /// <summary>Gets the host's origin.</summary>
    public Uri Host { get; }

    /// <summary>Gets the address of <c>register</c>; <c>challenge</c> and <c>confirm</c> are beside it.</summary>
    public Uri RegisterEndpoint => _registerEndpoint;

    /// <summary>Registers the keys' public halves under the handle, then confirms the handle with the RSA key.</summary>
    /// <param name="handle">The handle to register.</param>
    /// <param name="keys">The actor's keys.</param>
    /// <param name="cancellationToken">Cancels the calls.</param>
    /// <returns>The handle the host registered, which is always <paramref name="handle"/>.</returns>
    /// <exception cref="ActorEnrollmentException">A step was refused.</exception>
    public async Task<string> EnrollAsync(string handle, ActorKeys keys, CancellationToken cancellationToken = default)
    {
        string registered = await RegisterAsync(handle, keys, cancellationToken).ConfigureAwait(false);
        await ConfirmAsync(registered, keys, cancellationToken).ConfigureAwait(false);
        return registered;
    }

    /// <summary>Registers the keys' public halves under the handle (<c>POST /actor/register</c>).</summary>
    /// <param name="handle">The handle to register.</param>
    /// <param name="keys">The actor's keys.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The handle the host registered, which is always <paramref name="handle"/>.</returns>
    /// <exception cref="ActorEnrollmentException">
    /// The host answered with another handle (status 0), or refused: a <c>400</c> for any refusal (it doesn't say which), or a <c>429</c> with
    /// <see cref="ActorEnrollmentException.RetryAfter"/> when its key store is full.
    /// </exception>
    public async Task<string> RegisterAsync(string handle, ActorKeys keys, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        ArgumentNullException.ThrowIfNull(keys);
        ActorRegistrationRequest request = new ActorRegistrationRequest
        {
            KeySetHandle = handle,
            PublicRsaKeyPem = keys.PublicRsaKeyPem,
            PublicEccKeyPem = keys.PublicEccKeyPem,
        };
        ActorRegistrationResponse response = await PostAsync<ActorRegistrationRequest, ActorRegistrationResponse>(
            ActorEnrollmentStep.Register, _registerEndpoint, request, cancellationToken).ConfigureAwait(false);
        // Keys are saved under the handle that was asked for, so an answer naming another handle (which the reference
        // host never sends) would have the client confirm, and save keys for, a handle the host chose.
        if (!string.Equals(response.KeySetHandle, handle, StringComparison.Ordinal))
        {
            throw new ActorEnrollmentException(ActorEnrollmentStep.Register, 0, Array.Empty<string>());
        }

        return response.KeySetHandle;
    }

    /// <summary>
    /// Proves the handle holds the RSA key: asks for a challenge (<c>POST /actor/challenge</c>), signs it and sends the
    /// signature (<c>POST /actor/confirm</c>).
    /// </summary>
    /// <param name="handle">The registered handle.</param>
    /// <param name="keys">The keys registered under it.</param>
    /// <param name="cancellationToken">Cancels the calls.</param>
    /// <exception cref="ActorEnrollmentException">A step was refused, or the host said the handle wasn't confirmed.</exception>
    public async Task ConfirmAsync(string handle, ActorKeys keys, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        ArgumentNullException.ThrowIfNull(keys);
        ActorChallengeResponse challenge = await PostAsync<ActorChallengeRequest, ActorChallengeResponse>(
            ActorEnrollmentStep.Challenge, _challengeEndpoint, new ActorChallengeRequest { PersonHandle = handle }, cancellationToken).ConfigureAwait(false);

        string signature;
        try
        {
            signature = keys.SignChallenge(challenge.ChallengeBase64);
        }
        catch (FormatException)
        {
            throw new ActorEnrollmentException(ActorEnrollmentStep.Challenge, 0, Array.Empty<string>());
        }

        ActorConfirmResponse confirmed = await PostAsync<ActorConfirmRequest, ActorConfirmResponse>(
            ActorEnrollmentStep.Confirm, _confirmEndpoint, new ActorConfirmRequest { PersonHandle = handle, SignatureBase64 = signature }, cancellationToken).ConfigureAwait(false);
        if (!confirmed.Confirmed)
        {
            throw new ActorEnrollmentException(ActorEnrollmentStep.Confirm, 0, Array.Empty<string>());
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(ActorEnrollmentStep stepName, Uri endpoint, TRequest body, CancellationToken cancellationToken)
        where TResponse : class
    {
        // HttpClient.Timeout covers a headers-only send only up to the headers, so the whole step, body included, gets
        // its own deadline at that timeout: a host that stalls mid-body can't hold the call open.
        using CancellationTokenSource step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_http.Timeout != Timeout.InfiniteTimeSpan)
        {
            step.CancelAfter(_http.Timeout);
        }

        try
        {
            return await PostWithinAsync<TRequest, TResponse>(stepName, endpoint, body, step.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The host didn't finish answering {stepName} within {_http.Timeout}.");
        }
    }

    private async Task<TResponse> PostWithinAsync<TRequest, TResponse>(ActorEnrollmentStep step, Uri endpoint, TRequest body, CancellationToken cancellationToken)
        where TResponse : class
    {
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(body) };
        // Headers only, so the body is read through the bounded reader below rather than buffered whole by HttpClient.
        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        Uri? answeredFrom = response.RequestMessage?.RequestUri;
        if (answeredFrom == null || Uri.Compare(answeredFrom, endpoint, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped, StringComparison.Ordinal) != 0)
        {
            // A supplied client followed a redirect: the answer (and, for a 307 or 308, the body) went elsewhere.
            throw new ActorEnrollmentException(step, status, Array.Empty<string>());
        }

        if (response.StatusCode != HttpStatusCode.OK)
        {
            IReadOnlyList<string> messages = MessagesOf(await ReadBoundedAsync(response, cancellationToken).ConfigureAwait(false));
            throw new ActorEnrollmentException(step, status, messages, RetryAfterOf(response));
        }

        byte[]? content = await ReadBoundedAsync(response, cancellationToken).ConfigureAwait(false);
        if (content == null || content.Length == 0)
        {
            throw new ActorEnrollmentException(step, 0, Array.Empty<string>());
        }

        try
        {
            TResponse? answer = JsonSerializer.Deserialize<TResponse>(content, ReadOptions);
            return answer ?? throw new ActorEnrollmentException(step, 0, Array.Empty<string>());
        }
        catch (JsonException)
        {
            throw new ActorEnrollmentException(step, 0, Array.Empty<string>());
        }
    }

    // Reads the body, or returns null when it's longer than MaxResponseBodyBytes (by its Content-Length, or by what
    // arrives when it has none). The response was read headers-only, so nothing past the cap is buffered.
    private static async Task<byte[]?> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > MaxResponseBodyBytes)
        {
            return null;
        }

        byte[] buffer = new byte[MaxResponseBodyBytes + 1];
        int read = 0;
        using (Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false)) > 0)
            {
                read += n;
            }
        }

        return read > MaxResponseBodyBytes ? null : buffer.AsSpan(0, read).ToArray();
    }

    // The spec says a refusal's body may not be JSON (a 400, 401 or 415 before the handler), so only a body that parses
    // as a refusal body gives messages.
    private static IReadOnlyList<string> MessagesOf(byte[]? content)
    {
        if (content == null || content.Length == 0)
        {
            return Array.Empty<string>();
        }

        try
        {
            ActorAuthFailure? failure = JsonSerializer.Deserialize<ActorAuthFailure>(content, ReadOptions);
            return failure?.Messages ?? (IReadOnlyList<string>)Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is TimeSpan delta)
        {
            return delta;
        }

        if (response.Headers.RetryAfter?.Date is DateTimeOffset date)
        {
            TimeSpan wait = date - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        return null;
    }
}
