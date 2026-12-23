using Bam.Data.Repositories;

namespace Bam.Protocol.Data.Links;

/// <summary>
/// Links an agent to the person it was registered for (bam.protocol#291). <c>AgentData.ActorData</c> holds the same
/// link in memory, but the object store keeps only scalar properties, so the profile store writes this row too and
/// reads it back. It keys on the agent row's <c>Uuid</c>, not its handle: agent handles aren't unique, so a handle link
/// could attach one person's agent to another (bam.protocol#293 review). It sits outside the DAO-generated namespaces,
/// so no schema regeneration is needed.
/// </summary>
public class AgentPersonData : RepoData
{
    /// <summary>
    /// Gets or sets the <c>Uuid</c> of the agent row.
    /// </summary>
    public string AgentUuid { get; set; } = null!;

    /// <summary>
    /// Gets or sets the person's handle.
    /// </summary>
    public string PersonHandle { get; set; } = null!;
}
