using Bam.Data.Repositories;

namespace Bam.Protocol.Data.Keys;

/// <summary>
/// A public key that may never be registered again, kept after the key set that held it was deleted with its account
/// (bam.useraccounts#41). It holds only the key's identity and when it was retired, never the handle, so it keeps the
/// blocklist role of a revocation tombstone without naming anyone. The identity is the key's canonical fingerprint,
/// the SHA-256 of its DER <c>SubjectPublicKeyInfo</c> (see <c>PublicKeyFingerprint.Of</c>).
/// </summary>
public class RetiredKeyData : RepoData
{
    /// <summary>
    /// Gets or sets the retired key's identity: its canonical fingerprint.
    /// </summary>
    public string Fingerprint { get; set; } = null!;

    /// <summary>
    /// Gets or sets when the key was retired, in UTC.
    /// </summary>
    public DateTime RetiredUtc { get; set; }
}
