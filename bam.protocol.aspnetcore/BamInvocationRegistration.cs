using Bam.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Bam.Protocol.AspNetCore;

/// <summary>
/// Registers and maps the <c>/invoke</c> bridge that runs <see cref="MethodInvocationRequest"/>s behind actor
/// authentication.
/// </summary>
/// <remarks>
/// Host wiring, after <see cref="ActorAuthenticationRegistration.AddActorAuthentication(IServiceCollection, ActorAuthenticationOptions)"/>:
/// <code>
/// builder.Services.AddBamInvocation(webServiceRegistry, new BamInvocationOptions
/// {
///     InvocableTypes = new[] { typeof(LogEventService) }    // the complete allow-list; required
/// });
/// app.UseActorAuthentication();
/// app.MapBamInvocation();                                   // POST /invoke
/// </code>
/// The endpoint is never anonymous: the middleware demands a verified, admitted actor for every request to it, and
/// <see cref="BamInvocationHandler"/> applies the target method's own access and proof rules on top.
/// </remarks>
public static class BamInvocationRegistration
{
    /// <summary>
    /// Registers the bridge's services and names the <see cref="ServiceRegistry"/> whose types may be invoked.
    /// </summary>
    /// <param name="services">The host's service collection.</param>
    /// <param name="dispatchRegistry">The registry holding the invocable types; pass a <c>WebServiceRegistry</c> to enforce <c>[WebService]</c>.</param>
    /// <param name="options">Endpoint options; <see cref="BamInvocationOptions.InvocableTypes"/> must be set.</param>
    /// <returns>The service collection, for chaining.</returns>
    /// <remarks>
    /// Also registers an <see cref="AmbientActorContext"/> as <see cref="IActorContext"/> in
    /// <paramref name="dispatchRegistry"/> unless the host already registered one, so invoked services can take the
    /// verified caller by constructor. The allow-list of invocable types is exactly
    /// <see cref="BamInvocationOptions.InvocableTypes"/>, frozen here; it is never derived from
    /// <paramref name="dispatchRegistry"/>, whose type list also holds everything it has constructed.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <see cref="BamInvocationOptions.InvocableTypes"/> is null or empty, or lists a type that is not registered; or
    /// <see cref="BamInvocationOptions.MaxBodyBytes"/> is not positive or is over 100 MiB.
    /// </exception>
    /// <exception cref="InvalidOperationException">The bridge was already added to <paramref name="services"/>.</exception>
    public static IServiceCollection AddBamInvocation(this IServiceCollection services, ServiceRegistry dispatchRegistry, BamInvocationOptions options)
    {
        Args.ThrowIfNull(services, nameof(services));
        Args.ThrowIfNull(dispatchRegistry, nameof(dispatchRegistry));
        Args.ThrowIfNull(options, nameof(options));

        if (services.Any(descriptor => descriptor.ServiceType == typeof(BamInvocationDispatchRegistry)))
        {
            throw new InvalidOperationException("AddBamInvocation was already called on this service collection; the bridge has one dispatch registry and one allow-list, so register every invocable type in that single call.");
        }

        BamInvocationOptions effective = options;
        if (effective.InvocableTypes is null || effective.InvocableTypes.Count == 0)
        {
            throw new ArgumentException("BamInvocationOptions.InvocableTypes must list every type the bridge may dispatch to; the allow-list is never derived from the registry.", nameof(options));
        }

        string? sizeProblem = effective.MaxBodyBytesProblem();
        if (sizeProblem is not null)
        {
            throw new ArgumentException(sizeProblem, nameof(options));
        }

        AmbientActorContext ambient = new AmbientActorContext();
        if (!dispatchRegistry.Contains<IActorContext>())
        {
            dispatchRegistry.For<IActorContext>().Use(ambient);
        }

        services.AddSingleton(effective);
        services.AddSingleton(new BamInvocationDispatchRegistry(dispatchRegistry, effective.InvocableTypes));
        services.TryAddSingleton<IInvocationTargetResolver, RegisteredTypeInvocationTargetResolver>();
        services.TryAddSingleton<IActorContext>(ambient);
        services.AddSingleton<BamInvocationHandler>();
        return services;
    }

    /// <summary>
    /// Maps <c>POST {pattern}</c> to the invocation bridge.
    /// </summary>
    /// <param name="routes">The route builder.</param>
    /// <param name="pattern">The route pattern, or null for <see cref="BamInvocationOptions.Pattern"/>.</param>
    /// <returns>The route handler, for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// <see cref="AddBamInvocation"/> or <c>AddActorAuthentication</c> was not called, or actor authentication is
    /// not enabled, so the bridge would run without authentication; or
    /// <see cref="ActorAuthenticationOptions.MaxRequestBodyBytes"/> is below <see cref="BamInvocationOptions.MaxBodyBytes"/>,
    /// so the middleware would answer 413 to bodies the endpoint accepts (bam.protocol#184).
    /// </exception>
    public static RouteHandlerBuilder MapBamInvocation(this IEndpointRouteBuilder routes, string? pattern = null)
    {
        Args.ThrowIfNull(routes, nameof(routes));

        BamInvocationOptions? options = routes.ServiceProvider.GetService<BamInvocationOptions>();
        if (options is null || routes.ServiceProvider.GetService<BamInvocationDispatchRegistry>() is null)
        {
            throw new InvalidOperationException("MapBamInvocation requires AddBamInvocation(dispatchRegistry) on the service collection.");
        }

        ActorAuthenticationOptions? authentication = routes.ServiceProvider.GetService<ActorAuthenticationOptions>();
        if (authentication is null)
        {
            throw new InvalidOperationException("MapBamInvocation requires AddActorAuthentication: the invocation endpoint is never served without actor authentication.");
        }

        if (!authentication.Enabled)
        {
            throw new InvalidOperationException("MapBamInvocation requires ActorAuthenticationOptions.Enabled = true: without the middleware no request to the invocation endpoint can succeed.");
        }

        if (authentication.MaxRequestBodyBytes < options.MaxBodyBytes)
        {
            // The middleware ends every request with a body over its own cap with 413 before any endpoint runs
            // (bam.protocol#126), so a smaller cap silently shrinks the invocation limit clients size requests to.
            throw new InvalidOperationException($"MapBamInvocation requires ActorAuthenticationOptions.MaxRequestBodyBytes (ActorAuth:MaxRequestBodyBytes, {authentication.MaxRequestBodyBytes} bytes) to be at least BamInvocationOptions.MaxBodyBytes ({options.MaxBodyBytes} bytes): the actor middleware answers 413 to any body over its cap before the invocation endpoint runs. Raise the actor cap or lower the invocation limit.");
        }

        // Resolve the handler only once both prerequisites are known present, so a missing registration surfaces
        // as one of the messages above rather than as a container resolution error.
        _ = routes.ServiceProvider.GetRequiredService<BamInvocationHandler>();

        return routes
            .MapPost(pattern ?? options.Pattern, (HttpContext http, BamInvocationHandler handler) => handler.HandleAsync(http))
            .WithMetadata(new AnonymousAccessAttribute(false));
    }
}
