namespace Bam.Protocol.Access;

/// <summary>The kinds of change a statement makes (bam.protocol#242).</summary>
public enum AccessOperation
{
    /// <summary>The first statement only: creates <see cref="GroupRecord.Owner"/>, adds its first member and grants it <c>Write</c> on <c>bam://*</c>.</summary>
    Genesis,

    /// <summary>Creates a group, managed by an existing group.</summary>
    CreateGroup,

    /// <summary>Adds a member to a group.</summary>
    AddMember,

    /// <summary>Removes a member from a group.</summary>
    RemoveMember,

    /// <summary>Gives a group a level on a resource, or changes the level it has there.</summary>
    Grant,

    /// <summary>Takes a group's level on a resource away.</summary>
    Revoke,
}

/// <summary>The levels a directory belongs to. A verifier runs at one and refuses a log made for another.</summary>
public static class AccessDirectoryLevel
{
    /// <summary>Development.</summary>
    public const string Dev = "dev";

    /// <summary>Test.</summary>
    public const string Test = "test";

    /// <summary>Production.</summary>
    public const string Prod = "prod";

    /// <summary>Whether a value is one of the levels.</summary>
    /// <param name="level">The candidate.</param>
    /// <returns>Whether it's <see cref="Dev"/>, <see cref="Test"/> or <see cref="Prod"/>.</returns>
    public static bool IsValid(string? level) => level is Dev or Test or Prod;
}

/// <summary>
/// One change to the directory, before it's placed in a log. Build one with the factory methods; each sets exactly the
/// fields its operation uses.
/// </summary>
public sealed record AccessChange
{
    private AccessChange(AccessOperation operation, string? group = null, string? managedBy = null, string? description = null, MemberRef? member = null, ResourceName? resource = null, BamAccess level = BamAccess.Denied)
    {
        Operation = operation;
        Group = group;
        ManagedBy = managedBy;
        Description = description;
        Member = member;
        Resource = resource;
        Level = level;
    }

    /// <summary>The operation.</summary>
    public AccessOperation Operation { get; }

    /// <summary>The group changed; null for <see cref="AccessOperation.Genesis"/>, which always changes <see cref="GroupRecord.Owner"/>.</summary>
    public string? Group { get; }

    /// <summary>The managing group of a group being created.</summary>
    public string? ManagedBy { get; }

    /// <summary>The description of a group being created.</summary>
    public string? Description { get; }

    /// <summary>The member added or removed, or the owner's first member at genesis.</summary>
    public MemberRef? Member { get; }

    /// <summary>The resource granted or revoked.</summary>
    public ResourceName? Resource { get; }

    /// <summary>The level granted.</summary>
    public BamAccess Level { get; }

    /// <summary>The genesis change: <paramref name="owner"/>, a key-bound actor, becomes the owner group's first member.</summary>
    /// <param name="owner">The owner's actor; its key signs genesis.</param>
    /// <returns>The change.</returns>
    public static AccessChange Genesis(MemberRef owner) => new AccessChange(AccessOperation.Genesis, member: owner ?? throw new ArgumentNullException(nameof(owner)));

    /// <summary>Creates a group.</summary>
    /// <param name="group">The new group's name.</param>
    /// <param name="managedBy">The existing group whose members manage it.</param>
    /// <param name="description">What it's for.</param>
    /// <returns>The change.</returns>
    public static AccessChange CreateGroup(string group, string managedBy, string description) => new AccessChange(AccessOperation.CreateGroup, group: group, managedBy: managedBy, description: description ?? string.Empty);

    /// <summary>Adds a member to a group.</summary>
    /// <param name="group">The group.</param>
    /// <param name="member">The member.</param>
    /// <returns>The change.</returns>
    public static AccessChange AddMember(string group, MemberRef member) => new AccessChange(AccessOperation.AddMember, group: group, member: member);

    /// <summary>Removes a member from a group.</summary>
    /// <param name="group">The group.</param>
    /// <param name="member">The member.</param>
    /// <returns>The change.</returns>
    public static AccessChange RemoveMember(string group, MemberRef member) => new AccessChange(AccessOperation.RemoveMember, group: group, member: member);

    /// <summary>Grants a group a level on a resource.</summary>
    /// <param name="group">The group.</param>
    /// <param name="resource">The resource.</param>
    /// <param name="level">The level: read, execute or write.</param>
    /// <returns>The change.</returns>
    public static AccessChange Grant(string group, ResourceName resource, BamAccess level) => new AccessChange(AccessOperation.Grant, group: group, resource: resource, level: level);

    /// <summary>Revokes a group's level on a resource.</summary>
    /// <param name="group">The group.</param>
    /// <param name="resource">The resource.</param>
    /// <returns>The change.</returns>
    public static AccessChange Revoke(string group, ResourceName resource) => new AccessChange(AccessOperation.Revoke, group: group, resource: resource);
}

/// <summary>A change placed in a log: which directory, where in it, when, and by which key.</summary>
/// <param name="Directory">The level the log belongs to (<see cref="AccessDirectoryLevel"/>).</param>
/// <param name="Seq">The statement's position: 0 for genesis, then one more each time.</param>
/// <param name="Prev">The hash of the previous envelope; empty at seq 0.</param>
/// <param name="Change">The change.</param>
/// <param name="Time">When it was signed, in Unix seconds; never earlier than the statement before.</param>
/// <param name="Signer">The fingerprint of the key that signs it.</param>
public sealed record AccessStatement(string Directory, long Seq, string Prev, AccessChange Change, long Time, string Signer);
