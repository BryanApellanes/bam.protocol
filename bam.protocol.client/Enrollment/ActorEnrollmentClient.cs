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
/// It talks only to the host it was built for, and it refuses a redirect instead of following it. Its own
/// <see cref="HttpClient"/> doesn't follow redirects; with a supplied one, a <c>3xx</c> answer is refused all the same.
/// </remarks>
public sealed class ActorEnrollmentClient : IDisposable
{
    private static readonly JsonSerializerOptions ReadOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    /// <summary>Creates the client for one host.</summary>
    /// <param name="host">The host's base address; the enrollment endpoints are at <c>/actor/*</c> on its origin.</param>
    /// <param name="httpClient">The client to send with; null makes one that doesn't follow redirects.</param>
    /// <exception cref="ArgumentException">The address isn't an absolute http or https address.</exception>
    public ActorEnrollmentClient(Uri host, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.IsAbsoluteUri || (host.Scheme != Uri.UriSchemeHttps && host.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("The host address must be an absolute http or https address.", nameof(host));
        }

        Host = new Uri(host.GetLeftPart(UriPartial.Authority));
        _ownsHttp = httpClient == null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
    }

    /// <summary>Gets the host's origin.</summary>
    public Uri Host { get; }

    /// <summary>Registers the keys' public halves under the handle, then confirms the handle with the RSA key.</summary>
    /// <param name="handle">The handle to register.</param>
    /// <param name="keys">The actor's keys.</param>
    /// <param name="cancellationToken">Cancels the calls.</param>
    /// <returns>The handle the host registered.</returns>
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
    /// <returns>The handle the host registered.</returns>
    /// <exception cref="ActorEnrollmentException">
    /// The host refused: a <c>400</c> for any refusal (it doesn't say which), or a <c>429</c> with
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
            ActorEnrollmentStep.Register, "/actor/register", request, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(response.KeySetHandle))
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
            ActorEnrollmentStep.Challenge, "/actor/challenge", new ActorChallengeRequest { PersonHandle = handle }, cancellationToken).ConfigureAwait(false);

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
            ActorEnrollmentStep.Confirm, "/actor/confirm", new ActorConfirmRequest { PersonHandle = handle, SignatureBase64 = signature }, cancellationToken).ConfigureAwait(false);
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

    private async Task<TResponse> PostAsync<TRequest, TResponse>(ActorEnrollmentStep step, string path, TRequest body, CancellationToken cancellationToken)
        where TResponse : class
    {
        using HttpResponseMessage response = await _http.PostAsJsonAsync(new Uri(Host, path), body, cancellationToken).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (response.StatusCode != HttpStatusCode.OK)
        {
            IReadOnlyList<string> messages = await ReadMessagesAsync(response, cancellationToken).ConfigureAwait(false);
            throw new ActorEnrollmentException(step, status, messages, RetryAfterOf(response));
        }

        try
        {
            TResponse? answer = await response.Content.ReadFromJsonAsync<TResponse>(ReadOptions, cancellationToken).ConfigureAwait(false);
            return answer ?? throw new ActorEnrollmentException(step, 0, Array.Empty<string>());
        }
        catch (JsonException)
        {
            throw new ActorEnrollmentException(step, 0, Array.Empty<string>());
        }
    }

    // The spec says a refusal's body may not be JSON (a 400, 401 or 415 before the handler), so only a body that parses
    // as a refusal body gives messages.
    private static async Task<IReadOnlyList<string>> ReadMessagesAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
            {
                return Array.Empty<string>();
            }

            ActorAuthFailure? failure = JsonSerializer.Deserialize<ActorAuthFailure>(text, ReadOptions);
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
