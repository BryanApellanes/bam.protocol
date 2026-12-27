using System.Formats.Asn1;
using System.Text;
using Bam.Encryption.DeviceKeys;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Bam.Protocol;

/// <summary>
/// Signs DPoP proofs with a device key: a P-256 key an <see cref="IDeviceKeyStore"/> holds and never lets out, such as
/// one in a TPM, a Secure Enclave or an Android Keystore (bam.protocol#344).  A token bound to it can't be used from
/// another device, since the key can't be copied there.  The proofs are the ones <see cref="DpopProofSigner"/> makes,
/// so <see cref="DpopProofVerifier"/> accepts either.
/// </summary>
/// <remarks>
/// <para>
/// <b>Its own key.</b> Use a key made for DPoP alone, in a scope of its own (the native app's design uses
/// <c>dpop.{network}.{level}</c>), never an account key.  <see cref="CreateAsync"/> makes one with a random alias.
/// What it signs is a JWS signing input, whose first byte is always <c>e</c> (the base64url of <c>{"</c>), so it can't
/// be read as a <see cref="TaggedPayload"/> (<c>BAM-</c>) or a DER certificate (<c>0x30</c>) either.
/// </para>
/// <para>
/// <b>Failures.</b> A store that refuses or fails to sign surfaces as <see cref="DeviceKeySigningException"/>, carrying
/// the store's <see cref="DeviceKeyError"/>; a cancelled token surfaces as <see cref="OperationCanceledException"/>.
/// Each signature is checked against the key's public key before it's used, so a key replaced under the same id fails
/// here rather than at the server.
/// </para>
/// </remarks>
public sealed class DeviceKeyDpopProofSigner : IDpopProofSigner
{
    private const int CoordinateLength = 32;

    private readonly IDeviceKeyStore _store;
    private readonly ECPublicKeyParameters _publicKey;
    private readonly string? _promptReason;

    private DeviceKeyDpopProofSigner(IDeviceKeyStore store, DeviceKeyId id, ECPublicKeyParameters publicKey, Jwk jwk, string? promptReason)
    {
        _store = store;
        KeyId = id;
        _publicKey = publicKey;
        Jwk = jwk;
        _promptReason = promptReason;
    }

    /// <summary>Gets the device key the proofs are signed with; signing out deletes exactly this key.</summary>
    public DeviceKeyId KeyId { get; }

    /// <inheritdoc />
    public Jwk Jwk { get; }

    /// <inheritdoc />
    public string Thumbprint => Jwk.Thumbprint();

    /// <summary>
    /// Makes a new device key for DPoP, with a random alias and no prompt (every request is signed, so a prompt would
    /// show on every call), and a signer for it.
    /// </summary>
    /// <param name="store">The store to make the key in.</param>
    /// <param name="scope">The key's scope, kept apart from the account's keys, such as <c>dpop.connectd.dev</c>.</param>
    /// <param name="minimumProtection">The least protection the key may have; the store refuses rather than make a weaker key.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The signer, or why the key couldn't be made.</returns>
    public static async Task<DeviceKeyResult<DeviceKeyDpopProofSigner>> CreateAsync(IDeviceKeyStore store, string scope, DeviceKeyProtection minimumProtection = DeviceKeyProtection.Hardware, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        DeviceKeyCreateRequest request = new DeviceKeyCreateRequest { Scope = scope, Access = DeviceKeyAccess.None, MinimumProtection = minimumProtection };
        DeviceKeyResult<DeviceKeyInfo> created = await store.CreateAsync(request, cancellationToken).ConfigureAwait(false);
        if (!created.Succeeded || created.Value is null)
        {
            return Failed(created.Error);
        }

        DeviceKeyResult<DeviceKeyDpopProofSigner> signer = For(store, created.Value, null);
        if (!signer.Succeeded)
        {
            // A key this signer can't use is no use to anyone: don't leave it behind.
            await store.DeleteAsync(created.Value.Id, CancellationToken.None).ConfigureAwait(false);
        }

        return signer;
    }

    /// <summary>Makes a signer for a device key that already exists, such as one kept across app restarts.</summary>
    /// <param name="store">The store that holds the key.</param>
    /// <param name="id">The key's id.</param>
    /// <param name="promptReason">The text an operating-system prompt shows, if the key's access needs one.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The signer, or the store's failure; a key that isn't P-256 is <see cref="DeviceKeyErrorCategory.InvalidRequest"/>.</returns>
    public static async Task<DeviceKeyResult<DeviceKeyDpopProofSigner>> ForKeyAsync(IDeviceKeyStore store, DeviceKeyId id, string? promptReason = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(id);
        DeviceKeyResult<DeviceKeyInfo> found = await store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (!found.Succeeded || found.Value is null)
        {
            return Failed(found.Error);
        }

        return For(store, found.Value, promptReason);
    }

    /// <inheritdoc />
    /// <exception cref="DeviceKeySigningException">The store refused or failed to sign, or its signature doesn't verify
    /// against the key.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<string> ProofAsync(string method, Uri uri, DateTimeOffset now, string? accessToken = null, string? nonce = null, CancellationToken cancellationToken = default)
    {
        DpopProofClaims.Check(method, uri);
        cancellationToken.ThrowIfCancellationRequested();
        string signingInput = Es256CompactJws.SigningInput(DpopProofClaims.Header(Jwk), DpopProofClaims.Claims(method, uri, now, accessToken, nonce));
        DeviceKeyResult<DeviceKeySignature> signed = await _store.SignAsync(KeyId, Encoding.ASCII.GetBytes(signingInput), _promptReason, cancellationToken).ConfigureAwait(false);
        if (!signed.Succeeded || signed.Value is null)
        {
            DeviceKeyError error = signed.Error ?? new DeviceKeyError(DeviceKeyErrorCategory.PlatformFailure, "The store returned no signature.");
            if (error.Category == DeviceKeyErrorCategory.Cancelled && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            throw new DeviceKeySigningException(KeyId, error);
        }

        byte[]? raw = RawSignature(signed.Value.Der);
        string proof = raw is null ? string.Empty : Es256CompactJws.Compact(signingInput, raw);
        if (raw is null || !Es256CompactJws.Verify(proof, _publicKey))
        {
            throw new DeviceKeySigningException(KeyId, new DeviceKeyError(DeviceKeyErrorCategory.PlatformFailure, "The store's signature doesn't verify against the key's public key; the key may have been replaced under the same id."));
        }

        return proof;
    }

    /// <summary>
    /// Rewrites a DER (X9.62) ECDSA signature, as device keys return it, as the 64-byte r‖s a JWS carries.  Returns null
    /// for anything that isn't exactly a DER sequence of two positive integers that fit in 32 bytes.
    /// </summary>
    /// <param name="der">The DER signature.</param>
    /// <returns>The raw signature, or null.</returns>
    internal static byte[]? RawSignature(byte[]? der)
    {
        if (der is null || der.Length == 0)
        {
            return null;
        }

        try
        {
            AsnReader outer = new AsnReader(der, AsnEncodingRules.DER);
            AsnReader sequence = outer.ReadSequence();
            byte[] raw = new byte[CoordinateLength * 2];
            if (outer.HasData
                || !TryCopyInteger(sequence.ReadIntegerBytes().Span, raw.AsSpan(0, CoordinateLength))
                || !TryCopyInteger(sequence.ReadIntegerBytes().Span, raw.AsSpan(CoordinateLength, CoordinateLength))
                || sequence.HasData)
            {
                return null;
            }

            return raw;
        }
        catch (AsnContentException)
        {
            return null;
        }
    }

    private static bool TryCopyInteger(ReadOnlySpan<byte> integer, Span<byte> destination)
    {
        // DER integers are two's complement: a leading 0x00 only marks a positive value whose top bit is set.
        if (integer.Length == 0 || (integer[0] & 0x80) != 0)
        {
            return false;
        }

        ReadOnlySpan<byte> magnitude = integer[0] == 0 ? integer.Slice(1) : integer;
        if (magnitude.Length > destination.Length)
        {
            return false;
        }

        destination.Clear();
        magnitude.CopyTo(destination.Slice(destination.Length - magnitude.Length));
        return true;
    }

    private static DeviceKeyResult<DeviceKeyDpopProofSigner> For(IDeviceKeyStore store, DeviceKeyInfo key, string? promptReason)
    {
        ECPublicKeyParameters? publicKey;
        try
        {
            AsymmetricKeyParameter read = PublicKeyFactory.CreateKey(key.PublicKeySpki);
            publicKey = read as ECPublicKeyParameters;
        }
        catch (Exception)
        {
            publicKey = null;
        }

        if (publicKey is null || !Es256CompactJws.IsP256(publicKey))
        {
            return DeviceKeyResult<DeviceKeyDpopProofSigner>.Failure(DeviceKeyErrorCategory.InvalidRequest, $"Device key '{key.Id.Alias}' can't sign DPoP proofs: it isn't a P-256 key.");
        }

        return DeviceKeyResult<DeviceKeyDpopProofSigner>.Success(new DeviceKeyDpopProofSigner(store, key.Id, publicKey, Jwk.FromKey(publicKey), promptReason));
    }

    private static DeviceKeyResult<DeviceKeyDpopProofSigner> Failed(DeviceKeyError? error)
    {
        DeviceKeyError reason = error ?? new DeviceKeyError(DeviceKeyErrorCategory.PlatformFailure, "The store returned no key.");
        return DeviceKeyResult<DeviceKeyDpopProofSigner>.Failure(reason.Category, reason.Message);
    }
}
