using Bam.Data.Repositories;

namespace Bam.Protocol.Data.Links;

/// <summary>
/// A person's membership of a group (bam.protocol#291). <c>PersonData.GroupDatas</c> holds memberships in memory, but
/// the object store keeps only scalar properties, so the profile store records each membership as a row. It sits
/// outside the DAO-generated namespaces, so no schema regeneration is needed.
/// </summary>
public class GroupMembershipData : RepoData
{
    /// <summary>
    /// Gets or sets the member's person handle.
    /// </summary>
    public string PersonHandle { get; set; } = null!;

    /// <summary>
    /// Gets or sets the group's name.
    /// </summary>
    public string GroupName { get; set; } = null!;
}
