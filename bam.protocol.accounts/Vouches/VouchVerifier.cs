using Bam.Encryption;
using Org.BouncyCastle.Security;

namespace Bam.Protocol.Accounts;

/// <summary>Why a vouch was refused, or <see cref="None"/> when it verified.</summary>
public enum VouchRefusal
{
    /// <summary>The vouch verified.</summary>
    None,

    /// <summary>The statement's fields can't make a payload.</summary>
    MalformedStatement,

    /// <summary>The voucher hasn't signed.</summary>
    MissingVoucherSignature,

    /// <summary>The vouchee hasn't signed.</summary>
    MissingVoucheeSignature,

    /// <summary>A public key given to check against isn't a canonical P-256 SubjectPublicKeyInfo.</summary>
    MalformedKey,

    /// <summary>Both sides were given the same key: a vouch needs two people.</summary>
    SameKey,

    /// <summary>A signature isn't in its one strict, low-S DER form.</summary>
    NonCanonicalSignature,

    /// <summary>The voucher's signature doesn't verify against the voucher's key.</summary>
    BadVoucherSignature,

    /// <summary>The vouchee's signature doesn't verify against the vouchee's key.</summary>
    BadVoucheeSignature,

    /// <summary>The voucher's key doesn't count for the voucher's chain by its standing.</summary>
    VoucherKeyHasNoStanding,

    /// <summary>The vouchee's key doesn't count for the vouchee's chain by its standing.</summary>
    VoucheeKeyHasNoStanding,
}

/// <summary>
/// The outcome of checking a vouch.
/// </summary>
/// <param name="Refusal">Why it was refused, or <see cref="VouchRefusal.None"/>.</param>
/// <param name="Message">Why, for people; empty when it verified.</param>
public sealed record VouchVerification(VouchRefusal Refusal, string Message)
{
    /// <summary>A vouch that verified.</summary>
    public static VouchVerification Verified { get; } = new VouchVerification(VouchRefusal.None, string.Empty);

    /// <summary>Whether the vouch verified.</summary>
    public bool IsVerified => Refusal == VouchRefusal.None;
}

/// <summary>
/// Whether a device key counts for a chain, by the key's evaluated standing, at the time a vouch says it was made. This
/// is where the standing check plugs into <see cref="VouchVerifier.VerifyAsync"/>.
/// </summary>
public interface IVouchKeyStanding
{
    /// <summary>
    /// Whether <paramref name="deviceSpki"/> is a device key of <paramref name="chainId"/> that counts, by its evaluated
    /// standing, at <paramref name="time"/>.
    /// </summary>
    /// <param name="level">The level of the chain.</param>
    /// <param name="chainId">The chain id: 64 lowercase hex digits.</param>
    /// <param name="deviceSpki">The device key's canonical SubjectPublicKeyInfo.</param>
    /// <param name="time">The vouch's time, as a Unix time in seconds.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>True when the key counts.</returns>
    Task<bool> CountsAsync(ProcessModes level, string chainId, byte[] deviceSpki, long time, CancellationToken cancellationToken);
}

/// <summary>
/// Checks a <see cref="VouchStatement"/>: both people signed, each signature is in its one DER form, and each verifies
/// against the public key given for that side. A vouch with one signature is refused.
/// <para>
/// <see cref="Verify"/> checks the signatures only; it doesn't know which chain a key belongs to.
/// <see cref="VerifyAsync"/> also asks an <see cref="IVouchKeyStanding"/> whether each key counts for its chain, and a
/// vouch is accepted only through that call.
/// </para>
/// </summary>
public sealed class VouchVerifier
{
    private readonly IDetachedSignatureVerifier _signatures;

    /// <summary>
    /// A verifier.
    /// </summary>
    /// <param name="signatures">Verifies the device keys' signatures.</param>
    public VouchVerifier(IDetachedSignatureVerifier signatures)
    {
        _signatures = signatures ?? throw new ArgumentNullException(nameof(signatures));
    }

    /// <summary>
    /// Checks both signatures on <paramref name="statement"/> against the two device keys.
    /// </summary>
    /// <param name="statement">The vouch.</param>
    /// <param name="voucherSpki">The voucher's device key: a canonical P-256 SubjectPublicKeyInfo.</param>
    /// <param name="voucheeSpki">The vouchee's device key: a canonical P-256 SubjectPublicKeyInfo.</param>
    /// <returns>The outcome. Never throws for a bad statement, key or signature.</returns>
    public VouchVerification Verify(VouchStatement statement, byte[] voucherSpki, byte[] voucheeSpki)
    {
        ArgumentNullException.ThrowIfNull(statement);
        AccountKeyCodecResult<byte[]> payload = statement.Payload();
        if (!payload.Succeeded || payload.Value is null)
        {
            return Refuse(VouchRefusal.MalformedStatement, payload.Error ?? "The vouch can't be encoded.");
        }

        if (statement.VoucherSignature is not { Length: > 0 })
        {
            return Refuse(VouchRefusal.MissingVoucherSignature, "The voucher hasn't signed; a vouch needs both people's signatures.");
        }

        if (statement.VoucheeSignature is not { Length: > 0 })
        {
            return Refuse(VouchRefusal.MissingVoucheeSignature, "The vouchee hasn't signed; a vouch needs both people's signatures.");
        }

        if (voucherSpki is null || voucheeSpki is null || !AccountKeyText.IsCanonicalSpki(voucherSpki) || !AccountKeyText.IsCanonicalSpki(voucheeSpki))
        {
            return Refuse(VouchRefusal.MalformedKey, "Each key is a canonical P-256 SubjectPublicKeyInfo.");
        }

        if (voucherSpki.AsSpan().SequenceEqual(voucheeSpki))
        {
            return Refuse(VouchRefusal.SameKey, "The voucher and the vouchee signed with the same key.");
        }

        if (!AccountKeyDerSignature.IsCanonical(statement.VoucherSignature) || !AccountKeyDerSignature.IsCanonical(statement.VoucheeSignature))
        {
            return Refuse(VouchRefusal.NonCanonicalSignature, "Each signature is strict DER with a low S.");
        }

        if (!Verifies(payload.Value, statement.VoucherSignature, voucherSpki))
        {
            return Refuse(VouchRefusal.BadVoucherSignature, "The voucher's signature doesn't verify.");
        }

        if (!Verifies(payload.Value, statement.VoucheeSignature, voucheeSpki))
        {
            return Refuse(VouchRefusal.BadVoucheeSignature, "The vouchee's signature doesn't verify.");
        }

        return VouchVerification.Verified;
    }

    /// <summary>
    /// Checks both signatures as <see cref="Verify"/> does, then asks <paramref name="standing"/> whether each key counts
    /// for its own chain at the vouch's time. A vouch is accepted only when all of it holds.
    /// </summary>
    /// <param name="statement">The vouch.</param>
    /// <param name="voucherSpki">The voucher's device key.</param>
    /// <param name="voucheeSpki">The vouchee's device key.</param>
    /// <param name="standing">Says whether a key counts for a chain by its evaluated standing.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>The outcome.</returns>
    public async Task<VouchVerification> VerifyAsync(VouchStatement statement, byte[] voucherSpki, byte[] voucheeSpki, IVouchKeyStanding standing,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(standing);
        VouchVerification signed = Verify(statement, voucherSpki, voucheeSpki);
        if (!signed.IsVerified)
        {
            return signed;
        }

        if (!await standing.CountsAsync(statement.Level, statement.VoucherChainId, voucherSpki, statement.Time, cancellationToken).ConfigureAwait(false))
        {
            return Refuse(VouchRefusal.VoucherKeyHasNoStanding, "The voucher's key doesn't count for the voucher's chain.");
        }

        if (!await standing.CountsAsync(statement.Level, statement.VoucheeChainId, voucheeSpki, statement.Time, cancellationToken).ConfigureAwait(false))
        {
            return Refuse(VouchRefusal.VoucheeKeyHasNoStanding, "The vouchee's key doesn't count for the vouchee's chain.");
        }

        return VouchVerification.Verified;
    }

    private bool Verifies(byte[] payload, byte[] signature, byte[] spki)
    {
        IPublicKey key = new EccPublicKey(PublicKeyFactory.CreateKey(spki));
        return _signatures.Verify(payload, signature, key, AccountKeyChainVerifier.DeviceKeyAlgorithm).Success;
    }

    private static VouchVerification Refuse(VouchRefusal refusal, string message) => new VouchVerification(refusal, message);
}
