using Bam.Encryption.DeviceKeys;

namespace Bam.Protocol.Accounts;

/// <summary>Which of the two people in a vouch is signing.</summary>
public enum VouchParty
{
    /// <summary>The person giving the vouch.</summary>
    Voucher,

    /// <summary>The person receiving the vouch.</summary>
    Vouchee,
}

/// <summary>
/// Adds one person's signature to a <see cref="VouchStatement"/> with a device key held in an
/// <see cref="IDeviceKeyStore"/>. Each person's app calls it once, for its own side, with a current device key of that
/// person's chain; the statement then carries both signatures over the same payload. It never throws for a malformed
/// statement or a store failure: each comes back as a failed result for the app to show.
/// </summary>
public sealed class VouchSigner
{
    private readonly IDeviceKeyStore _store;

    /// <summary>
    /// A signer over a device key store.
    /// </summary>
    /// <param name="store">The store that holds the signing person's device key.</param>
    public VouchSigner(IDeviceKeyStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>
    /// Signs <paramref name="statement"/>'s payload for <paramref name="party"/> (one prompt) and returns the statement
    /// with that side's signature set, in its one strict, low-S DER form. The other side's signature is kept as it was.
    /// Both people sign identical bytes, so the signature doesn't record which side signed: before prompting, the signer
    /// refuses unless <paramref name="signerChainId"/> is the chain the statement names for <paramref name="party"/>.
    /// </summary>
    /// <param name="statement">The statement; its fields must make a payload.</param>
    /// <param name="party">Which side is signing.</param>
    /// <param name="signerChainId">The chain id of the person signing: it must be the statement's
    /// <see cref="VouchStatement.VoucherChainId"/> for the voucher, or <see cref="VouchStatement.VoucheeChainId"/> for the
    /// vouchee.</param>
    /// <param name="key">The signing person's current device key.</param>
    /// <param name="promptReason">What the platform prompt shows, if it shows one.</param>
    /// <param name="cancellationToken">Cancels the signing.</param>
    /// <returns>The signed statement; <see cref="DeviceKeyErrorCategory.InvalidRequest"/> when the statement's fields
    /// can't make a payload, the signer's chain isn't the one the statement names for its side, or the store's signature isn't a strict DER P-256 signature;
    /// <see cref="DeviceKeyErrorCategory.Cancelled"/> on cancellation; otherwise the store's own error.</returns>
    public async Task<DeviceKeyResult<VouchStatement>> SignAsync(VouchStatement statement, VouchParty party, string signerChainId, DeviceKeyId key, string? promptReason = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(key);
        if (party is not (VouchParty.Voucher or VouchParty.Vouchee))
        {
            return DeviceKeyResult<VouchStatement>.Failure(DeviceKeyErrorCategory.InvalidRequest, "party is the voucher or the vouchee.");
        }

        AccountKeyCodecResult<byte[]> payload = statement.Payload();
        if (!payload.Succeeded || payload.Value is null)
        {
            return DeviceKeyResult<VouchStatement>.Failure(DeviceKeyErrorCategory.InvalidRequest, payload.Error ?? "The vouch can't be encoded.");
        }

        string namedChain = party == VouchParty.Voucher ? statement.VoucherChainId : statement.VoucheeChainId;
        if (!string.Equals(signerChainId, namedChain, StringComparison.Ordinal))
        {
            return DeviceKeyResult<VouchStatement>.Failure(DeviceKeyErrorCategory.InvalidRequest,
                party == VouchParty.Voucher ? "The statement names another chain as the voucher." : "The statement names another chain as the vouchee.");
        }

        DeviceKeyResult<DeviceKeySignature> signed;
        try
        {
            signed = await _store.SignAsync(key, payload.Value, promptReason, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return DeviceKeyResult<VouchStatement>.Failure(DeviceKeyErrorCategory.Cancelled,
                cancellationToken.IsCancellationRequested ? "The request was cancelled." : "The device key store cancelled the request.");
        }

        if (!signed.Succeeded || signed.Value is null)
        {
            DeviceKeyError error = signed.Error ?? new DeviceKeyError(DeviceKeyErrorCategory.PlatformFailure, "The device key store failed.");
            return DeviceKeyResult<VouchStatement>.Failure(error.Category, error.Message);
        }

        if (signed.Value.Der is null || !AccountKeyDerSignature.TryCanonicalize(signed.Value.Der, out byte[] canonical))
        {
            return DeviceKeyResult<VouchStatement>.Failure(DeviceKeyErrorCategory.InvalidRequest, "The store's signature isn't a strict DER P-256 ECDSA signature.");
        }

        VouchStatement result = party == VouchParty.Voucher
            ? statement with { VoucherSignature = canonical }
            : statement with { VoucheeSignature = canonical };
        return DeviceKeyResult<VouchStatement>.Success(result);
    }
}
