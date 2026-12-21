using Bam.DependencyInjection;
using Bam.Encryption;
using Bam.Logging;
using Bam.Protocol.ContentSignatures;

namespace Bam.Protocol.Accounts;

/// <summary>Registers the reader side of the key repository (bam.protocol#124).</summary>
public static class AccountChainSourceRegistration
{
    /// <summary>
    /// Registers an <see cref="HttpAccountChainSource"/> for <paramref name="level"/> as the registry's
    /// <see cref="IAccountKeyChainSource"/>, and as itself for hosts that want <see cref="HttpAccountChainSource.LookupAsync"/>.
    /// It's a singleton, because it caches. It uses the registry's <see cref="IDetachedSignatureVerifier"/> and
    /// <see cref="TimeProvider"/> when the host registered them before this call, and its own otherwise. It always builds
    /// its own <see cref="HttpClient"/>, one that doesn't follow redirects and sends no default headers, rather than the
    /// registry's: a redirect could send the reader to another host, and a shared client's headers would go to the
    /// repository. The client has no timeout of its own, so <see cref="HttpAccountChainSourceOptions.FetchTimeout"/> is the
    /// only limit, and it recycles pooled connections every five minutes, so a repository that moves to a new address is
    /// followed.
    /// </summary>
    /// <param name="registry">The host registry.</param>
    /// <param name="level">The level and repository to trust. Required: there is no default level.</param>
    /// <param name="options">Cache and size limits; the defaults when null.</param>
    /// <returns>The registry, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="level"/> or <paramref name="options"/> can't be used.</exception>
    public static ServiceRegistry AddAccountChainSource(this ServiceRegistry registry, RepositoryLevel level, HttpAccountChainSourceOptions? options = null) =>
        Add(registry, level, null, options);

    /// <summary>
    /// Registers an <see cref="HttpAccountChainSource"/> as <see cref="AddAccountChainSource(ServiceRegistry, RepositoryLevel, HttpAccountChainSourceOptions?)"/>
    /// does, with a home domain it asks when the repository is down (bam.protocol#249).
    /// </summary>
    /// <param name="registry">The host registry.</param>
    /// <param name="level">The level and repository to trust.</param>
    /// <param name="homeDomain">The home domain: same level, another address.</param>
    /// <param name="options">Cache and size limits; the defaults when null.</param>
    /// <returns>The registry, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="level"/>, <paramref name="homeDomain"/> or
    /// <paramref name="options"/> can't be used.</exception>
    public static ServiceRegistry AddAccountChainSource(this ServiceRegistry registry, RepositoryLevel level, RepositoryLevel homeDomain, HttpAccountChainSourceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(homeDomain);
        return Add(registry, level, homeDomain, options);
    }

    private static ServiceRegistry Add(ServiceRegistry registry, RepositoryLevel level, RepositoryLevel? homeDomain, HttpAccountChainSourceOptions? options)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(level);
        IDetachedSignatureVerifier signatures = registry.Contains<IDetachedSignatureVerifier>() ? registry.Get<IDetachedSignatureVerifier>() : new DetachedSignatureVerifier();
        HttpClient http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        TimeProvider time = registry.Contains<TimeProvider>() ? registry.Get<TimeProvider>() : TimeProvider.System;
        ILogger? logger = registry.Contains<ILogger>() ? registry.Get<ILogger>() : null;
        HttpAccountChainSource source = new HttpAccountChainSource(http, level, homeDomain, signatures, options ?? new HttpAccountChainSourceOptions(), time, logger);
        registry.For<RepositoryLevel>().UseSingleton(level);
        registry.For<HttpAccountChainSource>().UseSingleton(source);
        registry.For<IAccountKeyChainSource>().UseSingleton<IAccountKeyChainSource>(source);
        return registry;
    }
}
