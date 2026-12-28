using Bam.Data.Repositories;
using Bam.Protocol.Data.Common;

namespace Bam.Protocol.Data.Profile;

public class PersonData : ActorData, IPerson
{
    public virtual List<OrganizationData> Organizations { get; set; } = null!;

    public virtual List<GroupData> GroupDatas { get; set; } = null!;

    public string Phone { get; set; } = null!;
    public string Email { get; set; } = null!;
    public string FirstName { get; set; } = null!;
    public string LastName { get; set; } = null!;
    public string MiddleName { get; set; } = null!;

    /// <summary>
    /// Gets or sets the person's account id: opaque, assigned once by the profile repository, never changed and never
    /// given to another account (bam.protocol#355). See <see cref="AccountIds"/> for its form. Null for a person saved
    /// before account ids existed, until <see cref="IProfileRepository.EnsureAccountId"/> assigns one.
    /// <para>
    /// The repository owns this value: <see cref="IProfileRepository.SavePerson"/> replaces whatever the caller set.
    /// No page or answer may carry it unless a design names that answer and who may receive it.
    /// </para>
    /// </summary>
    public string? AccountId { get; set; }
}