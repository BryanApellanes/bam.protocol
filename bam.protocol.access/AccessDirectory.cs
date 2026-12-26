namespace Bam.Protocol.Access;

/// <summary>
/// The verified projection of an access log (bam.protocol#242, design Q4): the groups, their members and their grants,
/// and the evaluation every check runs. Built only by <see cref="AccessStatementLog"/>, which applies each statement's
/// rules as it goes, so a directory always satisfies them: no group contains itself through any chain, no chain of groups
/// is longer than <see cref="MaximumDepth"/>, and <see cref="GroupRecord.Owner"/> always reaches a key-bound actor.
/// </summary>
public sealed class AccessDirectory
{
    /// <summary>The most groups on any chain of containment: a group, a group in it, and so on (design Q1, depth 4).</summary>
    public const int MaximumDepth = 4;

    private readonly Dictionary<string, GroupRecord> _groups;
    private readonly Dictionary<string, HashSet<MemberRef>> _members;
    private readonly Dictionary<string, Dictionary<string, Grant>> _grants;

    internal AccessDirectory(string level)
    {
        Level = level;
        Head = string.Empty;
        _groups = new Dictionary<string, GroupRecord>(StringComparer.Ordinal);
        _members = new Dictionary<string, HashSet<MemberRef>>(StringComparer.Ordinal);
        _grants = new Dictionary<string, Dictionary<string, Grant>>(StringComparer.Ordinal);
    }

    private AccessDirectory(AccessDirectory other)
    {
        Level = other.Level;
        Head = other.Head;
        Count = other.Count;
        Time = other.Time;
        _groups = new Dictionary<string, GroupRecord>(other._groups, StringComparer.Ordinal);
        _members = other._members.ToDictionary(pair => pair.Key, pair => new HashSet<MemberRef>(pair.Value), StringComparer.Ordinal);
        _grants = other._grants.ToDictionary(pair => pair.Key, pair => new Dictionary<string, Grant>(pair.Value, StringComparer.Ordinal), StringComparer.Ordinal);
    }

    /// <summary>The level the log belongs to.</summary>
    public string Level { get; }

    /// <summary>The hash of the last statement's envelope: the directory's version. Empty before genesis.</summary>
    public string Head { get; private set; }

    /// <summary>How many statements have been applied.</summary>
    public long Count { get; private set; }

    /// <summary>The last statement's time, in Unix seconds.</summary>
    public long Time { get; private set; }

    /// <summary>Every group.</summary>
    public IReadOnlyCollection<GroupRecord> Groups => _groups.Values;

    /// <summary>Every grant.</summary>
    public IReadOnlyCollection<Grant> Grants => _grants.Values.SelectMany(byResource => byResource.Values).ToList();

    /// <summary>A group, or null.</summary>
    /// <param name="name">The group's name.</param>
    /// <returns>The group.</returns>
    public GroupRecord? Group(string name) => _groups.TryGetValue(name, out GroupRecord? group) ? group : null;

    /// <summary>A group's direct members.</summary>
    /// <param name="name">The group's name.</param>
    /// <returns>The members, or none for an unknown group.</returns>
    public IReadOnlyCollection<MemberRef> MembersOf(string name) => _members.TryGetValue(name, out HashSet<MemberRef>? members) ? members.ToList() : new List<MemberRef>();

    /// <summary>
    /// The groups the principals belong to, directly or through groups that contain their groups.
    /// An <c>actor:</c> principal matches a member with the same handle and fingerprint; an <c>account:</c> one, the same account.
    /// </summary>
    /// <param name="principals">Who is asking: an actor, and its account when known.</param>
    /// <returns>The group names.</returns>
    public IReadOnlySet<string> GroupsOf(IEnumerable<MemberRef> principals)
    {
        ArgumentNullException.ThrowIfNull(principals);
        HashSet<MemberRef> asked = new HashSet<MemberRef>(principals.Where(principal => principal.Kind != MemberKind.Group));
        return Upward(_members.Where(pair => pair.Value.Overlaps(asked)).Select(pair => pair.Key));
    }

    /// <summary>
    /// The highest level the principals hold on a resource: the highest grant, to any group they belong to, on the
    /// resource or anything above it. <see cref="BamAccess.Denied"/> when there is none; there are no deny entries.
    /// </summary>
    /// <param name="principals">Who is asking.</param>
    /// <param name="resource">The resource.</param>
    /// <returns>The level.</returns>
    public BamAccess LevelFor(IEnumerable<MemberRef> principals, ResourceName resource) => LevelOf(GroupsOf(principals), resource);

    internal AccessDirectory Copy() => new AccessDirectory(this);

    internal void Recorded(string head, long time)
    {
        Head = head;
        Count++;
        Time = time;
    }

    // The groups a signing key belongs to: those with an actor member whose fingerprint is the key's, and those above them.
    internal IReadOnlySet<string> GroupsOfKey(string fingerprint) =>
        Upward(_members.Where(pair => pair.Value.Any(member => member.Kind == MemberKind.Actor && member.Fingerprint == fingerprint)).Select(pair => pair.Key));

    internal BamAccess LevelOfKey(string fingerprint, ResourceName resource) => LevelOf(GroupsOfKey(fingerprint), resource);

    internal bool HasGroup(string name) => _groups.ContainsKey(name);

    internal bool HasMember(string group, MemberRef member) => _members.TryGetValue(group, out HashSet<MemberRef>? members) && members.Contains(member);

    internal Grant? GrantOf(string group, ResourceName resource) => _grants.TryGetValue(group, out Dictionary<string, Grant>? byResource) && byResource.TryGetValue(resource.Value, out Grant? grant) ? grant : null;

    internal void AddGroup(GroupRecord group)
    {
        _groups.Add(group.Name, group);
        _members.Add(group.Name, new HashSet<MemberRef>());
        _grants.Add(group.Name, new Dictionary<string, Grant>(StringComparer.Ordinal));
    }

    internal void AddMember(string group, MemberRef member) => _members[group].Add(member);

    internal void RemoveMember(string group, MemberRef member) => _members[group].Remove(member);

    internal void SetGrant(Grant grant) => _grants[grant.Group][grant.Resource.Value] = grant;

    internal void RemoveGrant(string group, ResourceName resource) => _grants[group].Remove(resource.Value);

    // Whether 'to' is 'from' or inside it through group members.
    internal bool Reaches(string from, string to)
    {
        if (from == to)
        {
            return true;
        }
        return ChildGroups(from).Any(child => Reaches(child, to));
    }

    // The groups on the longest chain from 'group' down through its group members, itself included.
    internal int Height(string group) => 1 + ChildGroups(group).Select(Height).DefaultIfEmpty(0).Max();

    // The groups on the longest chain from 'group' up through the groups that contain it, itself included.
    internal int Up(string group) => 1 + ParentGroups(group).Select(Up).DefaultIfEmpty(0).Max();

    // Whether a group, through any chain of group members, holds at least one key-bound actor.
    internal bool ReachesAnActor(string group) => MembersOfGroup(group).Any(member => member.Kind == MemberKind.Actor) || ChildGroups(group).Any(ReachesAnActor);

    private BamAccess LevelOf(IReadOnlySet<string> groups, ResourceName resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        BamAccess level = BamAccess.Denied;
        foreach (string group in groups)
        {
            foreach (ResourceName at in resource.SelfAndAncestors())
            {
                Grant? grant = GrantOf(group, at);
                if (grant is not null && grant.Level > level)
                {
                    level = grant.Level;
                }
            }
        }
        return level;
    }

    private IReadOnlySet<string> Upward(IEnumerable<string> start)
    {
        HashSet<string> found = new HashSet<string>(StringComparer.Ordinal);
        Queue<string> next = new Queue<string>(start);
        while (next.Count > 0)
        {
            string group = next.Dequeue();
            if (found.Add(group))
            {
                foreach (string parent in ParentGroups(group))
                {
                    next.Enqueue(parent);
                }
            }
        }
        return found;
    }

    private IEnumerable<MemberRef> MembersOfGroup(string group) => _members.TryGetValue(group, out HashSet<MemberRef>? members) ? members : Enumerable.Empty<MemberRef>();

    private IEnumerable<string> ChildGroups(string group) => MembersOfGroup(group).Where(member => member.Kind == MemberKind.Group).Select(member => member.Value);

    private IEnumerable<string> ParentGroups(string group)
    {
        MemberRef asMember = MemberRef.Group(group);
        return _members.Where(pair => pair.Value.Contains(asMember)).Select(pair => pair.Key);
    }
}
