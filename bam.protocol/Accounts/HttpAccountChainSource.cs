using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Bam.Encryption;
using Bam.Protocol.ContentSignatures;

namespace Bam.Protocol.Accounts;

/// <summary>
/// An <see cref="IAccountKeyChainSource"/> that reads an account's <see cref="KeyHistoryDocument"/> from its level's key
/// repository (bam.protocol#124; spec/key-history.md, "Reading"). It never trusts the repository: it refuses a
/// document for another level or account, re-verifies the envelopes from genesis at its own level, refuses a document
/// whose head or key lines disagree with what the envelopes verify to, and refuses a chain that rewinds one it already
/// verified. It needs only an <see cref="HttpClient"/> and a signature verifier, so a plain web host can use it; reads
/// are public, with no actor client or request proof.
/// <para>
/// Verified chains are cached per account. A lookup that needs seq <c>n</c> (a certificate's <c>chainRef</c>) uses the
/// cached chain when it reaches <c>n</c> and is younger than <see cref="HttpAccountChainSourceOptions.CacheFor"/>, and
/// otherwise asks the repository, sending the cached <c>ETag</c>. When the repository can't be reached or answers with
/// an error, a cached chain that reaches <c>n</c> is still used (it can't see a later removal; threeheadz-tracker#62
/// Q13); with no such chain the lookup is <see cref="AccountChainLookup.Unavailable"/>, which a verifier reads as
/// unverified, never valid.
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
    private readonly ConcurrentDictionary<string, CachedChain> _cache = new ConcurrentDictionary<string, CachedChain>(StringComparer.Ordinal);

    /// <summary>Builds the source.</summary>
    /// <param name="http">The client the documents are fetched with.</param>
    /// <param name="level">The level and repository this source trusts. The verifier expects this level.</param>
    /// <param name="signatures">Verifies each entry's signature.</param>
    /// <param name="options">The cache and size limits.</param>
    /// <param name="time">The clock the cache ages by.</param>
    /// <exception cref="ArgumentException"><paramref name="level"/> or <paramref name="options"/> can't be used.</exception>
    public HttpAccountChainSource(HttpClient http, RepositoryLevel level, IDetachedSignatureVerifier signatures, HttpAccountChainSourceOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(level);
        ArgumentNullException.ThrowIfNull(signatures);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        string? problem = level.Problem() ?? options.Problem();
        if (problem is not null)
        {
            throw new ArgumentException(problem, level.Problem() is null ? nameof(options) : nameof(level));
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
    public Task<AccountKeyChain?> FindAsync(string accountId, CancellationToken cancellationToken) => FindAsync(accountId, 0, cancellationToken);

    /// <inheritdoc />
    public async Task<AccountKeyChain?> FindAsync(string accountId, long minimumHeadSeq, CancellationToken cancellationToken)
    {
        AccountChainLookup lookup = await LookupAsync(accountId, minimumHeadSeq, cancellationToken).ConfigureAwait(false);
        return lookup is AccountChainLookup.Found found ? found.Chain : null;
    }

    /// <summary>Looks an account's chain up, saying why when there's no chain to use.</summary>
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
        _cache.TryGetValue(accountId, out CachedChain? cached);
        bool cachedReaches = cached is not null && cached.State.HeadSeq >= minimumHeadSeq;
        if (cachedReaches && now - cached!.FetchedAt < _options.CacheFor)
        {
            return new AccountChainLookup.Found(cached.Chain, cached.State, true);
        }

        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (cached?.ETag is not null)
        {
            request.Headers.IfNoneMatch.Add(cached.ETag);
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return Fallback(cached, cachedReaches, $"The repository at {_level.BaseUri} couldn't be reached: {ex.Message}");
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                _cache[accountId] = cached with { FetchedAt = now };
                return new AccountChainLookup.Found(cached.Chain, cached.State, true);
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _cache.TryRemove(accountId, out _);
                return new AccountChainLookup.NotFound();
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                return Fallback(cached, cachedReaches, $"The repository answered {(int)response.StatusCode} for {address}.");
            }

            byte[]? body = await ReadCappedAsync(response.Content, cancellationToken).ConfigureAwait(false);
            if (body is null)
            {
                return new AccountChainLookup.Refused(AccountChainLookupRefusal.TooLarge, $"The document is over {_options.MaximumDocumentBytes} bytes.");
            }

            AccountChainLookup checkedLookup = Check(accountId, body, cached);
            if (checkedLookup is AccountChainLookup.Found found)
            {
                Remember(accountId, new CachedChain(found.Chain, found.State, response.Headers.ETag, now));
            }

            return checkedLookup;
        }
    }

    private AccountChainLookup Check(string accountId, byte[] body, CachedChain? cached)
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

        if (cached is not null && state.HashAt(cached.State.HeadSeq) != cached.State.HeadHash)
        {
            return new AccountChainLookup.Refused(AccountChainLookupRefusal.Rewound, $"The chain doesn't extend the one already verified at seq {cached.State.HeadSeq}.");
        }

        return new AccountChainLookup.Found(chain, state, false);
    }

    private static AccountChainLookup Fallback(CachedChain? cached, bool cachedReaches, string message) =>
        cachedReaches ? new AccountChainLookup.Found(cached!.Chain, cached.State, true) : new AccountChainLookup.Unavailable(message);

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

    private void Remember(string accountId, CachedChain entry)
    {
        if (!_cache.ContainsKey(accountId) && _cache.Count >= _options.MaximumCachedAccounts)
        {
            KeyValuePair<string, CachedChain>? oldest = null;
            foreach (KeyValuePair<string, CachedChain> pair in _cache)
            {
                if (oldest is null || pair.Value.FetchedAt < oldest.Value.Value.FetchedAt)
                {
                    oldest = pair;
                }
            }

            if (oldest is not null)
            {
                _cache.TryRemove(oldest.Value.Key, out _);
            }
        }

        _cache[accountId] = entry;
    }

    private sealed record CachedChain(AccountKeyChain Chain, AccountKeyState State, EntityTagHeaderValue? ETag, DateTimeOffset FetchedAt);
}
