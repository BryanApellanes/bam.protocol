using System.Net;
using System.Net.Http.Headers;
using Bam.Encryption;
using Bam.Protocol.ContentSignatures;

namespace Bam.Protocol.Accounts;

/// <summary>
/// An <see cref="IAccountKeyChainSource"/> that reads an account's <see cref="KeyHistoryDocument"/> from its level's key
/// repository (bam.protocol#124; spec/key-history.md, "Reading"). It never trusts the repository: it refuses a
/// document for another level or account, re-verifies the envelopes from genesis at its own level, refuses a document
/// whose head or key lines disagree with what the envelopes verify to, and never lets a chain replace one it already
/// verified unless the new chain extends it. It needs only an <see cref="HttpClient"/> and a signature verifier, so a
/// plain web host can use it; reads are public, with no actor client or request proof.
/// <para>
/// Verified chains are cached per account. A lookup that needs seq <c>n</c> (a certificate's <c>chainRef</c>) uses the
/// cached chain when it reaches <c>n</c> and is younger than <see cref="HttpAccountChainSourceOptions.CacheFor"/>, and
/// otherwise asks the repository, sending the cached <c>ETag</c>. Each fetch, body included, ends within
/// <see cref="HttpAccountChainSourceOptions.FetchTimeout"/>. When the repository can't be reached, times out or
/// answers with an error, a cached chain that reaches <c>n</c> is still used (it can't see a later removal;
/// threeheadz-tracker#62 Q13); with no such chain the lookup is <see cref="AccountChainLookup.Unavailable"/>, which a
/// verifier reads as unverified, never valid.
/// </para>
/// <para>
/// The cached chain is also the anchor against rewinding: a 404 doesn't remove it, a shorter chain the repository
/// serves later is answered with the cached one, and a chain that differs at or below the cached head is refused as
/// <see cref="AccountChainLookupRefusal.Rewound"/>. The anchor lives only as long as the cache entry: a restart or an
/// eviction forgets it.
/// </para>
/// </summary>
public sealed class HttpAccountChainSource : IAccountKeyChainSource
{
    private readonly HttpClient _http;
    private readonly RepositoryLevel _level;
    private readonly HttpAccountChainSourceOptions _options;
    private readonly AccountKeyChainVerifier _verifier;
    private readonly KeyHistoryProjection _projection = new KeyHistoryProjection();
    private readonly TimeProvider _time;
    private readonly object _gate = new object();
    private readonly Dictionary<string, CachedChain> _cache = new Dictionary<string, CachedChain>(StringComparer.Ordinal);
    private long _cachedBytes;

    /// <summary>Builds the source.</summary>
    /// <param name="http">The client the documents are fetched with. Give it no default headers, and don't let it follow
    /// redirects (<see cref="AccountChainSourceRegistration.AddAccountChainSource"/> builds one like that); the source
    /// treats any redirect status as an error.</param>
    /// <param name="level">The level and repository this source trusts. The verifier expects this level.</param>
    /// <param name="signatures">Verifies each entry's signature.</param>
    /// <param name="options">The cache, size and time limits.</param>
    /// <param name="time">The clock the cache ages by and the fetch deadline runs on.</param>
    /// <exception cref="ArgumentException"><paramref name="level"/> or <paramref name="options"/> can't be used.</exception>
    public HttpAccountChainSource(HttpClient http, RepositoryLevel level, IDetachedSignatureVerifier signatures, HttpAccountChainSourceOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(level);
        ArgumentNullException.ThrowIfNull(signatures);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        string? levelProblem = level.Problem();
        string? problem = levelProblem ?? options.Problem();
        if (problem is not null)
        {
            throw new ArgumentException(problem, levelProblem is null ? nameof(options) : nameof(level));
        }

        _http = http;
        _level = level;
        _options = options;
        _time = time;
        _verifier = new AccountKeyChainVerifier(new AccountKeyChainOptions { ExpectedLevel = level.Level, MaximumEntries = options.MaximumEntries }, signatures);
    }

    /// <summary>The level this source trusts.</summary>
    public RepositoryLevel Level => _level;

    /// <inheritdoc />
    /// <remarks>Null covers every lookup that isn't <see cref="AccountChainLookup.Found"/>: an unknown account, a refused
    /// document or an unreachable repository. <see cref="LookupAsync"/> tells them apart.</remarks>
    public Task<AccountKeyChain?> FindAsync(string accountId, CancellationToken cancellationToken) => FindAsync(accountId, 0, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Null covers every lookup that isn't <see cref="AccountChainLookup.Found"/>. A chain is returned even when
    /// it doesn't reach <paramref name="minimumHeadSeq"/> (the repository's head is behind); the verifier then finds no
    /// entry at that seq.</remarks>
    public async Task<AccountKeyChain?> FindAsync(string accountId, long minimumHeadSeq, CancellationToken cancellationToken)
    {
        AccountChainLookup lookup = await LookupAsync(accountId, minimumHeadSeq, cancellationToken).ConfigureAwait(false);
        return lookup is AccountChainLookup.Found found ? found.Chain : null;
    }

    /// <summary>
    /// Looks an account's chain up, saying why when there's no chain to use. A <see cref="AccountChainLookup.Found"/>
    /// chain may still fall short of <paramref name="minimumHeadSeq"/> when the repository's head is behind it.
    /// </summary>
    /// <param name="accountId">The account id: 64 lowercase hex digits.</param>
    /// <param name="minimumHeadSeq">The lowest head seq the caller can use; 0 when it has none in mind.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The verified chain, or why there is none.</returns>
    /// <exception cref="ArgumentException"><paramref name="accountId"/> isn't 64 lowercase hex digits.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<AccountChainLookup> LookupAsync(string accountId, long minimumHeadSeq, CancellationToken cancellationToken)
    {
        Uri address = _level.DocumentUri(accountId);
        DateTimeOffset now = _time.GetUtcNow();
        CachedChain? cached = Cached(accountId);
        bool cachedReaches = cached is not null && cached.State.HeadSeq >= minimumHeadSeq;
        if (cachedReaches && now - cached!.FetchedAt < _options.CacheFor)
        {
            return new AccountChainLookup.Found(cached.Chain, cached.State, true);
        }

        using CancellationTokenSource deadline = new CancellationTokenSource(_options.FetchTimeout, _time);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (cached?.ETag is not null)
        {
            request.Headers.IfNoneMatch.Add(cached.ETag);
        }

        HttpStatusCode status;
        EntityTagHeaderValue? etag;
        byte[]? body = null;
        try
        {
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            status = response.StatusCode;
            etag = response.Headers.ETag;
            if (status == HttpStatusCode.OK)
            {
                body = await ReadCappedAsync(response.Content, linked.Token).ConfigureAwait(false);
                if (body is null)
                {
                    return new AccountChainLookup.Refused(AccountChainLookupRefusal.TooLarge, $"The document is over {_options.MaximumDocumentBytes} bytes.");
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException)
        {
            string why = ex is OperationCanceledException ? $"didn't answer within {_options.FetchTimeout}" : $"couldn't be reached: {ex.Message}";
            return Fallback(accountId, minimumHeadSeq, $"The repository at {_level.BaseUri} {why}");
        }

        if (status == HttpStatusCode.NotModified && cached is not null)
        {
            return Settle(accountId, new AccountChainLookup.Found(cached.Chain, cached.State, true), cached.ETag, now);
        }

        if (status == HttpStatusCode.NotFound)
        {
            // The cached chain stays as the rewind anchor: an honest repository keeps every chain it accepted.
            return new AccountChainLookup.NotFound();
        }

        if (status != HttpStatusCode.OK || body is null)
        {
            return Fallback(accountId, minimumHeadSeq, $"The repository answered {(int)status} for {address}.");
        }

        AccountChainLookup checkedLookup = Check(accountId, body);
        return checkedLookup is AccountChainLookup.Found found ? Settle(accountId, found, etag, now) : checkedLookup;
    }

    private AccountChainLookup Check(string accountId, byte[] body)
    {
        AccountKeyCodecResult<KeyHistoryDocument> decoded = KeyHistoryDocumentCodec.Decode(body, _options.MaximumEntries);
        if (!decoded.Succeeded || decoded.Value is null)
        {
            return new AccountChainLookup.Refused(AccountChainLookupRefusal.Malformed, decoded.Error ?? "The document didn't read.");
        }

        KeyHistoryDocument document = decoded.Value;
        if (document.Level != _level.Level)
        {
            return new AccountChainLookup.Refused(AccountChainLookupRefusal.WrongLevel, $"The document is for the {AccountKeyEntryCodec.LevelName(document.Level)} level, not {AccountKeyEntryCodec.LevelName(_level.Level)}.");
        }

        if (document.AccountId != accountId)
        {
            return new AccountChainLookup.Refused(AccountChainLookupRefusal.WrongAccount, "The document is for another account.");
        }

        AccountKeyChain chain = new AccountKeyChain(document.Envelopes);
        AccountKeyVerification verification = _verifier.Verify(chain);
        if (verification is AccountKeyVerification.Refused refused)
        {
            return new AccountChainLookup.Refused(AccountChainLookupRefusal.Unverified, $"The chain was refused at seq {refused.Seq}: {refused.Code}. {refused.Message}");
        }

        AccountKeyState state = ((AccountKeyVerification.Verified)verification).State;
        if (state.AccountId != accountId)
        {
            return new AccountChainLookup.Refused(AccountChainLookupRefusal.WrongAccount, "The chain's genesis key is another account's.");
        }

        if (!KeyHistoryProjection.Agrees(document, _projection.Project(chain, state)))
        {
            return new AccountChainLookup.Refused(AccountChainLookupRefusal.ProjectionDisagrees, "The document's head or key lines disagree with its envelopes.");
        }

        return new AccountChainLookup.Found(chain, state, false);
    }

    /// <summary>
    /// Decides what a verified chain does to the cache, against the entry that is cached now rather than the one the
    /// lookup started with, so overlapping lookups can't rewind it. A chain that extends the cached one (or the same
    /// chain, on a 304) replaces it; a chain the cached one extends is answered with the cached one, which is left as
    /// it is; a chain that differs at or below either head is <see cref="AccountChainLookupRefusal.Rewound"/>.
    /// </summary>
    private AccountChainLookup Settle(string accountId, AccountChainLookup.Found found, EntityTagHeaderValue? etag, DateTimeOffset now)
    {
        lock (_gate)
        {
            _cache.TryGetValue(accountId, out CachedChain? current);
            if (current is null || found.State.HashAt(current.State.HeadSeq) == current.State.HeadHash)
            {
                Store(accountId, current, new CachedChain(found.Chain, found.State, etag, now, Bytes(found.Chain)));
                return found;
            }

            if (current.State.HashAt(found.State.HeadSeq) == found.State.HeadHash)
            {
                return new AccountChainLookup.Found(current.Chain, current.State, true);
            }

            return new AccountChainLookup.Refused(AccountChainLookupRefusal.Rewound, $"The chain doesn't extend the one already verified at seq {current.State.HeadSeq}.");
        }
    }

    /// <summary>
    /// Answers a lookup the repository couldn't, from the chain cached now (not the one the lookup started with, which an
    /// overlapping lookup may since have extended) when it reaches the seq asked for.
    /// </summary>
    private AccountChainLookup Fallback(string accountId, long minimumHeadSeq, string message)
    {
        CachedChain? current = Cached(accountId);
        return current is not null && current.State.HeadSeq >= minimumHeadSeq
            ? new AccountChainLookup.Found(current.Chain, current.State, true)
            : new AccountChainLookup.Unavailable(message);
    }

    private CachedChain? Cached(string accountId)
    {
        lock (_gate)
        {
            return _cache.TryGetValue(accountId, out CachedChain? cached) ? cached : null;
        }
    }

    private async Task<byte[]?> ReadCappedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long declared && declared > _options.MaximumDocumentBytes)
        {
            return null;
        }

        using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > _options.MaximumDocumentBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Stores an entry, evicting the entries fetched longest ago until the count and byte limits hold. An entry bigger
    /// than the byte budget isn't stored, and then the entry it would replace stays, so the account keeps its anchor.
    /// (<see cref="HttpAccountChainSourceOptions.Problem"/> keeps the budget at least the envelope bytes a document can
    /// carry, so this is a guard, not a path.) Called under the gate.
    /// </summary>
    private void Store(string accountId, CachedChain? replacing, CachedChain entry)
    {
        if (entry.Bytes > _options.MaximumCachedBytes)
        {
            return;
        }

        if (replacing is not null)
        {
            _cache.Remove(accountId);
            _cachedBytes -= replacing.Bytes;
        }

        while (_cache.Count > 0 && (_cache.Count >= _options.MaximumCachedAccounts || _cachedBytes + entry.Bytes > _options.MaximumCachedBytes))
        {
            KeyValuePair<string, CachedChain> oldest = _cache.MinBy(pair => pair.Value.FetchedAt);
            _cache.Remove(oldest.Key);
            _cachedBytes -= oldest.Value.Bytes;
        }

        _cache[accountId] = entry;
        _cachedBytes += entry.Bytes;
    }

    private static long Bytes(AccountKeyChain chain) => chain.Envelopes.Sum(envelope => (long)envelope.Length);

    private sealed record CachedChain(AccountKeyChain Chain, AccountKeyState State, EntityTagHeaderValue? ETag, DateTimeOffset FetchedAt, long Bytes);
}
