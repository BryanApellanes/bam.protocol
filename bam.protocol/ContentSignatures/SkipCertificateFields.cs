using System.Formats.Asn1;
using System.Security.Cryptography;

namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// One extension of a certificate, as its bytes say: the OID, whether it is marked critical, and its value.
/// </summary>
/// <param name="Oid">The extension's OID, dotted.</param>
/// <param name="Critical">Whether the extension is marked critical.</param>
/// <param name="Value">The extension's value: the contents of its <c>extnValue</c> OCTET STRING.</param>
public sealed record SkipCertificateExtension(string Oid, bool Critical, ReadOnlyMemory<byte> Value);

/// <summary>
/// The fields of a SKIP certificate that the content certificate rules check, read from its DER without recursing
/// (socialkeyinfrastructure.io#77; bam.protocol#190 round 5). A certificate part comes from anyone, and nesting inside
/// <c>tbsCertificate</c> passes the content-signature verifier and the platform loaders. So nothing here hands the bytes
/// to a recursive ASN.1 parser: each element is read at its own level, and names and key parameters are kept as their
/// encoded bytes, never decoded.
/// </summary>
/// <param name="TbsCertificate">The encoded <c>tbsCertificate</c>: the bytes the certificate's signature covers.</param>
/// <param name="Signature">The certificate's signature: the contents of <c>signatureValue</c>, a DER ECDSA signature.</param>
/// <param name="Issuer">The encoded issuer name.</param>
/// <param name="Subject">The encoded subject name.</param>
/// <param name="NotBefore">The start of the validity period.</param>
/// <param name="NotAfter">The end of the validity period.</param>
/// <param name="SubjectPublicKeyInfo">The encoded subject public key.</param>
/// <param name="Extensions">The extensions, in the order the certificate lists them.</param>
/// <param name="SignedWithEcdsaSha256">Whether both the certificate's <c>signatureAlgorithm</c> and its
/// <c>tbsCertificate.signature</c> are exactly ecdsa-with-SHA256 with no parameters, the one algorithm SKIP signs
/// with.</param>
public sealed record SkipCertificateFields(
    ReadOnlyMemory<byte> TbsCertificate,
    byte[] Signature,
    ReadOnlyMemory<byte> Issuer,
    ReadOnlyMemory<byte> Subject,
    DateTimeOffset NotBefore,
    DateTimeOffset NotAfter,
    ReadOnlyMemory<byte> SubjectPublicKeyInfo,
    IReadOnlyList<SkipCertificateExtension> Extensions,
    bool SignedWithEcdsaSha256)
{
    /// <summary>The most content octets a serial number may take (RFC 5280, 4.1.2.2).</summary>
    public const int MaximumSerialNumberBytes = 20;

    /// <summary>The most bytes an issuer or subject name may take, encoded.</summary>
    public const int MaximumNameBytes = 1024;

    /// <summary>The most relative distinguished names (RDN SETs) a name may hold.</summary>
    public const int MaximumRelativeNames = 16;

    /// <summary>The most attributes one relative distinguished name may hold.</summary>
    public const int MaximumAttributesPerName = 8;

    /// <summary>ecdsa-with-SHA256 as an AlgorithmIdentifier with its parameters absent (RFC 5758, 3.2).</summary>
    private static readonly byte[] EcdsaWithSha256Algorithm = Convert.FromHexString("300a06082a8648ce3d040302");

    /// <summary>The string types a name's attribute values may use: primitive, so a value never nests.</summary>
    private static readonly HashSet<int> NameStringTags = new HashSet<int>
    {
        (int)UniversalTagNumber.UTF8String,
        (int)UniversalTagNumber.PrintableString,
        (int)UniversalTagNumber.IA5String,
        (int)UniversalTagNumber.NumericString,
        (int)UniversalTagNumber.VisibleString,
        (int)UniversalTagNumber.T61String,
        (int)UniversalTagNumber.BMPString,
        (int)UniversalTagNumber.UniversalString,
    };

    /// <summary>
    /// The one SubjectPublicKeyInfo prefix a SKIP key may carry: id-ecPublicKey on P-256, then an uncompressed point. A
    /// key in this form is already canonical (bam.encryption's <c>CanonicalSpki</c>), so its fingerprint is the SHA-256
    /// of these bytes and no parser has to read its parameters.
    /// </summary>
    private static readonly byte[] P256SpkiPrefix = Convert.FromHexString("3059301306072a8648ce3d020106082a8648ce3d030107034200");

    private const int P256SpkiLength = 91;

    private static readonly Asn1Tag VersionTag = new Asn1Tag(TagClass.ContextSpecific, 0, true);
    private static readonly Asn1Tag IssuerUniqueIdTag = new Asn1Tag(TagClass.ContextSpecific, 1);
    private static readonly Asn1Tag SubjectUniqueIdTag = new Asn1Tag(TagClass.ContextSpecific, 2);
    private static readonly Asn1Tag ExtensionsTag = new Asn1Tag(TagClass.ContextSpecific, 3, true);

    /// <summary>
    /// Reads a certificate's fields. Strict DER at every level it reads: a v3 certificate with an INTEGER serial number
    /// of at most <see cref="MaximumSerialNumberBytes"/> octets, no unique ids, extensions present, and nothing after any
    /// element.
    /// </summary>
    /// <param name="certificate">The certificate's DER bytes.</param>
    /// <returns>The fields, or null when the bytes aren't a certificate in that shape.</returns>
    public static SkipCertificateFields? Read(ReadOnlyMemory<byte> certificate)
    {
        try
        {
            AsnReader outer = new AsnReader(certificate, AsnEncodingRules.DER);
            AsnReader certificateSequence = outer.ReadSequence();
            if (outer.HasData)
            {
                return null;
            }

            ReadOnlyMemory<byte> tbs = certificateSequence.ReadEncodedValue();
            ReadOnlyMemory<byte> outerAlgorithm = certificateSequence.ReadEncodedValue();
            byte[] signature = certificateSequence.ReadBitString(out int unusedBits);
            if (unusedBits != 0 || certificateSequence.HasData)
            {
                return null;
            }

            AsnReader fields = new AsnReader(tbs, AsnEncodingRules.DER).ReadSequence();
            AsnReader version = fields.ReadSequence(VersionTag);
            if (version.ReadInteger() != 2 || version.HasData)
            {
                return null;
            }

            if (fields.ReadIntegerBytes().Length > MaximumSerialNumberBytes)
            {
                return null;
            }

            ReadOnlyMemory<byte> innerAlgorithm = fields.ReadEncodedValue();
            ReadOnlyMemory<byte> issuer = ReadName(fields);
            AsnReader validity = fields.ReadSequence();
            DateTimeOffset notBefore = ReadTime(validity);
            DateTimeOffset notAfter = ReadTime(validity);
            if (validity.HasData)
            {
                return null;
            }

            ReadOnlyMemory<byte> subject = ReadName(fields);
            if (fields.PeekTag() != Asn1Tag.Sequence)
            {
                return null;
            }

            ReadOnlyMemory<byte> spki = fields.ReadEncodedValue();
            if (fields.HasData && (fields.PeekTag() == IssuerUniqueIdTag || fields.PeekTag() == SubjectUniqueIdTag))
            {
                return null;
            }

            List<SkipCertificateExtension> extensions = ReadExtensions(fields.ReadSequence(ExtensionsTag));
            if (fields.HasData)
            {
                return null;
            }

            bool ecdsaSha256 = outerAlgorithm.Span.SequenceEqual(EcdsaWithSha256Algorithm) && innerAlgorithm.Span.SequenceEqual(EcdsaWithSha256Algorithm);
            return new SkipCertificateFields(tbs, signature, issuer, subject, notBefore, notAfter, spki, extensions, ecdsaSha256);
        }
        catch (AsnContentException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The subject key's fingerprint: SHA-256 of its SubjectPublicKeyInfo, as 64 lowercase hex digits, when the key is a
    /// P-256 key in the one canonical form; otherwise null.
    /// </summary>
    /// <returns>The fingerprint, or null.</returns>
    public string? SubjectKeyFingerprint()
    {
        return IsCanonicalP256(SubjectPublicKeyInfo.Span) ? Convert.ToHexStringLower(SHA256.HashData(SubjectPublicKeyInfo.Span)) : null;
    }

    /// <summary>
    /// Whether the certificate's signature verifies over its <c>tbsCertificate</c> under a P-256 key, with
    /// ecdsa-with-SHA256.
    /// </summary>
    /// <param name="spki">The key, as a canonical P-256 SubjectPublicKeyInfo.</param>
    /// <returns>True when it verifies; false for any other key or signature.</returns>
    public bool IsSignedBy(ReadOnlySpan<byte> spki)
    {
        if (!IsCanonicalP256(spki))
        {
            return false;
        }

        try
        {
            using ECDsa key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out int read);
            return read == spki.Length && key.VerifyData(TbsCertificate.Span, Signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the issuer and subject are flat names: each at most <see cref="MaximumNameBytes"/> bytes, a SEQUENCE of
    /// at most <see cref="MaximumRelativeNames"/> RDN SETs, each holding 1 to <see cref="MaximumAttributesPerName"/>
    /// attributes whose value is a primitive string. Read element by element at fixed depth, so a name nested to the part
    /// limit is refused here, before any platform build or later reader sees it (socialkeyinfrastructure.io#137 review).
    /// The issuer must hold at least one RDN (RFC 5280, 4.1.2.4); the subject may be empty.
    /// </summary>
    /// <returns>True when both names are flat.</returns>
    public bool HasFlatNames() => IsFlatName(Issuer, false) && IsFlatName(Subject, true);

    /// <summary>Whether the time lies inside the validity period, both ends included (RFC 5280, 4.1.2.5).</summary>
    /// <param name="time">The time.</param>
    /// <returns>True when valid at that time.</returns>
    public bool IsValidAt(DateTimeOffset time) => time >= NotBefore && time <= NotAfter;

    /// <summary>Whether the bytes are a P-256 SubjectPublicKeyInfo in its one canonical form.</summary>
    /// <param name="spki">The bytes.</param>
    /// <returns>True for exactly that shape.</returns>
    public static bool IsCanonicalP256(ReadOnlySpan<byte> spki) => spki.Length == P256SpkiLength && spki.StartsWith(P256SpkiPrefix) && spki[P256SpkiPrefix.Length] == 0x04;

    private static ReadOnlyMemory<byte> ReadName(AsnReader fields)
    {
        if (fields.PeekTag() != Asn1Tag.Sequence)
        {
            throw new AsnContentException("A name is not a SEQUENCE.");
        }

        return fields.ReadEncodedValue();
    }

    private static bool IsFlatName(ReadOnlyMemory<byte> name, bool mayBeEmpty)
    {
        if (name.Length > MaximumNameBytes)
        {
            return false;
        }

        try
        {
            AsnReader outer = new AsnReader(name, AsnEncodingRules.DER);
            AsnReader relativeNames = outer.ReadSequence();
            int count = 0;
            while (relativeNames.HasData)
            {
                if (++count > MaximumRelativeNames)
                {
                    return false;
                }

                AsnReader attributes = relativeNames.ReadSetOf();
                int attributeCount = 0;
                while (attributes.HasData)
                {
                    if (++attributeCount > MaximumAttributesPerName)
                    {
                        return false;
                    }

                    AsnReader attribute = attributes.ReadSequence();
                    attribute.ReadObjectIdentifier();
                    Asn1Tag value = attribute.PeekTag();
                    if (value.IsConstructed || value.TagClass != TagClass.Universal || !NameStringTags.Contains(value.TagValue))
                    {
                        return false;
                    }

                    attribute.ReadEncodedValue();
                    if (attribute.HasData)
                    {
                        return false;
                    }
                }

                if (attributeCount == 0)
                {
                    return false;
                }
            }

            return !outer.HasData && (mayBeEmpty || count > 0);
        }
        catch (AsnContentException)
        {
            return false;
        }
    }

    private static DateTimeOffset ReadTime(AsnReader validity)
    {
        Asn1Tag tag = validity.PeekTag();
        if (tag == Asn1Tag.UtcTime)
        {
            return validity.ReadUtcTime();
        }

        if (tag == Asn1Tag.GeneralizedTime)
        {
            return validity.ReadGeneralizedTime();
        }

        throw new AsnContentException("A validity time is neither UTCTime nor GeneralizedTime.");
    }

    private static List<SkipCertificateExtension> ReadExtensions(AsnReader explicitExtensions)
    {
        AsnReader list = explicitExtensions.ReadSequence();
        if (explicitExtensions.HasData || !list.HasData)
        {
            throw new AsnContentException("The extensions are not one non-empty SEQUENCE.");
        }

        List<SkipCertificateExtension> extensions = new List<SkipCertificateExtension>();
        while (list.HasData)
        {
            AsnReader extension = list.ReadSequence();
            string oid = extension.ReadObjectIdentifier();
            bool critical = false;
            if (extension.PeekTag() == Asn1Tag.Boolean)
            {
                critical = extension.ReadBoolean();
                if (!critical)
                {
                    throw new AsnContentException("DER omits a critical flag of FALSE.");
                }
            }

            byte[] value = extension.ReadOctetString();
            if (extension.HasData)
            {
                throw new AsnContentException("An extension has bytes after its value.");
            }

            extensions.Add(new SkipCertificateExtension(oid, critical, value));
        }

        return extensions;
    }
}
