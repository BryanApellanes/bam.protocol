using Bam.Encryption;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Profile;
using Bam.Protocol.Profile;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Org.BouncyCastle.X509;

namespace Bam.Protocol;

public class CertificateManager : ICertificateManager
{
    public CertificateManager(IProfileRepository repository, CertificateAuthority certificateAuthority)
    {
        this.Repository = repository;
        this.CertificateAuthority = certificateAuthority;
    }

    protected IProfileRepository Repository { get; }
    protected CertificateAuthority CertificateAuthority { get; }

    public X509Certificate LoadRootCACertificate(IActor actor)
    {
        AgentCertificateData agentCert = Repository.FindAgentCertificateByHandle(actor.Handle);
        if (agentCert == null)
        {
            return null!;
        }

        CertificateData certData = Repository.FindCertificateByHash(agentCert.CertificateHash);
        if (certData == null)
        {
            return null!;
        }

        return ParseCertificate(certData.Pem);
    }

    public X509Certificate CreateRootCACertificate(IActor actor)
    {
        X509Certificate certificate = CertificateAuthority.CreateCertificate(actor.Name, new RsaPublicKey(GetOrCreatePublicKey(actor)));

        return SaveCertificate(actor, certificate);
    }

    public X509Certificate CreateSignedCertificate(IActor actor)
    {
        X509Certificate certificate = CertificateAuthority.CreateCertificate(actor.Name, new RsaPublicKey(GetOrCreatePublicKey(actor)), CertificateIssuanceOptions.EndEntity());

        return SaveCertificate(actor, certificate);
    }

    private string GetOrCreatePublicKey(IActor actor)
    {
        PublicKeySetData keySet = Repository.FindPublicKeySetByHandle(actor.Handle);
        if (keySet != null && !string.IsNullOrEmpty(keySet.PublicRsaKey))
        {
            return keySet.PublicRsaKey;
        }

        throw new InvalidOperationException($"Actor '{actor.Handle}' has no public RSA key. Register a key set before creating certificates.");
    }

    private X509Certificate SaveCertificate(IActor actor, X509Certificate certificate)
    {
        string pem = certificate.ObjectToPem();
        string hash = pem.Sha256();

        CertificateData certData = new CertificateData
        {
            Pem = pem,
            Hash = hash,
            HashAlgorithm = "SHA256",
        };
        Repository.SaveCertificate(certData);

        AgentCertificateData agentCert = new AgentCertificateData
        {
            AgentHandle = actor.Handle,
            CertificateHash = hash,
            CertificateHashAlgorithm = "SHA256",
        };
        Repository.SaveAgentCertificate(agentCert);

        return certificate;
    }

    /// <summary>The longest stored certificate PEM read back, in characters (bam.protocol#191).</summary>
    /// <remarks>An RSA-4096 certificate issued here is under 3,000 characters of PEM.</remarks>
    public const int MaximumPemLength = 16 * 1024;

    /// <summary>
    /// Reads a stored certificate back. The PEM is written only by <see cref="SaveCertificate"/>, from certificates this
    /// manager issued, but storage is outside this process, so the bytes are screened before BouncyCastle's recursive
    /// parser sees them (bam.protocol#191): a size bound, exactly one <c>CERTIFICATE</c> block with nothing else but
    /// whitespace, and DER nested no deeper than <see cref="DerNesting.DefaultMaximumDepth"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The stored PEM is not one well-formed certificate.</exception>
    private static X509Certificate ParseCertificate(string pem)
    {
        byte[] der = CertificateDer(pem) ?? throw new InvalidOperationException(MalformedStoredCertificate);
        X509Certificate? certificate;
        try
        {
            certificate = ReadOnBoundedStack(der);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Whatever BouncyCastle refused with, callers see the one documented failure; running out of memory is not
            // a malformed certificate, so it passes through.
            throw new InvalidOperationException(MalformedStoredCertificate, exception);
        }
        // The parser takes the first certificate out of a PKCS#7 bundle; what it read must be exactly the stored bytes.
        if (certificate is null || !certificate.GetEncoded().AsSpan().SequenceEqual(der))
        {
            throw new InvalidOperationException(MalformedStoredCertificate);
        }
        return certificate;
    }

    /// <summary>
    /// The stack BouncyCastle parses a stored certificate on. <see cref="MaximumPemLength"/> bounds the DER to about
    /// 12,000 bytes, so nesting to about 6,000 levels at two bytes a level; this stack holds that, so the eager parse
    /// survives even nesting <see cref="DerNesting"/> failed to refuse (bam.protocol#204 review).
    /// </summary>
    /// <remarks>
    /// This covers only what <c>ReadCertificate</c> decodes eagerly (the structure, BasicConstraints and KeyUsage).
    /// BouncyCastle decodes the public key and the other extensions later, on the caller's thread, so for those
    /// <see cref="DerNesting"/> is the only defence. Each load starts a thread: fine for loading a root CA, not for a hot
    /// path.
    /// </remarks>
    internal const int ParseStackBytes = 16 * 1024 * 1024;

    /// <summary>
    /// Parses <paramref name="der"/> with BouncyCastle on a thread whose stack is <see cref="ParseStackBytes"/>, and
    /// rethrows whatever the parse threw.
    /// </summary>
    internal static X509Certificate? ReadOnBoundedStack(byte[] der)
    {
        X509Certificate? certificate = null;
        ExceptionDispatchInfo? failure = null;
        Thread thread = new Thread(() =>
        {
            try
            {
                certificate = new X509CertificateParser().ReadCertificate(der);
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        }, ParseStackBytes);
        thread.Start();
        thread.Join();
        failure?.Throw();
        return certificate;
    }

    private const string MalformedStoredCertificate = "The stored certificate is not a single well-formed PEM certificate.";

    /// <summary>
    /// The DER of <paramref name="pem"/> when it is exactly one <c>CERTIFICATE</c> block, at most
    /// <see cref="MaximumPemLength"/> characters, whose DER is one element nested within
    /// <see cref="DerNesting.DefaultMaximumDepth"/>; otherwise null.
    /// </summary>
    /// <param name="pem">The PEM text.</param>
    /// <returns>The certificate's DER, or null.</returns>
    public static byte[]? CertificateDer(string? pem)
    {
        if (string.IsNullOrEmpty(pem) || pem.Length > MaximumPemLength)
        {
            return null;
        }

        if (!PemEncoding.TryFind(pem, out PemFields fields))
        {
            return null;
        }

        ReadOnlySpan<char> text = pem.AsSpan();
        if (!text[fields.Label].SequenceEqual("CERTIFICATE") || !text[..fields.Location.Start].IsWhiteSpace() || !text[fields.Location.End..].IsWhiteSpace())
        {
            return null;
        }

        byte[] der = new byte[fields.DecodedDataLength];
        if (!Convert.TryFromBase64Chars(text[fields.Base64Data], der, out int written) || written != der.Length)
        {
            return null;
        }

        return DerNesting.IsWithin(der) ? der : null;
    }
}
