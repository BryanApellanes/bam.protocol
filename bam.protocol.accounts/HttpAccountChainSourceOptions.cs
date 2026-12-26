namespace Bam.Protocol.Accounts;

/// <summary>Limits and cache rules for <c>HttpAccountChainSource</c> (in bam.protocol).</summary>
public sealed class HttpAccountChainSourceOptions
{
    /// <summary>
    /// How long a verified chain is used without asking the repository again, when it reaches the seq asked for. After
    /// that the source revalidates with the chain's <c>ETag</c>, so a removal is seen within this long. Default 5 minutes.
    /// </summary>
    public TimeSpan CacheFor { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long after asking the repository about an account the source answers again without asking, when the cached
    /// chain doesn't settle the lookup on its own: a lookup for a seq past the head the repository just served gets that
    /// head, unless it was confirmed longer than <see cref="MaximumStaleFor"/> ago (bam.protocol#279), and one after an
    /// error or a refused document gets the same answer. After a chain answer, a cached chain that
    /// reaches the seq is never replayed past <see cref="CacheFor"/>. After an error, a cached chain that reaches the seq
    /// is served for up to this long without asking, even past <see cref="CacheFor"/>, so a repository error can delay
    /// seeing a removal by up to this long. It keeps a caller who names a seq past the head from forcing one fetch per
    /// lookup (bam.protocol#260); a new entry is seen within this long of being published.
    /// At most <see cref="MaximumReplayInterval"/>; zero turns it off. Default 15 seconds.
    /// </summary>
    public TimeSpan RefetchAfter { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long after a 404 the source answers not found for that account without asking again, so unknown account ids
    /// can't force one fetch per lookup (bam.protocol#260); an account created meanwhile is found within this long. At most
    /// <see cref="MaximumReplayInterval"/>; zero turns it off. Default 1 minute.
    /// </summary>
    public TimeSpan NotFoundFor { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The oldest a cached chain may be and still answer a lookup (bam.protocol#249): when the repository is down, or a
    /// source answers with an older chain than the cached one, a cached chain older than this makes the lookup
    /// <see cref="AccountChainLookup.Unavailable"/> instead, so an outage or a lagging source can't keep a removed device
    /// verifying for longer than this. The age counts from when the repository or the home domain last confirmed the
    /// chain (<see cref="AccountChainLookup.Found.FetchedAt"/>). It holds every answer from the cache, a replayed one
    /// included (bam.protocol#279). Like every age the source measures, it is the larger of the time elapsed on the
    /// <see cref="TimeProvider"/>'s monotonic timestamp and on its wall clock, so neither a clock set back nor a monotonic
    /// clock stopped during sleep lengthens it (bam.protocol#283). Null removes the bound, keeping a stale chain
    /// for as long as the outage lasts (threeheadz-tracker#62 Q13); a verifier open to the public should keep one. Default
    /// one day.
    /// </summary>
    public TimeSpan? MaximumStaleFor { get; init; } = TimeSpan.FromDays(1);

    /// <summary>The longest <see cref="RefetchAfter"/> and <see cref="NotFoundFor"/> allowed: one hour.</summary>
    public static readonly TimeSpan MaximumReplayInterval = TimeSpan.FromHours(1);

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

    /// <summary>
    /// The relying parties whose passkeys may sign entries at this level (bam.protocol#251), such as a recovery passkey's
    /// <c>settle</c> (bam.protocol#252). Default <see cref="RelyingPartyPolicy.None"/>: a chain carrying any passkey-signed
    /// entry is refused as <see cref="AccountChainLookupRefusal.Unverified"/>, so a settled fork can't be read. A policy
    /// for another level makes the source's constructor throw.
    /// </summary>
    public IRelyingPartyPolicy RelyingParties { get; init; } = RelyingPartyPolicy.None;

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
        : RefetchAfter < TimeSpan.Zero || RefetchAfter > MaximumReplayInterval ? "RefetchAfter must not be negative and at most an hour."
        : NotFoundFor < TimeSpan.Zero || NotFoundFor > MaximumReplayInterval ? "NotFoundFor must not be negative and at most an hour."
        : MaximumStaleFor is TimeSpan stale && stale <= TimeSpan.Zero ? "MaximumStaleFor must be positive, or null for no bound."
        : MaximumStaleFor is TimeSpan bound && CacheFor > bound ? "CacheFor must not be longer than MaximumStaleFor, or the cache would answer with chains older than the staleness limit without asking."
        : FetchTimeout <= TimeSpan.Zero || FetchTimeout > MaximumFetchTimeout ? "FetchTimeout must be positive and at most an hour."
        : null;
}
