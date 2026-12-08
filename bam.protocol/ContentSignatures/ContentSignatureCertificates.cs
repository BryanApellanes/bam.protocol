using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// Reads an envelope's certificate parts strictly: each is exactly one DER X.509 certificate, byte for byte
/// (spec/content-signature.md, "Envelope"). PEM, trailing bytes, BER and bundles are refused, so every step and every
/// port reads the same certificate the signature was checked under.
/// </summary>
/// <remarks>
/// The bytes come from anyone. They go to the platform's certificate loader, which refuses deep nesting with an
/// exception, never to a recursive ASN.1 parser that a part nested to its 65 536-byte limit would run out of stack in
/// (bam.protocol#190 review).
/// </remarks>
public static class ContentSignatureCertificates
{
    /// <summary>Loads a part as exactly one DER certificate.</summary>
    /// <param name="part">The part's bytes.</param>
    /// <returns>The certificate, which the caller disposes, or null when the part is anything else.</returns>
    public static X509Certificate2? LoadExactlyOne(byte[] part)
    {
        ArgumentNullException.ThrowIfNull(part);
        if (part.Length == 0 || part[0] != 0x30)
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
}
