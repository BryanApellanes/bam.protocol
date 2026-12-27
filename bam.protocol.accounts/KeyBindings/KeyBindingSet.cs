namespace Bam.Protocol.Accounts;

/// <summary>A publisher's limits on one account's binding log (design §4, Limits).</summary>
public sealed record KeyBindingLimits
{
    /// <summary>The most entries an account holds, not counting binds that can never be live.</summary>
    public int MaximumEntries { get; init; } = 512;

    /// <summary>The most origin binds one device holds, not counting re-signs or binds that can never be live.</summary>
    public int MaximumBindsPerDevice { get; init; } = 32;

    /// <summary>The room kept for unbinds when the log is nearly full: binds are refused once the log holds
    /// <see cref="MaximumEntries"/> minus this.</summary>
    public int UnbindReserve { get; init; } = 32;

    /// <summary>The most unbinds a publisher stores from sync, on top of its own, before it refuses more and alerts.</summary>
    public int MaximumCopiedUnbinds { get; init; } = 128;

    /// <summary>The most receipts kept for one unbind. Past it, a receipt that verifies replaces one that doesn't, and
    /// any other is dropped, so a peer can't fill storage with receipts or crowd out a good one.</summary>
    public int MaximumReceiptsPerUnbind { get; init; } = 4;
}

/// <summary>An entry as a publisher stores it: the envelope, and whether a device pushed it or the sync job copied it.
/// A publisher reloads its log with these, so its limits on copied entries hold across a restart.</summary>
/// <param name="Envelope">The entry's envelope.</param>
/// <param name="Source">Where it came from.</param>
public sealed record StoredKeyBindingEntry(byte[] Envelope, KeyBindingSource Source);

/// <summary>Where an entry offered to a publisher came from.</summary>
public enum KeyBindingSource
{
    /// <summary>Pushed by the person's device: its signer must be current at the publisher's chain head.</summary>
    Push = 1,

    /// <summary>Copied from the other publisher by the sync job: stored even if its signer has since been removed.</summary>
    Copy = 2,
}

/// <summary>Why a publisher refused an entry.</summary>
public enum KeyBindingRefusal
{
    /// <summary>Not refused.</summary>
    None = 0,

    /// <summary>The envelope, payload or signature isn't a valid signed entry.</summary>
    Malformed,

    /// <summary>The entry names another account or level.</summary>
    WrongAccount,

    /// <summary>The signer isn't a current device key at the publisher's chain head.</summary>
    SignerNotCurrent,

    /// <summary>A Software device key may not bind (owner Q6).</summary>
    SoftwareKeyCannotBind,

    /// <summary>A Software device key may not unbind (D8): it can't remove what only hardware keys can add.</summary>
    SoftwareKeyCannotUnbind,

    /// <summary>Prod binds wait for device attestation (bam.maui#116), because protection is self-reported until then.</summary>
    BindAwaitsAttestation,

    /// <summary>A bind's possession proof doesn't verify, or there's no verifier for its kind.</summary>
    ProofInvalid,

    /// <summary>Another origin bind already carries this nonce. Only a pushed bind is refused for it; a copied one is
    /// stored, so a reader sees both and voids both (rule 3).</summary>
    DuplicateNonce,

    /// <summary>A re-signed bind names a bind the publisher doesn't hold.</summary>
    UnknownReplaces,

    /// <summary>A re-signed bind changes its target's key, proof or acknowledgements.</summary>
    ResignChanged,

    /// <summary>The publisher doesn't hold a bind of the unbind's fingerprint yet.</summary>
    BindNotFound,

    /// <summary>Every bind of the fingerprint is already revoked. Only a pushed unbind is refused for it; a copied one is
    /// stored, so two publishers that each took an unbind of the same key converge.</summary>
    DuplicateUnbind,

    /// <summary>A copied unbind whose signer isn't a listed hardware key came without a receipt.</summary>
    UnbindNotHonourable,

    /// <summary>The log is nearly full; binds are refused before unbinds.</summary>
    LogFull,

    /// <summary>The device holds as many binds as it may.</summary>
    DeviceFull,

    /// <summary>The publisher holds as many copied unbinds as it may; an admin alert follows.</summary>
    CopiedUnbindsFull,
}

/// <summary>What happened to an offered entry.</summary>
public enum KeyBindingAcceptanceOutcome
{
    /// <summary>Stored.</summary>
    Accepted = 1,

    /// <summary>The publisher already held it.</summary>
    Held = 2,

    /// <summary>Refused; see <see cref="KeyBindingAcceptance.Refusal"/>.</summary>
    Refused = 3,
}

/// <summary>A publisher's answer to an offered entry.</summary>
/// <param name="Outcome">Accepted, held already, or refused.</param>
/// <param name="Refusal">Why it was refused, when refused.</param>
/// <param name="Hash">The entry's name, when it decoded.</param>
/// <param name="Message">For people.</param>
public sealed record KeyBindingAcceptance(KeyBindingAcceptanceOutcome Outcome, KeyBindingRefusal Refusal, string? Hash, string Message)
{
    /// <summary>
    /// True for an accepted or held unbind the publisher holds no receipt for. The publisher must then issue its own
    /// receipt and store it (offer the unbind again with it): without one, the unbind stops counting if a settle later
    /// discards its signer's branch, and the key comes back.
    /// </summary>
    public bool NeedsReceipt { get; init; }
}

/// <summary>Whether a bind counts at the reader's chain head, and if not, why.</summary>
public enum KeyBindingStatus
{
    /// <summary>Live: listed in <c>.keys</c>.</summary>
    Live = 1,

    /// <summary>An honoured unbind it doesn't acknowledge revokes it or a bind it replaces.</summary>
    Revoked,

    /// <summary>Its own signer isn't a current Hardware device key.</summary>
    SignerNotCurrent,

    /// <summary>A bind in its replaces chain was signed by a key that isn't a listed Hardware key, or was compromised.</summary>
    AncestorNotTrusted,

    /// <summary>A bind in its replaces chain is unknown, or the chain loops or is too long: it fails closed.</summary>
    UnknownAncestor,

    /// <summary>A re-signed bind in its chain changes its target's key, proof or acknowledgements.</summary>
    ResignChanged,

    /// <summary>Its origin's possession proof doesn't verify, or another origin with a valid proof carries the same nonce.</summary>
    ProofInvalid,

    /// <summary>Prod binds wait for device attestation (bam.maui#116).</summary>
    AwaitsAttestation,
}

/// <summary>
/// An account's binding log as a set of signed entries and receipts, named by hash. Two publishers' sets join with
/// <see cref="Union"/>; <see cref="OnlyIn"/> shows what one holds that the other doesn't, so lag is visible.
/// </summary>
public sealed class KeyBindingSet
{
    private readonly Dictionary<string, SignedKeyBindingEntry> _entries = new Dictionary<string, SignedKeyBindingEntry>(StringComparer.Ordinal);
    private readonly Dictionary<string, KeyBindingSource> _sources = new Dictionary<string, KeyBindingSource>(StringComparer.Ordinal);
    private readonly Dictionary<string, List<UnbindReceipt>> _receipts = new Dictionary<string, List<UnbindReceipt>>(StringComparer.Ordinal);
    private readonly List<KeyBindingAcceptance> _unreadable = new List<KeyBindingAcceptance>();

    /// <summary>The entries, by name.</summary>
    public IReadOnlyDictionary<string, SignedKeyBindingEntry> Entries => _entries;

    /// <summary>Every receipt held, for every unbind.</summary>
    public IEnumerable<UnbindReceipt> Receipts => _receipts.Values.SelectMany(list => list);

    /// <summary>Entries and receipts that were offered to <see cref="KeyBindingLog.Read(IEnumerable{StoredKeyBindingEntry}, IEnumerable{UnbindReceipt})"/>
    /// and couldn't be read, with why.</summary>
    public IReadOnlyList<KeyBindingAcceptance> Unreadable => _unreadable;

    /// <summary>How many unbinds were stored from sync rather than pushed, counted from the stored entries.</summary>
    public int CopiedUnbinds => _entries.Values.Count(entry => entry.Entry.Op == KeyBindingOp.Unbind && SourceOf(entry.Hash) == KeyBindingSource.Copy);

    /// <summary>The names of the unbinds held with no receipt, ascending. A publisher issues and stores a receipt for
    /// each (see <see cref="KeyBindingAcceptance.NeedsReceipt"/>).</summary>
    public IReadOnlyList<string> UnbindsWithoutReceipt => _entries.Values
        .Where(entry => entry.Entry.Op == KeyBindingOp.Unbind && ReceiptsFor(entry.Hash).Count == 0)
        .Select(entry => entry.Hash).OrderBy(hash => hash, StringComparer.Ordinal).ToArray();

    /// <summary>Where a held entry came from, or null for one the set doesn't hold.</summary>
    /// <param name="hash">The entry's name.</param>
    /// <returns>Pushed or copied.</returns>
    public KeyBindingSource? SourceOf(string hash) => _sources.TryGetValue(hash, out KeyBindingSource source) ? source : null;

    /// <summary>The receipts held for an unbind.</summary>
    /// <param name="unbindHash">The unbind's name.</param>
    /// <returns>Its receipts.</returns>
    public IReadOnlyList<UnbindReceipt> ReceiptsFor(string unbindHash) => _receipts.TryGetValue(unbindHash, out List<UnbindReceipt>? list) ? list : Array.Empty<UnbindReceipt>();

    /// <summary>A new set holding every entry and receipt of this one and <paramref name="other"/>.</summary>
    /// <param name="other">The other publisher's set.</param>
    /// <returns>The union.</returns>
    public KeyBindingSet Union(KeyBindingSet other)
    {
        ArgumentNullException.ThrowIfNull(other);
        KeyBindingSet union = new KeyBindingSet();
        foreach (KeyBindingSet set in new[] { this, other })
        {
            foreach (SignedKeyBindingEntry entry in set._entries.Values)
            {
                union.Add(entry, set._sources[entry.Hash]);
            }

            foreach (UnbindReceipt receipt in set.Receipts)
            {
                union.AddReceipt(receipt);
            }
        }

        return union;
    }

    /// <summary>The names of the entries this set holds that <paramref name="other"/> doesn't.</summary>
    /// <param name="other">The other set.</param>
    /// <returns>The names, ascending.</returns>
    public IReadOnlyList<string> OnlyIn(KeyBindingSet other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return _entries.Keys.Where(hash => !other._entries.ContainsKey(hash)).OrderBy(hash => hash, StringComparer.Ordinal).ToArray();
    }

    internal void Add(SignedKeyBindingEntry entry, KeyBindingSource source)
    {
        if (_entries.TryAdd(entry.Hash, entry))
        {
            _sources[entry.Hash] = source;
        }
    }

    internal void ReplaceReceipt(UnbindReceipt held, UnbindReceipt replacement)
    {
        List<UnbindReceipt> list = _receipts[held.UnbindHash];
        list[list.IndexOf(held)] = replacement;
    }

    internal void AddReceipt(UnbindReceipt receipt)
    {
        if (!_receipts.TryGetValue(receipt.UnbindHash, out List<UnbindReceipt>? list))
        {
            list = new List<UnbindReceipt>();
            _receipts[receipt.UnbindHash] = list;
        }

        if (!list.Any(held => held.Publisher == receipt.Publisher && held.PublisherKeyFingerprint == receipt.PublisherKeyFingerprint && held.Signature.AsSpan().SequenceEqual(receipt.Signature)))
        {
            list.Add(receipt);
        }
    }

    internal void Unread(KeyBindingAcceptance refusal) => _unreadable.Add(refusal);
}

/// <summary>A log judged at a reader's chain head.</summary>
public sealed class KeyBindingJudgement
{
    private readonly Dictionary<string, KeyBindingStatus> _statuses;

    internal KeyBindingJudgement(Dictionary<string, KeyBindingStatus> statuses, IReadOnlyList<SignedKeyBindingEntry> live, IReadOnlyList<string> honouredUnbinds, IReadOnlyList<string> warnings)
    {
        _statuses = statuses;
        LiveEntries = live;
        HonouredUnbinds = honouredUnbinds;
        Warnings = warnings;
    }

    /// <summary>The live binds, by fingerprint then name.</summary>
    public IReadOnlyList<SignedKeyBindingEntry> LiveEntries { get; }

    /// <summary>The names of the unbinds the reader honours.</summary>
    public IReadOnlyList<string> HonouredUnbinds { get; }

    /// <summary>For people: unbinds honoured on a receipt that didn't verify, and similar fail-safe choices.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>The live binds' entries, one per fingerprint: what <c>.keys</c> lists.</summary>
    /// <returns>The live keys.</returns>
    public IReadOnlyList<KeyBindingEntry> Live() => LiveEntries.GroupBy(entry => entry.Entry.Fingerprint, StringComparer.Ordinal).Select(group => group.First().Entry).ToArray();

    /// <summary>A bind's status, or null for a name that isn't a bind in the set.</summary>
    /// <param name="bindHash">The bind's name.</param>
    /// <returns>Its status.</returns>
    public KeyBindingStatus? StatusOf(string bindHash) => _statuses.TryGetValue(bindHash, out KeyBindingStatus status) ? status : null;
}
