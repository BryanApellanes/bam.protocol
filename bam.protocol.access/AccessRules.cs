namespace Bam.Protocol.Access;

/// <summary>
/// The rules each statement must keep (spec/access-directory.md, "Verifying"). Checked in the order written here. A rule
/// may change the directory before refusing (removing a member, then finding the owner orphaned), so callers apply them
/// to a copy (<see cref="AccessStatementLog.Append(byte[], DateTimeOffset)"/>) or to a directory they discard on refusal
/// (<see cref="AccessStatementLog.Load"/>).
/// </summary>
internal static class AccessRules
{
    public static AccessVerification.Refused? Apply(AccessDirectory directory, AccessStatement statement)
    {
        AccessChange change = statement.Change;
        long seq = statement.Seq;
        if ((seq == 0) != (change.Operation == AccessOperation.Genesis))
        {
            return Refuse(AccessRefusal.GenesisOutOfPlace, seq, "Genesis is the first statement, and only the first.");
        }
        switch (change.Operation)
        {
            case AccessOperation.Genesis:
                return Genesis(directory, statement);
            case AccessOperation.CreateGroup:
                return CreateGroup(directory, statement);
            case AccessOperation.AddMember:
                return AddMember(directory, statement);
            case AccessOperation.RemoveMember:
                return RemoveMember(directory, statement);
            case AccessOperation.Grant:
                return Grant(directory, statement);
            default:
                return Revoke(directory, statement);
        }
    }

    // The owner's first member signs genesis with its own key; the owner group manages itself and holds Write on bam://*.
    private static AccessVerification.Refused? Genesis(AccessDirectory directory, AccessStatement statement)
    {
        MemberRef owner = statement.Change.Member!;
        if (owner.Fingerprint != statement.Signer)
        {
            return Refuse(AccessRefusal.GenesisSigner, statement.Seq, "Genesis is signed by the key of the actor it makes the owner.");
        }
        directory.AddGroup(new GroupRecord(GroupRecord.Owner, "The owner: Write on everything.", GroupRecord.Owner));
        directory.AddMember(GroupRecord.Owner, owner);
        directory.SetGrant(new Grant(GroupRecord.Owner, ResourceName.All, BamAccess.Write));
        return null;
    }

    private static AccessVerification.Refused? CreateGroup(AccessDirectory directory, AccessStatement statement)
    {
        AccessChange change = statement.Change;
        if (directory.HasGroup(change.Group!) || change.Group == change.ManagedBy)
        {
            return Refuse(AccessRefusal.GroupExists, statement.Seq, $"{change.Group} already exists, or would manage itself; only the owner group does.");
        }
        if (!directory.HasGroup(change.ManagedBy!))
        {
            return Refuse(AccessRefusal.UnknownGroup, statement.Seq, $"The managing group {change.ManagedBy} doesn't exist.");
        }
        AccessVerification.Refused? manager = CheckManager(directory, change.ManagedBy!, statement);
        if (manager is not null)
        {
            return manager;
        }
        directory.AddGroup(new GroupRecord(change.Group!, change.Description!, change.ManagedBy!));
        return null;
    }

    private static AccessVerification.Refused? AddMember(AccessDirectory directory, AccessStatement statement)
    {
        AccessChange change = statement.Change;
        string group = change.Group!;
        MemberRef member = change.Member!;
        AccessVerification.Refused? known = CheckGroupAndManager(directory, group, statement);
        if (known is not null)
        {
            return known;
        }
        if (directory.HasMember(group, member))
        {
            return Refuse(AccessRefusal.AlreadyMember, statement.Seq, $"{member} is already in {group}.");
        }
        if (member.Kind == MemberKind.Group)
        {
            if (!directory.HasGroup(member.Value))
            {
                return Refuse(AccessRefusal.UnknownGroup, statement.Seq, $"The member group {member.Value} doesn't exist.");
            }
            if (directory.Reaches(member.Value, group))
            {
                return Refuse(AccessRefusal.WouldCycle, statement.Seq, $"{member.Value} already contains {group}, so adding it would make a group contain itself.");
            }
            if (directory.Up(group) + directory.Height(member.Value) > AccessDirectory.MaximumDepth)
            {
                return Refuse(AccessRefusal.TooDeep, statement.Seq, $"A chain of groups would be longer than {AccessDirectory.MaximumDepth}.");
            }
        }
        directory.AddMember(group, member);
        return null;
    }

    private static AccessVerification.Refused? RemoveMember(AccessDirectory directory, AccessStatement statement)
    {
        AccessChange change = statement.Change;
        string group = change.Group!;
        MemberRef member = change.Member!;
        AccessVerification.Refused? known = CheckGroupAndManager(directory, group, statement);
        if (known is not null)
        {
            return known;
        }
        if (!directory.HasMember(group, member))
        {
            return Refuse(AccessRefusal.NotAMember, statement.Seq, $"{member} isn't in {group}.");
        }
        directory.RemoveMember(group, member);
        if (!directory.ReachesAnActor(GroupRecord.Owner))
        {
            return Refuse(AccessRefusal.WouldOrphanOwner, statement.Seq, "The owner group would be left with no key-bound actor, so no one could manage the directory.");
        }
        return null;
    }

    // A grant needs a manager of the group who also holds Write on the resource, so managing a group never lets anyone
    // give it more than they hold themselves.
    private static AccessVerification.Refused? Grant(AccessDirectory directory, AccessStatement statement)
    {
        AccessChange change = statement.Change;
        AccessVerification.Refused? allowed = CheckGrantAuthority(directory, statement);
        if (allowed is not null)
        {
            return allowed;
        }
        Grant? existing = directory.GrantOf(change.Group!, change.Resource!);
        if (existing is not null && existing.Level == change.Level)
        {
            return Refuse(AccessRefusal.SameGrant, statement.Seq, $"{change.Group} already has {AccessLevelText.Of(change.Level)} on {change.Resource}.");
        }
        directory.SetGrant(new Grant(change.Group!, change.Resource!, change.Level));
        return null;
    }

    private static AccessVerification.Refused? Revoke(AccessDirectory directory, AccessStatement statement)
    {
        AccessChange change = statement.Change;
        AccessVerification.Refused? allowed = CheckGrantAuthority(directory, statement);
        if (allowed is not null)
        {
            return allowed;
        }
        if (directory.GrantOf(change.Group!, change.Resource!) is null)
        {
            return Refuse(AccessRefusal.UnknownGrant, statement.Seq, $"{change.Group} has no grant on {change.Resource}.");
        }
        directory.RemoveGrant(change.Group!, change.Resource!);
        return null;
    }

    private static AccessVerification.Refused? CheckGrantAuthority(AccessDirectory directory, AccessStatement statement)
    {
        AccessChange change = statement.Change;
        AccessVerification.Refused? known = CheckGroupAndManager(directory, change.Group!, statement);
        if (known is not null)
        {
            return known;
        }
        if (change.Group == GroupRecord.Owner && change.Resource!.IsAll)
        {
            return Refuse(AccessRefusal.OwnerGrantFixed, statement.Seq, "The owner group's Write on bam://* can't be changed or revoked.");
        }
        if (directory.LevelOfKey(statement.Signer, change.Resource!) != BamAccess.Write)
        {
            return Refuse(AccessRefusal.NoWriteOnResource, statement.Seq, $"The signer doesn't hold Write on {change.Resource}, so can't grant or revoke there.");
        }
        return null;
    }

    private static AccessVerification.Refused? CheckGroupAndManager(AccessDirectory directory, string group, AccessStatement statement)
    {
        GroupRecord? record = directory.Group(group);
        if (record is null)
        {
            return Refuse(AccessRefusal.UnknownGroup, statement.Seq, $"{group} doesn't exist.");
        }
        return CheckManager(directory, record.ManagedBy, statement);
    }

    private static AccessVerification.Refused? CheckManager(AccessDirectory directory, string managingGroup, AccessStatement statement)
    {
        if (!directory.GroupsOfKey(statement.Signer).Contains(managingGroup))
        {
            return Refuse(AccessRefusal.NotAManager, statement.Seq, $"The signer's key isn't a member of {managingGroup}, which manages this.");
        }
        return null;
    }

    private static AccessVerification.Refused Refuse(AccessRefusal code, long seq, string message) => AccessStatementLog.Refuse(code, seq, message);
}
