using Bam.DependencyInjection;
using Bam.Encryption;
using Bam.Protocol.ContentSignatures;

namespace Bam.Protocol.Accounts;

/// <summary>Registers the reader side of the key repository (bam.protocol#124).</summary>
public static class AccountChainSourceRegistration
{
    /// <summary>
    /// Registers an <see cref="HttpAccountChainSource"/> for <paramref name="level"/> as the registry's
    /// <see cref="IAccountKeyChainSource"/>, and as itself for hosts that want <see cref="HttpAccountChainSource.LookupAsync"/>.
    /// It's a singleton, because it caches. It uses the registry's <see cref="IDetachedSignatureVerifier"/>,
    /// <see cref="HttpClient"/> and <see cref="TimeProvider"/> when the host registered them, and its own otherwise.
    /// </summary>
    /// <param name="registry">The host registry.</param>
    /// <param name="level">The level and repository to trust. Required: there is no default level.</param>
    /// <param name="options">Cache and size limits; the defaults when null.</param>
    /// <returns>The registry, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="level"/> or <paramref name="options"/> can't be used.</exception>
    public static ServiceRegistry AddAccountChainSource(this ServiceRegistry registry, RepositoryLevel level, HttpAccountChainSourceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(level);
        IDetachedSignatureVerifier signatures = registry.Contains<IDetachedSignatureVerifier>() ? registry.Get<IDetachedSignatureVerifier>() : new DetachedSignatureVerifier();
        HttpClient http = registry.Contains<HttpClient>() ? registry.Get<HttpClient>() : new HttpClient();
        TimeProvider time = registry.Contains<TimeProvider>() ? registry.Get<TimeProvider>() : TimeProvider.System;
        HttpAccountChainSource source = new HttpAccountChainSource(http, level, signatures, options ?? new HttpAccountChainSourceOptions(), time);
        registry.For<RepositoryLevel>().UseSingleton(level);
        registry.For<HttpAccountChainSource>().UseSingleton(source);
        registry.For<IAccountKeyChainSource>().UseSingleton<IAccountKeyChainSource>(source);
        return registry;
    }
}
