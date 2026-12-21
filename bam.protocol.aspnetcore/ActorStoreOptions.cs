namespace Bam.Protocol.AspNetCore;

/// <summary>
/// Where and how <see cref="PersistentActorStoresRegistration.AddPersistentActorStores"/> keeps an actor-auth host's
/// durable state: enrolled key sets, profiles, pending challenges, confirmations, the issuer's private keys and the
/// server signing key.
/// </summary>
public sealed record ActorStoreOptions
{
    /// <summary>The default subdirectory of <see cref="DataRoot"/> holding named keys (store key, HMAC keys, server key), used when <see cref="KeysPath"/> is unset.</summary>
    public const string KeysDirectory = "keys";

    /// <summary>The default subdirectory of <see cref="DataRoot"/> holding the encrypted profile and key-set store, used when <see cref="ProfilePath"/> is unset.</summary>
    public const string ProfileDirectory = "profile";

    /// <summary>The subdirectory of the keys directory (<see cref="ResolveKeysPath"/>) holding the issuer's opaque private-key store.</summary>
    public const string PrivateDirectory = "private";

    /// <summary>
    /// Gets the directory the stores persist under by default, and the base for a relative <see cref="KeysPath"/> or
    /// <see cref="ProfilePath"/>. Required. Keep it on a volume that survives restarts.
    /// </summary>
    /// <remarks>
    /// Back up and restore <see cref="ResolveKeysPath"/> and <see cref="ResolveProfilePath"/> as one unit, wherever they
    /// are: the profile store is encrypted with a key kept in the keys directory, so either one restored without the
    /// other is unreadable. With the defaults both sit under this directory; with a <see cref="KeysPath"/> outside it,
    /// a backup of this directory alone misses the keys.
    /// </remarks>
    public required string DataRoot { get; init; }

    /// <summary>
    /// Gets where the named keys live, or null for <c>&lt;DataRoot&gt;/keys</c>. Set it only to keep an existing layout
    /// readable (bamgateway keeps its keys at <c>Security:Actor:KeyStoragePath</c>); the issuer's private store is always
    /// its <see cref="PrivateDirectory"/>.
    /// </summary>
    /// <remarks>
    /// <b>A relative value is resolved against <see cref="DataRoot"/>, not the working directory.</b> A host whose
    /// setting is relative to the working directory must pass <c>Path.GetFullPath(setting)</c>. Pointing at the wrong
    /// directory fails silently: an empty keys directory gets a new store key, existing entries become
    /// unreadable, and new writes into a correct profile directory are encrypted with the new key, leaving the store mixed.
    /// </remarks>
    public string? KeysPath { get; init; }

    /// <summary>
    /// Gets where the encrypted profile and key-set store lives, or null for <c>&lt;DataRoot&gt;/profile</c>. Set it only
    /// to keep an existing layout readable (bamgateway's is <c>profiles</c>, plural).
    /// </summary>
    /// <remarks>
    /// <b>A relative value is resolved against <see cref="DataRoot"/>, not the working directory.</b> A host whose
    /// setting is relative to the working directory must pass <c>Path.GetFullPath(setting)</c>; an empty directory
    /// reached by mistake reads as a store with no enrolled actors.
    /// </remarks>
    public string? ProfilePath { get; init; }

    /// <summary>The full path of the named keys: <see cref="KeysPath"/>, or <c>&lt;DataRoot&gt;/keys</c>.</summary>
    /// <returns>The full path.</returns>
    public string ResolveKeysPath() => Resolve(KeysPath, KeysDirectory);

    /// <summary>The full path of the profile store: <see cref="ProfilePath"/>, or <c>&lt;DataRoot&gt;/profile</c>.</summary>
    /// <returns>The full path.</returns>
    public string ResolveProfilePath() => Resolve(ProfilePath, ProfileDirectory);

    private string Resolve(string? configured, string defaultDirectory)
    {
        string dataRoot = Path.GetFullPath(DataRoot);
        if (string.IsNullOrWhiteSpace(configured))
        {
            return Path.Combine(dataRoot, defaultDirectory);
        }

        return Path.GetFullPath(Path.IsPathRooted(configured) ? configured : Path.Combine(dataRoot, configured));
    }

    /// <summary>
    /// Gets the host's own actor handle, which issues enrollment certificates. Required. The issuer's key set registers
    /// under it, so it must match <see cref="Bam.Protocol.Data.KeySetHandles.Pattern"/> (an ASCII letter or digit, then
    /// up to 63 ASCII letters, digits, dots, underscores or hyphens, e.g. <c>api.lumberjack.live</c>);
    /// <see cref="PersistentActorStoresRegistration.AddPersistentActorStores"/> refuses any other value.
    /// </summary>
    public required string ServerName { get; init; }

    /// <summary>
    /// Gets the least time between two key rotations of one handle, or null for no limit. A limit keeps a handle from
    /// rotating into a fresh nonce quota as often as it likes.
    /// </summary>
    public TimeSpan? RotationInterval { get; init; }

    /// <summary>
    /// Gets the break-glass admin RSA public key PEM that authorizes key-set revocation, or null to leave revocation
    /// unavailable (fail-closed).
    /// </summary>
    public string? AdminPublicKeyPem { get; init; }

    /// <summary>
    /// Gets a value indicating whether to admit exactly the actors that confirmed possession of their keys, pinned to
    /// the ECC key they held when they confirmed (<see cref="ConfirmedActorAdmission"/>). Off by default, which leaves
    /// admission to <see cref="ConfiguredActorAdmission"/>, or to an <see cref="IActorAdmission"/> the host registered first.
    /// </summary>
    /// <remarks>
    /// This is <b>open enrollment gated on proof of possession</b>: <c>/actor/register</c> and <c>/actor/confirm</c> are
    /// anonymous, so anyone can register a key set of their own and confirm it. It replaces
    /// <see cref="ConfiguredActorAdmission"/>, so <see cref="ActorAuthenticationOptions.OpenEnrollment"/> has no effect
    /// while it is on, and <see cref="AddPersistentActorStores"/> throws when
    /// <see cref="ActorAuthenticationOptions.AdmittedHandles"/> lists any handle, rather than silently dropping the
    /// allowlist. An <see cref="IActorAdmission"/> the host registered first still wins.
    /// </remarks>
    public bool AdmitConfirmedActors { get; init; }
}
