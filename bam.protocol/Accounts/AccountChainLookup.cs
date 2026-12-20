namespace Bam.Protocol.Accounts;

/// <summary>Why <see cref="HttpAccountChainSource"/> refused a document the repository sent.</summary>
public enum AccountChainLookupRefusal
{
    /// <summary>Not a refusal.</summary>
    None = 0,

    /// <summary>The response was bigger than <see cref="HttpAccountChainSourceOptions.MaximumDocumentBytes"/>.</summary>
    TooLarge = 1,

    /// <summary>The document didn't read (<see cref="KeyHistoryDocumentCodec.Decode"/>).</summary>
    Malformed = 2,

    /// <summary>The document is for another level than the one this source trusts.</summary>
    WrongLevel = 3,

    /// <summary>The document, or the chain in it, is for another account than the one asked for.</summary>
    WrongAccount = 4,

    /// <summary>The envelopes didn't verify from genesis; the message carries the chain refusal and its seq.</summary>
    Unverified = 5,

    /// <summary>The envelopes verified, but the document's head or key lines say something else.</summary>
    ProjectionDisagrees = 6,

    /// <summary>
    /// The chain differs from the one this source already verified for the account at or below the lower of the two
    /// heads: neither extends the other. A repository could hide a removal that way, so the cached chain is kept. (A
    /// chain that is merely shorter isn't refused: the lookup is answered with the cached chain.)
    /// </summary>
    Rewound = 7,
}

/// <summary>
/// What <see cref="HttpAccountChainSource.LookupAsync"/> found. A chain is only ever returned after it verified from
/// genesis at this source's level; everything else is a typed outcome, never an exception for what the repository
/// sent.
/// </summary>
public abstract record AccountChainLookup
{
    private AccountChainLookup()
    {
    }

    /// <summary>A chain that verified, and the state it folded to.</summary>
    /// <param name="Chain">The verified chain.</param>
    /// <param name="State">Its state at the head.</param>
    /// <param name="FromCache">True when it came from the cache rather than this lookup's fetch.</param>
    public sealed record Found(AccountKeyChain Chain, AccountKeyState State, bool FromCache) : AccountChainLookup
    {
        /// <summary>
        /// When the repository or the home domain last confirmed this chain (a 200 or 304 that left it cached), so a verify page can say how
        /// old its key list is (bam.protocol#249). Default when the source doesn't track it.
        /// </summary>
        public DateTimeOffset FetchedAt { get; init; }
    }

    /// <summary>The repository has no chain for the account.</summary>
    public sealed record NotFound : AccountChainLookup;

    /// <summary>The repository sent something this source won't use.</summary>
    /// <param name="Code">Why.</param>
    /// <param name="Message">Why, for people and logs.</param>
    public sealed record Refused(AccountChainLookupRefusal Code, string Message) : AccountChainLookup;

    /// <summary>The repository couldn't be reached or answered with an error, and no cached chain reaches the seq asked for.</summary>
    /// <param name="Message">What went wrong, for people and logs.</param>
    public sealed record Unavailable(string Message) : AccountChainLookup;
}
