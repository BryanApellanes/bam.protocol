using System.Net;
using System.Net.Http.Headers;
using Bam.Encryption;
using Bam.Logging;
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
/// answers with an error, the source asks the home domain when it was given one (bam.protocol#249; the design's
/// Alternative C), under the same rules and against the same cache. When neither answers, a cached chain that reaches
/// <c>n</c> is still used, if the repository or the home domain confirmed it within <see cref="HttpAccountChainSourceOptions.MaximumStaleFor"/>
/// (it can't see a later removal; threeheadz-tracker#62 Q13); with no such chain the lookup is
/// <see cref="AccountChainLookup.Unavailable"/>, which a verifier reads as unverified, never valid. Every
/// <see cref="AccountChainLookup.Found"/> says when the repository or the home domain last confirmed its chain, and
/// a source that answers with an older chain than the cached one gets the cached chain only within the same limit.
/// </para>
/// <para>
/// A caller can't make the source ask the repository once per lookup (bam.protocol#260). Lookups for one account share
/// one request while it is in flight. After the repository answers, the source answers that account again without asking
/// for <see cref="HttpAccountChainSourceOptions.RefetchAfter"/>, even for a seq past the head it was just served, and for
/// <see cref="HttpAccountChainSourceOptions.NotFoundFor"/> after a 404. These bounds are per account: a host that exposes
/// lookups to anonymous callers still rate-limits them, since every new account id costs one fetch.
/// </para>
/// <para>
/// The cached chain is also the anchor against rewinding. Every verified chain is judged against it by
/// <see cref="AccountKeyChainPush.Judge"/> (spec/account-key-chain.md, "Pushing a chain"; bam.protocol#252): a chain that
/// extends it, or settles a fork with a recovery passkey listed before the fork, replaces it; a shorter chain the
/// repository serves later is answered with the cached one; any other chain that differs at or below the cached head
/// (a fork nothing settles, or a removed device rewriting history) is refused as
/// <see cref="AccountChainLookupRefusal.Rewound"/>. A 404 doesn't remove the anchor. It lives only as long as the cache
/// entry: a restart or an eviction forgets it. Passkey-signed entries verify only under
/// <see cref="HttpAccountChainSourceOptions.RelyingParties"/>.
/// </para>
/// </summary>
public sealed class HttpAccountChainSource : IAccountKeyChainSource
{
    private readonly HttpClient _http;
    private readonly RepositoryLevel _level;
    private readonly RepositoryLevel? _homeDomain;
    private readonly HttpAccountChainSourceOptions _options;
    private readonly AccountKeyChainVerifier _verifier;
    private readonly AccountKeyChainPush _push;
    private readonly ILogger? _logger;
    private const int MaximumSettleAttempts = 4;
    private readonly KeyHistoryProjection _projection = new KeyHistoryProjection();
    private readonly TimeProvider _time;
    private readonly object _gate = new object();
    private readonly Dictionary<string, CachedChain> _cache = new Dictionary<string, CachedChain>(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<AccountChainLookup>> _inFlight = new Dictionary<string, Task<AccountChainLookup>>(StringComparer.Ordinal);
    private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, Asked>>> _asked = new Dictionary<string, LinkedListNode<KeyValuePair<string, Asked>>>(StringComparer.Ordinal);
    private readonly LinkedList<KeyValuePair<string, Asked>> _askedOrder = new LinkedList<KeyValuePair<string, Asked>>();
    private long _cachedBytes;

    /// <summary>Builds a source that reads one repository.</summary>
    /// <param name="http">The client the documents are fetched with. Give it no default headers, and don't let it follow
    /// redirects; the source treats any redirect status as an error.</param>
    /// <param name="level">The level and repository this source trusts. The verifier expects this level.</param>
    /// <param name="signatures">Verifies each entry's signature.</param>
    /// <param name="options">The cache, size and time limits.</param>
    /// <param name="time">The clock the cache ages by and the fetch deadline runs on. Its timestamp must only move forward, as
    /// <see cref="TimeProvider.System"/>'s does; if it reads earlier than before, the cached chain's age counts as unknown.</param>
    /// <exception cref="ArgumentException"><paramref name="level"/> or <paramref name="options"/> can't be used.</exception>
    public HttpAccountChainSource(HttpClient http, RepositoryLevel level, IDetachedSignatureVerifier signatures, HttpAccountChainSourceOptions options, TimeProvider time)
        : this(http, level, null, signatures, options, time)
    {
    }

    /// <summary>Builds the source, with a home domain to ask when the repository is down.</summary>
    /// <param name="http">The client the documents are fetched with. Give it no default headers, and don't let it follow
    /// redirects (<see cref="AccountChainSourceRegistration.AddAccountChainSource"/> builds one like that); the source
    /// treats any redirect status as an error.</param>
    /// <param name="level">The level and repository this source trusts. The verifier expects this level.</param>
    /// <param name="homeDomain">The account server's copy (the home domain, whoiam.is), asked only when the repository
    /// can't be reached, times out or answers with an error; null for none. It must be at the same level, at another
    /// address, and serve documents at <c>keys/{accountId}</c> like the repository. Its answers pass the same checks and
    /// settle against the same cache, so it can't rewind a chain the repository served, or the other way round.</param>
    /// <param name="signatures">Verifies each entry's signature.</param>
    /// <param name="options">The cache, size and time limits.</param>
    /// <param name="time">The clock the cache ages by and the fetch deadline runs on. Its timestamp must only move forward, as
    /// <see cref="TimeProvider.System"/>'s does; if it reads earlier than before, the cached chain's age counts as unknown.</param>
    /// <exception cref="ArgumentException"><paramref name="level"/>, <paramref name="homeDomain"/> or
    /// <paramref name="options"/> can't be used.</exception>
    public HttpAccountChainSource(HttpClient http, RepositoryLevel level, RepositoryLevel? homeDomain, IDetachedSignatureVerifier signatures, HttpAccountChainSourceOptions options, TimeProvider time)
        : this(http, level, homeDomain, signatures, options, time, null)
    {
    }

    /// <summary>Builds the source with a home domain and a logger.</summary>
    /// <param name="http">The client the documents are fetched with; see the other constructors.</param>
    /// <param name="level">The level and repository this source trusts.</param>
    /// <param name="homeDomain">The home domain asked when the repository is down, or null.</param>
    /// <param name="signatures">Verifies each entry's signature.</param>
    /// <param name="options">The cache, size and time limits, and the level's relying parties.</param>
    /// <param name="time">The clock the cache ages by and the fetch deadline runs on. Its timestamp must only move forward, as
    /// <see cref="TimeProvider.System"/>'s does; if it reads earlier than before, the cached chain's age counts as unknown.</param>
    /// <param name="logger">Gets a warning when the home domain serves a document that doesn't read or is too large
    /// (bam.protocol#268); null for none.</param>
    /// <exception cref="ArgumentException"><paramref name="level"/>, <paramref name="homeDomain"/> or
    /// <paramref name="options"/> can't be used, or the relying-party policy is for another level.</exception>
    public HttpAccountChainSource(HttpClient http, RepositoryLevel level, RepositoryLevel? homeDomain, IDetachedSignatureVerifier signatures, HttpAccountChainSourceOptions options, TimeProvider time, ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(level);
        ArgumentNullException.ThrowIfNull(signatures);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        string? levelProblem = level.Problem();
        if (levelProblem is not null)
        {
            throw new ArgumentException(levelProblem, nameof(level));
        }

        string? homeProblem = homeDomain is null ? null
            : homeDomain.Problem()
            ?? (homeDomain.Level != level.Level ? "The home domain must be at the repository's level."
            : homeDomain.BaseUri == level.BaseUri ? "The home domain must be at another address than the repository."
            : null);
        if (homeProblem is not null)
        {
            throw new ArgumentException(homeProblem, nameof(homeDomain));
        }

        string? optionsProblem = options.Problem();
        if (optionsProblem is not null)
        {
            throw new ArgumentException(optionsProblem, nameof(options));
        }

        _http = http;
        _level = level;
        _homeDomain = homeDomain;
        _options = options;
        _time = time;
        IRelyingPartyPolicy relyingParties = options.RelyingParties
            ?? throw new ArgumentException("RelyingParties must not be null; use RelyingPartyPolicy.None for none.", nameof(options));
        if (relyingParties.Level is ProcessModes policyLevel && policyLevel != level.Level)
        {
            throw new ArgumentException($"The relying-party policy is for the {AccountKeyEntryCodec.LevelName(policyLevel)} level, not {AccountKeyEntryCodec.LevelName(level.Level)}.", nameof(options));
        }

        _logger = logger;
        _verifier = new AccountKeyChainVerifier(new AccountKeyChainOptions { ExpectedLevel = level.Level, MaximumEntries = options.MaximumEntries }, signatures, relyingParties);
        _push = new AccountKeyChainPush(_verifier);
    }

    /// <summary>The level this source trusts.</summary>
    public RepositoryLevel Level => _level;

    /// <summary>The home domain asked when the repository is down, or null.</summary>
    public RepositoryLevel? HomeDomain => _homeDomain;

    /// <summary>
    /// The clock every age is measured on: its wall time and its monotonic timestamp both (bam.protocol#283).
    /// <see cref="AccountChainSourceRegistration"/> uses <see cref="TimeProvider.System"/> unless the registry holds one.
    /// </summary>
    public TimeProvider Clock => _time;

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
    /// <returns>The verified chain, or why there is none. A found chain is the caller's own copy: writing into its
    /// envelopes changes nothing the source holds (bam.protocol#278).</returns>
    /// <exception cref="ArgumentException"><paramref name="accountId"/> isn't 64 lowercase hex digits.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<AccountChainLookup> LookupAsync(string accountId, long minimumHeadSeq, CancellationToken cancellationToken)
    {
        AccountChainLookup lookup = await LookupSharedAsync(accountId, minimumHeadSeq, cancellationToken).ConfigureAwait(false);
        return lookup is AccountChainLookup.Found found ? found with { Chain = Detached(found.Chain) } : lookup;
    }

    /// <summary>
    /// A copy of a chain whose envelopes are new arrays. The cache re-verifies its chains from their bytes (to repair an
    /// anchor a policy change broke, bam.protocol#273), so a caller that could write into them could strip the anchor a
    /// fork is rewound against; every found chain handed out is copied, including one several lookups shared.
    /// </summary>
    private static AccountKeyChain Detached(AccountKeyChain chain) =>
        new AccountKeyChain(chain.Envelopes.Select(envelope => (byte[])envelope.Clone()));

    /// <summary>
    /// The lookup, answered from the cache or the one fetch every lookup of the account shares. Its found chains may be
    /// the cache's own; <see cref="LookupAsync"/> copies them before they leave the source.
    /// </summary>
    private async Task<AccountChainLookup> LookupSharedAsync(string accountId, long minimumHeadSeq, CancellationToken cancellationToken)
    {
        Uri address = _level.DocumentUri(accountId);
        TaskCompletionSource<AccountChainLookup>? started = null;
        Task<AccountChainLookup> fetch;
        CachedChain? cached;
        lock (_gate)
        {
            Moment now = Now();
            _cache.TryGetValue(accountId, out cached);
            // Ages can't be shortened by setting the wall clock back, nor stretched by a monotonic clock that stops in sleep (bam.protocol#283).
            if (cached is not null && cached.State.HeadSeq >= minimumHeadSeq && Age(Confirmed(cached), now) < _options.CacheFor)
            {
                return FoundIn(cached);
            }

            if (_inFlight.TryGetValue(accountId, out Task<AccountChainLookup>? running))
            {
                fetch = running;
            }
            else
            {
                AccountChainLookup? replayed = Replay(accountId, cached, minimumHeadSeq, now);
                if (replayed is not null)
                {
                    return replayed;
                }

                started = new TaskCompletionSource<AccountChainLookup>(TaskCreationOptions.RunContinuationsAsynchronously);
                fetch = started.Task;
                _inFlight[accountId] = fetch;
            }
        }

        if (started is not null)
        {
            _ = FetchIntoAsync(accountId, address, cached, started);
        }

        AccountChainLookup outcome = await fetch.WaitAsync(cancellationToken).ConfigureAwait(false);
        return outcome is AccountChainLookup.Unavailable unavailable ? Fallback(accountId, minimumHeadSeq, unavailable.Message) : outcome;
    }

    /// <summary>
    /// Runs the one fetch the lookups for an account share, then, under the gate, remembers its answer and clears the
    /// in-flight slot in one step, so a lookup that arrives afterwards replays the answer instead of fetching again. The
    /// fetch runs on its own deadline, not a caller's token: a caller that gives up stops waiting, and the others still get
    /// the answer. It never faults; an unexpected exception reaches every waiting caller.
    /// </summary>
    private async Task FetchIntoAsync(string accountId, Uri address, CachedChain? cached, TaskCompletionSource<AccountChainLookup> started)
    {
        try
        {
            Fetched outcome = await FetchAsync(accountId, address, cached).ConfigureAwait(false);
            lock (_gate)
            {
                Moment asked = Now();
                Remember(accountId, new Asked(asked.Wall, asked.Stamp, outcome.Lookup is AccountChainLookup.Found ? null : outcome.Lookup, outcome.Behind));
                _inFlight.Remove(accountId);
            }

            started.SetResult(outcome.Lookup);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _inFlight.Remove(accountId);
            }

            started.SetException(ex);
        }
    }

    /// <summary>
    /// Asks the repository once and, when it is down and there is a home domain, the home domain once. An answer from
    /// neither comes back as <see cref="AccountChainLookup.Unavailable"/> whatever is cached; each caller then falls back
    /// for the seq it asked for. A refusal from the home domain stands (it fails closed); its 404 doesn't, since only the
    /// repository is asked to hold every account; nor does a home document that doesn't read or is too large, which says
    /// nothing about the account (bam.protocol#268): both are the same as the home domain being down, and the second is
    /// logged as a warning. Either source's older chain is answered with the cached one only within
    /// <see cref="HttpAccountChainSourceOptions.MaximumStaleFor"/> (<see cref="Unconfirmed"/>).
    /// </summary>
    private async Task<Fetched> FetchAsync(string accountId, Uri address, CachedChain? cached)
    {
        Fetched repository = await FetchFromAsync(_level, accountId, address, cached).ConfigureAwait(false);
        if (repository.Lookup is not AccountChainLookup.Unavailable down || _homeDomain is null)
        {
            return Unconfirmed(repository, $"The repository at {_level.BaseUri} served an older chain than the one held.");
        }

        Fetched home = await FetchFromAsync(_homeDomain, accountId, _homeDomain.DocumentUri(accountId), null).ConfigureAwait(false);
        switch (home.Lookup)
        {
            case AccountChainLookup.NotFound:
                return new Fetched(new AccountChainLookup.Unavailable($"{down.Message} The home domain at {_homeDomain.BaseUri} has no chain for the account."), false);
            case AccountChainLookup.Unavailable homeDown:
                return new Fetched(new AccountChainLookup.Unavailable($"{down.Message} {homeDown.Message}"), false);
            case AccountChainLookup.Refused { Code: AccountChainLookupRefusal.Malformed or AccountChainLookupRefusal.TooLarge } unusable:
                _logger?.AddEntry("The home domain at {0} answered 200 for account {1} with a document it can't use ({2}): {3}", LogEventType.Warning,
                    _homeDomain.BaseUri.ToString(), accountId, unusable.Code.ToString(), unusable.Message);
                return new Fetched(new AccountChainLookup.Unavailable($"{down.Message} The home domain at {_homeDomain.BaseUri} served a document it can't use ({unusable.Code})."), false);
            default:
                return Unconfirmed(home, $"{down.Message} The home domain at {_homeDomain.BaseUri} served an older chain than the one held.");
        }
    }

    /// <summary>
    /// Holds a source's older chain to the staleness limit. When <see cref="Settle"/> judged the fetched chain
    /// <see cref="AccountKeyPushResult.Behind"/> and answered with the cached chain, nothing confirmed the cached chain: a
    /// prefix says nothing about removals past its own head. So the cached chain stands in only while it is younger than
    /// <see cref="HttpAccountChainSourceOptions.MaximumStaleFor"/>, as it would for a source that couldn't answer; past it
    /// the lookup is unavailable. Only a Behind answer is held back: a chain this fetch stored, a 304 included, is never
    /// held back, however long the fetch took.
    /// </summary>
    private Fetched Unconfirmed(Fetched outcome, string message)
    {
        if (outcome.Behind && outcome.Confirmed is Moment confirmed && StaleSince(confirmed, Now()) is not null)
        {
            // Each caller's fallback then applies the same limit to the chain cached at that moment, and says how old it is.
            return new Fetched(new AccountChainLookup.Unavailable(message), true);
        }

        return outcome;
    }

    /// <summary>
    /// Asks one source once. <paramref name="revalidate"/> is the cached entry whose <c>ETag</c> goes in
    /// <c>If-None-Match</c>, or null to send none; only the repository's <c>ETag</c>s are kept, so the home domain is never
    /// sent one and its own isn't stored.
    /// </summary>
    private async Task<Fetched> FetchFromAsync(RepositoryLevel source, string accountId, Uri address, CachedChain? revalidate)
    {
        bool fromRepository = ReferenceEquals(source, _level);
        CachedChain? cached = revalidate;
        Moment now = Now();
        using CancellationTokenSource deadline = new CancellationTokenSource(_options.FetchTimeout, _time);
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
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            status = response.StatusCode;
            etag = response.Headers.ETag;
            if (status == HttpStatusCode.OK)
            {
                body = await ReadCappedAsync(response.Content, deadline.Token).ConfigureAwait(false);
                if (body is null)
                {
                    return new Fetched(new AccountChainLookup.Refused(AccountChainLookupRefusal.TooLarge, $"The document is over {_options.MaximumDocumentBytes} bytes."), false);
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            string why = ex is OperationCanceledException ? $"didn't answer within {_options.FetchTimeout}" : $"couldn't be reached: {ex.Message}";
            return new Fetched(new AccountChainLookup.Unavailable($"{(fromRepository ? "The repository" : "The home domain")} at {source.BaseUri} {why}."), false);
        }

        if (status == HttpStatusCode.NotModified && cached is not null)
        {
            return Settle(accountId, new AccountChainLookup.Found(cached.Chain, cached.State, true), cached.ETag, now);
        }

        if (status == HttpStatusCode.NotFound)
        {
            // The cached chain stays as the rewind anchor: an honest repository keeps every chain it accepted.
            return new Fetched(new AccountChainLookup.NotFound(), false);
        }

        if (status != HttpStatusCode.OK || body is null)
        {
            return new Fetched(new AccountChainLookup.Unavailable($"{(fromRepository ? "The repository" : "The home domain")} answered {(int)status} for {address}."), false);
        }

        AccountChainLookup checkedLookup = Check(accountId, body);
        return checkedLookup is AccountChainLookup.Found found ? Settle(accountId, found, fromRepository ? etag : null, now) : new Fetched(checkedLookup, false);
    }

    /// <summary>
    /// Answers without asking the repository when it was asked about this account within the last
    /// <see cref="HttpAccountChainSourceOptions.RefetchAfter"/> (<see cref="HttpAccountChainSourceOptions.NotFoundFor"/>
    /// after a 404). After a chain, only a lookup for a seq past the cached head is replayed, with the cached chain (which
    /// has no entry at that seq, so nothing verifies against it), held to <see cref="HttpAccountChainSourceOptions.MaximumStaleFor"/>
    /// like every answer from the cache (bam.protocol#279). A cached chain that reaches the seq only gets here once
    /// it is older than <see cref="HttpAccountChainSourceOptions.CacheFor"/>, and then the lookup asks, so the replay never
    /// stretches CacheFor (bam.protocol#261). After a chain judged <see cref="AccountKeyPushResult.Behind"/> (a lagging
    /// source), a lookup the cached chain reaches is answered from it as <see cref="Unconfirmed"/> would, without asking
    /// again, so a lagging repository costs one request per interval rather than one per lookup (bam.protocol#266); the
    /// interval runs from the Behind answer, while the cached chain keeps the time it was last confirmed. After a refusal
    /// the same refusal is replayed, and after an error the cached chain is used when it reaches the seq, as
    /// <see cref="Fallback"/> would. Null means ask. Called under the gate.
    /// </summary>
    private AccountChainLookup? Replay(string accountId, CachedChain? cached, long minimumHeadSeq, Moment now)
    {
        if (!_asked.TryGetValue(accountId, out LinkedListNode<KeyValuePair<string, Asked>>? node))
        {
            return null;
        }

        Asked asked = node.Value.Value;
        TimeSpan age = Age(new Moment(asked.At, asked.Stamp), now);
        TimeSpan interval = asked.Miss is AccountChainLookup.NotFound ? _options.NotFoundFor : _options.RefetchAfter;
        if (age >= interval)
        {
            return null;
        }

        return asked.Miss switch
        {
            null when asked.Behind => cached is not null && cached.State.HeadSeq < minimumHeadSeq ? Short(cached, $"An older chain than the one held was served at {asked.At:O}.", now)
                : Usable(cached, minimumHeadSeq, $"An older chain than the one held was served at {asked.At:O}.", now),
            null => cached is not null && cached.State.HeadSeq < minimumHeadSeq ? Short(cached, $"The repository's chain ended at seq {cached.State.HeadSeq} at {asked.At:O}.", now) : null,
            AccountChainLookup.Unavailable unavailable => Usable(cached, minimumHeadSeq, unavailable.Message, now),
            _ => asked.Miss,
        };
    }

    /// <summary>
    /// Remembers when the repository was last asked about an account and what it said, dropping answers too old to
    /// replay and then the oldest until fewer than <see cref="HttpAccountChainSourceOptions.MaximumCachedAccounts"/>
    /// remain, so unknown account ids can't grow it without bound. Called under the gate.
    /// </summary>
    private void Remember(string accountId, Asked asked)
    {
        if (_asked.Remove(accountId, out LinkedListNode<KeyValuePair<string, Asked>>? previous))
        {
            _askedOrder.Remove(previous);
        }

        TimeSpan longest = _options.NotFoundFor > _options.RefetchAfter ? _options.NotFoundFor : _options.RefetchAfter;
        if (longest <= TimeSpan.Zero)
        {
            return;
        }

        while (_askedOrder.First is LinkedListNode<KeyValuePair<string, Asked>> oldest
            && (Age(new Moment(oldest.Value.Value.At, oldest.Value.Value.Stamp), new Moment(asked.At, asked.Stamp)) >= longest || _askedOrder.Count >= _options.MaximumCachedAccounts))
        {
            _asked.Remove(oldest.Value.Key);
            _askedOrder.RemoveFirst();
        }

        _asked[accountId] = _askedOrder.AddLast(new KeyValuePair<string, Asked>(accountId, asked));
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
    /// Decides what a verified chain does to the cache, by <see cref="AccountKeyChainPush.Judge"/> against the entry cached
    /// now rather than the one the fetch started with.
    /// <list type="bullet">
    /// <item><see cref="AccountKeyPushResult.Extended"/> and <see cref="AccountKeyPushResult.Settled"/> replace the cached
    /// chain, with this fetch's time and <c>ETag</c>.</item>
    /// <item><see cref="AccountKeyPushResult.AlreadyHeld"/> (the same chain, a 304 included) renews it: the same chain and
    /// this fetch's time, with this fetch's <c>ETag</c>, or the cached one when this fetch has none (the home domain's
    /// are never kept), since the bytes are the same.</item>
    /// <item><see cref="AccountKeyPushResult.Behind"/> is answered with the cached chain, left as it is, and marked Behind
    /// for <see cref="Unconfirmed"/> and <see cref="Replay"/>.</item>
    /// <item><see cref="AccountKeyPushResult.Fork"/> and <see cref="AccountKeyPushResult.ConflictBelowHead"/> are
    /// <see cref="AccountChainLookupRefusal.Rewound"/>, and the cached chain is kept.</item>
    /// </list>
    /// The cached chain is verified again first (<see cref="Verifiable"/>), on every fetch, a 304 included, so a chain
    /// that stopped verifying is never renewed. <c>Judge</c> verifies chains too, so both run outside the gate, which
    /// every account shares; a fetched chain with the cached head short-cuts to AlreadyHeld without <c>Judge</c>. The answer is applied under the gate only if the cached entry is still the one it was judged
    /// against, and otherwise judged again. Fetches for one account share one request, so that doesn't happen today: it is
    /// defence in depth against a later change that lets them overlap.
    /// </summary>
    private Fetched Settle(string accountId, AccountChainLookup.Found found, EntityTagHeaderValue? etag, Moment now)
    {
        for (int attempt = 0; attempt < MaximumSettleAttempts; attempt++)
        {
            CachedChain? current = Cached(accountId);
            CachedChain? anchor = current is null ? null : Verifiable(accountId, current);
            AccountKeyPushResult judged = anchor is null ? Fresh(current, found)
                : Same(anchor, found) ? new AccountKeyPushResult.AlreadyHeld()
                : JudgeOrUnavailable(anchor, found);
            lock (_gate)
            {
                _cache.TryGetValue(accountId, out CachedChain? live);
                if (!ReferenceEquals(live, current))
                {
                    continue;
                }

                if (!ReferenceEquals(anchor, current))
                {
                    current = Replace(accountId, current!, anchor);
                }

                return Apply(accountId, current, judged, found, etag, now);
            }
        }

        return new Fetched(new AccountChainLookup.Unavailable("The cached chain kept changing while the fetched one was judged."), false);
    }

    /// <summary>Applies a judged answer to the cache. Called under the gate, with the entry the answer was judged against.</summary>
    private Fetched Apply(string accountId, CachedChain? current, AccountKeyPushResult judged, AccountChainLookup.Found found, EntityTagHeaderValue? etag, Moment now)
    {
        switch (judged)
        {
            case AccountKeyPushResult.Extended or AccountKeyPushResult.Settled or AccountKeyPushResult.AlreadyHeld:
                EntityTagHeaderValue? kept = judged is AccountKeyPushResult.AlreadyHeld ? etag ?? current?.ETag : etag;
                CachedChain entry = new CachedChain(found.Chain, found.State, kept, now.Wall, now.Stamp, Bytes(found.Chain));
                Store(accountId, current, entry);
                return new Fetched(found with { FetchedAt = entry.FetchedAt }, false);
            case AccountKeyPushResult.Behind:
                return new Fetched(FoundIn(current!), true, Confirmed(current!));
            case AccountKeyPushResult.Fork fork:
                return new Fetched(new AccountChainLookup.Refused(AccountChainLookupRefusal.Rewound, $"The chain forks from the one already verified (head {current!.State.HeadSeq}) at seq {fork.ForkSeq}, and no settle decides it."), false);
            case AccountKeyPushResult.ConflictBelowHead conflict:
                return new Fetched(new AccountChainLookup.Refused(AccountChainLookupRefusal.Rewound, $"The chain's entry at seq {conflict.Seq} is signed by a device the chain already verified (head {current!.State.HeadSeq}) removed."), false);
            case AccountKeyPushResult.Refused refused:
                return new Fetched(new AccountChainLookup.Refused(AccountChainLookupRefusal.Unverified, $"The chain was refused at seq {refused.Seq}: {refused.Code}."), false);
            case Undecided undecided:
                return new Fetched(new AccountChainLookup.Unavailable(undecided.Message), false);
            default:
                throw new InvalidOperationException($"Unexpected push result {judged.GetType().Name}.");
        }
    }

    /// <summary>
    /// The cached chain as it verifies now. It verified when it was stored, under this source's verifier, but a
    /// relying-party policy can change what verifies (bam.protocol#252's repair handoff). A chain that no longer verifies
    /// is cut back to the entries before the one refused, which still verify and still anchor the account; the cut is
    /// logged as a warning. When genesis itself is refused nothing is left, and the fetched chain is judged as if none
    /// were cached. Runs outside the gate.
    /// </summary>
    private CachedChain? Verifiable(string accountId, CachedChain cached)
    {
        if (_verifier.Verify(cached.Chain) is not AccountKeyVerification.Refused refused)
        {
            return cached;
        }

        string seq = refused.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (refused.Seq > 0)
        {
            AccountKeyChain prefix = new AccountKeyChain(cached.Chain.Envelopes.Take((int)refused.Seq));
            if (_verifier.Verify(prefix) is AccountKeyVerification.Verified verified)
            {
                _logger?.AddEntry("The cached chain for account {0} no longer verifies at seq {1} ({2}); it is cut back to the {3} entries before it.", LogEventType.Warning,
                    accountId, seq, refused.Code.ToString(), seq);
                return new CachedChain(prefix, verified.State, null, cached.FetchedAt, cached.Confirmed, Bytes(prefix));
            }
        }

        _logger?.AddEntry("The cached chain for account {0} no longer verifies at seq {1} ({2}), and no part of it does; it is dropped, and the account has no anchor until a chain verifies.", LogEventType.Warning,
            accountId, seq, refused.Code.ToString());
        return null;
    }

    /// <summary>
    /// The answer when no cached chain anchors the fetched one: Extended when nothing was cached. When the cached chain
    /// was dropped (see <see cref="Verifiable"/>), the fetched chain is verified first, because a 304 or a same-head
    /// answer is the cached chain itself, which hasn't been checked under the verifier as it is now.
    /// </summary>
    private AccountKeyPushResult Fresh(CachedChain? current, AccountChainLookup.Found found)
    {
        if (current is null)
        {
            return new AccountKeyPushResult.Extended(found.State, 0);
        }

        return _verifier.Verify(found.Chain) switch
        {
            AccountKeyVerification.Verified verified => new AccountKeyPushResult.Extended(verified.State, 0),
            AccountKeyVerification.Refused refused => new AccountKeyPushResult.Refused(refused.Code, refused.Seq, refused.Message),
            _ => throw new InvalidOperationException("Unexpected verification result."),
        };
    }

    /// <summary>
    /// <see cref="AccountKeyChainPush.Judge"/>, which throws <see cref="ArgumentException"/> when the anchor doesn't verify.
    /// It just did in <see cref="Verifiable"/>, so this can only happen with a verifier or policy that answers differently
    /// from one call to the next; the lookup is then unavailable and the cache is left as it is.
    /// </summary>
    private AccountKeyPushResult JudgeOrUnavailable(CachedChain anchor, AccountChainLookup.Found found)
    {
        try
        {
            return _push.Judge(anchor.Chain, found.Chain);
        }
        catch (ArgumentException ex)
        {
            return new Undecided($"The cached chain verified and then didn't, so the fetched chain couldn't be judged: {ex.Message}");
        }
    }

    /// <summary>Puts the repaired anchor in place of the cached entry, or removes the entry when nothing of it verified. Called under the gate.</summary>
    private CachedChain? Replace(string accountId, CachedChain current, CachedChain? anchor)
    {
        if (anchor is not null)
        {
            Store(accountId, current, anchor);
            return anchor;
        }

        _cache.Remove(accountId);
        _cachedBytes -= current.Bytes;
        return null;
    }

    /// <summary>A judgement that couldn't be made; <see cref="Apply"/> answers it as unavailable.</summary>
    private sealed record Undecided(string Message) : AccountKeyPushResult
    {
        public override bool Accepted => false;
    }

    private static bool Same(CachedChain cached, AccountChainLookup.Found found) =>
        cached.State.HeadSeq == found.State.HeadSeq && cached.State.HeadHash == found.State.HeadHash;

    /// <summary>
    /// Answers a lookup the repository couldn't, from the chain cached now when it reaches the seq asked for. Reading the
    /// cache now rather than when the fetch started is defence in depth, as in <see cref="Settle"/>.
    /// </summary>
    private AccountChainLookup Fallback(string accountId, long minimumHeadSeq, string message) =>
        Usable(Cached(accountId), minimumHeadSeq, message, Now());

    /// <summary>
    /// A cached chain standing in for a source that couldn't answer: used when it reaches the seq and the repository or
    /// the home domain confirmed it within <see cref="HttpAccountChainSourceOptions.MaximumStaleFor"/>; otherwise the lookup is
    /// unavailable, with <paramref name="message"/> saying why.
    /// </summary>
    private AccountChainLookup Usable(CachedChain? cached, long minimumHeadSeq, string message, Moment now)
    {
        if (cached is null || cached.State.HeadSeq < minimumHeadSeq)
        {
            return new AccountChainLookup.Unavailable(message);
        }

        return Short(cached, message, now);
    }

    /// <summary>
    /// A replayed answer short of the seq asked for: the cached chain as the repository last confirmed it, so the caller
    /// sees how far it reaches, held to <see cref="HttpAccountChainSourceOptions.MaximumStaleFor"/> like every answer from
    /// the cache (bam.protocol#279).
    /// </summary>
    private AccountChainLookup Short(CachedChain cached, string message, Moment now) =>
        Stale(cached, now) is TimeSpan stale
            ? new AccountChainLookup.Unavailable($"{message} The cached chain was last confirmed at {cached.FetchedAt:O}, not within MaximumStaleFor ({stale}) of now ({now.Wall:O}).")
            : FoundIn(cached);

    /// <summary>The staleness limit, when the cached chain was confirmed at least that long ago; otherwise null.</summary>
    private TimeSpan? Stale(CachedChain cached, Moment now) => StaleSince(Confirmed(cached), now);

    /// <summary><see cref="Stale"/> for a chain confirmed at <paramref name="confirmed"/>.</summary>
    private TimeSpan? StaleSince(Moment confirmed, Moment now) =>
        _options.MaximumStaleFor is TimeSpan stale && Age(confirmed, now) >= stale ? stale : null;

    /// <summary>
    /// The current wall time, for messages and <see cref="AccountChainLookup.Found.FetchedAt"/>, with a monotonic reading
    /// taken beside it; every age uses both (<see cref="Age"/>, bam.protocol#283).
    /// </summary>
    private Moment Now() => new Moment(_time.GetUtcNow(), _time.GetTimestamp());

    /// <summary>
    /// The time elapsed since <paramref name="since"/>: the larger of the monotonic time elapsed and the wall-clock time
    /// elapsed, a wall clock that reads earlier than it did then counting as none (bam.protocol#283). Setting the wall clock
    /// back can't make a cached chain young, even after it catches up, because the monotonic clock kept counting; and a
    /// monotonic clock that stops while the machine sleeps (CLOCK_MONOTONIC on Linux and macOS) can't either, because the
    /// wall clock kept counting. Either clock can only make the reader ask sooner. A timestamp that reads earlier than it
    /// did then breaks <see cref="TimeProvider.GetTimestamp"/>'s contract (an injected provider can); the age is then
    /// unknown, so neither fresh nor within any limit, as bam.protocol#280 had it.
    /// </summary>
    private TimeSpan Age(Moment since, Moment now)
    {
        TimeSpan monotonic = _time.GetElapsedTime(since.Stamp, now.Stamp);
        if (monotonic < TimeSpan.Zero)
        {
            return TimeSpan.MaxValue;
        }

        TimeSpan wall = now.Wall - since.Wall;
        return wall > monotonic ? wall : monotonic;
    }

    /// <summary>When the repository or home domain last confirmed <paramref name="cached"/>.</summary>
    private static Moment Confirmed(CachedChain cached) => new Moment(cached.FetchedAt, cached.Confirmed);

    private static AccountChainLookup.Found FoundIn(CachedChain cached) =>
        new AccountChainLookup.Found(cached.Chain, cached.State, true) { FetchedAt = cached.FetchedAt };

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
            KeyValuePair<string, CachedChain> oldest = _cache.MinBy(pair => pair.Value.Confirmed);
            _cache.Remove(oldest.Key);
            _cachedBytes -= oldest.Value.Bytes;
        }

        _cache[accountId] = entry;
        _cachedBytes += entry.Bytes;
    }

    private static long Bytes(AccountKeyChain chain) => chain.Envelopes.Sum(envelope => (long)envelope.Length);

    /// <summary>When the repository was last asked about an account, its answer when that wasn't a chain, and whether the
    /// chain it served was behind the cached one.</summary>
    private sealed record Asked(DateTimeOffset At, long Stamp, AccountChainLookup? Miss, bool Behind);

    /// <summary>One fetch's answer, and whether it was the cached chain answering for a source that served an older one.</summary>
    /// <summary>A fetch's answer. <c>Confirmed</c> is the held chain's monotonic reading when the answer is Behind.</summary>
    private sealed record Fetched(AccountChainLookup Lookup, bool Behind, Moment? Confirmed = null);

    /// <summary>A cached chain. <c>FetchedAt</c> is wall time, for messages; <c>Confirmed</c> is the monotonic reading beside it; its age uses both (<see cref="Age"/>).</summary>
    private sealed record CachedChain(AccountKeyChain Chain, AccountKeyState State, EntityTagHeaderValue? ETag, DateTimeOffset FetchedAt, long Confirmed, long Bytes);

    /// <summary>A moment: wall time, and a <see cref="TimeProvider.GetTimestamp"/> reading taken beside it.</summary>
    private readonly record struct Moment(DateTimeOffset Wall, long Stamp);
}
