using Bam.Protocol.Profile;
using Bam.Protocol.Server;
using Bam.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bam.Protocol.AspNetCore;

/// <summary>
/// Gates every request: endpoints marked <see cref="AnonymousAccessAttribute"/> pass through carrying
/// the anonymous sentinel; every other endpoint requires a bearer token that
/// <see cref="IActorTokenVerifier"/> accepts, otherwise the request ends with 401 and the fixed body
/// <see cref="FailureMessage"/>. The verifier's reason is logged, never returned, so a caller cannot tell
/// an unknown handle from a bad signature. On success the actor and its registered ECC key PEM are
/// recorded on the context (<see cref="ActorHttpContext"/>) for the endpoint filters. Request-body
/// buffering is enabled so <see cref="RequestProofEndpointFilter"/> can re-read the raw body after model
/// binding. After verification the actor must be admitted (<see cref="IActorAdmission"/>, given the
/// fingerprint of the key it presented); an unadmitted actor gets the same 401. Access-level checks and the
/// body signature apply to endpoints mapped with <c>RequireActorAccess</c>; any other non-anonymous endpoint
/// (including MVC controllers) gets authentication and admission only. Every request's body is bounded by
/// <see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/>: a larger one ends with 413 and the fixed body
/// <see cref="BodyTooLargeMessage"/>, before buffering or the proof's digest reads past the limit (bam.protocol#126).
/// </summary>
public sealed class ActorAuthenticationMiddleware
{
    private const string BearerScheme = "Bearer ";

    /// <summary>The body of every authentication failure, whatever the reason.</summary>
    public const string FailureMessage = "Authentication failed.";

    /// <summary>The body of a 413 for a request body over <see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/>.</summary>
    public const string BodyTooLargeMessage = "Request body too large.";

    private readonly RequestDelegate _next;
    private readonly long _maxRequestBodyBytes;

    /// <summary>Creates the middleware with the default body limit of <see cref="ActorAuthenticationOptions"/>.</summary>
    /// <param name="next">The next delegate in the pipeline.</param>
    public ActorAuthenticationMiddleware(RequestDelegate next) : this(next, new ActorAuthenticationOptions())
    {
    }

    /// <summary>Creates the middleware.</summary>
    /// <param name="next">The next delegate in the pipeline.</param>
    /// <param name="options">The options; <see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/> bounds every request body.</param>
    /// <exception cref="InvalidOperationException"><see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/> is out of range.</exception>
    public ActorAuthenticationMiddleware(RequestDelegate next, ActorAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(options);
        string? problem = options.MaxRequestBodyBytesProblem();
        if (problem is not null)
        {
            throw new InvalidOperationException(problem);
        }
        _next = next;
        _maxRequestBodyBytes = options.MaxRequestBodyBytes;
    }

    /// <summary>
    /// Authenticates the request, then continues the pipeline or ends it with 401.
    /// </summary>
    /// <param name="context">The request context.</param>
    /// <param name="verifier">The token verifier bound for the host's mode.</param>
    /// <param name="anonymousActors">Supplies the anonymous sentinel.</param>
    /// <param name="admission">Decides whether an authenticated actor, with the key it presented, is admitted.</param>
    /// <returns>A task that completes when the pipeline has run.</returns>
    public async Task InvokeAsync(HttpContext context, IActorTokenVerifier verifier, IAnonymousActorProvider anonymousActors, IActorAdmission admission)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentNullException.ThrowIfNull(anonymousActors);
        ArgumentNullException.ThrowIfNull(admission);

        if (context.Request.ContentLength > _maxRequestBodyBytes)
        {
            await RejectTooLargeAsync(context).ConfigureAwait(false);
            return;
        }
        BoundBody(context);

        AnonymousAccessAttribute? anonymous = context.GetEndpoint()?.Metadata.GetMetadata<AnonymousAccessAttribute>();
        if (anonymous is not null && anonymous.AllowAnonymous)
        {
            context.SetActor(anonymousActors.GetAnonymousActor(), null);
            await NextAsync(context).ConfigureAwait(false);
            return;
        }

        // Only a gated request is buffered, for RequestProofEndpointFilter to re-read; the buffer is bounded too.
        context.Request.EnableBuffering(bufferThreshold: 30 * 1024, bufferLimit: _maxRequestBodyBytes);

        string? authorization = context.Request.Headers[Headers.Authorization].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(authorization))
        {
            await RejectAsync(context, "Authorization header missing.").ConfigureAwait(false);
            return;
        }

        if (!authorization.StartsWith(BearerScheme, StringComparison.OrdinalIgnoreCase))
        {
            await RejectAsync(context, "Authorization header must use the Bearer scheme.").ConfigureAwait(false);
            return;
        }

        ActorTokenVerification verification = verifier.Verify(authorization.Substring(BearerScheme.Length).Trim());
        if (!verification.Success || verification.Actor is null)
        {
            await RejectAsync(context, string.Join(" ", verification.Messages)).ConfigureAwait(false);
            return;
        }

        // Enrollment is self-service, so a verified token only proves key possession. Admission decides whether
        // the actor gets in at all, on every non-anonymous endpoint, whether or not it carries RequireActorAccess.
        if (!admission.IsAdmitted(verification.Actor, PublicKeyFingerprint.Of(verification.EccPublicKeyPem)))
        {
            await RejectAsync(context, $"Actor '{verification.Actor.Handle}' is not admitted.").ConfigureAwait(false);
            return;
        }

        context.SetActor(verification.Actor, verification.EccPublicKeyPem);
        await NextAsync(context).ConfigureAwait(false);
    }

    /// <summary>
    /// Lowers the server's own body limit to this one when it is higher and can still change, and wraps the body so a
    /// read past the limit fails with 413 whether or not the server enforces one (a test host, or a limit already
    /// fixed).
    /// </summary>
    private void BoundBody(HttpContext context)
    {
        IHttpMaxRequestBodySizeFeature? serverLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (serverLimit is not null && !serverLimit.IsReadOnly && (serverLimit.MaxRequestBodySize is null || serverLimit.MaxRequestBodySize > _maxRequestBodyBytes))
        {
            serverLimit.MaxRequestBodySize = _maxRequestBodyBytes;
        }
        context.Request.Body = new BoundedRequestBodyStream(context.Request.Body, _maxRequestBodyBytes);
    }

    /// <summary>
    /// Runs the rest of the pipeline, turning a body read past the limit into 413 when nothing has been written yet.
    /// </summary>
    private async Task NextAsync(HttpContext context)
    {
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsBodyTooLarge(ex) && !context.Response.HasStarted)
        {
            await RejectTooLargeAsync(context).ConfigureAwait(false);
        }
    }

    // A body over the limit surfaces as the server's or the bounded stream's 413 BadHttpRequestException, or, read
    // through the request buffer, as the IOException EnableBuffering's bufferLimit throws.
    private static bool IsBodyTooLarge(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is BadHttpRequestException bad && bad.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return true;
            }
            if (current is IOException io && io.Message.Contains("buffer limit", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task RejectTooLargeAsync(HttpContext context)
    {
        context.Response.Clear();
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        context.Response.ContentType = "text/plain";
        await context.Response.WriteAsync(BodyTooLargeMessage).ConfigureAwait(false);
    }

    private static async Task RejectAsync(HttpContext context, string reason)
    {
        ILoggerFactory? loggers = context.RequestServices?.GetService<ILoggerFactory>();
        loggers?.CreateLogger<ActorAuthenticationMiddleware>().LogInformation("Actor authentication failed: {Reason}", reason);
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = "text/plain";
        await context.Response.WriteAsync(FailureMessage).ConfigureAwait(false);
    }
}
