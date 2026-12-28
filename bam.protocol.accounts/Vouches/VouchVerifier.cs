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

    /// <summary>The standing check couldn't tell whether the voucher's key counts, so the vouch is refused.</summary>
    VoucherKeyStandingUnknown,

    /// <summary>The standing check couldn't tell whether the vouchee's key counts, so the vouch is refused.</summary>
    VoucheeKeyStandingUnknown,
}

/// <summary>What a standing check says about one side's key.</summary>
public enum VouchKeyStanding
{
    /// <summary>The check couldn't answer: the chain is unknown, the source can't be reached, or the evidence is
    /// incomplete. A vouch is refused on this, exactly as on <see cref="DoesNotCount"/>. It is the default value.</summary>
    CannotTell,

    /// <summary>The key doesn't count for that side's chain.</summary>
    DoesNotCount,

    /// <summary>The key counts for that side's chain.</summary>
    Counts,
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
/// Whether one side's device key counts for that side's chain, by the key's evaluated standing. This is where the
/// standing check plugs into <see cref="VouchVerifier.VerifyAsync"/>. It gets the whole statement and the side being
/// checked, so it can match evidence (such as a receipt) to the signed payload.
/// <para>
/// Every implementation must hold to these:
/// <list type="bullet">
/// <item>The key counts by its evaluated standing, not by whether it is current at the head of a bare chain.</item>
/// <item>The statement's <see cref="VouchStatement.Time"/> is only the signers' claim. It never makes a removed key
/// count. A retired key's vouch counts only with a trusted receipt from before the key stopped. A compromised key's
/// vouch counts only with a trusted receipt from before its compromised-since time, and also before its stop when its
/// standing gives one. Marking a retired key compromised never widens what counts. A check that can't tell which came
/// first answers <see cref="VouchKeyStanding.CannotTell"/>. The full rule is bam.protocol#335.</item>
/// <item>A key whose chain is of another level than the statement's <see cref="VouchStatement.Level"/> doesn't count.
/// The host also checks that the statement's level is the level it serves.</item>
/// <item>A key that has only been requested, added to the chain but not finished, doesn't count.</item>
/// <item>Subject to the request-only mark, still pending: a device key marked request-only never counts for a vouch,
/// because a vouch is content signed as the person.</item>
/// <item>It fails closed. When it can't answer, it says <see cref="VouchKeyStanding.CannotTell"/>, and the vouch is
/// refused; it never defaults to <see cref="VouchKeyStanding.Counts"/>.</item>
/// </list>
/// </para>
/// </summary>
public interface IVouchKeyStanding
{
    /// <summary>
    /// The standing of <paramref name="deviceSpki"/> as the key that signed <paramref name="statement"/> for
    /// <paramref name="party"/>: the chain checked is <see cref="VouchStatement.VoucherChainId"/> for the voucher and
    /// <see cref="VouchStatement.VoucheeChainId"/> for the vouchee.
    /// </summary>
    /// <param name="statement">The vouch, whose payload both people signed.</param>
    /// <param name="party">The side being checked.</param>
    /// <param name="deviceSpki">That side's device key: a canonical SubjectPublicKeyInfo.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>Whether the key counts, doesn't, or the check can't tell.</returns>
    Task<VouchKeyStanding> StandingOfAsync(VouchStatement statement, VouchParty party, byte[] deviceSpki, CancellationToken cancellationToken);
}

/// <summary>
/// Checks a <see cref="VouchStatement"/>: both people signed, each signature is in its one DER form, and each verifies
/// against the public key given for that side. A vouch with one signature is refused.
/// <para>
/// <see cref="Verify"/> checks the signatures only; it doesn't know which chain a key belongs to.
/// <see cref="VerifyAsync"/> also asks an <see cref="IVouchKeyStanding"/> whether each key counts for its chain, and a
/// vouch is accepted only through that call.
/// </para>
/// <para>
/// Neither call checks that <see cref="VouchStatement.Exchanged"/> is fresh or unused, or that
/// <see cref="VouchStatement.Time"/> is near now; those are the store's checks.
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
    /// Checks both signatures as <see cref="Verify"/> does, then asks <paramref name="standing"/> about each side's key
    /// against that side's own chain. A vouch is accepted only when both keys count; a key that doesn't count, or whose
    /// standing the check can't tell, refuses it. The statement's time is the signers' claim and is not evidence of
    /// when the vouch was made.
    /// </summary>
    /// <param name="statement">The vouch.</param>
    /// <param name="voucherSpki">The voucher's device key.</param>
    /// <param name="voucheeSpki">The vouchee's device key.</param>
    /// <param name="standing">Says whether a key counts for its side's chain by its evaluated standing.</param>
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

        VouchKeyStanding voucher = await standing.StandingOfAsync(statement, VouchParty.Voucher, voucherSpki, cancellationToken).ConfigureAwait(false);
        if (voucher != VouchKeyStanding.Counts)
        {
            return voucher == VouchKeyStanding.DoesNotCount
                ? Refuse(VouchRefusal.VoucherKeyHasNoStanding, "The voucher's key doesn't count for the voucher's chain.")
                : Refuse(VouchRefusal.VoucherKeyStandingUnknown, "Whether the voucher's key counts can't be told, so the vouch is refused.");
        }

        VouchKeyStanding vouchee = await standing.StandingOfAsync(statement, VouchParty.Vouchee, voucheeSpki, cancellationToken).ConfigureAwait(false);
        if (vouchee != VouchKeyStanding.Counts)
        {
            return vouchee == VouchKeyStanding.DoesNotCount
                ? Refuse(VouchRefusal.VoucheeKeyHasNoStanding, "The vouchee's key doesn't count for the vouchee's chain.")
                : Refuse(VouchRefusal.VoucheeKeyStandingUnknown, "Whether the vouchee's key counts can't be told, so the vouch is refused.");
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
