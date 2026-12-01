using Bam.Data.Repositories;

namespace Bam.Protocol.AspNetCore;

/// <summary>
/// The record that a handle confirmed possession of its keys: the ECC key it held at that moment and when.
/// </summary>
public class ConfirmedActorData : RepoData
{
    /// <summary>Gets or sets the confirmed handle.</summary>
    public string Handle { get; set; } = string.Empty;

    /// <summary>Gets or sets the canonical fingerprint of the handle's ECC key when it confirmed.</summary>
    public string EccKeyFingerprint { get; set; } = string.Empty;

    /// <summary>Gets or sets when the confirmation succeeded.</summary>
    public DateTime ConfirmedUtc { get; set; }
}
