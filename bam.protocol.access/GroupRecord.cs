namespace Bam.Protocol.Access;

/// <summary>
/// A group (bam.protocol#242, design Q1): a named set of members, managed by the members of another group (or, for
/// <see cref="Owner"/> only, by itself).
/// </summary>
/// <param name="Name">The group's name: up to 4 segments joined by <c>/</c>, each a handle (see <see cref="IsValidName"/>).</param>
/// <param name="Description">What the group is for, for people; may be empty.</param>
/// <param name="ManagedBy">The group whose members may change this one.</param>
public sealed record GroupRecord(string Name, string Description, string ManagedBy)
{
    /// <summary>The built-in group that holds <c>Write</c> on <c>bam://*</c>; it manages itself and can never be left without a key-bound actor.</summary>
    public const string Owner = "owner";

    /// <summary>The most segments a group name has.</summary>
    public const int MaximumNameSegments = 4;

    /// <summary>The most characters a description has.</summary>
    public const int MaximumDescriptionLength = 200;

    /// <summary>Whether a group name is valid: 1 to 4 segments joined by <c>/</c>, each a lowercase letter or digit followed by up to 63 of <c>a-z</c>, <c>0-9</c>, <c>.</c>, <c>_</c> and <c>-</c>.</summary>
    /// <param name="name">The candidate name.</param>
    /// <returns>Whether it's a valid group name.</returns>
    public static bool IsValidName(string? name) => name is not null && AccessText.IsSegmented(name, MaximumNameSegments);
}

/// <summary>A group's access level on a resource and everything under it (bam.protocol#242, design Q2).</summary>
/// <param name="Group">The group's name.</param>
/// <param name="Resource">The resource.</param>
/// <param name="Level">The level: <see cref="BamAccess.Read"/>, <see cref="BamAccess.Execute"/> or <see cref="BamAccess.Write"/>, never <see cref="BamAccess.Denied"/> (there are no deny entries, design Q11).</param>
public sealed record Grant(string Group, ResourceName Resource, BamAccess Level);

/// <summary>The spelling of an access level in a statement.</summary>
public static class AccessLevelText
{
    /// <summary>A level's one spelling: <c>read</c>, <c>execute</c> or <c>write</c>.</summary>
    /// <param name="level">A grantable level.</param>
    /// <returns>Its spelling.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is <see cref="BamAccess.Denied"/> or unknown.</exception>
    public static string Of(BamAccess level) => level switch
    {
        BamAccess.Read => "read",
        BamAccess.Execute => "execute",
        BamAccess.Write => "write",
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Only read, execute and write can be granted."),
    };

    /// <summary>Reads a level in its one spelling.</summary>
    /// <param name="text">The spelling.</param>
    /// <param name="level">The level, when the text is one.</param>
    /// <returns>Whether the text is a grantable level.</returns>
    public static bool TryParse(string text, out BamAccess level)
    {
        switch (text)
        {
            case "read":
                level = BamAccess.Read;
                return true;
            case "execute":
                level = BamAccess.Execute;
                return true;
            case "write":
                level = BamAccess.Write;
                return true;
            default:
                level = BamAccess.Denied;
                return false;
        }
    }
}
