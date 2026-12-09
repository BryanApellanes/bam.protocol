using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// Reads an envelope's certificate parts strictly (spec/content-signature.md, "Envelope"). The verifier enforces DER
/// on a certificate's outer structure: the <c>Certificate</c> <c>SEQUENCE</c>, the <c>tbsCertificate</c> header,
/// <c>signatureAlgorithm</c> and <c>signatureValue</c>, with minimal definite lengths and nothing after, and the one
/// algorithm ecdsa-with-SHA256 with its parameters absent, the same bytes outside and in <c>tbsCertificate</c>. Then the
/// platform must load it, and what it loaded must be exactly the part's bytes. PEM, BER lengths, bundles and trailing
/// bytes are refused, so every step and every port reads the same certificate the signature was checked under.
/// Strictness inside <c>tbsCertificate</c> is the certificate rules' (socialkeyinfrastructure.io#77).
/// </summary>
/// <remarks>
/// The bytes come from anyone. The DER check reads only the outer elements, without recursing, so a part nested to its
/// 65 536-byte limit at the outer level is refused before anything else parses it; the nested-to-the-limit refused
/// vectors in <c>spec/vectors/content-signature.json</c> guard that. Nesting inside <c>tbsCertificate</c> passes the
/// walk: the platform loaders keep an <c>ANY</c> opaque, and the certificate rules must not hand the bytes to a
/// recursive parser (spec, "A part comes from anyone"; socialkeyinfrastructure.io#77).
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

    /// <summary>The OID of ecdsa-with-SHA256 (RFC 5758), the one signature algorithm a certificate part may carry.</summary>
    public const string EcdsaWithSha256Oid = "1.2.840.10045.4.3.2";

    /// <summary>The one AlgorithmIdentifier a certificate part may carry, in DER: ecdsa-with-SHA256 with its parameters
    /// absent.</summary>
    private static readonly byte[] EcdsaWithSha256 = EncodeAlgorithm(EcdsaWithSha256Oid);

    /// <summary>
    /// Whether the bytes are a <c>Certificate</c> in DER at its outer level: <c>SEQUENCE { tbsCertificate SEQUENCE,
    /// signatureAlgorithm AlgorithmIdentifier, signatureValue BIT STRING }</c> and nothing after, signed with
    /// ecdsa-with-SHA256 with no parameters, both outside and in <c>tbsCertificate.signature</c>. Each element is read
    /// once, at one level (the <c>tbsCertificate</c>'s first fields flat), so the walk is bounded by the part's length.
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

            ReadOnlyMemory<byte> tbs = certificate.ReadEncodedValue();
            if (!certificate.ReadEncodedValue().Span.SequenceEqual(EcdsaWithSha256))
            {
                return false;
            }

            certificate.ReadBitString(out int _);
            return !certificate.HasData && TbsSignatureIs(tbs, EcdsaWithSha256);
        }
        catch (AsnContentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether <c>tbsCertificate.signature</c> is exactly <paramref name="algorithm"/>: read flat, past the optional
    /// <c>[0] version</c> and the serial number, without descending into anything else.
    /// </summary>
    private static bool TbsSignatureIs(ReadOnlyMemory<byte> tbs, byte[] algorithm)
    {
        AsnReader fields = new AsnReader(tbs, AsnEncodingRules.DER).ReadSequence();
        if (fields.HasData && fields.PeekTag() == new Asn1Tag(TagClass.ContextSpecific, 0, true))
        {
            fields.ReadEncodedValue();
        }

        fields.ReadEncodedValue();
        return fields.ReadEncodedValue().Span.SequenceEqual(algorithm);
    }

    private static byte[] EncodeAlgorithm(string oid)
    {
        AsnWriter writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier(oid);
        }

        return writer.Encode();
    }
}
