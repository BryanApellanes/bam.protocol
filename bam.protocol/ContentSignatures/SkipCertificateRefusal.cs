namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// The content certificate rules' own refusal codes (socialkeyinfrastructure.io#77). The content-signature verifier
/// reports them as <c>CertificateRefused</c> with the code in <c>CertificateCode</c>. Each names the first rule that
/// failed. The account-chain resolutions keep bam.protocol's names (<c>WrongAccount</c>, <c>NoSuchEntry</c>,
/// <c>HashMismatch</c>, <c>KeyNotListedThere</c>).
/// </summary>
public static class SkipCertificateRefusal
{
    /// <summary>A certificate isn't a v3 DER certificate with extensions in the shape the rules read.</summary>
    public const string MalformedCertificate = nameof(MalformedCertificate);

    /// <summary>A certificate lists the same extension twice (RFC 5280, 4.2).</summary>
    public const string DuplicateExtension = nameof(DuplicateExtension);

    /// <summary>A certificate marks critical an extension outside the allow-list: basicConstraints, keyUsage,
    /// extKeyUsage and chainRef.</summary>
    public const string CriticalExtensionNotAllowed = nameof(CriticalExtensionNotAllowed);

    /// <summary>An allow-listed extension doesn't parse as its type.</summary>
    public const string MalformedExtension = nameof(MalformedExtension);

    /// <summary>An extension outside the allow-list has a value larger than
    /// <see cref="SkipCertificateProfile.MaximumOtherExtensionBytes"/>.</summary>
    public const string ExtensionTooLarge = nameof(ExtensionTooLarge);

    /// <summary>The issuer or subject isn't a flat name: too large, too many RDNs or attributes, or an attribute value
    /// that isn't a primitive string (<see cref="SkipCertificateFields.HasFlatNames"/>).</summary>
    public const string MalformedName = nameof(MalformedName);

    /// <summary>The certificate doesn't declare ecdsa-with-SHA256, with no parameters, in both its signature algorithm
    /// fields.</summary>
    public const string UnsupportedSignatureAlgorithm = nameof(UnsupportedSignatureAlgorithm);

    /// <summary>A certificate doesn't carry exactly one critical chainRef.</summary>
    public const string NoChainRef = nameof(NoChainRef);

    /// <summary>A certificate's key isn't a P-256 key in its canonical form.</summary>
    public const string UnsupportedKey = nameof(UnsupportedKey);

    /// <summary>No account key chain was found for the payload's account.</summary>
    public const string ChainNotFound = nameof(ChainNotFound);

    /// <summary>The payload's account key chain doesn't verify from genesis.</summary>
    public const string ChainRefused = nameof(ChainRefused);

    /// <summary>A chainRef names another account than the payload's.</summary>
    public const string WrongAccount = nameof(WrongAccount);

    /// <summary>The chain has no entry at a chainRef's seq.</summary>
    public const string NoSuchEntry = nameof(NoSuchEntry);

    /// <summary>The entry at a chainRef's seq has another envelope hash.</summary>
    public const string HashMismatch = nameof(HashMismatch);

    /// <summary>The entry a chainRef names didn't list the key in that role.</summary>
    public const string KeyNotListedThere = nameof(KeyNotListedThere);

    /// <summary>The device certificate names another entry than the process certificate: they aren't one device's.</summary>
    public const string DeviceMismatch = nameof(DeviceMismatch);

    /// <summary>The process certificate's signature doesn't verify under the request key its chainRef's entry lists.</summary>
    public const string NotIssuedByRequestKey = nameof(NotIssuedByRequestKey);

    /// <summary>The process certificate says it is a certificate authority.</summary>
    public const string ProcessCertificateIsCa = nameof(ProcessCertificateIsCa);

    /// <summary>The process certificate is valid for more than 24 hours.</summary>
    public const string ProcessValidityTooLong = nameof(ProcessValidityTooLong);

    /// <summary>The process certificate isn't valid at the reference time.</summary>
    public const string ProcessCertificateNotValid = nameof(ProcessCertificateNotValid);

    /// <summary>The device certificate isn't signed by its own subject key.</summary>
    public const string DeviceNotSelfSigned = nameof(DeviceNotSelfSigned);

    /// <summary>The device certificate isn't valid at the reference time.</summary>
    public const string DeviceCertificateNotValid = nameof(DeviceCertificateNotValid);

    /// <summary>The platform's build of the device certificate reported a status other than the unhandled chainRef.</summary>
    public const string DevicePathRefused = nameof(DevicePathRefused);

    /// <summary>A key was removed from the account, and no trusted receipt dates the content before that.</summary>
    public const string KeyRemoved = nameof(KeyRemoved);
}
