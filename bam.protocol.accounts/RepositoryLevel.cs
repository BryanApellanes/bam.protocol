namespace Bam.Protocol.Accounts;

/// <summary>
/// Which key repository a reader trusts for a level, and whose receipts count there (threeheadz-tracker#62 Q6 and Q12;
/// bam.protocol#124). Each level (dev, test, prod) has its own repository; a reader refuses another level's chain.
/// There is no default level: a host names the level it runs at, and the chain verifier's
/// <see cref="AccountKeyChainOptions.ExpectedLevel"/> is set from it.
/// </summary>
/// <param name="Level">The level: dev, test or prod.</param>
/// <param name="BaseUri">The repository's base address, ending in <c>/</c>; documents are at <c>keys/{accountId}</c>
/// under it. HTTPS, or HTTP to a loopback host for local work.</param>
/// <param name="TrustedReceiptDomains">The domains whose <c>BAM-RECEIPT-1</c> receipts a verifier at this level counts.
/// Read by the receipt-time implementation that comes with bam.protocol#199.</param>
public sealed record RepositoryLevel(ProcessModes Level, Uri BaseUri, IReadOnlyList<string> TrustedReceiptDomains)
{
    /// <summary>Why this level can't be used, or null when it can.</summary>
    /// <returns>The problem, for people, or null.</returns>
    public string? Problem()
    {
        if (!AccountKeyEntryCodec.IsLevel(Level))
        {
            return "Level must be dev, test or prod.";
        }

        if (BaseUri is null || !BaseUri.IsAbsoluteUri)
        {
            return "BaseUri must be an absolute address.";
        }

        if (!(BaseUri.Scheme == Uri.UriSchemeHttps || (BaseUri.Scheme == Uri.UriSchemeHttp && BaseUri.IsLoopback)))
        {
            return "BaseUri must be HTTPS, or HTTP to a loopback host.";
        }

        if (!BaseUri.AbsolutePath.EndsWith('/') || BaseUri.Query.Length != 0 || BaseUri.Fragment.Length != 0 || BaseUri.UserInfo.Length != 0)
        {
            return "BaseUri must end in / and carry no query, fragment or user info.";
        }

        if (TrustedReceiptDomains is null || TrustedReceiptDomains.Any(domain => domain is null || !AccountKeyText.IsRpId(domain)))
        {
            return "TrustedReceiptDomains must be a list of lowercase domain names.";
        }

        return null;
    }

    /// <summary>The address of an account's key history document.</summary>
    /// <param name="accountId">The account id: 64 lowercase hex digits.</param>
    /// <returns>The address.</returns>
    /// <exception cref="ArgumentException"><paramref name="accountId"/> isn't 64 lowercase hex digits.</exception>
    public Uri DocumentUri(string accountId)
    {
        if (accountId is null || !AccountKeyText.IsHex64(accountId))
        {
            throw new ArgumentException("An account id is 64 lowercase hex digits.", nameof(accountId));
        }

        return new Uri(BaseUri, "keys/" + accountId);
    }
}
