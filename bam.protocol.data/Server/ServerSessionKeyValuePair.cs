using Bam.Data.Repositories;

namespace Bam.Protocol.Data.Server;

/// <summary>
/// A named value in a server session. It is identified by its session and its name together, so two sessions can each
/// hold a value with the same name (bam.protocol#129).
/// </summary>
public class ServerSessionKeyValuePair : CompositeKeyAuditRepoData
{
    [CompositeKey]
    public virtual ulong ServerSessionId { get; set; }
    public virtual ServerSession? ServerSession { get; set; }

    [CompositeKey]
    public new string Key { get; set; } = null!;

    public string Value { get; set; } = null!;
}