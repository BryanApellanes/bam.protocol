using Bam.Protocol.Profile;
using Bam.Protocol.Server;
using Bam.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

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
    private readonly long? _serverWideLimit;

    /// <summary>Creates the middleware with the default body limit of <see cref="ActorAuthenticationOptions"/>.</summary>
    /// <param name="next">The next delegate in the pipeline.</param>
    public ActorAuthenticationMiddleware(RequestDelegate next) : this(next, new ActorAuthenticationOptions())
    {
    }

    /// <summary>Creates the middleware.</summary>
    /// <param name="next">The next delegate in the pipeline.</param>
    /// <param name="options">The options; <see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/> bounds every request body.</param>
    /// <remarks>
    /// Without the server's own settings the middleware only ever lowers the server's per-request body limit, never
    /// raises it. <see cref="ActorAuthenticationRegistration.UseActorAuthentication"/> uses the other constructor.
    /// </remarks>
    /// <exception cref="InvalidOperationException"><see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/> is out of range.</exception>
    public ActorAuthenticationMiddleware(RequestDelegate next, ActorAuthenticationOptions options) : this(next, options, serverWideLimit: null)
    {
    }

    /// <summary>Creates the middleware, knowing the server-wide body limit Kestrel starts every request with.</summary>
    /// <param name="next">The next delegate in the pipeline.</param>
    /// <param name="options">The options; <see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/> bounds every request body.</param>
    /// <param name="kestrel">Kestrel's options: <c>Limits.MaxRequestBodySize</c> is the limit each request starts with.</param>
    /// <remarks>
    /// A request whose limit still equals the server-wide one, so nothing earlier in the pipeline set it, has its limit
    /// raised as well as lowered to <see cref="ServerLimitFor"/> (bam.protocol#187). See <see cref="ShouldSetServerLimit"/>.
    /// The value is read once, here; Kestrel's limits don't reload. Only Kestrel is meant: on IIS or HTTP.sys these options
    /// still resolve to Kestrel's default, so a server whose own starting limit differs is never raised, which is safe,
    /// and one left at the shared 30,000,000-byte default is raised as on Kestrel.
    /// </remarks>
    /// <exception cref="InvalidOperationException"><see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/> is out of range.</exception>
    [ActivatorUtilitiesConstructor]
    public ActorAuthenticationMiddleware(RequestDelegate next, ActorAuthenticationOptions options, IOptions<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions> kestrel)
        : this(next, options, ServerWideLimitOf(kestrel))
    {
    }

    private ActorAuthenticationMiddleware(RequestDelegate next, ActorAuthenticationOptions options, long? serverWideLimit)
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
        _serverWideLimit = serverWideLimit;
    }

    private static long? ServerWideLimitOf(IOptions<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions> kestrel)
    {
        ArgumentNullException.ThrowIfNull(kestrel);
        return kestrel.Value.Limits.MaxRequestBodySize;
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
        BoundedRequestBodyStream body = BoundBody(context);

        AnonymousAccessAttribute? anonymous = context.GetEndpoint()?.Metadata.GetMetadata<AnonymousAccessAttribute>();
        if (anonymous is not null && anonymous.AllowAnonymous)
        {
            context.SetActor(anonymousActors.GetAnonymousActor(), null);
            await NextAsync(context, body).ConfigureAwait(false);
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
        await NextAsync(context, body).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets the server's own body limit to <see cref="ServerLimitFor"/> when <see cref="ShouldSetServerLimit"/> says so
    /// and the limit can still change, and wraps the body so a read past the limit fails with 413 whether or not the
    /// server enforces one (a test host, or a limit already fixed). The wrapper is the exact bound on body bytes; the
    /// server's limit is a backstop on wire bytes.
    /// </summary>
    private BoundedRequestBodyStream BoundBody(HttpContext context)
    {
        IHttpMaxRequestBodySizeFeature? serverLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        long target = ServerLimitFor(_maxRequestBodyBytes, context.Request.ContentLength);
        // A route that declares its own limit ([RequestSizeLimit], WithRequestSizeLimit) had it applied by UseRouting,
        // before this middleware: whatever its value, it was set earlier, so it is only ever lowered.
        long? serverWide = context.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>() is null ? _serverWideLimit : null;
        if (serverLimit is not null && !serverLimit.IsReadOnly && ShouldSetServerLimit(serverLimit.MaxRequestBodySize, serverWide, target))
        {
            serverLimit.MaxRequestBodySize = target;
        }
        BoundedRequestBodyStream body = new BoundedRequestBodyStream(context.Request.Body, _maxRequestBodyBytes);
        context.Request.Body = body;
        return body;
    }

    /// <summary>
    /// The least the server's own body limit is lowered to, for a body cap of <paramref name="maxRequestBodyBytes"/>.
    /// With a declared length the server counts body bytes, so the cap itself. With none (chunked) Kestrel counts wire
    /// bytes, chunk sizes, CRLFs and extensions included, so a body just under the cap would trip a limit of exactly the
    /// cap (bam.protocol#188). Then the cap plus the larger of the cap and 64 KiB: room for the framing of any chunking
    /// whose chunks carry 5 or more bytes, while the wrapper still bounds the body itself at exactly the cap.
    /// </summary>
    /// <param name="maxRequestBodyBytes">The configured body cap.</param>
    /// <param name="declaredLength">The request's Content-Length, or null when it declares none.</param>
    /// <returns>The server limit to set.</returns>
    /// <remarks>
    /// A host that pins the per-request limit itself, before this middleware or instead of it, needs the same room for
    /// chunked bodies: a limit of exactly the cap refuses chunked bodies some way under it.
    /// </remarks>
    public static long ServerLimitFor(long maxRequestBodyBytes, long? declaredLength)
    {
        return declaredLength is null ? maxRequestBodyBytes + Math.Max(maxRequestBodyBytes, ChunkedFramingFloor) : maxRequestBodyBytes;
    }

    /// <summary>
    /// Whether the middleware sets a request's server limit to <paramref name="target"/> (bam.protocol#187). It always
    /// lowers a limit that is unset or above the target. It raises one below the target only while that limit still equals
    /// the server-wide one: then nothing earlier in the pipeline chose a limit for this request, and the host's own
    /// <see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/> is the deliberate choice, so a cap above Kestrel's
    /// 30,000,000-byte default, or a server limit set equal to the cap, no longer answers 413 below the cap.
    /// </summary>
    /// <remarks>
    /// A limit set earlier is kept, with one exception. A route's own limit (<see cref="IRequestSizeLimitMetadata"/>,
    /// applied by <c>UseRouting</c>) is always kept: the middleware passes no server-wide limit for such a route. A limit
    /// an earlier middleware set is kept when it differs from the server-wide one. The feature doesn't say who set its
    /// value, though, so a middleware that pins exactly the server-wide value looks untouched and is raised to the target.
    /// The body is still bounded at the cap either way. A middleware that must hold such a limit runs after this one,
    /// or the host lowers <see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/>.
    /// </remarks>
    /// <param name="current">The request's server limit now; null when unlimited.</param>
    /// <param name="serverWideLimit">
    /// The limit every request starts with (Kestrel's <c>Limits.MaxRequestBodySize</c>); null when unknown or unlimited.
    /// An unlimited <paramref name="current"/> is lowered either way, so the two need no telling apart.
    /// </param>
    /// <param name="target">The limit <see cref="ServerLimitFor"/> chose.</param>
    /// <returns>True to set the request's limit to <paramref name="target"/>.</returns>
    public static bool ShouldSetServerLimit(long? current, long? serverWideLimit, long target)
    {
        if (current is null || current > target)
        {
            return true;
        }
        return serverWideLimit is not null && current == serverWideLimit && current < target;
    }

    /// <summary>The least framing room a body with no declared length gets over the cap (<see cref="ServerLimitFor"/>).</summary>
    public const long ChunkedFramingFloor = 64 * 1024;

    /// <summary>
    /// Runs the rest of the pipeline, then answers 413 if the body turned out to be over the limit and nothing has been
    /// written yet. The flag on <paramref name="body"/> is what counts: minimal-API body binding catches the 413
    /// exception (it is an <see cref="IOException"/>) and answers 400, so the exception alone can't be relied on. A
    /// raw reader that lets it propagate is caught here too.
    /// </summary>
    private async Task NextAsync(HttpContext context, BoundedRequestBodyStream body)
    {
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge && !context.Response.HasStarted)
        {
            await RejectTooLargeAsync(context).ConfigureAwait(false);
            return;
        }

        if (body.LimitExceeded && !context.Response.HasStarted)
        {
            await RejectTooLargeAsync(context).ConfigureAwait(false);
        }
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
