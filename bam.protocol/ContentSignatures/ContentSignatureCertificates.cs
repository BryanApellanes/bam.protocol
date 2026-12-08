using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// Reads an envelope's certificate parts strictly (spec/content-signature.md, "Envelope"). The verifier enforces DER
/// on a certificate's outer structure: the <c>Certificate</c> <c>SEQUENCE</c>, the <c>tbsCertificate</c> header,
/// <c>signatureAlgorithm</c> and <c>signatureValue</c>, with minimal definite lengths and nothing after. Then the
/// platform must load it, and what it loaded must be exactly the part's bytes. PEM, BER lengths, bundles and trailing
/// bytes are refused, so every step and every port reads the same certificate the signature was checked under.
/// Strictness inside <c>tbsCertificate</c> is the certificate rules' (socialkeyinfrastructure.io#77).
/// </summary>
/// <remarks>
/// The bytes come from anyone. The DER check reads only the outer elements, without recursing, and the platform's
/// loader refuses deep nesting with an exception. Neither is a recursive ASN.1 parser that a part nested to its
/// 65 536-byte limit would run out of stack in (bam.protocol#190 review).
/// </remarks>
public static class ContentSignatureCertificates
{
    /// <summary>Loads a part as exactly one DER certificate.</summary>
    /// <param name="part">The part's bytes.</param>
    /// <returns>The certificate, which the caller disposes, or null when the part is anything else.</returns>
    public static X509Certificate2? LoadExactlyOne(byte[] part)
    {
        ArgumentNullException.ThrowIfNull(part);
        if (!IsDerCertificateShape(part))
        {
            return null;
        }

        X509Certificate2 certificate;
        try
        {
            certificate = X509CertificateLoader.LoadCertificate(part);
        }
        catch (CryptographicException)
        {
            return null;
        }

        if (!certificate.RawData.AsSpan().SequenceEqual(part))
        {
            certificate.Dispose();
            return null;
        }

        return certificate;
    }

    /// <summary>The certificate's key as a DER SubjectPublicKeyInfo, as the platform reads it.</summary>
    /// <param name="certificate">The certificate.</param>
    /// <returns>The SubjectPublicKeyInfo, or null when it can't be read.</returns>
    public static byte[]? SubjectPublicKeyInfo(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        try
        {
            return certificate.PublicKey.ExportSubjectPublicKeyInfo();
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the bytes are a <c>Certificate</c> in DER at its outer level: <c>SEQUENCE { tbsCertificate SEQUENCE,
    /// signatureAlgorithm AlgorithmIdentifier, signatureValue BIT STRING }</c> and nothing after. Each element is read
    /// once, at one level, so the walk is bounded by the part's length.
    /// </summary>
    private static bool IsDerCertificateShape(byte[] part)
    {
        try
        {
            AsnReader outer = new AsnReader(part, AsnEncodingRules.DER);
            AsnReader certificate = outer.ReadSequence();
            if (outer.HasData)
            {
                return false;
            }

            if (certificate.PeekTag() != Asn1Tag.Sequence)
            {
                return false;
            }

            certificate.ReadEncodedValue();
            AsnReader algorithm = certificate.ReadSequence();
            algorithm.ReadObjectIdentifier();
            if (algorithm.HasData)
            {
                algorithm.ReadEncodedValue();
            }

            if (algorithm.HasData)
            {
                return false;
            }

            certificate.ReadBitString(out int _);
            return !certificate.HasData;
        }
        catch (AsnContentException)
        {
            return false;
        }
    }
}
