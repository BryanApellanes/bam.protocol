using System.Security.Cryptography.X509Certificates;
using Bam.Encryption;
using Bam.Protocol.Accounts;

namespace Bam.Protocol.ContentSignatures;

/// <summary>
/// Step 4 of verifying a content signature for SKIP (socialkeyinfrastructure.io#77; spec/content-signature.md,
/// "Verifying"; spec/account-key-chain.md, "chainRef"). It anchors both certificates in the payload account's key
/// chain, never in a platform trust store, and names the first rule that failed.
/// </summary>
/// <remarks>
/// <para>
/// <b>Certificate bytes come from anyone.</b> They are read with <see cref="SkipCertificateFields"/>, which never
/// recurses, and never handed to a recursive ASN.1 parser (bam.protocol#190 round 5). Both must declare ecdsa-with-SHA256
/// and carry flat names, and any extension outside the allow-list is bounded in size, so a certificate nested to the
/// part limit is refused before the platform or any later reader parses it. The device certificate reaches the
/// platform's chain build only after its chainRef resolved to its own key and its self-signature verified; any account
/// holder can sign one, which is why the shape checks come first. The build tolerates an invalid extension only because
/// every critical extension has already been parsed here.
/// </para>
/// <para>
/// <b>The order.</b> Read both certificates and check their extensions; verify the payload account's chain from genesis;
/// then the process certificate (anchored in the request key its chainRef's entry lists), the device certificate
/// (anchored in its own key, which the same entry lists), and last both keys' status at the chain head.
/// </para>
/// <para>
/// <b>Time.</b> The reference time is the earliest trusted receipt time for this payload, otherwise the signer's claimed
/// <c>signed</c>. A key removed from the account counts only with a receipt: for a compromised key, a receipt dated before
/// its <c>compromisedSince</c>. A retired key is refused until receipts carry the time the domain accepted the removal
/// (bam.protocol#103 part D).
/// </para>
/// </remarks>
public sealed class SkipContentCertificateRules : IContentCertificateRules
{
    /// <summary>The longest a process certificate may be valid for (threeheadz-tracker#45, "SKIP certificates").</summary>
    public static readonly TimeSpan MaximumProcessValidity = TimeSpan.FromHours(24);

    /// <summary>The only chain statuses the device certificate's build may report: the unhandled critical chainRef, which
    /// Windows also reports as an invalid extension.</summary>
    private const X509ChainStatusFlags TolerableDeviceStatus = X509ChainStatusFlags.HasNotSupportedCriticalExtension | X509ChainStatusFlags.InvalidExtension;

    private readonly IAccountKeyChainSource _chains;
    private readonly IContentReceiptTimes _receipts;
    private readonly AccountKeyChainVerifier _chainVerifier;

    /// <summary>The rules, with the chains they anchor in and the receipts they trust.</summary>
    /// <param name="chains">Where account key chains come from.</param>
    /// <param name="receipts">Which receipts count; <see cref="NoTrustedReceipts"/> until receipts have code.</param>
    /// <param name="signatures">Verifies the chain entries' device-key signatures.</param>
    /// <param name="chainOptions">The level the chains must name and their limits. Required: there's no default level, so
    /// the caller says which chains it accepts (bam.protocol#235). A chain from another level is refused as
    /// <see cref="SkipCertificateRefusal.ChainRefused"/> with <c>WrongLevel</c> at seq 0.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="chainOptions"/> is out of range.</exception>
    public SkipContentCertificateRules(IAccountKeyChainSource chains, IContentReceiptTimes receipts, IDetachedSignatureVerifier signatures, AccountKeyChainOptions chainOptions)
    {
        ArgumentNullException.ThrowIfNull(chains);
        ArgumentNullException.ThrowIfNull(receipts);
        ArgumentNullException.ThrowIfNull(signatures);
        ArgumentNullException.ThrowIfNull(chainOptions);
        _chains = chains;
        _receipts = receipts;
        _chainVerifier = new AccountKeyChainVerifier(chainOptions, signatures);
    }

    /// <inheritdoc />
    public async Task<ContentCertificateVerdict> CheckAsync(ContentCertificateCheck check, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(check);

        SkipCertificateFields? process = SkipCertificateFields.Read(check.Envelope.ProcessCertificate);
        SkipCertificateFields? device = SkipCertificateFields.Read(check.Envelope.DeviceCertificate);
        if (process is null || device is null)
        {
            return Refuse(SkipCertificateRefusal.MalformedCertificate, process is null ? "process" : "device", "isn't a v3 DER certificate in the shape SKIP issues.");
        }

        foreach ((SkipCertificateFields fields, string which) in new[] { (process, "process"), (device, "device") })
        {
            if (!fields.SignedWithEcdsaSha256)
            {
                return Refuse(SkipCertificateRefusal.UnsupportedSignatureAlgorithm, which, "doesn't declare ecdsa-with-SHA256 in both its signature algorithm fields.");
            }

            if (!fields.HasFlatNames())
            {
                return Refuse(SkipCertificateRefusal.MalformedName, which, "has an issuer or subject outside SKIP's flat name profile.");
            }
        }

        SkipCertificateProfileResult processProfile = SkipCertificateProfile.Check(process);
        if (!processProfile.Passed)
        {
            return Refuse(processProfile.RefusalCode!, "process", "has extensions the chainRef rule refuses.");
        }

        SkipCertificateProfileResult deviceProfile = SkipCertificateProfile.Check(device);
        if (!deviceProfile.Passed)
        {
            return Refuse(deviceProfile.RefusalCode!, "device", "has extensions the chainRef rule refuses.");
        }

        AccountChainRef processRef = check.ProcessChainRef;
        AccountKeyCodecResult<AccountChainRef> processRefResult = AccountChainRefCodec.FromCertificate(check.ProcessCertificate);
        if (!processRefResult.Succeeded || processRefResult.Value != processRef)
        {
            return Refuse(SkipCertificateRefusal.NoChainRef, "process", processRefResult.Error ?? "carries another chainRef than the one the signature was checked under.");
        }

        AccountKeyCodecResult<AccountChainRef> deviceRefResult = AccountChainRefCodec.FromCertificate(check.DeviceCertificate);
        if (!deviceRefResult.Succeeded || deviceRefResult.Value is null)
        {
            return Refuse(SkipCertificateRefusal.NoChainRef, "device", deviceRefResult.Error ?? "has no chainRef.");
        }

        AccountChainRef deviceRef = deviceRefResult.Value;
        if (!string.Equals(deviceRef.AccountId, processRef.AccountId, StringComparison.Ordinal))
        {
            return Refuse(SkipCertificateRefusal.WrongAccount, "device", "names another account than the payload's.");
        }

        if (deviceRef != processRef)
        {
            return Refuse(SkipCertificateRefusal.DeviceMismatch, "device", "names another chain entry than the process certificate.");
        }

        AccountKeyChain? chain = await _chains.FindAsync(processRef.AccountId, processRef.Seq, cancellationToken).ConfigureAwait(false);
        if (chain is null)
        {
            return ContentCertificateVerdict.Refuse(SkipCertificateRefusal.ChainNotFound, "No account key chain was found for the payload's account.");
        }

        AccountKeyVerification verification = _chainVerifier.Verify(chain);
        if (verification is not AccountKeyVerification.Verified verified)
        {
            AccountKeyVerification.Refused refused = (AccountKeyVerification.Refused)verification;
            return ContentCertificateVerdict.Refuse(SkipCertificateRefusal.ChainRefused, $"The account key chain was refused at seq {refused.Seq}: {refused.Code}.");
        }

        AccountKeyState state = verified.State;
        DateTimeOffset? receiptTime = await _receipts.EarliestAsync(check, cancellationToken).ConfigureAwait(false);
        if (receiptTime is null && !IsRepresentable(check.Payload.Signed))
        {
            return Refuse(SkipCertificateRefusal.ProcessCertificateNotValid, "process", "can't be valid at a signed time past the year 9999.");
        }

        DateTimeOffset referenceTime = receiptTime ?? DateTimeOffset.FromUnixTimeSeconds(check.Payload.Signed);

        AccountDeviceKey? listed = state.DeviceListedAt(processRef.Seq);
        string requestFingerprint = listed?.RequestFingerprint ?? string.Empty;
        AccountChainRefResolution processResolution = state.ResolveChainRef(processRef, requestFingerprint, AccountKeyRole.Request);
        if (processResolution != AccountChainRefResolution.Resolved || listed is null)
        {
            return Refuse(processResolution.ToString(), "process", "doesn't resolve to a request key in the account's chain.");
        }

        if (!process.IsSignedBy(listed.RequestSpki))
        {
            return Refuse(SkipCertificateRefusal.NotIssuedByRequestKey, "process", "isn't signed by the request key its chainRef's entry lists.");
        }

        if (processProfile.IsCertificateAuthority)
        {
            return Refuse(SkipCertificateRefusal.ProcessCertificateIsCa, "process", "says it is a certificate authority.");
        }

        if (process.NotAfter - process.NotBefore > MaximumProcessValidity)
        {
            return Refuse(SkipCertificateRefusal.ProcessValidityTooLong, "process", "is valid for more than 24 hours.");
        }

        if (!process.IsValidAt(referenceTime))
        {
            return Refuse(SkipCertificateRefusal.ProcessCertificateNotValid, "process", $"isn't valid at the reference time {referenceTime:O}.");
        }

        string? deviceFingerprint = device.SubjectKeyFingerprint();
        if (deviceFingerprint is null)
        {
            return Refuse(SkipCertificateRefusal.UnsupportedKey, "device", "doesn't carry a canonical P-256 key.");
        }

        AccountChainRefResolution deviceResolution = state.ResolveChainRef(deviceRef, deviceFingerprint, AccountKeyRole.Device);
        if (deviceResolution != AccountChainRefResolution.Resolved)
        {
            return Refuse(deviceResolution.ToString(), "device", "doesn't resolve to its own key in the account's chain.");
        }

        if (!device.IsSignedBy(device.SubjectPublicKeyInfo.Span))
        {
            return Refuse(SkipCertificateRefusal.DeviceNotSelfSigned, "device", "isn't signed by its own key.");
        }

        if (!device.IsValidAt(referenceTime))
        {
            return Refuse(SkipCertificateRefusal.DeviceCertificateNotValid, "device", $"isn't valid at the reference time {referenceTime:O}.");
        }

        string? pathProblem = DevicePathProblem(check.DeviceCertificate, referenceTime);
        if (pathProblem is not null)
        {
            return Refuse(SkipCertificateRefusal.DevicePathRefused, "device", pathProblem);
        }

        string? removed = RemovedKeyProblem(state.KeyStatusAt(deviceFingerprint), "device", receiptTime)
            ?? RemovedKeyProblem(state.KeyStatusAt(listed.RequestFingerprint), "request", receiptTime);
        if (removed is not null)
        {
            return ContentCertificateVerdict.Refuse(SkipCertificateRefusal.KeyRemoved, removed);
        }

        return ContentCertificateVerdict.Accept(referenceTime, receiptTime is not null);
    }

    /// <summary>
    /// Builds the device certificate with the platform, trusting exactly that certificate, at the reference time, with no
    /// extra store and nothing fetched. Returns why the build is refused, or null when it reported nothing but the
    /// unhandled chainRef.
    /// </summary>
    private static string? DevicePathProblem(X509Certificate2 device, DateTimeOffset referenceTime)
    {
        using X509Chain chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(device);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationTime = referenceTime.UtcDateTime;
        chain.ChainPolicy.VerificationTimeIgnored = false;
        chain.Build(device);

        if (chain.ChainElements.Count != 1)
        {
            return $"built a path of {chain.ChainElements.Count} certificates, not itself alone.";
        }

        X509ChainStatusFlags flags = chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (all, status) => all | status.Status);
        foreach (X509ChainElement element in chain.ChainElements)
        {
            flags = element.ChainElementStatus.Aggregate(flags, (all, status) => all | status.Status);
        }

        X509ChainStatusFlags refused = flags & ~TolerableDeviceStatus;
        return refused == X509ChainStatusFlags.NoError ? null : $"the platform's build reported {refused}.";
    }

    /// <summary>
    /// Why a key's status at the head refuses the content, or null when it doesn't: a current key passes; a compromised
    /// key passes only with a receipt dated before <c>compromisedSince</c>; a retired key doesn't pass yet.
    /// </summary>
    private static string? RemovedKeyProblem(AccountKeyStatus status, string which, DateTimeOffset? receiptTime)
    {
        if (status.Kind == AccountKeyStatusKind.Current)
        {
            return null;
        }

        if (status.Kind != AccountKeyStatusKind.Removed)
        {
            return $"The {which} key isn't in the account's chain.";
        }

        if (status.Reason == AccountKeyRemovalReason.Compromised && ReceiptPredatesCompromise(receiptTime, status.CompromisedSince))
        {
            return null;
        }

        return status.Reason == AccountKeyRemovalReason.Compromised
            ? $"The {which} key was marked compromised, and no trusted receipt dates the content before that."
            : $"The {which} key was retired from the account, and no trusted receipt dates the content before that.";
    }

    /// <summary>
    /// Whether a trusted receipt dates content before a key's <c>compromisedSince</c>. Fails closed: no receipt, no
    /// <c>compromisedSince</c>, or one past what <see cref="DateTimeOffset"/> can hold (the entry codec bounds it only
    /// below) is never "before".
    /// </summary>
    /// <param name="receiptTime">The earliest trusted receipt time, if any.</param>
    /// <param name="compromisedSince">The removal entry's <c>compromisedSince</c>, in Unix seconds, if any.</param>
    /// <returns>True only when both are present and the receipt is strictly earlier.</returns>
    public static bool ReceiptPredatesCompromise(DateTimeOffset? receiptTime, long? compromisedSince)
    {
        return receiptTime is DateTimeOffset receipt && compromisedSince is long since && IsRepresentable(since)
            && receipt < DateTimeOffset.FromUnixTimeSeconds(since);
    }

    /// <summary>Whether Unix seconds fall inside what <see cref="DateTimeOffset"/> can hold.</summary>
    private static bool IsRepresentable(long unixSeconds)
        => unixSeconds >= DateTimeOffset.MinValue.ToUnixTimeSeconds() && unixSeconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    private static ContentCertificateVerdict Refuse(string code, string which, string why) => ContentCertificateVerdict.Refuse(code, $"The {which} certificate {why}");
}
