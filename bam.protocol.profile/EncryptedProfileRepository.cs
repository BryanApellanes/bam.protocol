using Bam.Data.Objects;
using Bam.Encryption;
using Bam.Data.Repositories;
using Bam.Protocol.Data.Retired;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Common;
using Bam.Protocol.Data.Links;
using Bam.Protocol.Data.Profile;

namespace Bam.Protocol.Profile;

public class EncryptedProfileRepository : IProfileRepository
{
    /// <summary>
    /// Initializes a new instance of the <see cref="EncryptedProfileRepository"/> class with the
    /// default key-set policies — a <see cref="PublicKeySetRegistrar"/> verifying rotation proofs
    /// via <see cref="KeySetRotationProofChain.Default"/> (RSA, then ECDSA for ECC-only key sets), a <see cref="KeySetRevocation"/> whose
    /// admin key is unconfigured (revocation fails closed until a break-glass key is supplied),
    /// and a <see cref="PublicKeySetResolver"/> over the same repository as the resolution
    /// authority.
    /// </summary>
    /// <param name="repository">The object-data repository profile data is persisted in.</param>
    public EncryptedProfileRepository(ObjectDataRepository repository)
        : this(repository,
            new PublicKeySetRegistrar(repository, KeySetRotationProofChain.Default()),
            new KeySetRevocation(repository, new RsaRevocationAuthority(new RsaSignatureProvider(), new StaticAdminPublicKeySource(null))),
            new PublicKeySetResolver(repository))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="EncryptedProfileRepository"/> class with the
    /// default resolution authority, a <see cref="PublicKeySetResolver"/> over the same
    /// repository.
    /// </summary>
    /// <param name="repository">The object-data repository profile data is persisted in.</param>
    /// <param name="publicKeySetRegistrar">The registration policy guarding the key-set trust anchor; see <see cref="IPublicKeySetRegistrar"/>.</param>
    /// <param name="keySetRevocation">The break-glass revocation policy; see <see cref="IKeySetRevocation"/>.</param>
    public EncryptedProfileRepository(ObjectDataRepository repository, IPublicKeySetRegistrar publicKeySetRegistrar, IKeySetRevocation keySetRevocation)
        : this(repository, publicKeySetRegistrar, keySetRevocation, new PublicKeySetResolver(repository))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="EncryptedProfileRepository"/> class.
    /// </summary>
    /// <param name="repository">The object-data repository profile data is persisted in.</param>
    /// <param name="publicKeySetRegistrar">The registration policy guarding the key-set trust anchor; see <see cref="IPublicKeySetRegistrar"/>.</param>
    /// <param name="keySetRevocation">The break-glass revocation policy; see <see cref="IKeySetRevocation"/>.</param>
    /// <param name="publicKeySetResolver">The deterministic key-set resolution authority the read path delegates to; see <see cref="IPublicKeySetResolver"/>.</param>
    public EncryptedProfileRepository(ObjectDataRepository repository, IPublicKeySetRegistrar publicKeySetRegistrar, IKeySetRevocation keySetRevocation, IPublicKeySetResolver publicKeySetResolver)
        : this(repository, publicKeySetRegistrar, keySetRevocation, publicKeySetResolver, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="EncryptedProfileRepository"/> class that can purge the store's
    /// archive, so <see cref="DeletePublicKeySets"/> reaches archived key-set rows too (bam.protocol#314).
    /// <see cref="ProfileRepositoryServiceRegistration"/> uses this one.
    /// </summary>
    /// <param name="repository">The object store.</param>
    /// <param name="publicKeySetRegistrar">Registers and rotates key sets.</param>
    /// <param name="keySetRevocation">Revokes key sets.</param>
    /// <param name="publicKeySetResolver">Resolves key sets.</param>
    /// <param name="archivePurger">Purges the same store's archive; null when it can't, and archived rows then stay.</param>
    public EncryptedProfileRepository(ObjectDataRepository repository, IPublicKeySetRegistrar publicKeySetRegistrar, IKeySetRevocation keySetRevocation, IPublicKeySetResolver publicKeySetResolver, IObjectDataArchivePurger? archivePurger)
    {
        this.ArchivePurger = archivePurger;
        this.Repository = repository;
        this.PublicKeySetRegistrar = publicKeySetRegistrar;
        this.KeySetRevocation = keySetRevocation;
        this.PublicKeySetResolver = publicKeySetResolver;
    }

    protected ObjectDataRepository Repository { get; }

    /// <summary>
    /// Gets the registration policy guarding the key-set trust anchor.  The key-set members
    /// of this repository delegate to it so the policy stays in one independently testable
    /// place.
    /// </summary>
    protected IPublicKeySetRegistrar PublicKeySetRegistrar { get; }

    /// <summary>
    /// Gets the break-glass revocation policy.  <see cref="RevokePublicKeySet"/> delegates to it.
    /// </summary>
    protected IKeySetRevocation KeySetRevocation { get; }

    /// <summary>
    /// Gets the deterministic key-set resolution authority the read path delegates to, shared
    /// with the registrar so resolution and registration-time uniqueness can never disagree.
    /// </summary>
    protected IPublicKeySetResolver PublicKeySetResolver { get; }

    /// <summary>
    /// Gets what purges the store's archive, or null when this repository can't.
    /// </summary>
    protected IObjectDataArchivePurger? ArchivePurger { get; }

    public ProfileData SaveProfile(ProfileData profileData)
    {
        return Repository.Create(profileData);
    }

    public ProfileData FindProfileByHandle(string handle)
    {
        return Repository.Query<ProfileData>(p => p.ProfileHandle == handle).FirstOrDefault()!;
    }

    public ProfileData FindProfileByPersonHandle(string personHandle)
    {
        return Repository.Query<ProfileData>(p => p.PersonHandle == personHandle).FirstOrDefault()!;
    }

    // Account ids (bam.protocol#355) are read, assigned and retired under this process-wide lock, so two saves or two
    // first assignments for one person can't give them two ids. Cross-process exclusion is a store-level concern, as
    // for key sets (bam.protocol#12).
    private static readonly object AccountIdSync = new object();

    /// <summary>
    /// Saves a person, keeping the account id stored for them or, for a person stored without one or saved for the
    /// first time, assigning a new one (bam.protocol#355). Whatever <see cref="PersonData.AccountId"/> the caller set is
    /// replaced.
    /// <para>
    /// A stored person is recognized by handle, so a rename isn't supported: a changed handle stores a second person
    /// with a new id. The stored row is written over field by field, so a field the caller leaves null, such as
    /// <see cref="PersonData.Email"/>, clears the stored value. With more than one row for the handle, the row
    /// <see cref="FindPersonByHandle"/> chooses is the one written over.
    /// </para>
    /// <para>
    /// The stored person is looked up with a strict read, so a person row that can't be read in full is refused rather
    /// than taken for no person, or for a person with no id; and a failed write throws rather than return an id that
    /// wasn't stored (bam.data.objects#11, #39).
    /// </para>
    /// </summary>
    /// <exception cref="UnreadableObjectDataException">A stored person row can't be read in full; nothing is written.</exception>
    /// <exception cref="ObjectDataWriteException">The write didn't complete.</exception>
    public PersonData SavePerson(PersonData personData)
    {
        ArgumentNullException.ThrowIfNull(personData);
        lock (AccountIdSync)
        {
            PersonData? stored = string.IsNullOrEmpty(personData.Handle) ? null : FindPersonByHandleStrictly(personData.Handle);
            if (stored == null)
            {
                personData.AccountId = NewUnusedAccountId();
                return Repository.Create(personData);
            }

            // Write over the stored row, not beside it: carry its identity and audit state, as SaveByKey does.
            personData.Uuid = stored.Uuid;
            personData.Cuid = stored.Cuid;
            personData.Id = stored.Id;
            personData.Created = stored.Created;
            personData.CreatedBy = stored.CreatedBy;
            personData.Deleted = stored.Deleted;
            personData.AccountId = string.IsNullOrEmpty(stored.AccountId) ? NewUnusedAccountId() : stored.AccountId;
            return Repository.Update(personData);
        }
    }

    /// <inheritdoc />
    public PersonData CreatePerson(PersonData personData)
    {
        ArgumentNullException.ThrowIfNull(personData);
        ArgumentException.ThrowIfNullOrWhiteSpace(personData.Handle, nameof(personData));
        lock (AccountIdSync)
        {
            // Strict, under the same lock as the write: a row for the handle that can't be read refuses the create rather
            // than counting as free, so registration never writes over a stored person or inherits their id.
            if (FindPersonByHandleStrictly(personData.Handle) != null)
            {
                throw new PersonHandleTakenException(personData.Handle);
            }

            personData.AccountId = NewUnusedAccountId();
            return Repository.Create(personData);
        }
    }

    /// <inheritdoc />
    public string? EnsureAccountId(string handle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);

        // An id once stored doesn't change, and the chosen row prefers one with an id, so an id seen here is the one the
        // locked path would return. Only a person with no id yet takes the lock.
        string? existing = FindPersonByHandle(handle)?.AccountId;
        if (!string.IsNullOrEmpty(existing))
        {
            return existing;
        }

        lock (AccountIdSync)
        {
            // Strict, so a stored id that can't be read is refused, not replaced by a new one (bam.data.objects#39); and
            // Update throws when the write fails, so an id is returned only once it's stored (bam.data.objects#11).
            PersonData? person = FindPersonByHandleStrictly(handle);
            if (person == null)
            {
                return null;
            }
            if (!string.IsNullOrEmpty(person.AccountId))
            {
                return person.AccountId;
            }

            person.AccountId = NewUnusedAccountId();
            Repository.Update(person);
            return person.AccountId;
        }
    }

    /// <summary>
    /// Gets or sets what makes candidate account ids; <see cref="AccountIds.New"/> unless a test replaces it to force a
    /// clash with a live or retired id.
    /// </summary>
    internal Func<string> AccountIdSource { get; set; } = AccountIds.New;

    // A new id that no live person holds and no deleted person held. With 128 random bits a clash is not expected;
    // the check makes "never reused" hold even so.
    private string NewUnusedAccountId()
    {
        HashSet<string> retired = Repository.RetrieveAll<RetiredAccountIdData>().Select(r => r.AccountId).ToHashSet(StringComparer.Ordinal);
        while (true)
        {
            string candidate = AccountIdSource();
            if (!retired.Contains(candidate) && !Repository.Query<PersonData>(p => p.AccountId == candidate).Any())
            {
                return candidate;
            }
        }
    }

    /// <inheritdoc />
    public PersonData FindPersonByHandle(string handle)
    {
        return ChoosePerson(Repository.Query<PersonData>(p => p.Handle == handle))!;
    }

    // The same choice as FindPersonByHandle over a strict scan, which throws when any stored person can't be read in
    // full (bam.data.objects#39) instead of leaving it out or returning its unreadable property as null. A row that
    // can't be read can't be told apart from one with this handle, so one damaged person row refuses every save and
    // every first assignment until it's repaired: it fails closed, never with a second id.
    private PersonData? FindPersonByHandleStrictly(string handle)
    {
        return ChoosePerson(Repository.QueryStrict<PersonData>(p => p.Handle == handle));
    }

    /// <summary>
    /// Chooses one row from a handle's person rows without regard to the order the store lists them in, which comes from
    /// the file system and promises none: a row that has an account id first, so a handle's id never changes once one of
    /// its rows holds it, then the earliest <c>Created</c>, then the lowest <c>Uuid</c> by ordinal comparison.
    /// </summary>
    internal static PersonData? ChoosePerson(IEnumerable<PersonData> rows)
    {
        return rows
            .OrderBy(person => string.IsNullOrEmpty(person.AccountId) ? 1 : 0)
            .ThenBy(person => person.Created ?? DateTime.MaxValue)
            .ThenBy(person => person.Uuid, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    public DeviceData SaveDevice(DeviceData deviceData)
    {
        return Repository.Create(deviceData);
    }

    public DeviceData FindDeviceByHandle(string handle)
    {
        return Repository.Query<DeviceData>(d => d.Handle == handle).FirstOrDefault()!;
    }

    /// <summary>
    /// Saves an organization. A handle retired by <see cref="DeleteOrganization"/> is refused in any case.
    /// </summary>
    /// <exception cref="OrganizationHandleRetiredException">The handle belonged to a deleted organization.</exception>
    public OrganizationData SaveOrganization(OrganizationData organizationData)
    {
        if (!string.IsNullOrEmpty(organizationData.Handle) && IsRetiredOrganizationHandle(organizationData.Handle))
        {
            throw new OrganizationHandleRetiredException(organizationData.Handle);
        }
        return Repository.Create(organizationData);
    }

    /// <inheritdoc />
    public bool IsRetiredOrganizationHandle(string handle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        string key = handle.ToLowerInvariant();
        return Repository.RetrieveAll<RetiredOrganizationHandleData>().Any(r => r.Handle == key);
    }

    public OrganizationData FindOrganizationByHandle(string handle)
    {
        return Repository.Query<OrganizationData>(o => o.Handle == handle).FirstOrDefault()!;
    }

    /// <summary>
    /// Saves an agent. When its <see cref="AgentData.ActorData"/> names a person, the link is also written as an
    /// <see cref="AgentPersonData"/> row keyed on the agent row's <c>Uuid</c>, because the object store doesn't keep
    /// nested objects (bam.protocol#291). Saving the row again for a different person replaces the link; saving it
    /// without a person leaves an existing link alone.
    /// </summary>
    public AgentData SaveAgent(AgentData agentData)
    {
        AgentData saved = Repository.Create(agentData);
        string? personHandle = agentData.ActorData?.Handle;
        if (!string.IsNullOrEmpty(personHandle))
        {
            List<AgentPersonData> links = AgentLinksFor(saved.Uuid);
            if (!links.Any(link => link.PersonHandle == personHandle))
            {
                DeleteAll(links);
                Repository.Create(new AgentPersonData { AgentUuid = saved.Uuid, PersonHandle = personHandle });
            }
        }

        return WithPerson(saved);
    }

    /// <summary>
    /// Finds an agent by handle, with <see cref="AgentData.ActorData"/> restored from its <see cref="AgentPersonData"/>
    /// link when it has one.
    /// </summary>
    public AgentData FindAgentByHandle(string handle)
    {
        AgentData? agent = Repository.Query<AgentData>(a => a.Handle == handle).FirstOrDefault();
        return agent == null ? null! : WithPerson(agent);
    }

    /// <inheritdoc />
    public IEnumerable<AgentData> FindAgentsByPersonHandle(string personHandle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(personHandle);
        HashSet<string> agentUuids = AgentLinksOf(personHandle).Select(link => link.AgentUuid).ToHashSet(StringComparer.Ordinal);
        return Repository.RetrieveAll<AgentData>().Where(agent => agentUuids.Contains(agent.Uuid)).Select(WithPerson).ToList();
    }

    private AgentData WithPerson(AgentData agent)
    {
        if (agent.ActorData == null && AgentLinksFor(agent.Uuid).FirstOrDefault()?.PersonHandle is string personHandle)
        {
            agent.ActorData = new ActorData { Handle = personHandle, Name = FindPersonByHandle(personHandle)?.Name! };
        }

        return agent;
    }

    private List<AgentPersonData> AgentLinksFor(string agentUuid)
    {
        return Repository.RetrieveAll<AgentPersonData>().Where(link => link.AgentUuid == agentUuid).ToList();
    }

    private List<AgentPersonData> AgentLinksOf(string personHandle)
    {
        return Repository.RetrieveAll<AgentPersonData>().Where(link => link.PersonHandle == personHandle).ToList();
    }

    private List<GroupMembershipData> MembershipsOf(string personHandle)
    {
        return Repository.RetrieveAll<GroupMembershipData>().Where(membership => membership.PersonHandle == personHandle).ToList();
    }

    /// <inheritdoc />
    public PublicKeySetData SavePublicKeySet(PublicKeySetData publicKeySetData)
    {
        return PublicKeySetRegistrar.Register(publicKeySetData);
    }

    /// <inheritdoc />
    public PublicKeySetData RotatePublicKeySet(PublicKeySetData newKeySet, byte[] rotationSignature)
    {
        return PublicKeySetRegistrar.Rotate(newKeySet, rotationSignature);
    }

    /// <inheritdoc />
    public PublicKeySetData RevokePublicKeySet(string keySetHandle, byte[] adminProof, string? authorizedSuccessorFingerprint)
    {
        return KeySetRevocation.Revoke(keySetHandle, adminProof, authorizedSuccessorFingerprint);
    }

    /// <inheritdoc />
    public PublicKeySetData FindPublicKeySetByHandle(string keySetHandle)
    {
        return PublicKeySetRegistrar.Resolve(keySetHandle)!;
    }

    /// <inheritdoc />
    public PublicKeySetData FindPublicKeySetByPublicKey(string publicKeyPem)
    {
        return PublicKeySetResolver.ResolveByKeyMaterial(publicKeyPem)!;
    }

    public IEnumerable<PublicKeySetData> GetAllPublicKeySets()
    {
        return Repository.RetrieveAll<PublicKeySetData>();
    }

    public CertificateData SaveCertificate(CertificateData certificateData)
    {
        return Repository.Create(certificateData);
    }

    public CertificateData FindCertificateByHash(string hash)
    {
        return Repository.Query<CertificateData>(c => c.Hash == hash).FirstOrDefault()!;
    }

    public AgentCertificateData SaveAgentCertificate(AgentCertificateData agentCertificateData)
    {
        return Repository.Create(agentCertificateData);
    }

    public AgentCertificateData FindAgentCertificateByHandle(string agentHandle)
    {
        return Repository.Query<AgentCertificateData>(c => c.AgentHandle == agentHandle).FirstOrDefault()!;
    }

    public GroupData SaveGroup(GroupData groupData)
    {
        return Repository.Create(groupData);
    }

    public GroupData FindGroupByName(string name)
    {
        return Repository.Query<GroupData>(g => g.Name == name).FirstOrDefault()!;
    }

    /// <summary>
    /// Gets the groups a person belongs to, from their <see cref="GroupMembershipData"/> rows (bam.protocol#291).
    /// </summary>
    public IEnumerable<GroupData> GetGroupsForPerson(string personHandle)
    {
        List<GroupData> groups = new List<GroupData>();
        if (string.IsNullOrWhiteSpace(personHandle))
        {
            return groups;
        }

        foreach (string groupName in MembershipsOf(personHandle).Select(m => m.GroupName).Distinct(StringComparer.Ordinal))
        {
            GroupData? group = FindGroupByName(groupName);
            if (group != null)
            {
                groups.Add(group);
            }
        }

        return groups;
    }

    /// <summary>
    /// Adds a person to a group, creating the group if it doesn't exist, and records the membership as a
    /// <see cref="GroupMembershipData"/> row. Adding an existing membership changes nothing. The person must exist, so
    /// a membership can't outlive or precede its person.
    /// </summary>
    /// <exception cref="ArgumentException">Either argument is blank, or no person has the handle.</exception>
    public void AddPersonToGroup(string personHandle, string groupName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(personHandle);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupName);
        if (FindPersonByHandle(personHandle) == null)
        {
            throw new ArgumentException($"No person has the handle '{personHandle}'.", nameof(personHandle));
        }

        if (FindGroupByName(groupName) == null)
        {
            SaveGroup(new GroupData { Name = groupName, Description = groupName });
        }

        if (!MembershipsOf(personHandle).Any(m => m.GroupName == groupName))
        {
            Repository.Create(new GroupMembershipData { PersonHandle = personHandle, GroupName = groupName });
        }
    }

    /// <inheritdoc />
    public int DeleteProfiles(string personHandle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(personHandle);
        return DeleteAll(Repository.Query<ProfileData>(p => p.PersonHandle == personHandle));
    }

    /// <inheritdoc />
    public int DeletePerson(string handle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);

        lock (AccountIdSync)
        {
            // Read each of the handle's rows strictly before deleting anything, so an id that can't be read throws here
            // rather than being deleted unretired. Only this handle's rows are read strictly, so a damaged row elsewhere
            // doesn't stop a delete.
            List<PersonData> people = new List<PersonData>();
            foreach (PersonData listed in Repository.Query<PersonData>(p => p.Handle == handle))
            {
                // A row the scan lists but the strict read can't find (its uuid index entry is missing, as a crash
                // between the two index writes leaves it) refuses the delete, rather than being skipped while its row
                // and id stay behind a result of 0.
                PersonData? person = Repository.RetrieveStrict<PersonData>(listed.Uuid);
                if (person == null || person.Handle != handle)
                {
                    throw new UnreadableObjectDataException(new ObjectDataKey<PersonData>(), null,
                        $"a person row listed for the handle (uuid {listed.Uuid}) isn't found by a strict read of its uuid; nothing was deleted.");
                }
                people.Add(person);
            }

            // Memberships next, while the person row still marks whose they are.
            DeleteAll(MembershipsOf(handle));
            HashSet<string> retired = Repository.RetrieveAll<RetiredAccountIdData>().Select(r => r.AccountId).ToHashSet(StringComparer.Ordinal);
            DateTime retiredUtc = DateTime.UtcNow;
            foreach (PersonData person in people)
            {
                // Retire before deleting, so a failure part-way never frees an id that a deleted row held.
                if (!string.IsNullOrEmpty(person.AccountId) && retired.Add(person.AccountId))
                {
                    Repository.Create(new RetiredAccountIdData { AccountId = person.AccountId, RetiredUtc = retiredUtc });
                }
            }
            return DeleteAll(people);
        }
    }

    /// <inheritdoc />
    public int DeleteDevices(string handle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        return DeleteAll(Repository.Query<DeviceData>(d => d.Handle == handle));
    }

    /// <inheritdoc />
    public int DeleteAgents(string handle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        List<AgentData> agents = Repository.RetrieveAll<AgentData>().Where(a => a.Handle == handle).ToList();
        HashSet<string> agentUuids = agents.Select(agent => agent.Uuid).ToHashSet(StringComparer.Ordinal);

        // Agents first, then their person links, so a retry still finds what's left.
        int deleted = DeleteAll(agents);
        DeleteAll(Repository.RetrieveAll<AgentPersonData>().Where(link => agentUuids.Contains(link.AgentUuid)));
        return deleted;
    }

    /// <inheritdoc />
    public int DeleteAgentsOfPerson(string personHandle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(personHandle);
        List<AgentPersonData> links = AgentLinksOf(personHandle);
        HashSet<string> agentUuids = links.Select(link => link.AgentUuid).ToHashSet(StringComparer.Ordinal);

        // Agents first, then the links that find them, so a retry after a refused delete still finds what's left.
        int deleted = DeleteAll(Repository.RetrieveAll<AgentData>().Where(agent => agentUuids.Contains(agent.Uuid)));
        DeleteAll(links);
        return deleted;
    }

    /// <inheritdoc />
    public int DeleteGroupMemberships(string personHandle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(personHandle);
        return DeleteAll(MembershipsOf(personHandle));
    }

    /// <summary>
    /// The prefix of an organization's membership groups in this profile store: tenant/&lt;handle&gt;/. Only memberships
    /// recorded here with <see cref="AddPersonToGroup"/> are checked against it. The tenant members designed in
    /// threeheadz-tracker#82 live in the signed access directory (bam.protocol#242) or in configuration, which this store
    /// can't see.
    /// </summary>
    public static string TenantGroupPrefix(string organizationHandle) => "tenant/" + organizationHandle + "/";

    /// <inheritdoc />
    public int DeleteOrganization(string handle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);

        // Case doesn't tell organizations apart: Contoso and contoso are one handle, so both count here.
        List<OrganizationData> organizations = Repository.Query<OrganizationData>(o => string.Equals(o.Handle, handle, StringComparison.OrdinalIgnoreCase)).ToList();
        if (organizations.Count == 0)
        {
            return 0;
        }
        if (organizations.Count > 1)
        {
            // Registration doesn't stop a second organization taking a handle, and the handle can't tell them apart, so
            // deleting by handle could take an organization the caller never meant (bam.protocol#345 review).
            throw new InvalidOperationException($"{organizations.Count} organizations have the handle '{handle}', so none was deleted: the handle can't tell which one to remove.");
        }

        // Case doesn't matter: Contoso's groups are contoso's. A membership whose group can't be read counts as held,
        // so a damaged row refuses the delete rather than letting it through.
        string prefix = TenantGroupPrefix(handle);
        List<GroupMembershipData> memberships = Repository.RetrieveAll<GroupMembershipData>().ToList();
        int members = memberships
            .Where(m => m.GroupName != null && m.GroupName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.PersonHandle)
            .Distinct(StringComparer.Ordinal)
            .Count();
        List<string> held = new List<string>();
        if (members > 0)
        {
            held.Add(members == 1 ? "1 person in its groups" : $"{members} people in its groups");
        }
        if (memberships.Any(m => m.GroupName == null))
        {
            held.Add("a group membership that can't be read");
        }
        if (Repository.RetrieveAll<OrganizationMailingAddress>().Any(a => string.Equals(a.OrganizationHandle, handle, StringComparison.OrdinalIgnoreCase)))
        {
            held.Add("a mailing address");
        }
        if (Repository.RetrieveAll<OrganizationCertificateData>().Any(c => string.Equals(c.OrganizationHandle, handle, StringComparison.OrdinalIgnoreCase)))
        {
            held.Add("a certificate");
        }
        if (Repository.RetrieveAll<OrganizationAdditionalProperties>().Any(p => string.Equals(p.OrganizationHandle, handle, StringComparison.OrdinalIgnoreCase)))
        {
            held.Add("additional properties");
        }
        if (held.Count > 0)
        {
            throw new InvalidOperationException($"The organization '{handle}' still holds {string.Join(", ", held)}, so it wasn't deleted.");
        }

        // Keep the handle reserved before the row goes, so a failed delete never leaves the handle free.
        if (!IsRetiredOrganizationHandle(handle))
        {
            Repository.Create(new RetiredOrganizationHandleData { Handle = handle.ToLowerInvariant(), RetiredUtc = DateTime.UtcNow });
        }
        return DeleteAll(organizations);
    }

    /// <inheritdoc />
    public int DeleteAgentCertificates(string agentHandle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentHandle);
        List<AgentCertificateData> allLinks = Repository.RetrieveAll<AgentCertificateData>().ToList();
        List<AgentCertificateData> links = allLinks.Where(c => c.AgentHandle == agentHandle).ToList();
        int deleted = 0;

        // Certificates first, then the link rows: the links are the only way from a handle to its certificates, so
        // deleting them first would strand a certificate if a later delete failed, and a retry would find nothing
        // (bam.protocol#290 review). A certificate another agent's link still refers to stays.
        foreach (string hash in links.Select(c => c.CertificateHash).Where(h => !string.IsNullOrEmpty(h)).Distinct())
        {
            if (!allLinks.Any(c => c.CertificateHash == hash && c.AgentHandle != agentHandle))
            {
                deleted += DeleteAll(Repository.RetrieveAll<CertificateData>().Where(c => c.Hash == hash));
            }
        }

        return deleted + DeleteAll(links);
    }

    /// <inheritdoc />
    public int DeletePublicKeySets(string keySetHandle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keySetHandle);
        lock (KeySetRegistrationLock.Sync)
        {
            // A full scan, like every delete here, so a row a stale search index misses still goes.
            List<PublicKeySetData> rows = Repository.RetrieveAll<PublicKeySetData>()
                .Where(keySet => keySet.KeySetHandle == keySetHandle)
                .ToList();
            DateTime retiredUtc = DateTime.UtcNow;
            IReadOnlySet<string> heldElsewhere = RetiredKeys.HeldByOtherHandles(Repository, keySetHandle);
            foreach (PublicKeySetData row in rows)
            {
                // Retire first: a crash between the two leaves the row and its retired keys, and a retry finishes.
                // A revoked tombstone always retires its keys: it's what keeps them refused, and deleting the handle
                // mustn't lift a revocation for another handle that shares the key (bam.protocol#316 review, round 2).
                RetiredKeys.Retire(Repository, row, retiredUtc, row.RevokedUtc == null ? heldElsewhere : RetiredKeys.NoneHeld);
            }

            return DeleteAll(rows) + PurgeArchivedKeySets(keySetHandle, retiredUtc, heldElsewhere);
        }
    }

    /// <summary>
    /// Retires and purges the handle's archived key-set rows: the duplicates <see cref="PublicKeySetAudit"/> set aside
    /// keep the handle and their keys (bam.protocol#314). A row's keys are retired as it matches, before the purger
    /// marks it, so a purge finished on a rerun has already retired them. Throws when any archived row couldn't be
    /// read or purged, so the caller stops and retries, as for a refused live delete. Keys another handle's active row
    /// holds aren't retired: the audit archives a row because its key is someone else's.
    /// </summary>
    private int PurgeArchivedKeySets(string keySetHandle, DateTime retiredUtc, IReadOnlySet<string> heldElsewhere)
    {
        if (ArchivePurger is null)
        {
            return 0;
        }

        IObjectDataArchivePurgeResult result = ArchivePurger.PurgeAsync<PublicKeySetData>(row =>
        {
            if (row.KeySetHandle != keySetHandle)
            {
                return false;
            }

            RetiredKeys.Retire(Repository, row, retiredUtc, heldElsewhere);
            return true;
        }).GetAwaiter().GetResult();
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"The profile store couldn't purge every archived key-set row: {result.Failures.Count} failed and {result.Unreadable.Count} couldn't be read or have their keys retired. {string.Join("; ", result.Failures.Concat(result.Unreadable))}");
        }

        return result.Purged;
    }

    /// <summary>
    /// Deletes each row, throwing when the store refuses one so the caller stops and can retry. The deletes above find
    /// their rows with lambda queries or <c>RetrieveAll</c>, both full scans of the type, so a stale search index can't
    /// hide a row.
    /// </summary>
    private int DeleteAll<T>(IEnumerable<T> rows) where T : RepoData
    {
        int deleted = 0;
        foreach (T row in rows.ToList())
        {
            if (!Repository.Delete(row))
            {
                throw new InvalidOperationException($"The profile store refused to delete {typeof(T).Name} {row.Uuid}.");
            }

            deleted++;
        }

        return deleted;
    }

    /// <summary>
    /// Removes a person from a group by deleting their <see cref="GroupMembershipData"/> rows for it. The group stays.
    /// </summary>
    /// <exception cref="ArgumentException">Either argument is blank.</exception>
    public void RemovePersonFromGroup(string personHandle, string groupName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(personHandle);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupName);
        DeleteAll(MembershipsOf(personHandle).Where(m => m.GroupName == groupName));
    }
}
