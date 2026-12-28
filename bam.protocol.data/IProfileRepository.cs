using Bam.Protocol.Data.Common;
using Bam.Protocol.Data.Profile;

namespace Bam.Protocol.Data;

public interface IProfileRepository
{
    ProfileData SaveProfile(ProfileData profileData);
    ProfileData FindProfileByHandle(string handle);
    ProfileData FindProfileByPersonHandle(string personHandle);

    /// <summary>
    /// Saves a person. The repository owns <see cref="PersonData.AccountId"/> (bam.protocol#355): a person saved for the
    /// first time gets a new account id, one no live or deleted person has had; a person already stored keeps the id
    /// stored for them, whatever <paramref name="personData"/> carries. A stored person with no id yet gets one here.
    /// <para>
    /// A stored person is recognized by handle, so a rename isn't supported: saving a person under a changed handle
    /// stores a second person with a new id and leaves the first. The save writes every field: a field the caller leaves
    /// null, such as <see cref="PersonData.Email"/>, clears the stored value. When a handle has more than one stored row,
    /// the one <see cref="FindPersonByHandle"/> chooses is the one written over.
    /// </para>
    /// </summary>
    /// <param name="personData">The person to save.</param>
    /// <returns>The saved person, carrying its account id.</returns>
    PersonData SavePerson(PersonData personData);

    /// <summary>
    /// Stores a new person, giving them a new account id, and never writes over a stored one: registration's save
    /// (bam.protocol#355). The lookup for the handle and the write are made together, under the lock that guards account
    /// ids, and the lookup is strict, so a stored row for the handle that can't be read refuses the create instead of
    /// counting as a free handle. <see cref="SavePerson"/> stays the path for updating a stored person.
    /// </summary>
    /// <param name="personData">The person to store. Its handle is required.</param>
    /// <returns>The stored person, carrying its new account id.</returns>
    /// <exception cref="ArgumentException">The handle is null, empty or whitespace.</exception>
    /// <exception cref="PersonHandleTakenException">A person with the handle is already stored.</exception>
    /// <remarks>
    /// When a stored person row can't be read, the encrypted store throws <c>UnreadableObjectDataException</c>, and
    /// <c>ObjectDataWriteException</c> when the write fails; nothing is stored in either case.
    /// </remarks>
    PersonData CreatePerson(PersonData personData);

    /// <summary>
    /// Finds the person with a handle. One row per handle is expected, but a store can hold more (a row written before
    /// saves overwrote, or two processes signing up one handle). The choice among them never depends on the order the
    /// store lists rows in: a row that has an account id first, then the earliest <c>Created</c>, then the lowest
    /// <c>Uuid</c> by ordinal comparison. <see cref="SavePerson"/> and <see cref="EnsureAccountId"/> choose the same row.
    /// </summary>
    /// <param name="handle">The person's handle.</param>
    /// <returns>The chosen person, or null when no person has the handle.</returns>
    PersonData FindPersonByHandle(string handle);

    /// <summary>
    /// Returns a person's account id, assigning one first when the person has none, as a person saved before account
    /// ids existed doesn't (bam.protocol#355). The id is assigned once: concurrent calls for one person all return the
    /// same id, and later calls return it unchanged.
    /// </summary>
    /// <param name="handle">The person's handle.</param>
    /// <returns>The person's account id, or null when no person has the handle; an account with no person record has no
    /// account id.</returns>
    /// <exception cref="ArgumentException">The handle is null, empty or whitespace.</exception>
    /// <remarks>
    /// An implementation must fail closed: when the stored person, or the id stored for them, can't be read, or when
    /// storing a new id fails, it throws (the encrypted store throws <c>UnreadableObjectDataException</c> or
    /// <c>ObjectDataWriteException</c>) rather than return null or an id that isn't stored. <see cref="SavePerson"/>
    /// refuses an unreadable stored person the same way.
    /// </remarks>
    string? EnsureAccountId(string handle);

    DeviceData SaveDevice(DeviceData deviceData);
    DeviceData FindDeviceByHandle(string handle);

    /// <summary>
    /// Saves an organization. A handle a deleted organization held is refused, in any case (bam.protocol#345); check
    /// first with <see cref="IsRetiredOrganizationHandle"/>.
    /// </summary>
    /// <param name="organizationData">The organization to save.</param>
    /// <returns>The saved organization.</returns>
    /// <exception cref="OrganizationHandleRetiredException">The handle belonged to a deleted organization.</exception>
    OrganizationData SaveOrganization(OrganizationData organizationData);

    /// <summary>
    /// Whether <paramref name="handle"/>, in any case, belonged to a deleted organization in this store, so it can't
    /// be registered again.
    /// </summary>
    /// <param name="handle">The handle to check.</param>
    /// <returns>True when the handle is retired.</returns>
    bool IsRetiredOrganizationHandle(string handle);
    OrganizationData FindOrganizationByHandle(string handle);

    AgentData SaveAgent(AgentData agentData);
    AgentData FindAgentByHandle(string handle);

    /// <summary>
    /// Registers the first key set for a handle.  First registration wins: implementations
    /// MUST reject the save when a key set is already registered for the handle, because the
    /// registered key set is the trust anchor for device-key account confirmation (see
    /// <see cref="IPublicKeySetRegistrar"/>).  Consumers exposing this operation remain
    /// responsible for authenticating the caller.
    /// </summary>
    /// <param name="publicKeySetData">The key set to register.</param>
    /// <returns>The persisted key set.</returns>
    /// <exception cref="PublicKeySetConflictException">A key set is already registered for the handle.</exception>
    /// <exception cref="InvalidPublicKeySetException">The key material is not a parseable public key, or a slot holds a key of the wrong kind (the RSA slot must hold an RSA public key and the ECC slot an EC public key; a private key is refused).</exception>
    PublicKeySetData SavePublicKeySet(PublicKeySetData publicKeySetData);

    /// <summary>
    /// Replaces the registered key set for a handle, gated on proof of possession of the
    /// currently registered key: <paramref name="rotationSignature"/> must be a valid
    /// SHA512WITHRSA signature over <see cref="KeySetRotationPayload.Compose"/> of
    /// <paramref name="newKeySet"/>, made with the private key matching the currently
    /// registered public RSA key.  Implementations MUST update the existing row in place —
    /// rotation never creates a second row for the handle.
    /// </summary>
    /// <param name="newKeySet">The key set to rotate to, carrying the handle being rotated.</param>
    /// <param name="rotationSignature">The raw signature bytes proving possession of the current key.</param>
    /// <returns>The updated key set.</returns>
    /// <exception cref="InvalidKeySetRotationException">No key set is registered for the handle, the proof is invalid, or the proposed key material is not parseable or holds a key of the wrong kind for its slot.</exception>
    PublicKeySetData RotatePublicKeySet(PublicKeySetData newKeySet, byte[] rotationSignature);

    /// <summary>
    /// Revokes the active key set registered under a handle, gated on a break-glass admin proof
    /// (<paramref name="adminProof"/> — a signature over the target-bound
    /// <see cref="RevocationPayload"/> bound to <paramref name="authorizedSuccessorFingerprint"/>,
    /// verified against the configured admin public key).  Implementations MUST tombstone the row in
    /// place (<see cref="PublicKeySetData.RevokedUtc"/>): the handle becomes free to re-register, but
    /// the revoked key material stays blocklisted.  When a successor is bound, only that key may
    /// re-register the freed handle (bam.protocol#21).  See <see cref="IKeySetRevocation"/> and
    /// bam.protocol#11.
    /// </summary>
    /// <param name="keySetHandle">The handle whose active key set is being revoked.</param>
    /// <param name="adminProof">The raw admin signature bytes authorizing the revocation.</param>
    /// <param name="authorizedSuccessorFingerprint">
    /// The canonical fingerprint of the key authorized to re-register the freed handle, or null to
    /// bind no successor (leaving the handle openly re-registrable).
    /// </param>
    /// <returns>The tombstoned key set.</returns>
    /// <exception cref="KeySetRevocationException">No active key set is registered for the handle.</exception>
    /// <exception cref="UnauthorizedRevocationException">The admin proof does not authorize the revocation.</exception>
    PublicKeySetData RevokePublicKeySet(string keySetHandle, byte[] adminProof, string? authorizedSuccessorFingerprint);

    /// <summary>
    /// Finds the authoritative key set registered for a handle.  Implementations MUST resolve
    /// deterministically: when duplicate rows exist (legacy data or direct store tampering),
    /// the earliest-created row wins, so a later-added row can never displace the first
    /// registration.  A revoked key set is not authoritative and MUST NOT be returned.
    /// </summary>
    /// <param name="keySetHandle">The handle to resolve.</param>
    /// <returns>The authoritative key set, or null when none is registered.</returns>
    PublicKeySetData FindPublicKeySetByHandle(string keySetHandle);

    /// <summary>
    /// Finds the authoritative key set carrying the specified PEM-encoded public key material
    /// (matched against both the RSA and ECC key fields).  Implementations MUST resolve
    /// deterministically per <see cref="IPublicKeySetResolver"/>: when duplicate rows carry the
    /// material, the earliest-created row wins, and material spanning more than one handle is
    /// logged as a misattribution risk.  This is the preferred key-to-profile lookup — unlike a
    /// digest-based match it can be served by an indexed store lookup.
    /// </summary>
    /// <param name="publicKeyPem">The PEM-encoded public key material to resolve.</param>
    /// <returns>The authoritative key set carrying the material, or null when none does.</returns>
    PublicKeySetData FindPublicKeySetByPublicKey(string publicKeyPem);

    IEnumerable<PublicKeySetData> GetAllPublicKeySets();

    CertificateData SaveCertificate(CertificateData certificateData);
    CertificateData FindCertificateByHash(string hash);

    AgentCertificateData SaveAgentCertificate(AgentCertificateData agentCertificateData);
    AgentCertificateData FindAgentCertificateByHandle(string agentHandle);

    GroupData SaveGroup(GroupData groupData);
    GroupData FindGroupByName(string name);
    IEnumerable<GroupData> GetGroupsForPerson(string personHandle);

    /// <summary>
    /// Finds the agents registered for a person, as <c>ProfileManager.RegisterAgent</c> links them.
    /// </summary>
    /// <param name="personHandle">The person's handle.</param>
    /// <returns>The person's agents; empty when there are none.</returns>
    /// <exception cref="ArgumentException">The handle is null, empty or whitespace.</exception>
    IEnumerable<AgentData> FindAgentsByPersonHandle(string personHandle);
    void AddPersonToGroup(string personHandle, string groupName);
    void RemovePersonFromGroup(string personHandle, string groupName);

    // Account deletion (bam.useraccounts#41). Each delete finds what is left for the handle and removes it, so a
    // repeat after a failure part-way finishes the job, and a repeat with nothing left returns 0. Each throws
    // ArgumentException for a null, empty or whitespace handle, and InvalidOperationException when the store refuses
    // a delete.

    /// <summary>
    /// Deletes every profile of a person.
    /// </summary>
    /// <param name="personHandle">The person's handle.</param>
    /// <returns>How many profiles were deleted.</returns>
    int DeleteProfiles(string personHandle);

    /// <summary>
    /// Deletes a person and their group memberships, memberships first. Groups, which other people share, stay. Their
    /// agents are separate; see <see cref="DeleteAgentsOfPerson"/>. The person's account id is retired, kept with only a
    /// date, so it is never assigned again (bam.protocol#355). Each of the handle's person rows is read strictly first, so
    /// when a stored id can't be read, a listed row can't be found by a strict read, or retiring an id fails, it throws
    /// before deleting anything that holds the id.
    /// </summary>
    /// <param name="handle">The person's handle.</param>
    /// <returns>How many person rows were deleted.</returns>
    int DeletePerson(string handle);

    /// <summary>
    /// Deletes the devices registered under a device handle. A device row doesn't name its person: the link is the
    /// person's profile, whose <see cref="ProfileData.DeviceHandle"/> holds the latest device registered for them, so a
    /// caller reads the profiles' device handles before deleting the profiles.
    /// </summary>
    /// <param name="handle">The device handle.</param>
    /// <returns>How many devices were deleted.</returns>
    int DeleteDevices(string handle);

    /// <summary>
    /// Deletes the agents registered under an agent handle, and their links to people. Agent handles aren't unique, so
    /// this deletes every agent with the handle; to delete only a person's agents, see <see cref="DeleteAgentsOfPerson"/>.
    /// </summary>
    /// <param name="handle">The agent handle.</param>
    /// <returns>How many agents were deleted.</returns>
    int DeleteAgents(string handle);

    /// <summary>
    /// Deletes the agents registered for a person, and the links to them. An agent registered before bam.protocol#291
    /// has no stored link, so it can't be found from the person.
    /// </summary>
    /// <param name="personHandle">The person's handle.</param>
    /// <returns>How many agents were deleted.</returns>
    int DeleteAgentsOfPerson(string personHandle);

    /// <summary>
    /// Deletes a person's group memberships. The groups stay.
    /// </summary>
    /// <param name="personHandle">The person's handle.</param>
    /// <returns>How many memberships were deleted.</returns>
    int DeleteGroupMemberships(string personHandle);

    /// <summary>
    /// Deletes an organization that holds nothing in this profile store: no one in any of its
    /// <c>tenant/&lt;handle&gt;/</c> groups recorded here, and no mailing address, certificate or additional properties.
    /// Onboarding uses this to undo an organization it created (bamtk#518).
    /// <para>
    /// It sees only this store. Tenant members kept in the signed access directory (bam.protocol#242) or in
    /// configuration are not checked: a caller that uses those must check them itself before calling this. Empty
    /// <c>GroupData</c> rows for the organization's groups are left behind.
    /// </para>
    /// <para>
    /// It refuses when more than one organization has the handle, since the handle can't tell them apart, and when a
    /// group membership in the store can't be read.
    /// </para>
    /// <para>
    /// The handle stays reserved: saving an organization under it again, in any case, is refused.
    /// </para>
    /// </summary>
    /// <param name="handle">The organization's handle.</param>
    /// <returns>How many organization rows were deleted: 0 when none is left.</returns>
    /// <exception cref="InvalidOperationException">The organization still holds something, which the message names,
    /// or more than one organization has the handle; nothing is deleted.</exception>
    int DeleteOrganization(string handle);

    /// <summary>
    /// Deletes the certificates issued to an agent, and each certificate no other agent certificate still refers to.
    /// </summary>
    /// <param name="agentHandle">The agent's handle; for a person, their handle.</param>
    /// <returns>How many agent-certificate and certificate rows were deleted, together.</returns>
    int DeleteAgentCertificates(string agentHandle);

    /// <summary>
    /// Deletes a handle's key set: the active row and every rotation or revocation tombstone. Before a row goes, each
    /// key it holds is recorded as retired (a fingerprint and a date, no handle), and registration and rotation refuse
    /// a retired key under any handle, as they refuse a revoked one. Archived rows for the handle (duplicates the key-set
    /// audit set aside) are retired and purged too, when the store can purge its archive (bam.protocol#314). A key that
    /// another handle's active row still holds isn't retired, so the deletion can't blocklist a living account's key.
    /// </summary>
    /// <param name="keySetHandle">The key set's handle.</param>
    /// <returns>How many key-set rows were deleted, live and archived together.</returns>
    /// <exception cref="System.InvalidOperationException">The store refused a delete, or an archived key-set row couldn't
    /// be read, purged or have its keys retired. The message names the rows and can hold file paths, so keep it out of
    /// responses. Nothing reports the handle deleted; an unreadable archived row needs an operator, since no retry
    /// clears it.</exception>
    int DeletePublicKeySets(string keySetHandle);
}
