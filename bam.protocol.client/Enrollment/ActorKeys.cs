using System.Security.Cryptography;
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
/// <remarks>
/// <see cref="Save"/> writes the RSA pair and then the ECC pair. The two writes aren't atomic as a pair: if the second
/// fails, <see cref="Save"/> throws, and the handle's saved keys may be a new RSA pair beside an old ECC pair. Save again,
/// or enroll again, before relying on them.
/// </remarks>
public sealed class ActorKeys : IDisposable
{
    /// <summary>The shortest RSA key <see cref="Generate"/> makes.</summary>
    public const RsaKeyLength MinimumRsaKeyLength = RsaKeyLength._2048;

    private readonly RsaPublicPrivateKeyPair _rsa;
    private readonly EccKeyPair _ecc;
    private bool _disposed;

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
    /// <param name="rsaKeyLength">
    /// The RSA key length: 4096 by default, at least <see cref="MinimumRsaKeyLength"/>. A 4096-bit key can take several
    /// seconds to generate.
    /// </param>
    /// <returns>The keys; the caller disposes them.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The length is under 2048 bits.</exception>
    public static ActorKeys Generate(RsaKeyLength rsaKeyLength = RsaKeyLength._4096)
    {
        if ((int)rsaKeyLength < (int)MinimumRsaKeyLength)
        {
            throw new ArgumentOutOfRangeException(nameof(rsaKeyLength), rsaKeyLength, "An actor's RSA key is at least 2048 bits.");
        }

        return new ActorKeys(new RsaPublicPrivateKeyPair(rsaKeyLength), new EccKeyPair());
    }

    /// <summary>
    /// Gets whether a handle can name saved keys: 1 to 64 characters, starting with an ASCII letter or digit, then letters,
    /// digits, <c>.</c>, <c>_</c> or <c>-</c>. This is bam.protocol#158's handle pattern.
    /// </summary>
    /// <param name="handle">The handle.</param>
    public static bool IsValidHandle(string? handle)
    {
        if (string.IsNullOrEmpty(handle) || handle.Length > 64 || !IsAsciiLetterOrDigit(handle[0]))
        {
            return false;
        }

        foreach (char c in handle)
        {
            if (!IsAsciiLetterOrDigit(c) && c != '.' && c != '_' && c != '-')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The name under which <see cref="Save"/> keeps a handle's RSA key pair.</summary>
    /// <param name="handle">The actor's handle.</param>
    /// <exception cref="ArgumentException">The handle isn't valid (<see cref="IsValidHandle"/>).</exception>
    public static string RsaKeyName(string handle) => KeyName(handle, "rsa");

    /// <summary>The name under which <see cref="Save"/> keeps a handle's ECC key pair.</summary>
    /// <param name="handle">The actor's handle.</param>
    /// <exception cref="ArgumentException">The handle isn't valid (<see cref="IsValidHandle"/>).</exception>
    public static string EccKeyName(string handle) => KeyName(handle, "ecc");

    /// <summary>Loads the keys saved for a handle.</summary>
    /// <param name="storage">Where the keys are kept.</param>
    /// <param name="handle">The actor's handle.</param>
    /// <returns>The keys, or null when either of them isn't saved.</returns>
    /// <exception cref="ArgumentException">The handle isn't valid.</exception>
    /// <exception cref="InvalidOperationException">A saved key doesn't parse.</exception>
    public static ActorKeys? Load(INamedKeyStorage storage, string handle)
    {
        ArgumentNullException.ThrowIfNull(storage);
        byte[]? rsaPem = storage.GetNamedKey(RsaKeyName(handle));
        byte[]? eccPem = storage.GetNamedKey(EccKeyName(handle));
        try
        {
            if (rsaPem == null || rsaPem.Length == 0 || eccPem == null || eccPem.Length == 0)
            {
                return null;
            }

            return new ActorKeys(new RsaPublicPrivateKeyPair(rsaPem), new EccKeyPair(new EccPublicPrivateKeyPair(eccPem)));
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException($"The keys saved for {handle} could not be read.", ex);
        }

        // The arrays aren't cleared here: the key pairs keep them as their Pem, and Dispose clears them.
    }

    /// <summary>Saves both key pairs under the handle's names, replacing any saved before.</summary>
    /// <param name="storage">Where the keys are kept.</param>
    /// <param name="handle">The actor's handle.</param>
    /// <exception cref="ArgumentException">The handle isn't valid.</exception>
    /// <exception cref="InvalidOperationException">The storage refused a key.</exception>
    /// <exception cref="ObjectDisposedException">The keys were disposed.</exception>
    public void Save(INamedKeyStorage storage, string handle)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ThrowIfDisposed();
        string rsaName = RsaKeyName(handle);
        string eccName = EccKeyName(handle);
        if (!storage.SaveNamedKey(rsaName, _rsa.Pem))
        {
            throw new InvalidOperationException($"The keys for {handle} could not be saved.");
        }

        byte[] eccPem = new AsymmetricCipherKeyPair(_ecc.PublicKey.Value, _ecc.PrivateKey.Value).ToPem(Encoding.UTF8);
        try
        {
            if (!storage.SaveNamedKey(eccName, eccPem))
            {
                throw new InvalidOperationException($"The keys for {handle} could not be saved.");
            }
        }
        finally
        {
            Clear(eccPem);
        }
    }

    /// <summary>Returns the ECC private key as a provider, for <see cref="ActorAuthRequestDecorator"/>.</summary>
    /// <exception cref="ObjectDisposedException">The keys were disposed.</exception>
    public IPrivateKeyProvider EccPrivateKey()
    {
        ThrowIfDisposed();
        return new PrivateKeyProvider(_ecc.PrivateKey.Value);
    }

    /// <summary>
    /// Signs an <c>/actor/challenge</c> answer the way the host verifies it: SHA512WITHRSA over the UTF-8 of the
    /// challenge's base64 text, with the RSA key (<see cref="RsaPrivateKey.Sign(byte[])"/>).
    /// </summary>
    /// <remarks>
    /// The base64 re-encoding is load-bearing. The same RSA key authorises key-set rotation, whose signature is
    /// SHA512WITHRSA over a rotation payload's text (<c>KeySetRotationPayload</c>). Signing the base64 text of the host's
    /// bytes, never the host's bytes or text themselves, means no challenge a host picks can make this signature verify
    /// as a rotation or revocation. Never change this to sign host-chosen bytes or text directly. A test pins it.
    /// </remarks>
    /// <param name="challengeBase64">The challenge, as the host sent it.</param>
    /// <returns>The signature, base64 encoded, for <c>/actor/confirm</c>.</returns>
    /// <exception cref="FormatException">The challenge isn't base64.</exception>
    /// <exception cref="ObjectDisposedException">The keys were disposed.</exception>
    public string SignChallenge(string challengeBase64)
    {
        ArgumentNullException.ThrowIfNull(challengeBase64);
        ThrowIfDisposed();
        byte[] challenge = Convert.FromBase64String(challengeBase64);
        RsaPrivateKey privateKey = new RsaPrivateKey(_rsa.GetAsymmetricCipherKeyPair().Private);
        return Convert.ToBase64String(privateKey.Sign(challenge).SignatureBytes);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _rsa.Dispose();
        _ecc.Dispose();
    }

    // The handle is kept readable in the name, and a digest of its exact UTF-8 bytes keeps names distinct where storage
    // wouldn't: on a case-insensitive file system "Ada" and "ada" would otherwise be one file.
    private static string KeyName(string handle, string kind)
    {
        if (!IsValidHandle(handle))
        {
            throw new ArgumentException("A handle is 1 to 64 ASCII letters, digits, '.', '_' or '-', starting with a letter or digit.", nameof(handle));
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(handle));
        string suffix = Convert.ToHexString(digest, 0, 8).ToLowerInvariant();
        return $"actor-{handle}-{suffix}-{kind}";
    }

    private static bool IsAsciiLetterOrDigit(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');

    private static void Clear(byte[]? bytes)
    {
        if (bytes != null)
        {
            Array.Clear(bytes);
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
