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

    // Indexes kept current by AddMember and RemoveMember, so no walk scans every group: the groups that directly contain
    // a group, the groups that directly list a member, and the groups that list an actor with a key's fingerprint.
    private readonly Dictionary<string, HashSet<string>> _parents;
    private readonly Dictionary<MemberRef, HashSet<string>> _listedIn;
    private readonly Dictionary<string, HashSet<string>> _byFingerprint;

    // Grants by resource, then group, kept current by SetGrant and RemoveGrant, so a level check walks the resource's
    // ancestors once rather than once per group.
    private readonly Dictionary<string, Dictionary<string, Grant>> _grantsByResource;

    // The last signing key's groups, reused while no membership changes (statements from one signer often run together).
    private string? _cachedKey;
    private IReadOnlySet<string>? _cachedKeyGroups;

    internal AccessDirectory(string level)
    {
        Level = level;
        Head = string.Empty;
        _groups = new Dictionary<string, GroupRecord>(StringComparer.Ordinal);
        _members = new Dictionary<string, HashSet<MemberRef>>(StringComparer.Ordinal);
        _grants = new Dictionary<string, Dictionary<string, Grant>>(StringComparer.Ordinal);
        _parents = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        _listedIn = new Dictionary<MemberRef, HashSet<string>>();
        _byFingerprint = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        _grantsByResource = new Dictionary<string, Dictionary<string, Grant>>(StringComparer.Ordinal);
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
        _parents = other._parents.ToDictionary(pair => pair.Key, pair => new HashSet<string>(pair.Value, StringComparer.Ordinal), StringComparer.Ordinal);
        _listedIn = other._listedIn.ToDictionary(pair => pair.Key, pair => new HashSet<string>(pair.Value, StringComparer.Ordinal));
        _byFingerprint = other._byFingerprint.ToDictionary(pair => pair.Key, pair => new HashSet<string>(pair.Value, StringComparer.Ordinal), StringComparer.Ordinal);
        _grantsByResource = other._grantsByResource.ToDictionary(pair => pair.Key, pair => new Dictionary<string, Grant>(pair.Value, StringComparer.Ordinal), StringComparer.Ordinal);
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
        return Upward(asked.SelectMany(principal => _listedIn.TryGetValue(principal, out HashSet<string>? groups) ? groups : Enumerable.Empty<string>()), count: false);
    }

    /// <summary>
    /// The highest level the principals hold on a resource: the highest grant, to any group they belong to, on the
    /// resource or anything above it. <see cref="BamAccess.Denied"/> when there is none; there are no deny entries.
    /// </summary>
    /// <param name="principals">Who is asking.</param>
    /// <param name="resource">The resource.</param>
    /// <returns>The level.</returns>
    public BamAccess LevelFor(IEnumerable<MemberRef> principals, ResourceName resource) => LevelOf(GroupsOf(principals), resource, count: false);

    /// <summary>How many groups the internal walks have visited: a measure of their cost that tests can check without
    /// timing. Only the walks the rules run count; public reads (<see cref="GroupsOf"/>, <see cref="LevelFor"/>) never
    /// write, so a served directory stays read-only.</summary>
    internal long Visits { get; private set; }

    /// <summary>How many grant lookups the rules' level checks made, counted the same way as <see cref="Visits"/>.</summary>
    internal long GrantLookups { get; private set; }

    internal AccessDirectory Copy() => new AccessDirectory(this);

    internal void Recorded(string head, long time)
    {
        Head = head;
        Count++;
        Time = time;
    }

    // The groups a signing key belongs to: those with an actor member whose fingerprint is the key's, and those above them.
    internal IReadOnlySet<string> GroupsOfKey(string fingerprint)
    {
        if (_cachedKey != fingerprint || _cachedKeyGroups is null)
        {
            _cachedKeyGroups = Upward(_byFingerprint.TryGetValue(fingerprint, out HashSet<string>? groups) ? groups : Enumerable.Empty<string>(), count: true);
            _cachedKey = fingerprint;
        }
        return _cachedKeyGroups;
    }

    internal BamAccess LevelOfKey(string fingerprint, ResourceName resource) => LevelOf(GroupsOfKey(fingerprint), resource, count: true);

    internal bool HasGroup(string name) => _groups.ContainsKey(name);

    internal bool HasMember(string group, MemberRef member) => _members.TryGetValue(group, out HashSet<MemberRef>? members) && members.Contains(member);

    internal Grant? GrantOf(string group, ResourceName resource) => _grants.TryGetValue(group, out Dictionary<string, Grant>? byResource) && byResource.TryGetValue(resource.Value, out Grant? grant) ? grant : null;

    internal void AddGroup(GroupRecord group)
    {
        _groups.Add(group.Name, group);
        _members.Add(group.Name, new HashSet<MemberRef>());
        _grants.Add(group.Name, new Dictionary<string, Grant>(StringComparer.Ordinal));
    }

    internal void AddMember(string group, MemberRef member)
    {
        if (!_members[group].Add(member))
        {
            return;
        }
        ForgetKeyGroups();
        Index(_listedIn, member, group);
        if (member.Kind == MemberKind.Group)
        {
            Index(_parents, member.Value, group);
        }
        else if (member.Kind == MemberKind.Actor)
        {
            Index(_byFingerprint, member.Fingerprint!, group);
        }
    }

    internal void RemoveMember(string group, MemberRef member)
    {
        if (!_members[group].Remove(member))
        {
            return;
        }
        ForgetKeyGroups();
        Unindex(_listedIn, member, group);
        if (member.Kind == MemberKind.Group)
        {
            Unindex(_parents, member.Value, group);
        }
        else if (member.Kind == MemberKind.Actor && !_members[group].Any(other => other.Kind == MemberKind.Actor && other.Fingerprint == member.Fingerprint))
        {
            // Another handle with the same key may still be listed; the group stays indexed for that key until both are gone.
            Unindex(_byFingerprint, member.Fingerprint!, group);
        }
    }

    internal void SetGrant(Grant grant)
    {
        _grants[grant.Group][grant.Resource.Value] = grant;
        if (!_grantsByResource.TryGetValue(grant.Resource.Value, out Dictionary<string, Grant>? byGroup))
        {
            byGroup = new Dictionary<string, Grant>(StringComparer.Ordinal);
            _grantsByResource[grant.Resource.Value] = byGroup;
        }
        byGroup[grant.Group] = grant;
    }

    internal void RemoveGrant(string group, ResourceName resource)
    {
        _grants[group].Remove(resource.Value);
        if (_grantsByResource.TryGetValue(resource.Value, out Dictionary<string, Grant>? byGroup) && byGroup.Remove(group) && byGroup.Count == 0)
        {
            _grantsByResource.Remove(resource.Value);
        }
    }

    // Every walk below visits each group at most once per call and follows each link from a visited group once, so its
    // cost is bounded by groups plus links, not by the number of paths between them (which shared parents make far larger).

    // Whether 'to' is 'from' or inside it through group members.
    internal bool Reaches(string from, string to)
    {
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        Stack<string> next = new Stack<string>();
        next.Push(from);
        while (next.Count > 0)
        {
            string group = next.Pop();
            if (!seen.Add(group))
            {
                continue;
            }
            Visits++;
            if (group == to)
            {
                return true;
            }
            foreach (string child in ChildGroups(group))
            {
                next.Push(child);
            }
        }
        return false;
    }

    // The groups on the longest chain from 'group' down through its group members, itself included.
    internal int Height(string group) => Longest(group, ChildGroups, new Dictionary<string, int>(StringComparer.Ordinal));

    // The groups on the longest chain from 'group' up through the groups that contain it, itself included.
    internal int Up(string group) => Longest(group, ParentGroups, new Dictionary<string, int>(StringComparer.Ordinal));

    // Whether a group, through any chain of group members, holds at least one key-bound actor.
    internal bool ReachesAnActor(string group)
    {
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        Stack<string> next = new Stack<string>();
        next.Push(group);
        while (next.Count > 0)
        {
            string current = next.Pop();
            if (!seen.Add(current))
            {
                continue;
            }
            Visits++;
            if (MembersOfGroup(current).Any(member => member.Kind == MemberKind.Actor))
            {
                return true;
            }
            foreach (string child in ChildGroups(current))
            {
                next.Push(child);
            }
        }
        return false;
    }

    // The length of the longest chain from 'group' along 'step', memoized so each group is measured once. The rules keep
    // the directory free of cycles, so the recursion ends, and its depth is at most MaximumDepth plus the group added.
    private int Longest(string group, Func<string, IEnumerable<string>> step, Dictionary<string, int> known)
    {
        if (known.TryGetValue(group, out int length))
        {
            return length;
        }
        Visits++;
        int longest = 0;
        foreach (string next in step(group))
        {
            longest = Math.Max(longest, Longest(next, step, known));
        }
        known[group] = 1 + longest;
        return 1 + longest;
    }

    private static void Index<TKey>(Dictionary<TKey, HashSet<string>> index, TKey key, string group)
        where TKey : notnull
    {
        if (!index.TryGetValue(key, out HashSet<string>? groups))
        {
            groups = new HashSet<string>(StringComparer.Ordinal);
            index[key] = groups;
        }
        groups.Add(group);
    }

    private static void Unindex<TKey>(Dictionary<TKey, HashSet<string>> index, TKey key, string group)
        where TKey : notnull
    {
        if (index.TryGetValue(key, out HashSet<string>? groups) && groups.Remove(group) && groups.Count == 0)
        {
            index.Remove(key);
        }
    }

    // The highest grant to any of the groups on the resource or an ancestor. The ancestors are walked once; at each, the
    // smaller of the groups asked about and the groups granted there is the one iterated.
    private BamAccess LevelOf(IReadOnlySet<string> groups, ResourceName resource, bool count)
    {
        ArgumentNullException.ThrowIfNull(resource);
        BamAccess level = BamAccess.Denied;
        if (groups.Count == 0)
        {
            return level;
        }
        foreach (ResourceName at in resource.SelfAndAncestors())
        {
            if (!_grantsByResource.TryGetValue(at.Value, out Dictionary<string, Grant>? byGroup))
            {
                continue;
            }
            if (groups.Count <= byGroup.Count)
            {
                foreach (string group in groups)
                {
                    if (count)
                    {
                        GrantLookups++;
                    }
                    if (byGroup.TryGetValue(group, out Grant? grant) && grant.Level > level)
                    {
                        level = grant.Level;
                    }
                }
            }
            else
            {
                foreach (KeyValuePair<string, Grant> granted in byGroup)
                {
                    if (count)
                    {
                        GrantLookups++;
                    }
                    if (granted.Value.Level > level && groups.Contains(granted.Key))
                    {
                        level = granted.Value.Level;
                    }
                }
            }
        }
        return level;
    }

    private void ForgetKeyGroups()
    {
        _cachedKey = null;
        _cachedKeyGroups = null;
    }

    private IReadOnlySet<string> Upward(IEnumerable<string> start, bool count)
    {
        HashSet<string> found = new HashSet<string>(StringComparer.Ordinal);
        Queue<string> next = new Queue<string>(start);
        while (next.Count > 0)
        {
            string group = next.Dequeue();
            if (found.Add(group))
            {
                if (count)
                {
                    Visits++;
                }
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

    private IEnumerable<string> ParentGroups(string group) => _parents.TryGetValue(group, out HashSet<string>? parents) ? parents : Enumerable.Empty<string>();
}
