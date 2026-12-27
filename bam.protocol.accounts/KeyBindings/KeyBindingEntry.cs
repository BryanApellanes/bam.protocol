using System.Text;
using Bam.Encryption.DeviceKeys;

namespace Bam.Protocol.Accounts;

/// <summary>What a key binding entry does.</summary>
public enum KeyBindingOp
{
    /// <summary>Binds an SSH or OpenPGP key to the account.</summary>
    Bind = 1,

    /// <summary>Revokes every bind of a fingerprint that doesn't acknowledge this unbind.</summary>
    Unbind = 2,
}

/// <summary>The kind of key a binding names.</summary>
public enum KeyBindingKind
{
    /// <summary>An SSH public key, as its wire-format blob.</summary>
    Ssh = 1,

    /// <summary>An OpenPGP public key, as its public key packet.</summary>
    OpenPgp = 2,
}

/// <summary>
/// One <c>BAM-KEYBIND-1</c> entry in an account's binding log (bam.protocol#338; threeheadz-tracker#102, design §4): a
/// bind or an unbind of an SSH or OpenPGP key, signed by a Hardware device key. The log is a set, not a line: entries
/// have no seq or prev, and each is named by the SHA-256 of its signed payload (<see cref="SignedKeyBindingEntry.Hash"/>).
/// </summary>
/// <param name="AccountId">The account id: its genesis device key's fingerprint.</param>
/// <param name="Level">The level the account's chain names.</param>
/// <param name="Op">Bind or unbind.</param>
/// <param name="Kind">SSH or OpenPGP.</param>
/// <param name="PublicKey">The bound key's blob for a bind; empty for an unbind.</param>
/// <param name="Fingerprint">The bound key's fingerprint (<see cref="FingerprintOf"/>). A reader computes it from
/// <paramref name="PublicKey"/> and refuses a bind whose stated fingerprint differs.</param>
/// <param name="Label">A name the person gave the key, up to 64 code points; empty for an unbind.</param>
/// <param name="Device">The signing device key's fingerprint.</param>
/// <param name="DeviceKey">The signing device key's canonical SPKI, so the signature can be checked after a settle
/// removes the signer from the chain.</param>
/// <param name="PossessionProof">The bound key's own signature over the possession statement; a re-signed bind carries
/// its target's. Empty for an unbind.</param>
/// <param name="Nonce">A fresh nonce on every entry, so no two entries share a name.</param>
/// <param name="Replaces">For a re-signed bind, the hash of the bind it replaces; null otherwise.</param>
/// <param name="Acknowledges">The unbinds of this fingerprint this bind has seen, by hash, ascending.</param>
public sealed record KeyBindingEntry(
    string AccountId,
    ProcessModes Level,
    KeyBindingOp Op,
    KeyBindingKind Kind,
    byte[] PublicKey,
    string Fingerprint,
    string Label,
    string Device,
    byte[] DeviceKey,
    byte[] PossessionProof,
    string Nonce,
    string? Replaces,
    IReadOnlyList<string> Acknowledges)
{
    /// <summary>The fingerprint of a bound key: lowercase hex SHA-256 of its blob.</summary>
    /// <param name="publicKey">The key's blob.</param>
    /// <returns>Its fingerprint.</returns>
    public static string FingerprintOf(byte[] publicKey)
    {
        ArgumentNullException.ThrowIfNull(publicKey);
        return AccountKeyText.Sha256Hex(publicKey);
    }

    /// <summary>
    /// The statement a bound key signs to prove it's held: <c>bind &lt;kind&gt; &lt;level&gt; &lt;accountId&gt;
    /// &lt;fingerprint&gt; &lt;device&gt; &lt;nonce&gt;</c>, where <c>device</c> is the origin bind's signing device. A
    /// proof copied into another device's entry therefore doesn't verify.
    /// </summary>
    /// <param name="kind">The key's kind.</param>
    /// <param name="level">The level.</param>
    /// <param name="accountId">The account id.</param>
    /// <param name="fingerprint">The key's fingerprint.</param>
    /// <param name="device">The origin bind's device fingerprint.</param>
    /// <param name="nonce">The origin bind's nonce.</param>
    /// <returns>The statement.</returns>
    public static string PossessionStatement(KeyBindingKind kind, ProcessModes level, string accountId, string fingerprint, string device, string nonce)
        => string.Join(' ', "bind", KeyBindingEntryCodec.KindName(kind), AccountKeyEntryCodec.LevelName(level), accountId, fingerprint, device, nonce);
}

/// <summary>An entry with its payload, signature and name, as read from a log.</summary>
/// <param name="Entry">The parsed entry.</param>
/// <param name="Payload">The payload the device key signed.</param>
/// <param name="Signature">The device key's strict, low-S DER signature.</param>
/// <param name="Envelope">The encoded envelope (<see cref="AccountKeyEnvelopeCodec"/>).</param>
public sealed record SignedKeyBindingEntry(KeyBindingEntry Entry, byte[] Payload, byte[] Signature, byte[] Envelope)
{
    /// <summary>The entry's name: lowercase hex SHA-256 of its payload. An altered signature can't make a second
    /// entry, because only the one DER form is accepted.</summary>
    public string Hash { get; } = AccountKeyText.Sha256Hex(Payload);
}

/// <summary>
/// Encodes and decodes <see cref="KeyBindingEntry"/> payloads: <c>BAM-KEYBIND-1</c>, then one <c>key:value</c> line per
/// field in a fixed order (account, level, op, kind, key, fingerprint, label, device, devicekey, proof, nonce, replaces,
/// acknowledges). Parsing is strict: a payload is accepted only if encoding what it parsed to gives back the same bytes.
/// </summary>
public static class KeyBindingEntryCodec
{
    /// <summary>The most code points a label may have.</summary>
    public const int MaximumLabelLength = 64;

    /// <summary>The most bytes a bound key's blob may have.</summary>
    public const int MaximumPublicKeyBytes = 16 * 1024;

    /// <summary>The most bytes a possession proof may have.</summary>
    public const int MaximumProofBytes = 16 * 1024;

    /// <summary>The most unbinds one bind may acknowledge.</summary>
    public const int MaximumAcknowledges = 64;

    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

    private static readonly string[] FieldNames = { "account", "level", "op", "kind", "key", "fingerprint", "label", "device", "devicekey", "proof", "nonce", "replaces", "acknowledges" };

    /// <summary>The name a kind has on a <c>kind:</c> line.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns><c>ssh</c> or <c>openpgp</c>.</returns>
    public static string KindName(KeyBindingKind kind) => kind switch
    {
        KeyBindingKind.Ssh => "ssh",
        KeyBindingKind.OpenPgp => "openpgp",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a key binding kind."),
    };

    /// <summary>Encodes an entry as the payload its device key signs.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The payload, or why the entry can't be encoded.</returns>
    public static AccountKeyCodecResult<byte[]> Encode(KeyBindingEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string? problem = Check(entry);
        if (problem is not null)
        {
            return AccountKeyCodecResult<byte[]>.Failure(problem);
        }

        string[] lines =
        {
            "account:" + entry.AccountId,
            "level:" + AccountKeyEntryCodec.LevelName(entry.Level),
            "op:" + (entry.Op == KeyBindingOp.Bind ? "bind" : "unbind"),
            "kind:" + KindName(entry.Kind),
            "key:" + (entry.PublicKey.Length == 0 ? string.Empty : AccountKeyText.Base64Url(entry.PublicKey)),
            "fingerprint:" + entry.Fingerprint,
            "label:" + entry.Label,
            "device:" + entry.Device,
            "devicekey:" + AccountKeyText.Base64Url(entry.DeviceKey),
            "proof:" + (entry.PossessionProof.Length == 0 ? string.Empty : AccountKeyText.Base64Url(entry.PossessionProof)),
            "nonce:" + entry.Nonce,
            "replaces:" + (entry.Replaces ?? string.Empty),
            "acknowledges:" + string.Join(',', entry.Acknowledges),
        };
        DeviceKeyResult<byte[]> built = TaggedPayload.Build(TaggedPayload.KeyBind, lines);
        return built.Succeeded
            ? AccountKeyCodecResult<byte[]>.Success(built.Value!)
            : AccountKeyCodecResult<byte[]>.Failure(built.Error?.Message ?? "The payload could not be built.");
    }

    /// <summary>Parses a payload into an entry.</summary>
    /// <param name="payload">The payload's bytes.</param>
    /// <returns>The entry, or why the payload isn't one.</returns>
    public static AccountKeyCodecResult<KeyBindingEntry> Decode(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        string text;
        try
        {
            text = StrictUtf8.GetString(payload);
        }
        catch (DecoderFallbackException)
        {
            return AccountKeyCodecResult<KeyBindingEntry>.Failure("The payload is not UTF-8.");
        }

        string[] lines = text.Split('\n');
        if (lines[0] != TaggedPayload.KeyBind)
        {
            return AccountKeyCodecResult<KeyBindingEntry>.Failure($"The payload is not tagged {TaggedPayload.KeyBind}.");
        }

        if (lines.Length != FieldNames.Length + 1)
        {
            return AccountKeyCodecResult<KeyBindingEntry>.Failure($"A key binding entry has {FieldNames.Length} fields.");
        }

        string[] values = new string[FieldNames.Length];
        for (int index = 0; index < FieldNames.Length; index++)
        {
            string prefix = FieldNames[index] + ":";
            if (!lines[index + 1].StartsWith(prefix, StringComparison.Ordinal))
            {
                return AccountKeyCodecResult<KeyBindingEntry>.Failure($"Field {index + 1} should be {FieldNames[index]}.");
            }

            values[index] = lines[index + 1].Substring(prefix.Length);
        }

        ProcessModes? level = AccountKeyEntryCodec.LevelFromName(values[1]);
        KeyBindingOp? op = values[2] switch { "bind" => KeyBindingOp.Bind, "unbind" => KeyBindingOp.Unbind, _ => null };
        KeyBindingKind? kind = values[3] switch { "ssh" => KeyBindingKind.Ssh, "openpgp" => KeyBindingKind.OpenPgp, _ => null };
        if (level is null || op is null || kind is null)
        {
            return AccountKeyCodecResult<KeyBindingEntry>.Failure("The level, op or kind is not one of its names.");
        }

        if (!TryBytes(values[4], out byte[] key) || !TryBytes(values[9], out byte[] proof) || !AccountKeyText.TryBase64Url(values[8], out byte[] deviceKey))
        {
            return AccountKeyCodecResult<KeyBindingEntry>.Failure("A key, device key or proof is not base64url in its one spelling.");
        }

        string[] acknowledges = values[12].Length == 0 ? Array.Empty<string>() : values[12].Split(',');
        KeyBindingEntry entry = new KeyBindingEntry(values[0], level.Value, op.Value, kind.Value, key, values[5], values[6], values[7], deviceKey, proof, values[10], values[11].Length == 0 ? null : values[11], acknowledges);
        AccountKeyCodecResult<byte[]> encoded = Encode(entry);
        if (!encoded.Succeeded)
        {
            return AccountKeyCodecResult<KeyBindingEntry>.Failure(encoded.Error!);
        }

        return encoded.Value!.AsSpan().SequenceEqual(payload)
            ? AccountKeyCodecResult<KeyBindingEntry>.Success(entry)
            : AccountKeyCodecResult<KeyBindingEntry>.Failure("The payload is not in its one encoding.");
    }

    /// <summary>
    /// Decodes an envelope into a signed entry and checks its signature against the entry's own device key: a DER
    /// envelope, a strict low-S signature, a canonical device key whose fingerprint is <c>device</c>, and a signature
    /// that verifies. Whether the device may sign is the log's question, not this one's.
    /// </summary>
    /// <param name="envelope">The encoded envelope.</param>
    /// <param name="signatures">Verifies the device key's signature.</param>
    /// <returns>The signed entry, or why the envelope isn't one.</returns>
    public static AccountKeyCodecResult<SignedKeyBindingEntry> Open(byte[] envelope, Bam.Encryption.IDetachedSignatureVerifier signatures)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(signatures);
        AccountKeyCodecResult<AccountKeyEnvelope> decoded = AccountKeyEnvelopeCodec.Decode(envelope);
        if (!decoded.Succeeded)
        {
            return AccountKeyCodecResult<SignedKeyBindingEntry>.Failure(decoded.Error!);
        }

        if (decoded.Value!.Kind != AccountKeySignatureKind.Der)
        {
            return AccountKeyCodecResult<SignedKeyBindingEntry>.Failure("A key binding entry is signed by a device key.");
        }

        if (!AccountKeyDerSignature.IsCanonical(decoded.Value.Signature))
        {
            return AccountKeyCodecResult<SignedKeyBindingEntry>.Failure("The signature is not strict DER with a low S.");
        }

        AccountKeyCodecResult<KeyBindingEntry> entry = Decode(decoded.Value.Payload);
        if (!entry.Succeeded)
        {
            return AccountKeyCodecResult<SignedKeyBindingEntry>.Failure(entry.Error!);
        }

        Bam.Encryption.IPublicKey key = new Bam.Encryption.EccPublicKey(Org.BouncyCastle.Security.PublicKeyFactory.CreateKey(entry.Value!.DeviceKey));
        if (!signatures.Verify(decoded.Value.Payload, decoded.Value.Signature, key, AccountKeyChainVerifier.DeviceKeyAlgorithm).Success)
        {
            return AccountKeyCodecResult<SignedKeyBindingEntry>.Failure("The signature doesn't verify against the entry's device key.");
        }

        return AccountKeyCodecResult<SignedKeyBindingEntry>.Success(new SignedKeyBindingEntry(entry.Value, decoded.Value.Payload, decoded.Value.Signature, envelope));
    }

    private static bool TryBytes(string text, out byte[] data)
    {
        if (text.Length == 0)
        {
            data = Array.Empty<byte>();
            return true;
        }

        return AccountKeyText.TryBase64Url(text, out data);
    }

    private static string? Check(KeyBindingEntry entry)
    {
        if (entry.AccountId is null || !AccountKeyText.IsHex64(entry.AccountId))
        {
            return "account is not a fingerprint.";
        }

        if (!AccountKeyEntryCodec.IsLevel(entry.Level))
        {
            return "level is not dev, test or prod.";
        }

        if (entry.Op is not (KeyBindingOp.Bind or KeyBindingOp.Unbind) || entry.Kind is not (KeyBindingKind.Ssh or KeyBindingKind.OpenPgp))
        {
            return "op or kind is out of range.";
        }

        if (entry.PublicKey is null || entry.PossessionProof is null || entry.DeviceKey is null || entry.Acknowledges is null || entry.Label is null || entry.Nonce is null || entry.Device is null || entry.Fingerprint is null)
        {
            return "A field is null.";
        }

        if (!AccountKeyText.IsHex64(entry.Fingerprint) || !AccountKeyText.IsHex64(entry.Device))
        {
            return "fingerprint or device is not a fingerprint.";
        }

        if (!AccountKeyText.IsCanonicalSpki(entry.DeviceKey) || AccountKeyText.Fingerprint(entry.DeviceKey) != entry.Device)
        {
            return "devicekey is not the canonical key device names.";
        }

        if (!AccountKeyText.IsNonce(entry.Nonce))
        {
            return "nonce is not 16 to 128 base64url characters.";
        }

        if (entry.Replaces is not null && !AccountKeyText.IsHex64(entry.Replaces))
        {
            return "replaces is not a hash.";
        }

        if (entry.Acknowledges.Count > MaximumAcknowledges || entry.Acknowledges.Any(hash => hash is null || !AccountKeyText.IsHex64(hash))
            || !entry.Acknowledges.SequenceEqual(entry.Acknowledges.Distinct(StringComparer.Ordinal).OrderBy(hash => hash, StringComparer.Ordinal)))
        {
            return $"acknowledges must be up to {MaximumAcknowledges} distinct hashes in ascending order.";
        }

        if (entry.Label.EnumerateRunes().Count() > MaximumLabelLength || entry.Label.Any(char.IsControl))
        {
            return $"label must be up to {MaximumLabelLength} code points with no control characters.";
        }

        if (entry.Op == KeyBindingOp.Bind)
        {
            if (entry.PublicKey.Length is 0 or > MaximumPublicKeyBytes || entry.PossessionProof.Length is 0 or > MaximumProofBytes)
            {
                return "A bind carries a key and a proof within their limits.";
            }

            return KeyBindingEntry.FingerprintOf(entry.PublicKey) == entry.Fingerprint ? null : "fingerprint is not the key's.";
        }

        return entry.PublicKey.Length == 0 && entry.PossessionProof.Length == 0 && entry.Label.Length == 0 && entry.Replaces is null && entry.Acknowledges.Count == 0
            ? null
            : "An unbind names a fingerprint only: no key, proof, label, replaces or acknowledges.";
    }
}
