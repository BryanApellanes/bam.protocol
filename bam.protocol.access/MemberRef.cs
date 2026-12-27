namespace Bam.Protocol.Access;

/// <summary>What kind of member a <see cref="MemberRef"/> names.</summary>
public enum MemberKind
{
    /// <summary>A person, by account: <c>account:&lt;id&gt;</c>.</summary>
    Account,

    /// <summary>One key-bound actor, such as an agent, a service or the <c>bam</c> CLI: <c>actor:&lt;handle&gt;@&lt;fingerprint&gt;</c>.</summary>
    Actor,

    /// <summary>A group, so groups nest: <c>group:&lt;name&gt;</c>.</summary>
    Group,
}

/// <summary>
/// A member of a group (bam.protocol#242, design Q1). Each value has exactly one spelling: <see cref="TryParse"/> refuses
/// anything <see cref="ToString"/> wouldn't write, so two refs are equal exactly when their text is.
/// </summary>
public sealed record MemberRef
{
    private MemberRef(MemberKind kind, string value, string? handle, string? fingerprint)
    {
        Kind = kind;
        Value = value;
        Handle = handle;
        Fingerprint = fingerprint;
    }

    /// <summary>The kind of member.</summary>
    public MemberKind Kind { get; }

    /// <summary>The text after the kind's prefix: an account id, <c>handle@fingerprint</c>, or a group name.</summary>
    public string Value { get; }

    /// <summary>An actor's handle; null for other kinds.</summary>
    public string? Handle { get; }

    /// <summary>An actor's key fingerprint (64 lowercase hex); null for other kinds.</summary>
    public string? Fingerprint { get; }

    /// <summary>A person's account. The id is a handle today and becomes the account id when those land; its form doesn't change.</summary>
    /// <param name="id">A handle today, or the account id from the person record once it lands. The directory checks only its form, never what it refers to.</param>
    /// <returns>The ref.</returns>
    /// <exception cref="ArgumentException">The id isn't a valid account id.</exception>
    public static MemberRef Account(string id) => Parse("account:" + id);

    /// <summary>A key-bound actor.</summary>
    /// <param name="handle">The actor's handle.</param>
    /// <param name="fingerprint">The actor key's fingerprint, 64 lowercase hex.</param>
    /// <returns>The ref.</returns>
    /// <exception cref="ArgumentException">The handle or fingerprint isn't valid.</exception>
    public static MemberRef Actor(string handle, string fingerprint) => Parse("actor:" + handle + "@" + fingerprint);

    /// <summary>A group.</summary>
    /// <param name="name">The group's name.</param>
    /// <returns>The ref.</returns>
    /// <exception cref="ArgumentException">The name isn't a valid group name.</exception>
    public static MemberRef Group(string name) => Parse("group:" + name);

    /// <summary>Parses a ref, throwing when it isn't one.</summary>
    /// <param name="text">The ref's text.</param>
    /// <returns>The ref.</returns>
    /// <exception cref="ArgumentException">The text isn't a ref in its one spelling.</exception>
    public static MemberRef Parse(string text) => TryParse(text, out MemberRef? member) ? member! : throw new ArgumentException($"'{text}' isn't a member: account:<id>, actor:<handle>@<fingerprint> or group:<name>.", nameof(text));

    /// <summary>Parses a ref in its one spelling.</summary>
    /// <param name="text">The ref's text.</param>
    /// <param name="member">The ref, when the text is one.</param>
    /// <returns>Whether the text is a ref.</returns>
    public static bool TryParse(string? text, out MemberRef? member)
    {
        member = null;
        if (text is null)
        {
            return false;
        }
        if (text.StartsWith("account:", StringComparison.Ordinal))
        {
            string id = text.Substring("account:".Length);
            if (AccessText.IsHandle(id))
            {
                member = new MemberRef(MemberKind.Account, id, null, null);
            }
        }
        else if (text.StartsWith("actor:", StringComparison.Ordinal))
        {
            string value = text.Substring("actor:".Length);
            int at = value.IndexOf('@');
            if (at > 0 && value.IndexOf('@', at + 1) < 0)
            {
                string handle = value.Substring(0, at);
                string fingerprint = value.Substring(at + 1);
                if (AccessText.IsHandle(handle) && AccessText.IsHex64(fingerprint))
                {
                    member = new MemberRef(MemberKind.Actor, value, handle, fingerprint);
                }
            }
        }
        else if (text.StartsWith("group:", StringComparison.Ordinal))
        {
            string name = text.Substring("group:".Length);
            if (GroupRecord.IsValidName(name))
            {
                member = new MemberRef(MemberKind.Group, name, null, null);
            }
        }
        return member is not null;
    }

    /// <inheritdoc />
    public override string ToString() => Kind switch
    {
        MemberKind.Account => "account:" + Value,
        MemberKind.Actor => "actor:" + Value,
        _ => "group:" + Value,
    };
}
