namespace Bam.Protocol.Access;

/// <summary>
/// A protected resource (bam.protocol#242, design Q2): <c>bam://*</c> for everything, or
/// <c>bam://&lt;product&gt;</c> followed by path segments, such as <c>bam://bambot/admin/agents</c> or
/// <c>bam://bambot/service/AgentService/Pause</c>. A grant on a resource covers everything under it.
/// <para>
/// Each name has one spelling: a lowercase product of <c>a-z</c>, <c>0-9</c>, <c>.</c> and <c>-</c>, then up to 8
/// segments, each a letter or digit followed by up to 127 of <c>A-Z</c>, <c>a-z</c>, <c>0-9</c>, <c>.</c>, <c>_</c>
/// and <c>-</c>. No empty segment, no trailing slash, no query, fragment or percent-encoding, so two names are the same
/// resource exactly when their text is equal, and a segment can't be <c>.</c> or <c>..</c>.
/// </para>
/// </summary>
public sealed record ResourceName
{
    /// <summary>The scheme and separator every name starts with.</summary>
    public const string Prefix = "bam://";

    /// <summary>The most path segments after the product.</summary>
    public const int MaximumSegments = 8;

    private ResourceName(string value)
    {
        Value = value;
    }

    /// <summary>Everything: <c>bam://*</c>.</summary>
    public static ResourceName All { get; } = new ResourceName(Prefix + "*");

    /// <summary>The name's text.</summary>
    public string Value { get; }

    /// <summary>Whether this is <see cref="All"/>.</summary>
    public bool IsAll => Value == All.Value;

    /// <summary>The resource one level up: the name without its last segment, a product's parent is <see cref="All"/>, and <see cref="All"/> has none.</summary>
    public ResourceName? Parent
    {
        get
        {
            if (IsAll)
            {
                return null;
            }
            int slash = Value.LastIndexOf('/');
            return slash < Prefix.Length ? All : new ResourceName(Value.Substring(0, slash));
        }
    }

    /// <summary>Parses a name, throwing when it isn't one.</summary>
    /// <param name="text">The name's text.</param>
    /// <returns>The name.</returns>
    /// <exception cref="ArgumentException">The text isn't a resource name in its one spelling.</exception>
    public static ResourceName Parse(string text) => TryParse(text, out ResourceName? name) ? name! : throw new ArgumentException($"'{text}' isn't a resource: bam://* or bam://<product>/<segment>...", nameof(text));

    /// <summary>Parses a name in its one spelling.</summary>
    /// <param name="text">The name's text.</param>
    /// <param name="name">The name, when the text is one.</param>
    /// <returns>Whether the text is a name.</returns>
    public static bool TryParse(string? text, out ResourceName? name)
    {
        name = null;
        if (text is null || text.Length > 1024 || !text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }
        if (text == All.Value)
        {
            name = All;
            return true;
        }
        string[] parts = text.Substring(Prefix.Length).Split('/');
        if (parts.Length - 1 > MaximumSegments || !IsProduct(parts[0]) || !parts.Skip(1).All(IsSegment))
        {
            return false;
        }
        name = new ResourceName(text);
        return true;
    }

    /// <summary>Whether this resource is <paramref name="other"/> or anywhere under it.</summary>
    /// <param name="other">The possible ancestor.</param>
    /// <returns>Whether a grant on <paramref name="other"/> covers this resource.</returns>
    public bool IsUnder(ResourceName other)
    {
        ArgumentNullException.ThrowIfNull(other);
        for (ResourceName? at = this; at is not null; at = at.Parent)
        {
            if (at.Value == other.Value)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>This resource, then each ancestor up to <see cref="All"/>.</summary>
    /// <returns>The resource and its ancestors, nearest first.</returns>
    public IEnumerable<ResourceName> SelfAndAncestors()
    {
        for (ResourceName? at = this; at is not null; at = at.Parent)
        {
            yield return at;
        }
    }

    /// <inheritdoc />
    public override string ToString() => Value;

    private static bool IsProduct(string text)
    {
        if (text.Length < 1 || text.Length > 63 || !(text[0] is >= 'a' and <= 'z' or >= '0' and <= '9'))
        {
            return false;
        }
        return text.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-');
    }

    private static bool IsSegment(string text)
    {
        if (text.Length < 1 || text.Length > 128 || !char.IsAsciiLetterOrDigit(text[0]))
        {
            return false;
        }
        return text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
    }
}
