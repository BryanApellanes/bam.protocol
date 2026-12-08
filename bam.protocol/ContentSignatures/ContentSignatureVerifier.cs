using System.Security.Cryptography;
using Bam.Encryption;
using Bam.Protocol.Accounts;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// The outcome of verifying a content signature. A refusal names the first step that failed; a success carries the
/// account, the content type and the reference time.
/// </summary>
public sealed class ContentSignatureResult
{
    private ContentSignatureResult(ContentSignatureRefusal refusal, string? message, string? certificateCode, ContentSignaturePayload? payload, DateTimeOffset referenceTime, bool timeFromReceipt)
    {
        Refusal = refusal;
        Message = message;
        CertificateCode = certificateCode;
        Payload = payload;
        ReferenceTime = referenceTime;
        TimeFromReceipt = timeFromReceipt;
    }

    /// <summary>Whether the signature verified.</summary>
    public bool Verified => Refusal == ContentSignatureRefusal.None;

    /// <summary>The first step that failed, or <see cref="ContentSignatureRefusal.None"/>.</summary>
    public ContentSignatureRefusal Refusal { get; }

    /// <summary>Why, for people, when refused.</summary>
    public string? Message { get; }

    /// <summary>The certificate or chain verifier's code, for <see cref="ContentSignatureRefusal.CertificateRefused"/>.</summary>
    public string? CertificateCode { get; }

    /// <summary>The decoded payload, once it decoded (also on a later refusal).</summary>
    public ContentSignaturePayload? Payload { get; }

    /// <summary>The account that signed, when verified.</summary>
    public string? AccountId => Verified ? Payload?.AccountId : null;

    /// <summary>The content's media type, as signed, when verified. Reported, not checked against the bytes.</summary>
    public string? Type => Verified ? Payload?.Type : null;

    /// <summary>The reference time, when verified.</summary>
    public DateTimeOffset ReferenceTime { get; }

    /// <summary>True when <see cref="ReferenceTime"/> is a trusted receipt's time; false when only the signer asserts
    /// it.</summary>
    public bool TimeFromReceipt { get; }

    internal static ContentSignatureResult Success(ContentSignaturePayload payload, ContentCertificateVerdict verdict) => new ContentSignatureResult(ContentSignatureRefusal.None, null, null, payload, verdict.ReferenceTime, verdict.TimeFromReceipt);

    internal static ContentSignatureResult Refused(ContentSignatureRefusal refusal, string message, ContentSignaturePayload? payload = null, string? certificateCode = null) => new ContentSignatureResult(refusal, message, certificateCode, payload, default, false);

    /// <inheritdoc />
    public override string ToString() => Verified ? $"Verified {AccountId} {Type} at {ReferenceTime:O}" : $"{Refusal}{(CertificateCode is null ? string.Empty : " (" + CertificateCode + ")")}: {Message}";
}

/// <summary>
/// Verifies a content signature (spec/content-signature.md, "Verifying"): the envelope and payload decode, the content
/// matches, the signature verifies under the process certificate's key, then the certificate and chain rules
/// (<see cref="IContentCertificateRules"/>). The one entry point the C# verifier and the bam.js and bam.py ports mirror.
/// </summary>
public sealed class ContentSignatureVerifier
{
    /// <summary>The signature algorithm, fixed here and never read from the envelope.</summary>
    public const string Algorithm = "SHA-256withECDSA";

    private readonly IDetachedSignatureVerifier _signatures;
    private readonly IContentCertificateRules _rules;

    /// <summary>Creates the verifier.</summary>
    /// <param name="signatures">Checks the ECDSA signature.</param>
    /// <param name="rules">Step 4: the certificate and chain rules.</param>
    public ContentSignatureVerifier(IDetachedSignatureVerifier signatures, IContentCertificateRules rules)
    {
        ArgumentNullException.ThrowIfNull(signatures);
        ArgumentNullException.ThrowIfNull(rules);
        _signatures = signatures;
        _rules = rules;
    }

    /// <summary>Verifies a detached signature over some content.</summary>
    /// <param name="content">The content's exact bytes.</param>
    /// <param name="envelope">The envelope's bytes (a <c>.bamsig</c> file).</param>
    /// <param name="cancellationToken">Passed to the certificate rules.</param>
    /// <returns>The result.</returns>
    public async Task<ContentSignatureResult> VerifyAsync(byte[] content, byte[] envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(envelope);

        // 1. The envelope and payload decode.
        ContentSignatureCodecResult<ContentSignatureEnvelope> decoded = ContentSignatureEnvelopeCodec.Decode(envelope);
        if (!decoded.Succeeded)
        {
            return ContentSignatureResult.Refused(decoded.Refusal, decoded.Error!);
        }

        ContentSignatureCodecResult<ContentSignaturePayload> payload = ContentSignaturePayloadCodec.Decode(decoded.Value!.Payload);
        if (!payload.Succeeded)
        {
            return ContentSignatureResult.Refused(payload.Refusal, payload.Error!);
        }

        ContentSignaturePayload signed = payload.Value!;

        // 2. The content matches.
        if (content.LongLength != signed.Length || Convert.ToHexStringLower(SHA256.HashData(content)) != signed.Sha256)
        {
            return ContentSignatureResult.Refused(ContentSignatureRefusal.ContentMismatch, "These bytes are not the content that was signed.", signed);
        }

        // 3. The signature verifies under the process certificate's key.
        if (!AccountKeyDerSignature.IsCanonical(decoded.Value.Signature))
        {
            return ContentSignatureResult.Refused(ContentSignatureRefusal.NonCanonicalSignature, "The signature is not strict DER with a low S.", signed);
        }

        IPublicKey? key = ProcessKey(decoded.Value.ProcessCertificate);
        if (key is null)
        {
            return ContentSignatureResult.Refused(ContentSignatureRefusal.BadSignature, "The process certificate is not an X.509 certificate with a P-256 key.", signed);
        }

        if (!_signatures.Verify(decoded.Value.Payload, decoded.Value.Signature, key, Algorithm).Success)
        {
            return ContentSignatureResult.Refused(ContentSignatureRefusal.BadSignature, "The signature doesn't verify over the payload under the process certificate's key.", signed);
        }

        // 4. The certificates and the chain.
        ContentCertificateVerdict verdict = await _rules.CheckAsync(decoded.Value, signed, cancellationToken).ConfigureAwait(false);
        if (!verdict.Accepted)
        {
            return ContentSignatureResult.Refused(ContentSignatureRefusal.CertificateRefused, verdict.Message ?? "The certificates or the chain were refused.", signed, verdict.Code);
        }

        return ContentSignatureResult.Success(signed, verdict);
    }

    /// <summary>Verifies a text that may carry an inline signature.</summary>
    /// <param name="text">The text's exact bytes, signature line included.</param>
    /// <param name="cancellationToken">Passed to the certificate rules.</param>
    /// <returns>The result, or null when the text has no inline signature.</returns>
    public async Task<ContentSignatureResult?> VerifyInlineAsync(byte[] text, CancellationToken cancellationToken = default)
    {
        ContentSignatureInlineRead read = ContentSignatureInline.Read(text);
        switch (read.Kind)
        {
            case ContentSignatureInlineKind.None:
                return null;
            case ContentSignatureInlineKind.Malformed:
                return ContentSignatureResult.Refused(ContentSignatureRefusal.MalformedEnvelope, "The signature line is not strict base64url.");
            default:
                return await VerifyAsync(read.Content, read.Envelope, cancellationToken).ConfigureAwait(false);
        }
    }

    private static IPublicKey? ProcessKey(byte[] certificate)
    {
        try
        {
            X509Certificate parsed = new X509CertificateParser().ReadCertificate(certificate);
            if (parsed is null)
            {
                return null;
            }

            byte[] spki = parsed.CertificateStructure.SubjectPublicKeyInfo.GetEncoded();
            return AccountKeyText.IsCanonicalSpki(spki) ? new EccPublicKey(PublicKeyFactory.CreateKey(spki)) : null;
        }
        catch (Exception ex) when (ex is Org.BouncyCastle.Security.Certificates.CertificateException or IOException or ArgumentException or InvalidCastException)
        {
            return null;
        }
    }
}
