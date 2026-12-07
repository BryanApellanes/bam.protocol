using Bam.Data.Repositories;

namespace Bam.Protocol.Data.Client;

/// <summary>
/// A named value in a client session. It is identified by its session and its name together, so two sessions can each
/// hold a value with the same name (bam.protocol#129).
/// </summary>
public class ClientSessionKeyValue : KeyedAuditRepoData
{
    [CompositeKey]
    public virtual ulong ClientSessionDataId { get; set; }
    public virtual ClientSessionData? ClientSessionData { get; set; }

    [CompositeKey]
    public new string Key { get; set; } = null!;

    public string Value { get; set; } = null!;
}