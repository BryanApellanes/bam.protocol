namespace Bam.Protocol.Accounts;

/// <summary>Limits and cache rules for <see cref="HttpAccountChainSource"/>.</summary>
public sealed class HttpAccountChainSourceOptions
{
    /// <summary>
    /// How long a verified chain is used without asking the repository again, when it reaches the seq asked for. After
    /// that the source revalidates with the chain's <c>ETag</c>, so a removal is seen within this long. Default 5 minutes.
    /// </summary>
    public TimeSpan CacheFor { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The largest response the source reads. Default 4 MiB.</summary>
    public int MaximumDocumentBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>The most envelopes a chain may have (<see cref="AccountKeyChainOptions.MaximumEntries"/>). Default 1024.</summary>
    public int MaximumEntries { get; init; } = 1024;

    /// <summary>The most accounts kept in the cache; the one fetched longest ago goes first. Default 10 000.</summary>
    public int MaximumCachedAccounts { get; init; } = 10_000;

    /// <summary>
    /// The most envelope bytes kept in the cache across all accounts; the entries fetched longest ago go first until the
    /// cache is under it, and a chain bigger than this isn't cached at all. This, not the account count, bounds the
    /// cache's memory: without it a repository minting long chains could fill <see cref="MaximumCachedAccounts"/> entries
    /// of up to <see cref="MaximumDocumentBytes"/> each. Default 64 MiB.
    /// </summary>
    public long MaximumCachedBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>
    /// How long one fetch may take, from sending the request to the last byte of the body; past it the repository is
    /// treated as unreachable. Default 10 seconds.
    /// </summary>
    public TimeSpan FetchTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Why these options can't be used, or null when they can.</summary>
    /// <returns>The problem, or null.</returns>
    public string? Problem() =>
        CacheFor < TimeSpan.Zero ? "CacheFor must not be negative."
        : MaximumDocumentBytes < 1 ? "MaximumDocumentBytes must be positive."
        : MaximumEntries < 1 ? "MaximumEntries must be positive."
        : MaximumCachedAccounts < 1 ? "MaximumCachedAccounts must be positive."
        : MaximumCachedBytes < 1 ? "MaximumCachedBytes must be positive."
        : FetchTimeout <= TimeSpan.Zero || FetchTimeout == Timeout.InfiniteTimeSpan ? "FetchTimeout must be positive and finite."
        : null;
}
