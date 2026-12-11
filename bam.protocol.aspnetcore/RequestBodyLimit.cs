using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Bam.Protocol.AspNetCore;

/// <summary>
/// Bounds one request's body at an exact cap the way <see cref="ActorAuthenticationMiddleware"/> bounds every body at
/// <see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/>, for a host that caps request bodies per path
/// (bam.protocol#216).
/// </summary>
/// <example>
/// After <c>UseRouting</c> and before <c>UseActorAuthentication</c>:
/// <code>
/// app.UseRouting();
/// app.Use((context, next) => context.Request.Path.StartsWithSegments("/actor/echo")
///     ? RequestBodyLimit.BoundAsync(context, 16 * 1024, next)
///     : next(context));
/// app.UseActorAuthentication();
/// </code>
/// </example>
public static class RequestBodyLimit
{
    /// <summary>
    /// Runs <paramref name="next"/> with the request body bounded at exactly <paramref name="maxBodyBytes"/>:
    /// <list type="bullet">
    /// <item>A declared <c>Content-Length</c> over the cap is answered 413 with
    /// <see cref="ActorAuthenticationMiddleware.BodyTooLargeMessage"/>, and <paramref name="next"/> doesn't run.</item>
    /// <item>The server's own per-request limit is lowered to
    /// <see cref="ActorAuthenticationMiddleware.ServerLimitFor"/> when it can still change and is unset or higher, so a
    /// chunked body up to the cap fits its framing (bam.protocol#188). It is never raised: a lower limit chosen earlier
    /// (Kestrel's, or a route's <c>[RequestSizeLimit]</c>) is kept.</item>
    /// <item>The body is wrapped so a read past the cap fails with a 413 <see cref="BadHttpRequestException"/>, and once
    /// <paramref name="next"/> returns, a body found over the cap is answered 413 if nothing has been written, even when
    /// minimal-API binding caught that exception and answered 400.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// Put it after <c>UseRouting</c>, which applies a route's <c>[RequestSizeLimit]</c>, so that limit is in place first and
    /// only ever lowered here; placed before it, a route's limit would overwrite this one (the body is still bounded at
    /// the cap either way). Put it before <see cref="ActorAuthenticationMiddleware"/>: that middleware keeps the lower limit set here and
    /// wraps the body again at its own cap, so the smaller of the two caps wins. A cap above
    /// <see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/> still ends at the middleware's cap.
    /// </remarks>
    /// <param name="context">The request context.</param>
    /// <param name="maxBodyBytes">The most body bytes the request may carry: positive and at most
    /// <see cref="ActorAuthenticationOptions.MaximumRequestBodyBytesLimit"/>.</param>
    /// <param name="next">The rest of the pipeline.</param>
    /// <returns>A task that completes when the request has been answered.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxBodyBytes"/> is out of range. Thrown at the call,
    /// not as a faulted task, on the first request to reach it: check a configured cap at start-up.</exception>
    public static Task BoundAsync(HttpContext context, long maxBodyBytes, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (maxBodyBytes <= 0 || maxBodyBytes > ActorAuthenticationOptions.MaximumRequestBodyBytesLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBodyBytes), maxBodyBytes,
                $"The body cap must be positive and at most {ActorAuthenticationOptions.MaximumRequestBodyBytesLimit} bytes.");
        }

        if (context.Request.ContentLength > maxBodyBytes)
        {
            return RejectTooLargeAsync(context);
        }

        IHttpMaxRequestBodySizeFeature? serverLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        long target = ActorAuthenticationMiddleware.ServerLimitFor(maxBodyBytes, context.Request.ContentLength);
        if (serverLimit is not null && !serverLimit.IsReadOnly && ActorAuthenticationMiddleware.ShouldSetServerLimit(serverLimit.MaxRequestBodySize, serverWideLimit: null, target))
        {
            serverLimit.MaxRequestBodySize = target;
        }

        BoundedRequestBodyStream body = new BoundedRequestBodyStream(context.Request.Body, maxBodyBytes);
        context.Request.Body = body;
        return RunBoundedAsync(context, body, next);
    }

    /// <summary>
    /// Runs <paramref name="next"/>, then answers 413 if <paramref name="body"/> turned out to be over its cap and nothing
    /// has been written yet. The flag on <paramref name="body"/> is what counts: minimal-API body binding catches the 413
    /// exception (it is an <see cref="IOException"/>) and answers 400, so the exception alone can't be relied on. A raw
    /// reader that lets it propagate is caught here too.
    /// </summary>
    internal static async Task RunBoundedAsync(HttpContext context, BoundedRequestBodyStream body, RequestDelegate next)
    {
        try
        {
            await next(context).ConfigureAwait(false);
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

    /// <summary>Answers 413 with <see cref="ActorAuthenticationMiddleware.BodyTooLargeMessage"/>.</summary>
    internal static async Task RejectTooLargeAsync(HttpContext context)
    {
        context.Response.Clear();
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        context.Response.ContentType = "text/plain";
        await context.Response.WriteAsync(ActorAuthenticationMiddleware.BodyTooLargeMessage).ConfigureAwait(false);
    }
}
