using Bam.Data.Repositories;

namespace Bam.Protocol.Data.Retired;

/// <summary>
/// An organization handle that may not be registered again, kept when the organization is deleted. Groups, grants and
/// links elsewhere may still name the handle, so whoever took it next would inherit them; until the tenancy design
/// settles whether handles can ever be reused, a deleted handle stays reserved. The handle is stored lower-cased, so
/// registration refuses every case variant.
/// </summary>
public class RetiredOrganizationHandleData : RepoData
{
    /// <summary>Gets or sets the retired handle, lower-cased with the invariant culture.</summary>
    public string Handle { get; set; } = null!;

    /// <summary>Gets or sets when the handle was retired, in UTC.</summary>
    public DateTime RetiredUtc { get; set; }
}
