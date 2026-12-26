using System.Globalization;
using System.Text;

namespace Bam.Protocol.Access;

/// <summary>The outcome of encoding or decoding part of an access log: a value, or why there is none. Never an exception for bad input.</summary>
/// <typeparam name="T">The value's type.</typeparam>
public sealed class AccessCodecResult<T>
{
    private AccessCodecResult(T? value, string? error)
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
    public static AccessCodecResult<T> Success(T value) => new AccessCodecResult<T>(value, null);

    /// <summary>No value, and why.</summary>
    public static AccessCodecResult<T> Failure(string error) => new AccessCodecResult<T>(default, error);
}

/// <summary>
/// Turns an <see cref="AccessStatement"/> into the payload its signer signs, and parses a payload back (spec/access-directory.md).
/// The payload is UTF-8: the tag <see cref="Tag"/>, then one <c>key:value</c> field per line, joined by a
/// line feed with none at the end, in a fixed order. Parsing is strict: a payload is accepted only if encoding what it
/// parsed to gives back the same bytes, so each statement has exactly one encoding.
/// </summary>
public static class AccessStatementCodec
{
    /// <summary>
    /// The payload's tag. bam.encryption reserves it as <c>TaggedPayload.Access</c> (bam.protocol#242), so no other
    /// signed payload uses it and its device-key builder refuses it. It's spelt here until bam.protocol records a
    /// bam.encryption that has the constant.
    /// </summary>
    public const string Tag = "BAM-ACCESS-1";

    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

    /// <summary>Encodes a statement as the payload its signer signs.</summary>
    /// <param name="statement">The statement.</param>
    /// <returns>The payload, or why the statement can't be encoded.</returns>
    public static AccessCodecResult<byte[]> Encode(AccessStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        AccessCodecResult<List<string>> fields = Fields(statement);
        if (!fields.Succeeded)
        {
            return AccessCodecResult<byte[]>.Failure(fields.Error!);
        }
        return AccessCodecResult<byte[]>.Success(StrictUtf8.GetBytes(Tag + "\n" + string.Join("\n", fields.Value!)));
    }

    /// <summary>Parses a payload, refusing anything that isn't a statement in its one encoding.</summary>
    /// <param name="payload">The payload.</param>
    /// <returns>The statement, or why the payload isn't one.</returns>
    public static AccessCodecResult<AccessStatement> Decode(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        string text;
        try
        {
            text = StrictUtf8.GetString(payload);
        }
        catch (DecoderFallbackException)
        {
            return AccessCodecResult<AccessStatement>.Failure("The payload isn't UTF-8.");
        }
        string[] lines = text.Split('\n');
        if (lines.Length < 2 || lines[0] != Tag)
        {
            return AccessCodecResult<AccessStatement>.Failure($"The payload doesn't start with {Tag}.");
        }
        Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0 || !values.TryAdd(line.Substring(0, colon), line.Substring(colon + 1)))
            {
                return AccessCodecResult<AccessStatement>.Failure("Each field is key:value, and no key comes twice.");
            }
        }
        AccessCodecResult<AccessStatement> parsed = Parse(values);
        if (!parsed.Succeeded)
        {
            return parsed;
        }
        AccessCodecResult<byte[]> again = Encode(parsed.Value!);
        if (!again.Succeeded || !again.Value!.AsSpan().SequenceEqual(payload))
        {
            return AccessCodecResult<AccessStatement>.Failure("The payload isn't in its one encoding: a field is out of order, extra, missing or spelt another way.");
        }
        return parsed;
    }

    /// <summary>The spelling of an operation.</summary>
    /// <param name="operation">The operation.</param>
    /// <returns>Its spelling in an <c>op</c> field.</returns>
    public static string OperationText(AccessOperation operation) => operation switch
    {
        AccessOperation.Genesis => "genesis",
        AccessOperation.CreateGroup => "create-group",
        AccessOperation.AddMember => "add-member",
        AccessOperation.RemoveMember => "remove-member",
        AccessOperation.Grant => "grant",
        _ => "revoke",
    };

    private static AccessCodecResult<List<string>> Fields(AccessStatement statement)
    {
        AccessChange change = statement.Change;
        if (!AccessDirectoryLevel.IsValid(statement.Directory))
        {
            return Fail("directory is dev, test or prod.");
        }
        if (statement.Seq < 0)
        {
            return Fail("seq is 0 or more.");
        }
        if (statement.Seq == 0 ? statement.Prev.Length != 0 : !AccessText.IsHex64(statement.Prev))
        {
            return Fail("prev is empty at seq 0 and a 64-hex hash after it.");
        }
        if (statement.Time < 0 || !AccessText.IsHex64(statement.Signer))
        {
            return Fail("time is Unix seconds and signer a 64-hex key fingerprint.");
        }
        List<string> fields = new List<string>
        {
            "directory:" + statement.Directory,
            "seq:" + AccessText.Decimal(statement.Seq),
            "prev:" + statement.Prev,
            "op:" + OperationText(change.Operation),
        };
        switch (change.Operation)
        {
            case AccessOperation.Genesis:
                if (change.Member is null || change.Member.Kind != MemberKind.Actor)
                {
                    return Fail("genesis names a key-bound actor (actor:<handle>@<fingerprint>) as the owner.");
                }
                fields.Add("member:" + change.Member);
                break;
            case AccessOperation.CreateGroup:
                if (!GroupRecord.IsValidName(change.Group) || !GroupRecord.IsValidName(change.ManagedBy))
                {
                    return Fail("create-group names a valid group and managing group.");
                }
                if (!IsDescription(change.Description))
                {
                    return Fail($"A description is at most {GroupRecord.MaximumDescriptionLength} characters, with no control characters or line breaks.");
                }
                fields.Add("group:" + change.Group);
                fields.Add("managedby:" + change.ManagedBy);
                fields.Add("description:" + change.Description);
                break;
            case AccessOperation.AddMember:
            case AccessOperation.RemoveMember:
                if (!GroupRecord.IsValidName(change.Group) || change.Member is null)
                {
                    return Fail("add-member and remove-member name a valid group and a member.");
                }
                fields.Add("group:" + change.Group);
                fields.Add("member:" + change.Member);
                break;
            case AccessOperation.Grant:
                if (!GroupRecord.IsValidName(change.Group) || change.Resource is null || change.Level is not (BamAccess.Read or BamAccess.Execute or BamAccess.Write))
                {
                    return Fail("grant names a valid group, a resource, and read, execute or write.");
                }
                fields.Add("group:" + change.Group);
                fields.Add("resource:" + change.Resource);
                fields.Add("level:" + AccessLevelText.Of(change.Level));
                break;
            default:
                if (!GroupRecord.IsValidName(change.Group) || change.Resource is null)
                {
                    return Fail("revoke names a valid group and a resource.");
                }
                fields.Add("group:" + change.Group);
                fields.Add("resource:" + change.Resource);
                break;
        }
        fields.Add("time:" + AccessText.Decimal(statement.Time));
        fields.Add("signer:" + statement.Signer);
        return AccessCodecResult<List<string>>.Success(fields);
    }

    private static AccessCodecResult<AccessStatement> Parse(Dictionary<string, string> values)
    {
        if (!values.TryGetValue("directory", out string? directory) || !values.TryGetValue("seq", out string? seqText) || !AccessText.TryDecimal(seqText, out long seq)
            || !values.TryGetValue("prev", out string? prev) || !values.TryGetValue("op", out string? op)
            || !values.TryGetValue("time", out string? timeText) || !AccessText.TryDecimal(timeText, out long time) || !values.TryGetValue("signer", out string? signer))
        {
            return AccessCodecResult<AccessStatement>.Failure("A statement has directory, seq, prev, op, time and signer.");
        }
        AccessChange? change = op switch
        {
            "genesis" => Member(values) is MemberRef owner ? AccessChange.Genesis(owner) : null,
            "create-group" => values.TryGetValue("group", out string? g) && values.TryGetValue("managedby", out string? m) && values.TryGetValue("description", out string? d) ? AccessChange.CreateGroup(g, m, d) : null,
            "add-member" => values.TryGetValue("group", out string? g) && Member(values) is MemberRef added ? AccessChange.AddMember(g, added) : null,
            "remove-member" => values.TryGetValue("group", out string? g) && Member(values) is MemberRef removed ? AccessChange.RemoveMember(g, removed) : null,
            "grant" => values.TryGetValue("group", out string? g) && Resource(values) is ResourceName r && values.TryGetValue("level", out string? l) && AccessLevelText.TryParse(l, out BamAccess level) ? AccessChange.Grant(g, r, level) : null,
            "revoke" => values.TryGetValue("group", out string? g) && Resource(values) is ResourceName r ? AccessChange.Revoke(g, r) : null,
            _ => null,
        };
        if (change is null)
        {
            return AccessCodecResult<AccessStatement>.Failure($"'{op}' isn't an operation, or its fields are missing or invalid.");
        }
        return AccessCodecResult<AccessStatement>.Success(new AccessStatement(directory, seq, prev, change, time, signer));
    }

    private static MemberRef? Member(Dictionary<string, string> values) => values.TryGetValue("member", out string? text) && MemberRef.TryParse(text, out MemberRef? member) ? member : null;

    private static ResourceName? Resource(Dictionary<string, string> values) => values.TryGetValue("resource", out string? text) && ResourceName.TryParse(text, out ResourceName? resource) ? resource : null;

    // Free text a person reads before signing: no control characters (Cc), no line or paragraph separators, no lone surrogates.
    private static bool IsDescription(string? text)
    {
        if (text is null)
        {
            return false;
        }
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (!Rune.TryGetRuneAt(text, i, out Rune rune))
            {
                return false;
            }
            UnicodeCategory category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                return false;
            }
            i += rune.Utf16SequenceLength - 1;
            count++;
        }
        return count <= GroupRecord.MaximumDescriptionLength;
    }

    private static AccessCodecResult<List<string>> Fail(string error) => AccessCodecResult<List<string>>.Failure(error);
}
