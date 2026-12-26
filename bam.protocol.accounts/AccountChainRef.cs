namespace Bam.Protocol.Accounts;

/// <summary>
/// Where in an account key chain a certificate's key was listed (threeheadz-tracker#45, "SKIP certificates";
/// socialkeyinfrastructure.io#75, rules 2 and 3): the account id, the seq of the <c>genesis</c> or <c>add-device</c>
/// entry that listed the key, and the SHA-256 of that entry's envelope.
/// </summary>
/// <param name="AccountId">The account id: 64 lowercase hex digits.</param>
/// <param name="Seq">The seq of the entry that listed the key.</param>
/// <param name="EnvelopeHash">That entry's envelope hash: 64 lowercase hex digits, as <see cref="AccountKeyState.HashAt"/> gives it.</param>
public sealed record AccountChainRef(string AccountId, long Seq, string EnvelopeHash);

/// <summary>How <see cref="AccountKeyState.ResolveChainRef"/> found a <see cref="AccountChainRef"/>.</summary>
public enum AccountChainRefResolution
{
    /// <summary>The entry exists, its envelope hash matches, and it is the entry that listed the key.</summary>
    Resolved = 0,

    /// <summary>The reference names another account.</summary>
    WrongAccount = 1,

    /// <summary>The chain has no entry at that seq.</summary>
    NoSuchEntry = 2,

    /// <summary>The entry at that seq has another envelope hash.</summary>
    HashMismatch = 3,

    /// <summary>The chain never listed the key, or listed it at another seq.</summary>
    KeyNotListedThere = 4,
}
