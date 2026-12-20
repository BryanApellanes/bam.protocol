using System.Buffers;
using System.Text.Json;
using Bam.Encryption.DeviceKeys;

namespace Bam.Protocol.Accounts;

/// <summary>
/// Writes and reads a <see cref="KeyHistoryDocument"/> as JSON (spec/key-history.md, "Document"). Names are camelCase;
/// levels, roles, protections and reasons are written in the spelling the chain's payloads use (<c>dev</c>,
/// <c>device</c>, <c>strongbox</c>, <c>compromised</c>); envelopes are standard base64 with padding. Reading is strict
/// about shape (every field present, the right JSON type, no field twice, valid text, no envelope over the limits) and ignores
/// fields it doesn't know. It checks nothing a verifier checks: a document that reads is not yet a document to trust.
/// </summary>
public static class KeyHistoryDocumentCodec
{
    private static readonly string[] DocumentFields = { "level", "accountId", "headSeq", "headHash", "envelopes", "keys" };
    private static readonly string[] LineFields = { "fingerprint", "role", "name", "protection", "addedSeq", "removal" };
    private static readonly string[] RemovalFields = { "reason", "removedSeq", "compromisedSince" };

    /// <summary>Writes a document as UTF-8 JSON.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The JSON.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The document names a level, role, protection or reason that has no spelling.</exception>
    public static byte[] Encode(KeyHistoryDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArrayBufferWriter<byte> buffer = new ArrayBufferWriter<byte>();
        using (Utf8JsonWriter writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("level", AccountKeyEntryCodec.LevelName(document.Level));
            writer.WriteString("accountId", document.AccountId);
            writer.WriteNumber("headSeq", document.HeadSeq);
            writer.WriteString("headHash", document.HeadHash);
            writer.WriteStartArray("envelopes");
            foreach (byte[] envelope in document.Envelopes)
            {
                writer.WriteStringValue(Convert.ToBase64String(envelope));
            }

            writer.WriteEndArray();
            writer.WriteStartArray("keys");
            foreach (KeyHistoryLine line in document.Keys)
            {
                writer.WriteStartObject();
                writer.WriteString("fingerprint", line.Fingerprint);
                writer.WriteString("role", RoleName(line.Role));
                writer.WriteString("name", line.Name);
                writer.WriteString("protection", AccountKeyEntryCodec.ProtectionName(line.Protection));
                writer.WriteNumber("addedSeq", line.AddedSeq);
                if (line.Removal is null)
                {
                    writer.WriteNull("removal");
                }
                else
                {
                    writer.WriteStartObject("removal");
                    writer.WriteString("reason", AccountKeyEntryCodec.ReasonName(line.Removal.Reason));
                    writer.WriteNumber("removedSeq", line.Removal.RemovedSeq);
                    if (line.Removal.CompromisedSince is long since)
                    {
                        writer.WriteNumber("compromisedSince", since);
                    }
                    else
                    {
                        writer.WriteNull("compromisedSince");
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Reads a document. Bad input never throws: the result says why it didn't read.</summary>
    /// <param name="json">UTF-8 JSON.</param>
    /// <param name="maximumEntries">The most envelopes to accept (<see cref="AccountKeyChainOptions.MaximumEntries"/>).</param>
    /// <returns>The document, or why it didn't read.</returns>
    public static AccountKeyCodecResult<KeyHistoryDocument> Decode(ReadOnlyMemory<byte> json, int maximumEntries)
    {
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            string? problem = Read(parsed.RootElement, maximumEntries, out KeyHistoryDocument? document);
            return problem is null && document is not null ? AccountKeyCodecResult<KeyHistoryDocument>.Success(document) : AccountKeyCodecResult<KeyHistoryDocument>.Failure(problem ?? "The document didn't read.");
        }
        catch (JsonException)
        {
            return AccountKeyCodecResult<KeyHistoryDocument>.Failure("The document isn't JSON.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // GetString throws these for a lone surrogate escape or invalid UTF-8 inside a string, which Parse accepts.
            return AccountKeyCodecResult<KeyHistoryDocument>.Failure("The document has a string that isn't valid text.");
        }
    }

    private static string? Read(JsonElement root, int maximumEntries, out KeyHistoryDocument? document)
    {
        document = null;
        string? problem = Fields(root, DocumentFields, "The document", out Dictionary<string, JsonElement> fields);
        if (problem is not null)
        {
            return problem;
        }

        ProcessModes? level = fields["level"].ValueKind == JsonValueKind.String ? AccountKeyEntryCodec.LevelFromName(fields["level"].GetString()!) : null;
        if (level is null)
        {
            return "level is not dev, test or prod.";
        }

        if (!Hex64(fields["accountId"]) || !Hex64(fields["headHash"]))
        {
            return "accountId and headHash must be 64 lowercase hex characters.";
        }

        if (!Seq(fields["headSeq"], out long headSeq))
        {
            return "headSeq must be a non-negative integer.";
        }

        JsonElement envelopesElement = fields["envelopes"];
        if (envelopesElement.ValueKind != JsonValueKind.Array)
        {
            return "envelopes must be an array.";
        }

        int count = envelopesElement.GetArrayLength();
        if (count == 0 || count > maximumEntries)
        {
            return $"envelopes must hold 1 to {maximumEntries} entries.";
        }

        List<byte[]> envelopes = new List<byte[]>(count);
        foreach (JsonElement item in envelopesElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString()!.Length > (AccountKeyEnvelopeCodec.MaximumEnvelopeBytes + 2) / 3 * 4)
            {
                return $"Each envelope must be a base64 string of at most {AccountKeyEnvelopeCodec.MaximumEnvelopeBytes} bytes.";
            }

            string text = item.GetString()!;
            if (!text.All(IsBase64Character))
            {
                return "Each envelope must be standard base64, with no spaces or line breaks.";
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(text);
            }
            catch (FormatException)
            {
                return "Each envelope must be standard base64.";
            }

            if (bytes.Length == 0 || bytes.Length > AccountKeyEnvelopeCodec.MaximumEnvelopeBytes)
            {
                return $"Each envelope must be 1 to {AccountKeyEnvelopeCodec.MaximumEnvelopeBytes} bytes.";
            }

            envelopes.Add(bytes);
        }

        JsonElement keysElement = fields["keys"];
        if (keysElement.ValueKind != JsonValueKind.Array || keysElement.GetArrayLength() > 2 * maximumEntries)
        {
            return $"keys must be an array of at most {2 * maximumEntries} lines.";
        }

        List<KeyHistoryLine> keys = new List<KeyHistoryLine>();
        foreach (JsonElement item in keysElement.EnumerateArray())
        {
            problem = ReadLine(item, out KeyHistoryLine? line);
            if (problem is not null)
            {
                return problem;
            }

            keys.Add(line!);
        }

        document = new KeyHistoryDocument(level.Value, fields["accountId"].GetString()!, headSeq, fields["headHash"].GetString()!, envelopes, keys);
        return null;
    }

    private static string? ReadLine(JsonElement item, out KeyHistoryLine? line)
    {
        line = null;
        string? problem = Fields(item, LineFields, "A key line", out Dictionary<string, JsonElement> fields);
        if (problem is not null)
        {
            return problem;
        }

        if (!Hex64(fields["fingerprint"]))
        {
            return "fingerprint must be 64 lowercase hex characters.";
        }

        AccountKeyRole role = fields["role"].ValueKind == JsonValueKind.String ? RoleFromName(fields["role"].GetString()!) : AccountKeyRole.None;
        if (role == AccountKeyRole.None)
        {
            return "role is not device or request.";
        }

        if (fields["name"].ValueKind != JsonValueKind.String)
        {
            return "name must be a string.";
        }

        DeviceKeyProtection? protection = fields["protection"].ValueKind == JsonValueKind.String ? AccountKeyEntryCodec.ProtectionFromName(fields["protection"].GetString()!) : null;
        if (protection is null)
        {
            return "protection is not software, hardware or strongbox.";
        }

        if (!Seq(fields["addedSeq"], out long addedSeq))
        {
            return "addedSeq must be a non-negative integer.";
        }

        KeyHistoryRemoval? removal = null;
        if (fields["removal"].ValueKind != JsonValueKind.Null)
        {
            problem = ReadRemoval(fields["removal"], out removal);
            if (problem is not null)
            {
                return problem;
            }
        }

        line = new KeyHistoryLine(fields["fingerprint"].GetString()!, role, fields["name"].GetString()!, protection.Value, addedSeq, removal);
        return null;
    }

    private static string? ReadRemoval(JsonElement item, out KeyHistoryRemoval? removal)
    {
        removal = null;
        string? problem = Fields(item, RemovalFields, "A removal", out Dictionary<string, JsonElement> fields);
        if (problem is not null)
        {
            return problem;
        }

        AccountKeyRemovalReason? reason = fields["reason"].ValueKind == JsonValueKind.String
            ? fields["reason"].GetString() switch { "retired" => AccountKeyRemovalReason.Retired, "compromised" => AccountKeyRemovalReason.Compromised, _ => null }
            : null;
        if (reason is null)
        {
            return "reason is not retired or compromised.";
        }

        if (!Seq(fields["removedSeq"], out long removedSeq))
        {
            return "removedSeq must be a non-negative integer.";
        }

        long? since = null;
        if (fields["compromisedSince"].ValueKind != JsonValueKind.Null)
        {
            if (!Seq(fields["compromisedSince"], out long value))
            {
                return "compromisedSince must be null or a non-negative integer.";
            }

            since = value;
        }

        if ((reason == AccountKeyRemovalReason.Compromised) != since.HasValue)
        {
            return "A compromised removal has a compromisedSince time, and a retired one has none.";
        }

        removal = new KeyHistoryRemoval(reason.Value, removedSeq, since);
        return null;
    }

    /// <summary>Collects an object's known fields, refusing a missing one or one written twice.</summary>
    private static string? Fields(JsonElement element, string[] names, string what, out Dictionary<string, JsonElement> fields)
    {
        fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object)
        {
            return what + " must be a JSON object.";
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (Array.IndexOf(names, property.Name) >= 0 && !fields.TryAdd(property.Name, property.Value))
            {
                return $"{what} has {property.Name} twice.";
            }
        }

        foreach (string name in names)
        {
            if (!fields.ContainsKey(name))
            {
                return $"{what} has no {name}.";
            }
        }

        return null;
    }

    private static bool IsBase64Character(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/' or '=';

    private static bool Hex64(JsonElement element) => element.ValueKind == JsonValueKind.String && AccountKeyText.IsHex64(element.GetString()!);

    private static bool Seq(JsonElement element, out long value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value) && value >= 0;
    }

    private static string RoleName(AccountKeyRole role) => role switch
    {
        AccountKeyRole.Device => "device",
        AccountKeyRole.Request => "request",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Not a key role."),
    };

    private static AccountKeyRole RoleFromName(string name) => name switch
    {
        "device" => AccountKeyRole.Device,
        "request" => AccountKeyRole.Request,
        _ => AccountKeyRole.None,
    };
}
