using Bam.Data.Repositories;

namespace Bam.Protocol.Data.Retired;

/// <summary>
/// An account id that may not be assigned again, kept when its person is deleted (bam.protocol#355). Access lists and
/// stored subjects elsewhere may still name the id, so whoever got it next would inherit them. Only the id and a date
/// are kept: not the handle or anything else about the person.
/// </summary>
public class RetiredAccountIdData : RepoData
{
    /// <summary>Gets or sets the retired account id.</summary>
    public string AccountId { get; set; } = null!;

    /// <summary>Gets or sets when the id was retired, in UTC.</summary>
    public DateTime RetiredUtc { get; set; }
}
