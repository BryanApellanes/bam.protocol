using System.Text;
using Bam.Encryption;
using Bam.Protocol.Profile;
using Org.BouncyCastle.Crypto;

namespace Bam.Protocol.Client.Enrollment;

/// <summary>
/// An actor's two key pairs (spec/actor-auth.md): RSA, which proves possession at <c>/actor/confirm</c>, and ECC, which
/// signs tokens and request proofs. Keys are generated here and kept in an <see cref="INamedKeyStorage"/>. The private
/// halves never leave this type except as an <see cref="IPrivateKeyProvider"/> for <see cref="ActorAuthRequestDecorator"/>.
/// </summary>
public sealed class ActorKeys : IDisposable
{
    private readonly RsaPublicPrivateKeyPair _rsa;
    private readonly EccKeyPair _ecc;

    private ActorKeys(RsaPublicPrivateKeyPair rsa, EccKeyPair ecc)
    {
        _rsa = rsa;
        _ecc = ecc;
        PublicRsaKeyPem = rsa.PublicKeyPem;
        PublicEccKeyPem = ecc.PublicPem;
        RsaFingerprint = PublicKeyFingerprint.Of(PublicRsaKeyPem) ?? throw new InvalidOperationException("The RSA public key has no fingerprint.");
        EccFingerprint = PublicKeyFingerprint.Of(PublicEccKeyPem) ?? throw new InvalidOperationException("The ECC public key has no fingerprint.");
    }

    /// <summary>Gets the RSA public key, as PEM.</summary>
    public string PublicRsaKeyPem { get; }

    /// <summary>Gets the ECC public key, as PEM.</summary>
    public string PublicEccKeyPem { get; }

    /// <summary>Gets the RSA public key's fingerprint (<see cref="PublicKeyFingerprint.Of"/>: 64 lower-case hex digits).</summary>
    public string RsaFingerprint { get; }

    /// <summary>
    /// Gets the ECC public key's fingerprint (<see cref="PublicKeyFingerprint.Of"/>: 64 lower-case hex digits). It is the
    /// key a host's server token and admission are bound to.
    /// </summary>
    public string EccFingerprint { get; }

    /// <summary>Generates a new RSA and ECC key pair.</summary>
    /// <param name="rsaKeyLength">The RSA key length; 4096 by default.</param>
    /// <returns>The keys; the caller disposes them.</returns>
    public static ActorKeys Generate(RsaKeyLength rsaKeyLength = RsaKeyLength._4096)
    {
        return new ActorKeys(new RsaPublicPrivateKeyPair(rsaKeyLength), new EccKeyPair());
    }

    /// <summary>The name under which <see cref="Save"/> keeps a handle's RSA key pair.</summary>
    /// <param name="handle">The actor's handle.</param>
    public static string RsaKeyName(string handle) => $"actor-{RequireHandle(handle)}-rsa";

    /// <summary>The name under which <see cref="Save"/> keeps a handle's ECC key pair.</summary>
    /// <param name="handle">The actor's handle.</param>
    public static string EccKeyName(string handle) => $"actor-{RequireHandle(handle)}-ecc";

    /// <summary>Loads the keys saved for a handle.</summary>
    /// <param name="storage">Where the keys are kept.</param>
    /// <param name="handle">The actor's handle.</param>
    /// <returns>The keys, or null when either of them isn't saved.</returns>
    /// <exception cref="InvalidOperationException">A saved key doesn't parse.</exception>
    public static ActorKeys? Load(INamedKeyStorage storage, string handle)
    {
        ArgumentNullException.ThrowIfNull(storage);
        byte[]? rsaPem = storage.GetNamedKey(RsaKeyName(handle));
        byte[]? eccPem = storage.GetNamedKey(EccKeyName(handle));
        if (rsaPem == null || rsaPem.Length == 0 || eccPem == null || eccPem.Length == 0)
        {
            return null;
        }

        try
        {
            return new ActorKeys(new RsaPublicPrivateKeyPair(rsaPem), new EccKeyPair(new EccPublicPrivateKeyPair(eccPem)));
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException($"The keys saved for {handle} could not be read.", ex);
        }
    }

    /// <summary>Saves both key pairs under the handle's names, replacing any saved before.</summary>
    /// <param name="storage">Where the keys are kept.</param>
    /// <param name="handle">The actor's handle.</param>
    /// <exception cref="InvalidOperationException">The storage refused a key.</exception>
    public void Save(INamedKeyStorage storage, string handle)
    {
        ArgumentNullException.ThrowIfNull(storage);
        AsymmetricCipherKeyPair ecc = new AsymmetricCipherKeyPair(_ecc.PublicKey.Value, _ecc.PrivateKey.Value);
        if (!storage.SaveNamedKey(RsaKeyName(handle), _rsa.Pem) || !storage.SaveNamedKey(EccKeyName(handle), ecc.ToPem(Encoding.UTF8)))
        {
            throw new InvalidOperationException($"The keys for {handle} could not be saved.");
        }
    }

    /// <summary>
    /// Returns the ECC private key as a provider, for <see cref="ActorAuthRequestDecorator"/>.
    /// </summary>
    public IPrivateKeyProvider EccPrivateKey() => new PrivateKeyProvider(_ecc.PrivateKey.Value);

    /// <summary>
    /// Signs an <c>/actor/challenge</c> answer the way the host verifies it: SHA512WITHRSA over the UTF-8 of the
    /// challenge's base64 text, with the RSA key (<see cref="RsaPrivateKey.Sign(byte[])"/>).
    /// </summary>
    /// <param name="challengeBase64">The challenge, as the host sent it.</param>
    /// <returns>The signature, base64 encoded, for <c>/actor/confirm</c>.</returns>
    /// <exception cref="FormatException">The challenge isn't base64.</exception>
    public string SignChallenge(string challengeBase64)
    {
        ArgumentNullException.ThrowIfNull(challengeBase64);
        byte[] challenge = Convert.FromBase64String(challengeBase64);
        RsaPrivateKey privateKey = new RsaPrivateKey(_rsa.GetAsymmetricCipherKeyPair().Private);
        return Convert.ToBase64String(privateKey.Sign(challenge).SignatureBytes);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _rsa.Dispose();
        _ecc.Dispose();
    }

    private static string RequireHandle(string handle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        return handle;
    }
}
