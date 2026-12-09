namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// Why a content signature was refused (spec/content-signature.md, "Refusal codes"). The verifier names the first step
/// that failed, never a bare false.
/// </summary>
public enum ContentSignatureRefusal
{
    /// <summary>The signature verified.</summary>
    None = 0,

    /// <summary>The envelope doesn't decode: the wrong magic, an unknown kind, a part out of bounds or cut short, too
    /// few or too many parts, bytes after the last part. Also an inline signature that isn't strict base64url.</summary>
    MalformedEnvelope = 1,

    /// <summary>The envelope is longer than <see cref="ContentSignatureEnvelopeCodec.MaximumEnvelopeBytes"/>. Refused
    /// before anything in it is read.</summary>
    EnvelopeTooLarge = 2,

    /// <summary>The payload isn't the one encoding of a <c>BAM-CONTENT-1</c> payload.</summary>
    MalformedPayload = 3,

    /// <summary>The content's length or SHA-256 isn't the payload's. This file isn't the signed one; nothing says it
    /// was forged.</summary>
    ContentMismatch = 4,

    /// <summary>The signature isn't strict DER with a low S.</summary>
    NonCanonicalSignature = 5,

    /// <summary>The signature doesn't verify over the payload under the process certificate's key, or the process
    /// certificate isn't exactly one DER X.509 certificate with a P-256 key to verify it under.</summary>
    BadSignature = 6,

    /// <summary>The certificate and chain rules (step 4) refused. <see cref="ContentSignatureResult.CertificateCode"/>
    /// carries their own code.</summary>
    CertificateRefused = 7,

    /// <summary>The process certificate's <c>chainRef</c> doesn't name the payload's account, or the certificate carries
    /// no <c>chainRef</c> to read one from. Checked after the signature and before the certificate rules, so a key that
    /// is valid for one account can't sign as another.</summary>
    AccountMismatch = 8,
}
