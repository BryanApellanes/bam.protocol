using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bam.Encryption;
using Bam.Encryption.Cose;
using Bam.Encryption.DeviceKeys;
using Bam.Encryption.WebAuthn;

namespace Bam.Protocol.Accounts;

/// <summary>The outcome of <see cref="AccountKeyPasskeyCheck.Check"/>.</summary>
public abstract record AccountKeyPasskeyResult
{
    /// <summary>The assertion is in its one form and verifies under the listed recovery passkey.</summary>
    /// <param name="Recovery">The recovery passkey that signed.</param>
    public sealed record Passed(AccountRecoveryRecord Recovery) : AccountKeyPasskeyResult;

    /// <summary>The assertion is refused.</summary>
    /// <param name="Code">Why.</param>
    /// <param name="Message">Why, for people. It never quotes the caller's bytes unsanitized.</param>
    public sealed record Failed(AccountKeyRefusal Code, string Message) : AccountKeyPasskeyResult;
}

/// <summary>
/// Checks one passkey-signed envelope (kind 2) against its entry's signer line, the chain's listed recovery passkeys and
/// the host's <see cref="IRelyingPartyPolicy"/> (spec/account-key-chain.md, "WebAuthn"). Every byte but the signature is
/// either signed or bound to something signed, and the signature has one form, so the envelope has one encoding and one hash.
/// <para>The checks run in a fixed order, and the first that fails decides the code:</para>
/// <list type="number">
/// <item>the envelope is kind 2, else <see cref="AccountKeyRefusal.WrongSignatureKind"/>;</item>
/// <item>part 5 equals the signer line's RP id, else <see cref="AccountKeyRefusal.BadAssertion"/>;</item>
/// <item>the policy allows the RP id, else <see cref="AccountKeyRefusal.RpIdNotAllowed"/>;</item>
/// <item>among the listed recoveries with the signer's credential id (none: <see cref="AccountKeyRefusal.UnknownRecovery"/>),
/// one has <c>HMAC-SHA256(salt, RP id)</c> as its <c>rptag</c>, else <see cref="AccountKeyRefusal.RpTagMismatch"/>; that
/// listing's key checks the signature;</item>
/// <item>clientDataJSON is strict UTF-8 JSON with no repeated member, of type <c>webauthn.get</c>, with the challenge
/// <see cref="TaggedPayload.ChallengeFor"/> of the payload and no true <c>crossOrigin</c>, else
/// <see cref="AccountKeyRefusal.BadAssertion"/>; its origin is allowed, else <see cref="AccountKeyRefusal.OriginNotAllowed"/>;</item>
/// <item>authenticatorData parses, its rpIdHash is SHA-256 of the RP id, UP and UV are set, AT is clear, and an extension
/// block (ED) is a CBOR map, else <see cref="AccountKeyRefusal.BadAssertion"/>. The sign count is ignored: synced
/// passkeys send 0, and the challenge already binds seq and prev;</item>
/// <item>the signature is strict DER with a low S, else <see cref="AccountKeyRefusal.NonCanonicalSignature"/>;</item>
/// <item>it verifies over <c>authenticatorData || SHA-256(clientDataJSON)</c> under the recovery's ES256 key, else
/// <see cref="AccountKeyRefusal.BadSignature"/>.</item>
/// </list>
/// </summary>
public sealed class AccountKeyPasskeyCheck
{
    /// <summary>The signature algorithm of a recovery passkey: ES256.</summary>
    public const string PasskeyAlgorithm = "SHA-256withECDSA";

    private const int AuthenticatorHeaderBytes = 37;
    private const int MaximumMessageText = 200;
    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

    private readonly IRelyingPartyPolicy _policy;
    private readonly IDetachedSignatureVerifier _signatures;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="policy">The relying parties of the verifier's level.</param>
    /// <param name="signatures">The signature verifier.</param>
    public AccountKeyPasskeyCheck(IRelyingPartyPolicy policy, IDetachedSignatureVerifier signatures)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(signatures);
        _policy = policy;
        _signatures = signatures;
    }

    /// <summary>Checks a passkey-signed envelope. Never throws for bad input.</summary>
    /// <param name="envelope">The decoded envelope.</param>
    /// <param name="entry">The entry its payload decodes to, whose signer is a passkey.</param>
    /// <param name="state">The chain's state before the entry.</param>
    /// <returns>The recovery passkey that signed, or the refusal.</returns>
    public AccountKeyPasskeyResult Check(AccountKeyEnvelope envelope, AccountKeyEntry entry, AccountKeyState state)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(state);
        if (!entry.Signer.IsPasskey)
        {
            throw new ArgumentException("The entry's signer isn't a passkey.", nameof(entry));
        }

        if (envelope.Kind != AccountKeySignatureKind.WebAuthn)
        {
            return Fail(AccountKeyRefusal.WrongSignatureKind, "A recovery passkey's signature is carried as a WebAuthn assertion.");
        }

        string rpId = envelope.RpId!;
        if (!string.Equals(rpId, entry.Signer.RpId, StringComparison.Ordinal))
        {
            return Fail(AccountKeyRefusal.BadAssertion, "The envelope's RP id isn't the signer line's RP id.");
        }

        if (!_policy.AllowsRpId(rpId))
        {
            return Fail(AccountKeyRefusal.RpIdNotAllowed, $"The RP id {rpId} isn't a relying party of this level.");
        }

        AccountRecoveryRecord[] listed = state.Recoveries.Where(recovery => recovery.CredentialId.AsSpan().SequenceEqual(entry.Signer.CredentialId)).ToArray();
        if (listed.Length == 0)
        {
            return Fail(AccountKeyRefusal.UnknownRecovery, "The signer isn't a listed recovery passkey.");
        }

        string rpTag = RpTag(envelope.Salt!, rpId);
        AccountRecoveryRecord? recovery = listed.FirstOrDefault(candidate => string.Equals(candidate.RpTag, rpTag, StringComparison.Ordinal));
        if (recovery is null)
        {
            return Fail(AccountKeyRefusal.RpTagMismatch, "The salt and RP id don't give the listed recovery passkey's rptag.");
        }

        AccountKeyPasskeyResult.Failed? clientFailure = CheckClientData(envelope, rpId);
        if (clientFailure is not null)
        {
            return clientFailure;
        }

        AccountKeyPasskeyResult.Failed? authenticatorFailure = CheckAuthenticatorData(envelope.AuthenticatorData!, rpId);
        if (authenticatorFailure is not null)
        {
            return authenticatorFailure;
        }

        if (!AccountKeyDerSignature.IsCanonical(envelope.Signature))
        {
            return Fail(AccountKeyRefusal.NonCanonicalSignature, "The passkey's signature is not strict DER with a low S.");
        }

        return SignatureVerifies(envelope, recovery)
            ? new AccountKeyPasskeyResult.Passed(recovery)
            : Fail(AccountKeyRefusal.BadSignature, "The assertion's signature doesn't verify under the recovery passkey's key.");
    }

    /// <summary>Whether an encoded COSE_Key is one a recovery passkey may sign with: EC2, ES256, P-256.</summary>
    /// <param name="coseKey">The encoded COSE_Key.</param>
    /// <returns>True for an ES256 P-256 key whose point is on the curve.</returns>
    public static bool IsSupportedRecoveryKey(byte[] coseKey)
    {
        ArgumentNullException.ThrowIfNull(coseKey);
        try
        {
            CoseKey key = CoseKey.Parse(coseKey);
            if (key.Algorithm != CoseAlgorithm.ES256)
            {
                return false;
            }

            key.ToPublicKey();
            return true;
        }
        catch (CoseKeyException)
        {
            return false;
        }
        catch (CborFormatException)
        {
            return false;
        }
    }

    private AccountKeyPasskeyResult.Failed? CheckClientData(AccountKeyEnvelope envelope, string rpId)
    {
        byte[] raw = envelope.ClientDataJson!;
        string? shapeProblem = StrictJsonProblem(raw);
        if (shapeProblem is not null)
        {
            return Fail(AccountKeyRefusal.BadAssertion, "clientDataJSON " + shapeProblem);
        }

        if (!ClientData.TryParse(raw, out ClientData? clientData, out string? error))
        {
            return Fail(AccountKeyRefusal.BadAssertion, WebAuthnText.Printable(error, MaximumMessageText));
        }

        if (!string.Equals(clientData!.Type, ClientData.TypeGet, StringComparison.Ordinal))
        {
            return Fail(AccountKeyRefusal.BadAssertion, "clientDataJSON's type isn't webauthn.get.");
        }

        if (!string.Equals(clientData.Challenge, TaggedPayload.ChallengeFor(envelope.Payload), StringComparison.Ordinal))
        {
            return Fail(AccountKeyRefusal.BadAssertion, "clientDataJSON's challenge isn't the payload's challenge.");
        }

        if (clientData.CrossOrigin)
        {
            return Fail(AccountKeyRefusal.BadAssertion, "The assertion ran in a cross-origin frame.");
        }

        return _policy.AllowsOrigin(rpId, clientData.Origin)
            ? null
            : Fail(AccountKeyRefusal.OriginNotAllowed, $"The origin {WebAuthnText.Printable(clientData.Origin, MaximumMessageText)} isn't allowed for {rpId}.");
    }

    private static AccountKeyPasskeyResult.Failed? CheckAuthenticatorData(byte[] raw, string rpId)
    {
        if (!AuthenticatorData.TryParse(raw, out AuthenticatorData? data, out string? error))
        {
            return Fail(AccountKeyRefusal.BadAssertion, WebAuthnText.Printable(error, MaximumMessageText));
        }

        if (!data!.RpIdHash.AsSpan().SequenceEqual(SHA256.HashData(Encoding.ASCII.GetBytes(rpId))))
        {
            return Fail(AccountKeyRefusal.BadAssertion, "authenticatorData's rpIdHash isn't the SHA-256 of the RP id.");
        }

        if (!data.UserPresent || !data.UserVerified)
        {
            return Fail(AccountKeyRefusal.BadAssertion, "authenticatorData must have both UP and UV set.");
        }

        if (data.Flags.HasFlag(AuthenticatorFlags.AttestedCredentialIncluded))
        {
            return Fail(AccountKeyRefusal.BadAssertion, "An assertion's authenticatorData has no attested credential.");
        }

        // With AT clear, any extension block starts right after the 37-byte header. The parser checked it is one CBOR
        // value running to the end; WebAuthn requires that value to be a map (major type 5).
        if (data.Flags.HasFlag(AuthenticatorFlags.ExtensionsIncluded) && (raw[AuthenticatorHeaderBytes] >> 5) != 5)
        {
            return Fail(AccountKeyRefusal.BadAssertion, "authenticatorData's extensions aren't a CBOR map.");
        }

        return null;
    }

    private bool SignatureVerifies(AccountKeyEnvelope envelope, AccountRecoveryRecord recovery)
    {
        if (!IsSupportedRecoveryKey(recovery.CoseKey))
        {
            return false;
        }

        IPublicKey key = CoseKey.Parse(recovery.CoseKey).ToPublicKey();
        byte[] signed = envelope.AuthenticatorData!.Concat(SHA256.HashData(envelope.ClientDataJson!)).ToArray();
        return _signatures.Verify(signed, envelope.Signature, key, PasskeyAlgorithm).Success;
    }

    /// <summary>
    /// Why clientDataJSON isn't in its one form, or null: it must be strict UTF-8 and one JSON object, and no member of any
    /// object may appear twice, since parsers disagree about which copy wins. Only the browser writes it, and browsers never
    /// repeat a member.
    /// </summary>
    private static string? StrictJsonProblem(byte[] raw)
    {
        try
        {
            StrictUtf8.GetString(raw);
        }
        catch (DecoderFallbackException)
        {
            return "is not UTF-8.";
        }

        Utf8JsonReader reader = new Utf8JsonReader(raw, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        Stack<HashSet<string>> members = new Stack<HashSet<string>>();
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return "is not a JSON object.";
            }

            members.Push(new HashSet<string>(StringComparer.Ordinal));
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        members.Push(new HashSet<string>(StringComparer.Ordinal));
                        break;
                    case JsonTokenType.EndObject:
                        members.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                        if (!members.Peek().Add(reader.GetString()!))
                        {
                            return "repeats a member.";
                        }

                        break;
                }
            }
        }
        catch (JsonException)
        {
            return "is not valid JSON.";
        }
        catch (InvalidOperationException)
        {
            return "is not valid JSON.";
        }

        // The reader refuses anything but whitespace after the object, since it reads one JSON value only.
        return null;
    }

    private static AccountKeyPasskeyResult.Failed Fail(AccountKeyRefusal code, string message) => new AccountKeyPasskeyResult.Failed(code, message);

    /// <summary>A recovery passkey's <c>rptag</c>: <c>HMAC-SHA256(salt, RP id)</c>, lowercase hex.</summary>
    /// <param name="salt">The envelope's salt.</param>
    /// <param name="rpId">The RP id the assertion was made for.</param>
    /// <returns>The tag its <c>add-recovery</c> carries.</returns>
    internal static string RpTag(byte[] salt, string rpId) => Convert.ToHexStringLower(HMACSHA256.HashData(salt, Encoding.ASCII.GetBytes(rpId)));
}
