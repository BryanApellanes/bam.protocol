using Bam.Protocol.Data;
using Bam.Protocol.Data.Profile;
using System.Globalization;
using Bam.UserAccounts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Bam.Protocol.AspNetCore;

/// <summary>
/// Self-service enrollment: register a key set (<see cref="IPublicKeySetRegistrar"/>), request a
/// confirmation challenge, and confirm it by signature (<see cref="IAccountConfirmation"/> — the
/// existing device-key confirmation flow). All three are anonymous by necessity. Failure responses are
/// deliberately generic (anti-probing, matching the confirmation flow's own stance); handler logic is
/// exposed for direct testing. Enrolling grants no access by itself: confirmation proves possession of the
/// registered keys, and <see cref="IActorAdmission"/> decides whether the actor holds any access.
/// </summary>
public static class ActorEnrollmentEndpoints
{
    /// <summary>The default route prefix.</summary>
    public const string DefaultPrefix = "/actor";

    /// <summary>The message a registration gets when a bounded key-set store is full (429).</summary>
    public const string CapacityMessage = "Registration is not available right now; try again later.";

    /// <summary>
    /// Maps <c>{prefix}/register</c>, <c>{prefix}/challenge</c>, and <c>{prefix}/confirm</c>.
    /// </summary>
    /// <param name="routes">The host's route builder.</param>
    /// <param name="prefix">The route prefix; defaults to <see cref="DefaultPrefix"/>.</param>
    /// <returns>The route group, for further configuration.</returns>
    public static RouteGroupBuilder MapActorEnrollment(this IEndpointRouteBuilder routes, string prefix = DefaultPrefix)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder group = routes.MapGroup(prefix).WithMetadata(new AnonymousAccessAttribute());
        group.MapPost("/register", (HttpContext http, ActorRegistrationRequest request, IPublicKeySetRegistrar registrar) => Register(request, registrar, http));
        group.MapPost("/challenge", (ActorChallengeRequest request, IAccountConfirmation confirmation) => Challenge(request, confirmation));
        group.MapPost("/confirm", (ActorConfirmRequest request, IAccountConfirmation confirmation) => Confirm(request, confirmation));
        return group;
    }

    /// <summary>Registers a key set for a handle.</summary>
    /// <param name="request">The handle and PEM material.</param>
    /// <param name="registrar">Admits key sets under the store's uniqueness and blocklist policy.</param>
    /// <param name="http">The request; when given, a 429 sets <c>Retry-After</c> on its response, in whole seconds until the
    /// store's earliest key set expires (at least one). Set before the response starts.</param>
    /// <returns>200 with the registered handle; 429 when a bounded store is full; otherwise the same generic 400 for every refusal (a taken handle, invalid key material, a revoked key).</returns>
    public static IResult Register(ActorRegistrationRequest request, IPublicKeySetRegistrar registrar, HttpContext? http = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(registrar);
        try
        {
            PublicKeySetData registered = registrar.Register(new PublicKeySetData
            {
                KeySetHandle = request.KeySetHandle,
                PublicRsaKey = request.PublicRsaKeyPem,
                PublicEccKey = request.PublicEccKeyPem,
            });
            return Results.Ok(new ActorRegistrationResponse { KeySetHandle = registered.KeySetHandle });
        }
        catch (KeySetCapacityExceededException exception)
        {
            // A full store says nothing about the handle or its key, so it gets its own answer: the caller should retry later.
            if (http != null && exception.RetryAfter is TimeSpan retryAfter)
            {
                long seconds = Math.Max(1L, (long)Math.Ceiling(retryAfter.TotalSeconds));
                http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            }
            return Results.Json(new ActorAuthFailure { Messages = [CapacityMessage] }, statusCode: StatusCodes.Status429TooManyRequests);
        }
        catch (Exception exception) when (exception is KeySetRegistrationException || exception is InvalidOperationException || exception is ArgumentException)
        {
            return Results.Json(new ActorAuthFailure { Messages = ["Registration was not accepted."] }, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    /// <summary>Creates a confirmation challenge for a handle.</summary>
    /// <param name="request">The handle.</param>
    /// <param name="confirmation">The confirmation flow.</param>
    /// <returns>200 with the challenge bytes (base64) and expiry.</returns>
    public static IResult Challenge(ActorChallengeRequest request, IAccountConfirmation confirmation)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(confirmation);
        ConfirmationChallenge challenge = confirmation.CreateChallenge(request.PersonHandle);
        return Results.Ok(new ActorChallengeResponse
        {
            ChallengeBase64 = Convert.ToBase64String(challenge.ChallengeBytes),
            ExpiresUtc = challenge.ExpiresUtc,
        });
    }

    /// <summary>Confirms a handle by verifying the signed challenge.</summary>
    /// <param name="request">The handle and the signature over the challenge.</param>
    /// <param name="confirmation">The confirmation flow.</param>
    /// <returns>200 when confirmed, otherwise 401 with a generic reason.</returns>
    public static IResult Confirm(ActorConfirmRequest request, IAccountConfirmation confirmation)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(confirmation);
        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(request.SignatureBase64);
        }
        catch (FormatException)
        {
            return Results.Json(new ActorAuthFailure { Messages = ["Confirmation was not accepted."] }, statusCode: StatusCodes.Status401Unauthorized);
        }

        ConfirmationResult result = confirmation.VerifySignedChallenge(request.PersonHandle, signature);
        if (!result.Confirmed)
        {
            return Results.Json(new ActorAuthFailure { Messages = ["Confirmation was not accepted."] }, statusCode: StatusCodes.Status401Unauthorized);
        }

        return Results.Ok(new ActorConfirmResponse { Confirmed = true });
    }
}
