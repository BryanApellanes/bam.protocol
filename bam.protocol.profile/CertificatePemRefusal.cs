namespace Bam.Protocol;

/// <summary>
/// Why <see cref="CertificateManager.ReadCertificateDer"/> refused certificate PEM (bam.protocol#208).
/// </summary>
public enum CertificatePemRefusal
{
    /// <summary>Not refused: the PEM is one certificate within every bound.</summary>
    None = 0,

    /// <summary>The PEM is longer than <see cref="CertificateManager.MaximumPemLength"/> characters.</summary>
    TooLong,

    /// <summary>
    /// The PEM is not exactly one RFC 7468 <c>CERTIFICATE</c> block with nothing but whitespace around it: it is empty,
    /// holds no block, a block with another label or bad base64, text outside the block, or a second block.
    /// </summary>
    NotOneCertificateBlock,

    /// <summary>
    /// The block's bytes are not exactly one complete DER element: empty, truncated (a length running past the data),
    /// not DER, or followed by more bytes. Only the outer element's header and length are checked here.
    /// </summary>
    NotDer,

    /// <summary>
    /// The block is one DER element, but <see cref="DerNesting.IsWithin(System.ReadOnlyMemory{byte}, int)"/> refused what
    /// is inside it: nesting deeper than <see cref="DerNesting.DefaultMaximumDepth"/>, or a malformation below the outer
    /// element, which that check doesn't tell apart from depth.
    /// </summary>
    Nesting,
}
