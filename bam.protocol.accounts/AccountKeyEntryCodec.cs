using System.Globalization;
using System.Text;
using Bam.Encryption;
using Bam.Encryption.DeviceKeys;
using Bam.Encryption.Cose;

namespace Bam.Protocol.Accounts;

/// <summary>
/// The outcome of encoding or decoding part of an account key chain: a value, or why there is none. Never an exception
/// for bad input.
/// </summary>
/// <typeparam name="T">The value's type.</typeparam>
public sealed class AccountKeyCodecResult<T>
{
    private AccountKeyCodecResult(T? value, string? error)
    {
        Value = value;
        Error = error;
    }

    /// <summary>Whether there is a value.</summary>
    public bool Succeeded => Error is null;

    /// <summary>The value, when <see cref="Succeeded"/>.</summary>
    public T? Value { get; }

    /// <summary>Why there is no value, for people.</summary>
    public string? Error { get; }

    /// <summary>A value.</summary>
    public static AccountKeyCodecResult<T> Success(T value) => new AccountKeyCodecResult<T>(value, null);

    /// <summary>No value, and why.</summary>
    public static AccountKeyCodecResult<T> Failure(string error) => new AccountKeyCodecResult<T>(default, error);
}

/// <summary>
/// Turns an <see cref="AccountKeyEntry"/> into the payload a device key or passkey signs, and parses a payload back.
/// The payload is a <see cref="TaggedPayload"/> tagged <see cref="TaggedPayload.AccountKey"/>: one <c>key:value</c>
/// line per field, in the fixed order spec/account-key-chain.md gives. Parsing is strict: a payload is accepted only if
/// encoding what it parsed to gives back the same bytes, so each entry has exactly one encoding.
/// </summary>
public static class AccountKeyEntryCodec
{
    /// <summary>The most Unicode scalar values (code points) a device's name may have.</summary>
    public const int MaximumNameLength = 64;

    /// <summary>The most bytes a passkey credential id may have (WebAuthn's limit).</summary>
    public const int MaximumCredentialIdBytes = 1023;

    /// <summary>The most bytes an encoded COSE_Key may have.</summary>
    public const int MaximumCoseKeyBytes = 1024;

    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

    /// <summary>
    /// Encodes an entry as the payload its signer signs.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The payload, or why the entry can't be encoded (a field out of its allowed form).</returns>
    public static AccountKeyCodecResult<byte[]> Encode(AccountKeyEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string? problem = Check(entry);
        if (problem is not null)
        {
            return AccountKeyCodecResult<byte[]>.Failure(problem);
        }

        List<string> lines = new List<string>
        {
            "account:" + entry.AccountId,
            "seq:" + AccountKeyText.Decimal(entry.Seq),
            "prev:" + entry.Prev,
            "op:" + OpName(entry.Operation.Op),
        };
        lines.AddRange(OperationLines(entry.Operation));
        lines.Add("signer:" + entry.Signer);
        DeviceKeyResult<byte[]> built = TaggedPayload.Build(TaggedPayload.AccountKey, lines.ToArray());
        return built.Succeeded
            ? AccountKeyCodecResult<byte[]>.Success(built.Value!)
            : AccountKeyCodecResult<byte[]>.Failure(built.Error?.Message ?? "The payload could not be built.");
    }

    /// <summary>
    /// Parses a payload into an entry.
    /// </summary>
    /// <param name="payload">The payload's bytes.</param>
    /// <returns>The entry, or why the payload isn't one: not UTF-8, the wrong tag, an unknown op, a field missing,
    /// extra, out of order or out of its form, or any spelling other than the one <see cref="Encode"/> writes.</returns>
    public static AccountKeyCodecResult<AccountKeyEntry> Decode(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        string text;
        try
        {
            text = StrictUtf8.GetString(payload);
        }
        catch (DecoderFallbackException)
        {
            return AccountKeyCodecResult<AccountKeyEntry>.Failure("The payload is not UTF-8.");
        }

        string[] lines = text.Split('\n');
        if (lines[0] != TaggedPayload.AccountKey)
        {
            return AccountKeyCodecResult<AccountKeyEntry>.Failure($"The payload is not tagged {TaggedPayload.AccountKey}.");
        }

        FieldReader reader = new FieldReader(lines);
        string account = reader.Next("account");
        string seqText = reader.Next("seq");
        string prev = reader.Next("prev");
        string opText = reader.Next("op");
        if (reader.Problem is not null)
        {
            return AccountKeyCodecResult<AccountKeyEntry>.Failure(reader.Problem);
        }

        if (!AccountKeyText.TryDecimal(seqText, out long seq))
        {
            return AccountKeyCodecResult<AccountKeyEntry>.Failure("seq is not a decimal in its one spelling.");
        }

        AccountKeyOp? op = OpFromName(opText);
        if (op is null)
        {
            return AccountKeyCodecResult<AccountKeyEntry>.Failure("The op is not an operation.");
        }

        AccountKeyCodecResult<AccountKeyOperation> operation = ReadOperation(op.Value, reader);
        if (!operation.Succeeded)
        {
            return AccountKeyCodecResult<AccountKeyEntry>.Failure(operation.Error!);
        }

        string signerText = reader.Next("signer");
        if (reader.Problem is not null)
        {
            return AccountKeyCodecResult<AccountKeyEntry>.Failure(reader.Problem);
        }

        if (!reader.AtEnd)
        {
            return AccountKeyCodecResult<AccountKeyEntry>.Failure("The payload has lines after signer.");
        }

        AccountKeySigner? signer = ParseSigner(signerText);
        if (signer is null)
        {
            return AccountKeyCodecResult<AccountKeyEntry>.Failure("signer is neither a fingerprint nor passkey:<rp id>:<credential id>.");
        }

        AccountKeyEntry entry = new AccountKeyEntry(account, seq, prev, operation.Value!, signer);
        AccountKeyCodecResult<byte[]> again = Encode(entry);
        if (!again.Succeeded)
        {
            return AccountKeyCodecResult<AccountKeyEntry>.Failure(again.Error!);
        }

        return again.Value!.AsSpan().SequenceEqual(payload)
            ? AccountKeyCodecResult<AccountKeyEntry>.Success(entry)
            : AccountKeyCodecResult<AccountKeyEntry>.Failure("The payload is not in its one encoding.");
    }

    /// <summary>The name an op has on the <c>op:</c> line.</summary>
    public static string OpName(AccountKeyOp op) => op switch
    {
        AccountKeyOp.Genesis => "genesis",
        AccountKeyOp.AddDevice => "add-device",
        AccountKeyOp.RemoveDevice => "remove-device",
        AccountKeyOp.AddRecovery => "add-recovery",
        AccountKeyOp.RemoveRecovery => "remove-recovery",
        AccountKeyOp.Link => "link",
        AccountKeyOp.Unlink => "unlink",
        AccountKeyOp.MarkCompromised => "mark-compromised",
        AccountKeyOp.ResetDevices => "reset-devices",
        AccountKeyOp.Settle => "settle",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Not an operation."),
    };

    private static AccountKeyOp? OpFromName(string name) => name switch
    {
        "genesis" => AccountKeyOp.Genesis,
        "add-device" => AccountKeyOp.AddDevice,
        "remove-device" => AccountKeyOp.RemoveDevice,
        "add-recovery" => AccountKeyOp.AddRecovery,
        "remove-recovery" => AccountKeyOp.RemoveRecovery,
        "link" => AccountKeyOp.Link,
        "unlink" => AccountKeyOp.Unlink,
        "mark-compromised" => AccountKeyOp.MarkCompromised,
        "reset-devices" => AccountKeyOp.ResetDevices,
        "settle" => AccountKeyOp.Settle,
        _ => null,
    };

    private static IEnumerable<string> OperationLines(AccountKeyOperation operation)
    {
        switch (operation)
        {
            case GenesisOperation genesis:
                return DeviceLines(genesis.Device).Append("level:" + LevelName(genesis.Level)).Concat(ConsentLines(genesis.Consent));
            case AddDeviceOperation add:
                return DeviceLines(add.Device).Concat(ConsentLines(add.Consent));
            case RemoveDeviceOperation remove:
                return new[]
                {
                    "fingerprint:" + remove.Fingerprint,
                    "reason:" + ReasonName(remove.Reason),
                    "since:" + (remove.CompromisedSince is long since ? AccountKeyText.Decimal(since) : string.Empty),
                };
            case AddRecoveryOperation addRecovery:
                return new[] { "rptag:" + addRecovery.RpTag, "credential:" + AccountKeyText.Base64Url(addRecovery.CredentialId), "cosekey:" + AccountKeyText.Base64Url(addRecovery.CoseKey) };
            case RemoveRecoveryOperation removeRecovery:
                return new[] { "rptag:" + removeRecovery.RpTag, "credential:" + AccountKeyText.Base64Url(removeRecovery.CredentialId) };
            case LinkOperation link:
                return new[] { "domaintag:" + link.DomainTag, "handletag:" + link.HandleTag, "nonce:" + link.Nonce };
            case UnlinkOperation unlink:
                return new[] { "domaintag:" + unlink.DomainTag };
            case MarkCompromisedOperation mark:
                return new[] { "fingerprint:" + mark.Fingerprint, "since:" + AccountKeyText.Decimal(mark.Since) };
            case ResetDevicesOperation reset:
                return DeviceLines(reset.Device).Append("cancelled:" + AccountKeyText.Decimal(reset.CancelledSeq)).Concat(ConsentLines(reset.Consent));
            case SettleOperation settle:
                return new[] { "forkseq:" + AccountKeyText.Decimal(settle.ForkSeq), "discarded:" + settle.DiscardedHash };
            default:
                throw new ArgumentOutOfRangeException(nameof(operation), operation.GetType().Name, "Not an operation.");
        }
    }

    private static IEnumerable<string> DeviceLines(AccountDeviceKey device) => new[]
    {
        "device:" + AccountKeyText.Base64Url(device.DeviceSpki),
        "request:" + AccountKeyText.Base64Url(device.RequestSpki),
        "name:" + device.Name,
        "protection:" + ProtectionName(device.Protection),
    };

    /// <summary>
    /// The consent's three lines (bam.protocol#374): <c>nonce</c>, <c>devicesig</c> and <c>requestsig</c>. A missing
    /// consent, or a missing signature, is an empty value, so the entry still decodes and the verifier refuses it as
    /// <see cref="AccountKeyRefusal.AddedKeyDidNotConsent"/> rather than as a malformed entry.
    /// </summary>
    private static IEnumerable<string> ConsentLines(AddedKeyConsent? consent) => new[]
    {
        "nonce:" + (consent?.Nonce ?? string.Empty),
        "devicesig:" + (consent is null ? string.Empty : AccountKeyText.Base64Url(consent.DeviceSignature)),
        "requestsig:" + (consent is null ? string.Empty : AccountKeyText.Base64Url(consent.RequestSignature)),
    };

    /// <summary>Reads the consent's three lines: null when all three are empty.</summary>
    private static AddedKeyConsent? ReadConsent(FieldReader reader, ref string? problem)
    {
        string nonce = reader.Next("nonce");
        string deviceSignature = reader.Next("devicesig");
        string requestSignature = reader.Next("requestsig");
        if (reader.Problem is not null)
        {
            return null;
        }

        if (nonce.Length == 0 && deviceSignature.Length == 0 && requestSignature.Length == 0)
        {
            return null;
        }

        byte[] device = Array.Empty<byte>();
        byte[] request = Array.Empty<byte>();
        if ((deviceSignature.Length != 0 && !AccountKeyText.TryBase64Url(deviceSignature, out device))
            || (requestSignature.Length != 0 && !AccountKeyText.TryBase64Url(requestSignature, out request)))
        {
            problem = "devicesig and requestsig must be empty or base64url without padding.";
            return null;
        }

        return new AddedKeyConsent(nonce, device, request);
    }

    private static AccountKeyCodecResult<AccountKeyOperation> ReadOperation(AccountKeyOp op, FieldReader reader)
    {
        AccountKeyOperation? operation = null;
        string? problem = null;
        switch (op)
        {
            case AccountKeyOp.Genesis:
            case AccountKeyOp.AddDevice:
            case AccountKeyOp.ResetDevices:
                AccountDeviceKey? device = ReadDevice(reader, ref problem);
                if (device is null)
                {
                    break;
                }

                if (op == AccountKeyOp.ResetDevices)
                {
                    string cancelled = reader.Next("cancelled");
                    if (reader.Problem is null)
                    {
                        if (AccountKeyText.TryDecimal(cancelled, out long cancelledSeq))
                        {
                            AddedKeyConsent? resetConsent = ReadConsent(reader, ref problem);
                            operation = reader.Problem is null && problem is null ? new ResetDevicesOperation(device, cancelledSeq, resetConsent) : null;
                        }
                        else
                        {
                            problem = "cancelled is not a decimal in its one spelling.";
                        }
                    }
                }
                else if (op == AccountKeyOp.Genesis)
                {
                    string level = reader.Next("level");
                    if (reader.Problem is null)
                    {
                        ProcessModes? parsedLevel = LevelFromName(level);
                        if (parsedLevel is null)
                        {
                            problem = "level is not dev, test or prod.";
                        }
                        else
                        {
                            AddedKeyConsent? genesisConsent = ReadConsent(reader, ref problem);
                            operation = reader.Problem is null && problem is null ? new GenesisOperation(device, parsedLevel.Value, genesisConsent) : null;
                        }
                    }
                }
                else
                {
                    AddedKeyConsent? addConsent = ReadConsent(reader, ref problem);
                    operation = reader.Problem is null && problem is null ? new AddDeviceOperation(device, addConsent) : null;
                }

                break;
            case AccountKeyOp.RemoveDevice:
            {
                string fingerprint = reader.Next("fingerprint");
                string reason = reader.Next("reason");
                string since = reader.Next("since");
                if (reader.Problem is not null)
                {
                    break;
                }

                AccountKeyRemovalReason? parsedReason = reason switch
                {
                    "retired" => AccountKeyRemovalReason.Retired,
                    "compromised" => AccountKeyRemovalReason.Compromised,
                    _ => null,
                };
                if (parsedReason is null)
                {
                    problem = "reason is neither retired nor compromised.";
                }
                else if (parsedReason == AccountKeyRemovalReason.Retired)
                {
                    operation = since.Length == 0 ? new RemoveDeviceOperation(fingerprint, AccountKeyRemovalReason.Retired, null) : null;
                    problem = since.Length == 0 ? null : "A key removed as retired has no since time.";
                }
                else if (AccountKeyText.TryDecimal(since, out long sinceValue))
                {
                    operation = new RemoveDeviceOperation(fingerprint, AccountKeyRemovalReason.Compromised, sinceValue);
                }
                else
                {
                    problem = "A key removed as compromised needs since, a decimal Unix time in seconds.";
                }

                break;
            }
            case AccountKeyOp.AddRecovery:
            {
                string rpTag = reader.Next("rptag");
                string credential = reader.Next("credential");
                string coseKey = reader.Next("cosekey");
                if (reader.Problem is not null)
                {
                    break;
                }

                if (!AccountKeyText.TryBase64Url(credential, out byte[] credentialId) || !AccountKeyText.TryBase64Url(coseKey, out byte[] coseKeyBytes))
                {
                    problem = "credential and cosekey must be base64url without padding.";
                    break;
                }

                operation = new AddRecoveryOperation(rpTag, credentialId, coseKeyBytes);
                break;
            }
            case AccountKeyOp.RemoveRecovery:
            {
                string rpTag = reader.Next("rptag");
                string credential = reader.Next("credential");
                if (reader.Problem is not null)
                {
                    break;
                }

                if (!AccountKeyText.TryBase64Url(credential, out byte[] credentialId))
                {
                    problem = "credential must be base64url without padding.";
                    break;
                }

                operation = new RemoveRecoveryOperation(rpTag, credentialId);
                break;
            }
            case AccountKeyOp.Link:
            {
                string domainTag = reader.Next("domaintag");
                string handleTag = reader.Next("handletag");
                string nonce = reader.Next("nonce");
                if (reader.Problem is null)
                {
                    operation = new LinkOperation(domainTag, handleTag, nonce);
                }

                break;
            }
            case AccountKeyOp.Unlink:
            {
                string domainTag = reader.Next("domaintag");
                if (reader.Problem is null)
                {
                    operation = new UnlinkOperation(domainTag);
                }

                break;
            }
            case AccountKeyOp.MarkCompromised:
            {
                string fingerprint = reader.Next("fingerprint");
                string since = reader.Next("since");
                if (reader.Problem is not null)
                {
                    break;
                }

                if (AccountKeyText.TryDecimal(since, out long sinceValue))
                {
                    operation = new MarkCompromisedOperation(fingerprint, sinceValue);
                }
                else
                {
                    problem = "since is not a decimal in its one spelling.";
                }

                break;
            }
            case AccountKeyOp.Settle:
            {
                string forkSeq = reader.Next("forkseq");
                string discarded = reader.Next("discarded");
                if (reader.Problem is not null)
                {
                    break;
                }

                if (AccountKeyText.TryDecimal(forkSeq, out long forkSeqValue))
                {
                    operation = new SettleOperation(forkSeqValue, discarded);
                }
                else
                {
                    problem = "forkseq is not a decimal in its one spelling.";
                }

                break;
            }
        }

        problem ??= reader.Problem;
        return operation is not null && problem is null
            ? AccountKeyCodecResult<AccountKeyOperation>.Success(operation)
            : AccountKeyCodecResult<AccountKeyOperation>.Failure(problem ?? "The operation's fields could not be read.");
    }

    private static AccountDeviceKey? ReadDevice(FieldReader reader, ref string? problem)
    {
        string device = reader.Next("device");
        string request = reader.Next("request");
        string name = reader.Next("name");
        string protection = reader.Next("protection");
        if (reader.Problem is not null)
        {
            return null;
        }

        if (!AccountKeyText.TryBase64Url(device, out byte[] deviceSpki) || !AccountKeyText.TryBase64Url(request, out byte[] requestSpki))
        {
            problem = "device and request must be base64url without padding.";
            return null;
        }

        DeviceKeyProtection? parsedProtection = ProtectionFromName(protection);
        if (parsedProtection is null)
        {
            problem = "protection is not software, hardware or strongbox.";
            return null;
        }

        return new AccountDeviceKey(deviceSpki, requestSpki, name, parsedProtection.Value);
    }

    private static AccountKeySigner? ParseSigner(string text)
    {
        if (AccountKeyText.IsHex64(text))
        {
            return AccountKeySigner.Device(text);
        }

        if (!text.StartsWith("passkey:", StringComparison.Ordinal))
        {
            return null;
        }

        string rest = text.Substring("passkey:".Length);
        int colon = rest.IndexOf(':');
        if (colon < 0)
        {
            return null;
        }

        string rpId = rest.Substring(0, colon);
        return AccountKeyText.IsRpId(rpId) && AccountKeyText.TryBase64Url(rest.Substring(colon + 1), out byte[] credentialId)
            ? AccountKeySigner.Passkey(rpId, credentialId)
            : null;
    }

    /// <summary>The first field out of its allowed form, or null when every field is in form.</summary>
    private static string? Check(AccountKeyEntry entry)
    {
        if (!AccountKeyText.IsHex64(entry.AccountId))
        {
            return "account must be a fingerprint: 64 lowercase hex characters.";
        }

        if (entry.Seq < 0)
        {
            return "seq can't be negative.";
        }

        if (entry.Seq == 0 ? entry.Prev.Length != 0 : !AccountKeyText.IsHex64(entry.Prev))
        {
            return "prev is empty at seq 0, and otherwise the SHA-256 of the previous envelope in lowercase hex.";
        }

        if ((entry.Operation.Op == AccountKeyOp.Genesis) != (entry.Seq == 0))
        {
            return "genesis is the entry at seq 0, and only it.";
        }

        if (entry.Signer.IsPasskey ? !AccountKeyText.IsRpId(entry.Signer.RpId!) || !CredentialInForm(entry.Signer.CredentialId!) : !AccountKeyText.IsHex64(entry.Signer.DeviceFingerprint ?? string.Empty))
        {
            return "signer must be a fingerprint, or a passkey with a lowercase RP id and a credential id.";
        }

        return entry.Operation switch
        {
            GenesisOperation genesis => LevelNameOrEmpty(genesis.Level).Length == 0 ? "level is not dev, test or prod." : CheckDevice(genesis.Device) ?? CheckConsent(genesis.Consent),
            AddDeviceOperation add => CheckDevice(add.Device) ?? CheckConsent(add.Consent),
            RemoveDeviceOperation remove => !AccountKeyText.IsHex64(remove.Fingerprint)
                ? "fingerprint must be 64 lowercase hex characters."
                : (remove.Reason == AccountKeyRemovalReason.Compromised) != remove.CompromisedSince.HasValue || remove.CompromisedSince < 0
                    ? "A compromised removal has a since time (a non-negative Unix time in seconds), and a retired one has none."
                    : remove.Reason is not (AccountKeyRemovalReason.Retired or AccountKeyRemovalReason.Compromised) ? "reason is not a removal reason." : null,
            AddRecoveryOperation addRecovery => !AccountKeyText.IsHex64(addRecovery.RpTag)
                ? "rptag must be 64 lowercase hex characters."
                : !CredentialInForm(addRecovery.CredentialId)
                    ? $"credential must be 1 to {MaximumCredentialIdBytes} bytes."
                    : CheckCoseKey(addRecovery.CoseKey),
            RemoveRecoveryOperation removeRecovery => !AccountKeyText.IsHex64(removeRecovery.RpTag)
                ? "rptag must be 64 lowercase hex characters."
                : !CredentialInForm(removeRecovery.CredentialId) ? $"credential must be 1 to {MaximumCredentialIdBytes} bytes." : null,
            LinkOperation link => !AccountKeyText.IsHex64(link.DomainTag) || !AccountKeyText.IsHex64(link.HandleTag)
                ? "domaintag and handletag must be 64 lowercase hex characters."
                : !AccountKeyText.IsNonce(link.Nonce) ? "nonce must be 16 to 128 base64url characters." : null,
            UnlinkOperation unlink => AccountKeyText.IsHex64(unlink.DomainTag) ? null : "domaintag must be 64 lowercase hex characters.",
            MarkCompromisedOperation mark => !AccountKeyText.IsHex64(mark.Fingerprint)
                ? "fingerprint must be 64 lowercase hex characters."
                : mark.Since < 0 ? "since can't be negative." : null,
            ResetDevicesOperation reset => reset.CancelledSeq < 0 ? "cancelled can't be negative." : CheckDevice(reset.Device) ?? CheckConsent(reset.Consent),
            SettleOperation settle => settle.ForkSeq < 1
                ? "forkseq must be at least 1: two branches always share genesis."
                : AccountKeyText.IsHex64(settle.DiscardedHash) ? null : "discarded must be 64 lowercase hex characters.",
            _ => "Not an operation.",
        };
    }

    /// <summary>
    /// A consent's form, not whether it holds (the verifier checks that): the nonce empty or 16 to 128 base64url
    /// characters, and each signature empty or at most <see cref="AddedKeyConsent.MaximumSignatureBytes"/> bytes. Empty
    /// values are allowed so an entry with a missing consent or signature still encodes, and is refused for it.
    /// </summary>
    private static string? CheckConsent(AddedKeyConsent? consent)
    {
        if (consent is null)
        {
            return null;
        }

        if (consent.Nonce is null || consent.DeviceSignature is null || consent.RequestSignature is null)
        {
            return "A consent's nonce and signatures are never null; a missing one is empty.";
        }

        if (consent.Nonce.Length != 0 && !AccountKeyText.IsNonce(consent.Nonce))
        {
            return "nonce must be 16 to 128 base64url characters.";
        }

        return consent.DeviceSignature.Length > AddedKeyConsent.MaximumSignatureBytes || consent.RequestSignature.Length > AddedKeyConsent.MaximumSignatureBytes
            ? $"devicesig and requestsig are at most {AddedKeyConsent.MaximumSignatureBytes} bytes."
            : null;
    }

    private static string? CheckDevice(AccountDeviceKey device)
    {
        if (!AccountKeyText.IsCanonicalSpki(device.DeviceSpki) || !AccountKeyText.IsCanonicalSpki(device.RequestSpki))
        {
            return "device and request must be P-256 public keys in canonical DER SubjectPublicKeyInfo form.";
        }

        if (device.DeviceSpki.AsSpan().SequenceEqual(device.RequestSpki))
        {
            return "The request key must be a different key from the device key.";
        }

        if (!IsName(device.Name))
        {
            return $"name must be 1 to {MaximumNameLength} code points, with no Unicode White_Space at either end.";
        }

        if (HasLineOrParagraphSeparator(device.Name))
        {
            return "name may not contain a line or paragraph separator (U+2028, U+2029): a screen could show one name as two lines.";
        }

        return device.Protection is DeviceKeyProtection.Software or DeviceKeyProtection.Hardware or DeviceKeyProtection.StrongBox
            ? null
            : "protection is not software, hardware or strongbox.";
    }

    /// <summary>
    /// Whether <paramref name="name"/> holds U+2028 or U+2029, the only characters in the Unicode categories Zl and Zp,
    /// anywhere. <see cref="TaggedPayload"/> refuses them in every field (bam.encryption#41); checking a name here first
    /// gives it its own reason (bam.protocol#177).
    /// </summary>
    /// <param name="name">The device name.</param>
    /// <returns>True when the name holds a line or paragraph separator.</returns>
    private static bool HasLineOrParagraphSeparator(string name)
    {
        foreach (char character in name)
        {
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category == UnicodeCategory.LineSeparator || category == UnicodeCategory.ParagraphSeparator)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A name: 1 to <see cref="MaximumNameLength"/> Unicode scalar values (not UTF-16 units, not bytes), whose first and
    /// last are not Unicode White_Space (U+0009-000D, U+0020, U+0085, U+00A0, U+1680, U+2000-200A, U+2028, U+2029, U+202F,
    /// U+205F, U+3000; exactly what <see cref="Rune.IsWhiteSpace"/> reports). On encode, this is where a lone surrogate
    /// is refused; on decode, strict UTF-8 refuses it first. U+2028 and U+2029 are refused anywhere in a name, not only
    /// at its ends, by <see cref="HasLineOrParagraphSeparator"/>, which <see cref="CheckDevice"/> runs after this.
    /// </summary>
    private static bool IsName(string name)
    {
        List<Rune> runes = new List<Rune>();
        ReadOnlySpan<char> rest = name.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out Rune rune, out int used) != System.Buffers.OperationStatus.Done)
            {
                return false;
            }

            runes.Add(rune);
            rest = rest[used..];
        }

        return runes.Count is > 0 and <= MaximumNameLength && !Rune.IsWhiteSpace(runes[0]) && !Rune.IsWhiteSpace(runes[^1]);
    }

    private static string? CheckCoseKey(byte[] coseKey)
    {
        if (coseKey.Length is 0 or > MaximumCoseKeyBytes)
        {
            return $"cosekey must be 1 to {MaximumCoseKeyBytes} bytes.";
        }

        try
        {
            CoseKey.Parse(coseKey);
            return null;
        }
        catch (CoseKeyException e)
        {
            return "cosekey is not a COSE_Key: " + e.Message;
        }
    }

    private static bool CredentialInForm(byte[] credentialId) => credentialId.Length is > 0 and <= MaximumCredentialIdBytes;

    /// <summary>The name a removal reason has on a <c>reason:</c> line, and in a key history document.</summary>
    internal static string ReasonName(AccountKeyRemovalReason reason) => reason == AccountKeyRemovalReason.Compromised ? "compromised" : "retired";

    /// <summary>The name a level has on genesis's <c>level:</c> line: <c>dev</c>, <c>test</c> or <c>prod</c>.</summary>
    /// <param name="level">The level.</param>
    /// <returns>Its name.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> isn't one of the three.</exception>
    public static string LevelName(ProcessModes level)
    {
        string name = LevelNameOrEmpty(level);
        return name.Length != 0 ? name : throw new ArgumentOutOfRangeException(nameof(level), level, "Not a level.");
    }

    /// <summary>The level a <c>level:</c> value names, in its one spelling; null for anything else.</summary>
    /// <param name="name">The value.</param>
    /// <returns>The level, or null.</returns>
    public static ProcessModes? LevelFromName(string name) => name switch
    {
        "dev" => ProcessModes.Dev,
        "test" => ProcessModes.Test,
        "prod" => ProcessModes.Prod,
        _ => null,
    };

    /// <summary>Whether a level is one the codec writes: dev, test or prod. The one definition the options check too.</summary>
    /// <param name="level">The level.</param>
    /// <returns>True for dev, test and prod.</returns>
    internal static bool IsLevel(ProcessModes level) => LevelNameOrEmpty(level).Length != 0;

    private static string LevelNameOrEmpty(ProcessModes level) => level switch
    {
        ProcessModes.Dev => "dev",
        ProcessModes.Test => "test",
        ProcessModes.Prod => "prod",
        _ => string.Empty,
    };

    /// <summary>The name a protection has on a <c>protection:</c> line, and in a key history document.</summary>
    internal static string ProtectionName(DeviceKeyProtection protection) => protection switch
    {
        DeviceKeyProtection.Software => "software",
        DeviceKeyProtection.Hardware => "hardware",
        DeviceKeyProtection.StrongBox => "strongbox",
        _ => throw new ArgumentOutOfRangeException(nameof(protection), protection, "Not a protection."),
    };

    /// <summary>The protection a <c>protection:</c> value names, in its one spelling; null for anything else.</summary>
    internal static DeviceKeyProtection? ProtectionFromName(string name) => name switch
    {
        "software" => DeviceKeyProtection.Software,
        "hardware" => DeviceKeyProtection.Hardware,
        "strongbox" => DeviceKeyProtection.StrongBox,
        _ => null,
    };

    /// <summary>Reads <c>key:value</c> lines in order, remembering the first line that isn't the one expected.</summary>
    private sealed class FieldReader
    {
        private readonly string[] _lines;
        private int _index = 1;

        public FieldReader(string[] lines)
        {
            _lines = lines;
        }

        public string? Problem { get; private set; }

        public bool AtEnd => _index >= _lines.Length;

        public string Next(string key)
        {
            if (Problem is not null)
            {
                return string.Empty;
            }

            if (_index >= _lines.Length)
            {
                Problem = $"The payload ends before {key}.";
                return string.Empty;
            }

            string line = _lines[_index];
            string prefix = key + ":";
            if (!line.StartsWith(prefix, StringComparison.Ordinal))
            {
                Problem = $"Expected {key} at line {_index + 1}.";
                return string.Empty;
            }

            _index++;
            return line.Substring(prefix.Length);
        }
    }
}
