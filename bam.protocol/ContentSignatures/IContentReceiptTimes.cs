
namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// Reads a trusted domain's receipt time for a signed payload (spec/content-signature.md, "Time"). A receipt counts only
/// when it verifies, comes from a domain the verifier trusts, and is bound to the SHA-256 of the envelope's payload bytes
/// (part 1), never to the content's hash. The <c>BAM-RECEIPT-1</c> format is bam.protocol#103 part D's; until it has
/// code, <see cref="NoTrustedReceipts"/> is the only implementation, and part D plugs in here without changing the
/// rules.
/// </summary>
public interface IContentReceiptTimes
{
    /// <summary>The earliest trusted receipt time for this check's payload.</summary>
    /// <param name="check">What the content-signature verifier established, receipts included.</param>
    /// <param name="cancellationToken">Cancels fetching a receipt key.</param>
    /// <returns>The receipt time, or null when no receipt counts.</returns>
    Task<DateTimeOffset?> EarliestAsync(ContentCertificateCheck check, CancellationToken cancellationToken);
}

/// <summary>
/// Trusts no receipt. The reference time is then always the signer's claimed <c>signed</c> time, and a key that was
/// removed from the account, retired or compromised, is refused for everything it signed outside the chain.
/// </summary>
public sealed class NoTrustedReceipts : IContentReceiptTimes
{
    /// <inheritdoc />
    public Task<DateTimeOffset?> EarliestAsync(ContentCertificateCheck check, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(check);
        return Task.FromResult<DateTimeOffset?>(null);
    }
}
