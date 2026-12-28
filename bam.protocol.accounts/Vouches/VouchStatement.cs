using System.Text;

namespace Bam.Protocol.Accounts;

/// <summary>
/// An in-person vouch (<c>BAM-VOUCH-1</c>): two people, each with an account key chain, meet, exchange a fresh value by
/// NFC or QR, and both sign the same statement with a current device key of their own chain. A vouch counts only with
/// both signatures; one signature is refused. Vouches are stored beside the chains, never in them.
/// </summary>
/// <param name="Level">The level both chains belong to: dev, test or prod.</param>
/// <param name="VoucherChainId">The chain id of the person giving the vouch: 64 lowercase hex digits.</param>
/// <param name="VoucheeChainId">The chain id of the person receiving the vouch: 64 lowercase hex digits, not the
/// voucher's.</param>
/// <param name="Exchanged">The value the two exchanged in person: 16 to 128 characters of the base64url alphabet.</param>
/// <param name="Time">When the vouch was made: a non-negative Unix time in seconds.</param>
/// <param name="VoucherSignature">The voucher's device key's strict, low-S DER signature over <see cref="Payload"/>;
/// empty until the voucher signs.</param>
/// <param name="VoucheeSignature">The vouchee's device key's strict, low-S DER signature over <see cref="Payload"/>;
/// empty until the vouchee signs.</param>
public sealed record VouchStatement(ProcessModes Level, string VoucherChainId, string VoucheeChainId, string Exchanged, long Time,
    byte[] VoucherSignature, byte[] VoucheeSignature)
{
    /// <summary>The tag the payload starts with.</summary>
    public const string Tag = "BAM-VOUCH-1";

    /// <summary>
    /// A statement neither person has signed yet.
    /// </summary>
    /// <param name="level">The level.</param>
    /// <param name="voucherChainId">The voucher's chain id.</param>
    /// <param name="voucheeChainId">The vouchee's chain id.</param>
    /// <param name="exchanged">The value exchanged in person.</param>
    /// <param name="time">When, as a Unix time in seconds.</param>
    /// <returns>The unsigned statement.</returns>
    public static VouchStatement Unsigned(ProcessModes level, string voucherChainId, string voucheeChainId, string exchanged, long time)
        => new VouchStatement(level, voucherChainId, voucheeChainId, exchanged, time, Array.Empty<byte>(), Array.Empty<byte>());

    /// <summary>Whether both people have signed. Says nothing about whether the signatures verify.</summary>
    public bool HasBothSignatures => VoucherSignature is { Length: > 0 } && VoucheeSignature is { Length: > 0 };

    /// <summary>
    /// The bytes both people sign: <c>BAM-VOUCH-1</c>, then <c>level</c>, <c>voucher</c>, <c>vouchee</c>,
    /// <c>exchanged</c> and <c>time</c> as <c>key:value</c> lines joined by <c>\n</c>, UTF-8, with no trailing newline
    /// (the layout of <see cref="UnbindReceipt.Payload"/> and the account key chain entries). The signatures are not
    /// part of the payload, so both people sign identical bytes.
    /// </summary>
    /// <returns>The payload, or why the statement's fields can't be one.</returns>
    public AccountKeyCodecResult<byte[]> Payload()
    {
        if (VoucherChainId is null || !AccountKeyText.IsHex64(VoucherChainId) || VoucheeChainId is null || !AccountKeyText.IsHex64(VoucheeChainId))
        {
            return AccountKeyCodecResult<byte[]>.Failure("voucher and vouchee are chain ids: 64 lowercase hex digits.");
        }

        if (VoucherChainId == VoucheeChainId)
        {
            return AccountKeyCodecResult<byte[]>.Failure("voucher and vouchee are different chains.");
        }

        if (!AccountKeyEntryCodec.IsLevel(Level))
        {
            return AccountKeyCodecResult<byte[]>.Failure("level is dev, test or prod.");
        }

        if (Exchanged is null || !AccountKeyText.IsNonce(Exchanged))
        {
            return AccountKeyCodecResult<byte[]>.Failure("exchanged is 16 to 128 characters of the base64url alphabet.");
        }

        if (Time < 0)
        {
            return AccountKeyCodecResult<byte[]>.Failure("time is a non-negative Unix time in seconds.");
        }

        string text = string.Join('\n', Tag, "level:" + AccountKeyEntryCodec.LevelName(Level), "voucher:" + VoucherChainId, "vouchee:" + VoucheeChainId,
            "exchanged:" + Exchanged, "time:" + AccountKeyText.Decimal(Time));
        return AccountKeyCodecResult<byte[]>.Success(Encoding.UTF8.GetBytes(text));
    }
}
