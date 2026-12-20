using System.Formats.Asn1;
using Bam.Protocol.Accounts;

namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// What a certificate's extensions say, once they pass the allow-list.
/// </summary>
/// <param name="RefusalCode">The <see cref="SkipCertificateRefusal"/> code when the extensions are refused; null when
/// they pass.</param>
/// <param name="IsCertificateAuthority">Whether basicConstraints says CA true.</param>
public sealed record SkipCertificateProfileResult(string? RefusalCode, bool IsCertificateAuthority)
{
    /// <summary>Whether the extensions pass.</summary>
    public bool Passed => RefusalCode is null;
}

/// <summary>
/// Checks a certificate's extensions against the chainRef rule's allow-list (spec/account-key-chain.md, "chainRef" →
/// "Verifying", step 1): read from the extensions themselves, never inferred from a chain status. No extension appears
/// twice; the only critical extensions are basicConstraints, keyUsage, extKeyUsage and chainRef; and each of those parses
/// as its type wherever it appears; any other extension's value is at most
/// <see cref="MaximumOtherExtensionBytes"/> bytes. Every value is read flat, without recursing.
/// </summary>
public static class SkipCertificateProfile
{
    /// <summary>basicConstraints (RFC 5280, 4.2.1.9).</summary>
    public const string BasicConstraintsOid = "2.5.29.19";

    /// <summary>keyUsage (RFC 5280, 4.2.1.3).</summary>
    public const string KeyUsageOid = "2.5.29.15";

    /// <summary>extKeyUsage (RFC 5280, 4.2.1.12).</summary>
    public const string ExtendedKeyUsageOid = "2.5.29.37";

    /// <summary>
    /// The most bytes the value of an extension outside the allow-list may take. Those values are never parsed here, but
    /// the platform's build and later readers may parse them, so their size, and with it any nesting inside, is bounded
    /// (socialkeyinfrastructure.io#137 review).
    /// </summary>
    public const int MaximumOtherExtensionBytes = 1024;

    /// <summary>Checks the extensions.</summary>
    /// <param name="fields">The certificate's fields.</param>
    /// <returns>Whether they pass, and whether the certificate is a certificate authority.</returns>
    public static SkipCertificateProfileResult Check(SkipCertificateFields fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        bool isCertificateAuthority = false;
        foreach (SkipCertificateExtension extension in fields.Extensions)
        {
            if (!seen.Add(extension.Oid))
            {
                return new SkipCertificateProfileResult(SkipCertificateRefusal.DuplicateExtension, false);
            }

            if (extension.Oid == BasicConstraintsOid)
            {
                bool? ca = ReadBasicConstraints(extension.Value);
                if (ca is null)
                {
                    return new SkipCertificateProfileResult(SkipCertificateRefusal.MalformedExtension, false);
                }

                isCertificateAuthority = ca.Value;
            }
            else if (extension.Oid == KeyUsageOid)
            {
                if (!IsKeyUsage(extension.Value))
                {
                    return new SkipCertificateProfileResult(SkipCertificateRefusal.MalformedExtension, false);
                }
            }
            else if (extension.Oid == ExtendedKeyUsageOid)
            {
                if (!IsExtendedKeyUsage(extension.Value))
                {
                    return new SkipCertificateProfileResult(SkipCertificateRefusal.MalformedExtension, false);
                }
            }
            else if (extension.Oid == AccountChainRefCodec.Oid)
            {
                if (!AccountChainRefCodec.Decode(extension.Value).Succeeded)
                {
                    return new SkipCertificateProfileResult(SkipCertificateRefusal.MalformedExtension, false);
                }
            }
            else if (extension.Critical)
            {
                return new SkipCertificateProfileResult(SkipCertificateRefusal.CriticalExtensionNotAllowed, false);
            }
            else if (extension.Value.Length > MaximumOtherExtensionBytes)
            {
                return new SkipCertificateProfileResult(SkipCertificateRefusal.ExtensionTooLarge, false);
            }
        }

        return new SkipCertificateProfileResult(null, isCertificateAuthority);
    }

    /// <summary>
    /// Reads <c>BasicConstraints ::= SEQUENCE { cA BOOLEAN DEFAULT FALSE, pathLenConstraint INTEGER (0..MAX) OPTIONAL }</c>
    /// in DER, where a cA of FALSE is omitted.
    /// </summary>
    private static bool? ReadBasicConstraints(ReadOnlyMemory<byte> value)
    {
        try
        {
            AsnReader outer = new AsnReader(value, AsnEncodingRules.DER);
            AsnReader sequence = outer.ReadSequence();
            if (outer.HasData)
            {
                return null;
            }

            bool ca = false;
            if (sequence.HasData && sequence.PeekTag() == Asn1Tag.Boolean)
            {
                ca = sequence.ReadBoolean();
                if (!ca)
                {
                    return null;
                }
            }

            if (sequence.HasData && (sequence.ReadInteger() < 0 || sequence.HasData))
            {
                return null;
            }

            return ca;
        }
        catch (AsnContentException)
        {
            return null;
        }
    }

    /// <summary>Whether the value is <c>KeyUsage ::= BIT STRING</c> in DER, with at least one bit set.</summary>
    private static bool IsKeyUsage(ReadOnlyMemory<byte> value)
    {
        try
        {
            AsnReader reader = new AsnReader(value, AsnEncodingRules.DER);
            byte[] bits = reader.ReadBitString(out int _);
            return !reader.HasData && bits.Any(octet => octet != 0);
        }
        catch (AsnContentException)
        {
            return false;
        }
    }

    /// <summary>Whether the value is <c>ExtKeyUsageSyntax ::= SEQUENCE SIZE (1..MAX) OF KeyPurposeId</c> in DER.</summary>
    private static bool IsExtendedKeyUsage(ReadOnlyMemory<byte> value)
    {
        try
        {
            AsnReader outer = new AsnReader(value, AsnEncodingRules.DER);
            AsnReader purposes = outer.ReadSequence();
            if (outer.HasData || !purposes.HasData)
            {
                return false;
            }

            while (purposes.HasData)
            {
                purposes.ReadObjectIdentifier();
            }

            return true;
        }
        catch (AsnContentException)
        {
            return false;
        }
    }
}
