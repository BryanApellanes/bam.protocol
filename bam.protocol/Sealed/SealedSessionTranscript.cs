using System.Globalization;
using System.Security.Cryptography;
using Bam.Encryption.DeviceKeys;

namespace Bam.Protocol.Sealed;

/// <summary>
/// The text both sides build that says what a sealed session is (spec/sealed-frames.md section 3): seven lines under
/// <c>BAM-SESSION-TRANSCRIPT-1</c>, joined by <c>\n</c>, with no trailing newline. The host signs it with its key, and
/// its SHA-256 salts the frame keys (<see cref="SealedFrameKeys"/>).
/// </summary>
public static class SealedSessionTranscript
{
    /// <summary>
    /// The transcript's first line, <c>BAM-SESSION-TRANSCRIPT-1</c>. The transcript belongs to bam.protocol, so this is its
    /// public name; the value is bam.encryption's <see cref="TaggedPayload.SessionTranscript"/>, kept in the one registry of
    /// tags so no two signed texts share a first line. A token's signed text starts <c>ey</c> and can never begin with it.
    /// </summary>
    public const string Tag = TaggedPayload.SessionTranscript;

    /// <summary>Builds the transcript's bytes.</summary>
    /// <param name="audience">The host's canonical origin, from the builder's own configuration, never from the host's answer or a <c>Host</c> header.</param>
    /// <param name="actorKeyFingerprint">The fingerprint of the actor's registered key (the token's <c>kfp</c> claim).</param>
    /// <param name="sessionId">The session id the host chose.</param>
    /// <param name="clientPublicKey">The client's session key, base64url text exactly as it went over the wire.</param>
    /// <param name="serverPublicKey">The host's session key, base64url text exactly as it went over the wire.</param>
    /// <param name="expires">The session's expiry, Unix seconds.</param>
    /// <returns>The UTF-8 bytes.</returns>
    /// <exception cref="ArgumentException">A field is empty, or holds a control character.</exception>
    public static byte[] Build(string audience, string actorKeyFingerprint, string sessionId, string clientPublicKey, string serverPublicKey, long expires)
    {
        RequireField(audience, nameof(audience));
        RequireField(actorKeyFingerprint, nameof(actorKeyFingerprint));
        RequireField(sessionId, nameof(sessionId));
        RequireField(clientPublicKey, nameof(clientPublicKey));
        RequireField(serverPublicKey, nameof(serverPublicKey));
        DeviceKeyResult<byte[]> built = TaggedPayload.Build(
            Tag,
            audience,
            actorKeyFingerprint,
            sessionId,
            clientPublicKey,
            serverPublicKey,
            expires.ToString(CultureInfo.InvariantCulture));
        if (!built.Succeeded || built.Value is null)
        {
            throw new ArgumentException(built.Error?.Message ?? "The transcript's fields are not valid.");
        }

        return built.Value;
    }

    /// <summary>
    /// Checks the host's signature over a transcript: ECDSA P-256 with SHA-256, the signature ASN.1 DER and base64url.
    /// A client calls this with each key it pins (or, with no pins, the published current and next keys) before it
    /// derives anything.
    /// </summary>
    /// <param name="transcript">The transcript's bytes, built from the client's own audience.</param>
    /// <param name="signature">The <c>signature</c> field of the host's answer.</param>
    /// <param name="hostPublicKeySpki">A host key's SubjectPublicKeyInfo.</param>
    /// <returns>True when the key is the accepted P-256 form (<see cref="SealedPublicKey"/>) and the signature verifies
    /// with it.</returns>
    public static bool VerifySignature(byte[] transcript, string? signature, byte[] hostPublicKeySpki)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(hostPublicKeySpki);
        if (string.IsNullOrEmpty(signature) || !SealedPublicKey.IsAccepted(hostPublicKeySpki))
        {
            // Another 256-bit curve (brainpoolP256r1, secp256k1) or an off-curve point never verifies.
            return false;
        }

        try
        {
            byte[] der = Base64UrlEncoder.Default.Decode(signature);
            using ECDsa key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(hostPublicKeySpki, out _);
            return key.VerifyData(transcript, der, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (FormatException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static void RequireField(string value, string name)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw new ArgumentException("Every transcript field is required.", name);
        }
    }
}
