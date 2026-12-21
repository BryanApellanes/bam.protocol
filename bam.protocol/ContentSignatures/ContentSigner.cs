using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Bam.Protocol.Accounts;

namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// Signs content with a process key (spec/content-signature.md): builds the payload, signs it with a low S, and puts
/// it in an envelope with the process and device certificates.
/// </summary>
public static class ContentSigner
{
    /// <summary>Signs some content.</summary>
    /// <param name="processKey">The process key: P-256, the key the process certificate names.</param>
    /// <param name="payload">What is signed, from <see cref="ContentSignaturePayload.For"/>.</param>
    /// <param name="processCertificate">The process certificate, DER.</param>
    /// <param name="deviceCertificate">The device certificate, DER.</param>
    /// <returns>The envelope's bytes, a detached <c>.bamsig</c>; <see cref="ContentSignatureInline.Append"/> carries it
    /// inline in text.</returns>
    /// <exception cref="ArgumentException">The key isn't P-256 or isn't the one the process certificate names, a
    /// certificate isn't exactly one DER certificate, or a field or part is out of bounds.</exception>
    public static byte[] Sign(ECDsa processKey, ContentSignaturePayload payload, byte[] processCertificate, byte[] deviceCertificate)
    {
        ArgumentNullException.ThrowIfNull(processKey);
        ArgumentNullException.ThrowIfNull(processCertificate);
        ArgumentNullException.ThrowIfNull(deviceCertificate);
        if (processKey.ExportParameters(false).Curve.Oid?.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
        {
            throw new ArgumentException("A process key is P-256.", nameof(processKey));
        }

        using (X509Certificate2? device = ContentSignatureCertificates.LoadExactlyOne(deviceCertificate))
        {
            if (device is null)
            {
                throw new ArgumentException("The device certificate is not exactly one DER X.509 certificate.", nameof(deviceCertificate));
            }
        }

        using (X509Certificate2? process = ContentSignatureCertificates.LoadExactlyOne(processCertificate))
        {
            if (process is null)
            {
                throw new ArgumentException("The process certificate is not exactly one DER X.509 certificate.", nameof(processCertificate));
            }

            byte[]? certified = ContentSignatureCertificates.SubjectPublicKeyInfo(process);
            if (certified is null || !certified.AsSpan().SequenceEqual(processKey.ExportSubjectPublicKeyInfo()))
            {
                throw new ArgumentException("The process key is not the key the process certificate names.", nameof(processKey));
            }
        }

        byte[] encoded = ContentSignaturePayloadCodec.Encode(payload);
        byte[] signature = AccountKeyDerSignature.Canonicalize(processKey.SignData(encoded, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        return ContentSignatureEnvelopeCodec.Encode(new ContentSignatureEnvelope(encoded, signature, processCertificate, deviceCertificate, Array.Empty<byte[]>()));
    }
}
