namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// Step 4 of verifying a content signature: the certificate and chain rules (spec/content-signature.md, "Verifying";
/// spec/account-key-chain.md, "chainRef"). <see cref="ContentSignatureVerifier"/> calls it only after the envelope and
/// payload decoded, the content matched and the signature verified under the process certificate's key. The
/// implementation, with the certificate verifier's own codes, is socialkeyinfrastructure.io#77's.
/// </summary>
/// <remarks>
/// An implementation checks <see cref="ContentSignatureEnvelope.ProcessCertificate"/> only as a process certificate and
/// <see cref="ContentSignatureEnvelope.DeviceCertificate"/> only as a device certificate: the place in the envelope
/// decides which is which, never the certificate. It asks <c>KeyStatusAt</c> about the key that resolved (the device
/// certificate's subject key; the request key read from the chain entry the process certificate's <c>chainRef</c>
/// names), and builds the device certificate with no store but itself and no network fetch.
/// </remarks>
public interface IContentCertificateRules
{
    /// <summary>Checks the certificates, the chain and any receipts, and decides the reference time.</summary>
    /// <param name="envelope">The decoded envelope.</param>
    /// <param name="payload">The decoded payload; its <see cref="ContentSignaturePayload.Signed"/> is only the signer's
    /// claim.</param>
    /// <param name="cancellationToken">Cancels fetching a chain or a receipt key.</param>
    /// <returns>The verdict.</returns>
    Task<ContentCertificateVerdict> CheckAsync(ContentSignatureEnvelope envelope, ContentSignaturePayload payload, CancellationToken cancellationToken);
}

/// <summary>
/// What the certificate and chain rules decided.
/// </summary>
public sealed class ContentCertificateVerdict
{
    private ContentCertificateVerdict(bool accepted, string? code, string? message, DateTimeOffset referenceTime, bool timeFromReceipt)
    {
        Accepted = accepted;
        Code = code;
        Message = message;
        ReferenceTime = referenceTime;
        TimeFromReceipt = timeFromReceipt;
    }

    /// <summary>Whether the certificates and chain hold.</summary>
    public bool Accepted { get; }

    /// <summary>The certificate or chain verifier's own refusal code, when refused.</summary>
    public string? Code { get; }

    /// <summary>Why, for people, when refused.</summary>
    public string? Message { get; }

    /// <summary>The reference time the rules were checked at, when accepted.</summary>
    public DateTimeOffset ReferenceTime { get; }

    /// <summary>True when <see cref="ReferenceTime"/> is a trusted domain's receipt time; false when it is only the
    /// signer's claim.</summary>
    public bool TimeFromReceipt { get; }

    /// <summary>The certificates and chain hold at this time.</summary>
    /// <param name="referenceTime">The time they were checked at.</param>
    /// <param name="timeFromReceipt">Whether that time came from a verified receipt.</param>
    /// <returns>The verdict.</returns>
    public static ContentCertificateVerdict Accept(DateTimeOffset referenceTime, bool timeFromReceipt) => new ContentCertificateVerdict(true, null, null, referenceTime, timeFromReceipt);

    /// <summary>The certificates or chain don't hold.</summary>
    /// <param name="code">The verifier's own code.</param>
    /// <param name="message">Why, for people.</param>
    /// <returns>The verdict.</returns>
    public static ContentCertificateVerdict Refuse(string code, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return new ContentCertificateVerdict(false, code, message, default, false);
    }
}
