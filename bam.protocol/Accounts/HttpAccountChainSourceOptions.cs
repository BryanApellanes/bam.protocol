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
    /// of up to <see cref="MaximumDocumentBytes"/> each. It must be at least <see cref="SmallestCachedBytes"/>, the most
    /// envelope bytes a document can carry, so every chain the source accepts can be cached and keep its account's rewind
    /// anchor. Default 64 MiB.
    /// </summary>
    public long MaximumCachedBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>
    /// How long one fetch may take, from sending the request to the last byte of the body; past it the repository is
    /// treated as unreachable. At most <see cref="MaximumFetchTimeout"/>. Default 10 seconds.
    /// </summary>
    public TimeSpan FetchTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The longest <see cref="FetchTimeout"/> allowed: one hour.</summary>
    public static readonly TimeSpan MaximumFetchTimeout = TimeSpan.FromHours(1);

    /// <summary>
    /// The smallest <see cref="MaximumCachedBytes"/> allowed: three quarters of <see cref="MaximumDocumentBytes"/>. The
    /// cache counts decoded envelope bytes, and a document carries them as base64, four characters for every three bytes,
    /// so no document the source accepts holds more.
    /// </summary>
    public long SmallestCachedBytes => (long)MaximumDocumentBytes * 3 / 4;

    /// <summary>Why these options can't be used, or null when they can.</summary>
    /// <returns>The problem, or null.</returns>
    public string? Problem() =>
        CacheFor < TimeSpan.Zero ? "CacheFor must not be negative."
        : MaximumDocumentBytes < 1 ? "MaximumDocumentBytes must be positive."
        : MaximumEntries < 1 ? "MaximumEntries must be positive."
        : MaximumCachedAccounts < 1 ? "MaximumCachedAccounts must be positive."
        : MaximumCachedBytes < SmallestCachedBytes ? "MaximumCachedBytes must be at least three quarters of MaximumDocumentBytes, so every chain the source accepts can be cached."
        : FetchTimeout <= TimeSpan.Zero || FetchTimeout > MaximumFetchTimeout ? "FetchTimeout must be positive and at most an hour."
        : null;
}
