using Bam.Encryption;
using Org.BouncyCastle.Security;

namespace Bam.Protocol.Access;

/// <summary>Why a log was refused (spec/access-directory.md, "Refusal codes").</summary>
public enum AccessRefusal
{
    /// <summary>The log has more statements than the verifier accepts.</summary>
    TooManyStatements,

    /// <summary>An envelope or payload doesn't decode, or isn't in its one encoding.</summary>
    Malformed,

    /// <summary>The statement belongs to another level's directory.</summary>
    WrongDirectory,

    /// <summary><c>seq</c> isn't the statement's position.</summary>
    WrongSeq,

    /// <summary><c>prev</c> isn't the hash of the envelope before.</summary>
    WrongPrev,

    /// <summary><c>time</c> is earlier than the statement before.</summary>
    TimeWentBack,

    /// <summary>The envelope's key isn't the payload's <c>signer</c>, or isn't a canonical P-256 key.</summary>
    WrongSignerKey,

    /// <summary>The signature isn't strict DER with a low S.</summary>
    NonCanonicalSignature,

    /// <summary>The signature doesn't verify over the payload.</summary>
    BadSignature,

    /// <summary>Genesis isn't the first statement, or the first statement isn't genesis.</summary>
    GenesisOutOfPlace,

    /// <summary>Genesis isn't signed by the key of the actor it names.</summary>
    GenesisSigner,

    /// <summary>The signer isn't a member of the managing group of what the statement changes.</summary>
    NotAManager,

    /// <summary>A grant or revoke is signed by a key that doesn't hold <c>Write</c> on the resource.</summary>
    NoWriteOnResource,

    /// <summary>The statement names a group that doesn't exist.</summary>
    UnknownGroup,

    /// <summary>A group with that name already exists, or a group would manage itself.</summary>
    GroupExists,

    /// <summary>The member is already in the group.</summary>
    AlreadyMember,

    /// <summary>The member isn't in the group.</summary>
    NotAMember,

    /// <summary>Adding the group would make a group contain itself.</summary>
    WouldCycle,

    /// <summary>Adding the group would make a chain of groups longer than <see cref="AccessDirectory.MaximumDepth"/>.</summary>
    TooDeep,

    /// <summary>Removing the member would leave the owner group with no key-bound actor.</summary>
    WouldOrphanOwner,

    /// <summary>The grant is already in place at that level.</summary>
    SameGrant,

    /// <summary>The group has no grant on that resource.</summary>
    UnknownGrant,

    /// <summary>The owner group's <c>Write</c> on <c>bam://*</c> can't be changed or revoked.</summary>
    OwnerGrantFixed,
}

/// <summary>The outcome of verifying a log: the directory it projects, or the first statement refused and why.</summary>
public abstract record AccessVerification
{
    private AccessVerification()
    {
    }

    /// <summary>Every statement passed.</summary>
    /// <param name="Directory">The directory the log projects.</param>
    public sealed record Verified(AccessDirectory Directory) : AccessVerification;

    /// <summary>A statement was refused; nothing after it was read.</summary>
    /// <param name="Code">Why.</param>
    /// <param name="Seq">The refused statement's position.</param>
    /// <param name="Message">Why, for people.</param>
    public sealed record Refused(AccessRefusal Code, long Seq, string Message) : AccessVerification;
}

/// <summary>
/// An append-only, hash-linked log of signed statements, and its verified projection (bam.protocol#242, design Q3).
/// Verification starts at genesis every time, as <c>HttpAccountChainSource</c> does for account chains, so a host never
/// trusts the server or file it read the log from. It never throws for bad input.
/// </summary>
public sealed class AccessStatementLog
{
    /// <summary>The most statements a log has unless the host says otherwise.</summary>
    public const int DefaultMaximumStatements = 10000;

    /// <summary>The signature algorithm statements use: ECDSA P-256 with SHA-256.</summary>
    public const string SignatureAlgorithm = "SHA-256withECDSA";

    private static readonly IDetachedSignatureVerifier Signatures = new DetachedSignatureVerifier();

    private readonly List<byte[]> _envelopes;
    private readonly int _maximumStatements;

    private AccessStatementLog(string level, int maximumStatements, List<byte[]> envelopes, AccessDirectory directory)
    {
        Level = level;
        _maximumStatements = maximumStatements;
        _envelopes = envelopes;
        Directory = directory;
    }

    /// <summary>The level this log belongs to.</summary>
    public string Level { get; }

    /// <summary>The verified projection of every statement so far.</summary>
    public AccessDirectory Directory { get; private set; }

    /// <summary>The encoded envelopes, from genesis.</summary>
    public IReadOnlyList<byte[]> Envelopes => _envelopes.Select(envelope => (byte[])envelope.Clone()).ToList();

    /// <summary>An empty log for a level, ready for genesis.</summary>
    /// <param name="level">The level (<see cref="AccessDirectoryLevel"/>).</param>
    /// <param name="maximumStatements">The most statements it may hold.</param>
    /// <returns>The log.</returns>
    /// <exception cref="ArgumentException">The level isn't dev, test or prod.</exception>
    public static AccessStatementLog Empty(string level, int maximumStatements = DefaultMaximumStatements)
    {
        if (!AccessDirectoryLevel.IsValid(level))
        {
            throw new ArgumentException("The level is dev, test or prod.", nameof(level));
        }
        return new AccessStatementLog(level, maximumStatements, new List<byte[]>(), new AccessDirectory(level));
    }

    /// <summary>Verifies a whole log from genesis.</summary>
    /// <param name="envelopes">The encoded envelopes, in order.</param>
    /// <param name="level">The level this host runs at; a log made for another is refused. There is no default.</param>
    /// <param name="maximumStatements">The most statements accepted.</param>
    /// <returns>The verified log, or the refusal.</returns>
    public static AccessLogResult Load(IReadOnlyList<byte[]> envelopes, string level, int maximumStatements = DefaultMaximumStatements)
    {
        ArgumentNullException.ThrowIfNull(envelopes);
        AccessStatementLog log = Empty(level, maximumStatements);
        foreach (byte[] envelope in envelopes)
        {
            AccessVerification step = log.Append(envelope);
            if (step is AccessVerification.Refused refused)
            {
                return new AccessLogResult(null, refused);
            }
        }
        return new AccessLogResult(log, null);
    }

    /// <summary>The statement that would come next: this log's level, the next seq and the head as prev.</summary>
    /// <param name="change">The change.</param>
    /// <param name="signerFingerprint">The signing key's fingerprint (<see cref="AccessStatementSigner.FingerprintOf"/>).</param>
    /// <param name="time">When it's signed, in Unix seconds.</param>
    /// <returns>The statement, ready for <see cref="AccessStatementSigner.Sign"/>.</returns>
    public AccessStatement Next(AccessChange change, string signerFingerprint, long time) => new AccessStatement(Level, Directory.Count, Directory.Head, change, time, signerFingerprint);

    /// <summary>Checks one more statement against the directory so far and, when it passes, appends it.</summary>
    /// <param name="envelope">The encoded envelope.</param>
    /// <returns>The new directory, or why the statement was refused; a refused statement changes nothing.</returns>
    public AccessVerification Append(byte[] envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        long seq = Directory.Count;
        if (seq >= _maximumStatements)
        {
            return Refuse(AccessRefusal.TooManyStatements, seq, $"A log has at most {_maximumStatements} statements here.");
        }
        AccessCodecResult<AccessEnvelope> decoded = AccessEnvelopeCodec.Decode(envelope);
        if (!decoded.Succeeded)
        {
            return Refuse(AccessRefusal.Malformed, seq, decoded.Error!);
        }
        AccessCodecResult<AccessStatement> parsed = AccessStatementCodec.Decode(decoded.Value!.Payload);
        if (!parsed.Succeeded)
        {
            return Refuse(AccessRefusal.Malformed, seq, parsed.Error!);
        }
        AccessStatement statement = parsed.Value!;
        AccessVerification.Refused? refused = CheckPlace(statement, seq) ?? CheckSignature(decoded.Value!, statement, seq);
        if (refused is not null)
        {
            return refused;
        }
        AccessDirectory next = Directory.Copy();
        refused = AccessRules.Apply(next, statement);
        if (refused is not null)
        {
            return refused;
        }
        next.Recorded(AccessEnvelopeCodec.Hash(envelope), statement.Time);
        _envelopes.Add((byte[])envelope.Clone());
        Directory = next;
        return new AccessVerification.Verified(next);
    }

    private AccessVerification.Refused? CheckPlace(AccessStatement statement, long seq)
    {
        if (statement.Directory != Level)
        {
            return Refuse(AccessRefusal.WrongDirectory, seq, $"The statement is for the {statement.Directory} directory; this one is {Level}.");
        }
        if (statement.Seq != seq)
        {
            return Refuse(AccessRefusal.WrongSeq, seq, $"seq is {statement.Seq}, not its position {seq}.");
        }
        if (statement.Prev != Directory.Head)
        {
            return Refuse(AccessRefusal.WrongPrev, seq, "prev isn't the hash of the envelope before.");
        }
        if (seq > 0 && statement.Time < Directory.Time)
        {
            return Refuse(AccessRefusal.TimeWentBack, seq, "time is earlier than the statement before.");
        }
        return null;
    }

    private static AccessVerification.Refused? CheckSignature(AccessEnvelope envelope, AccessStatement statement, long seq)
    {
        Bam.Encryption.DeviceKeys.DeviceKeyResult<byte[]> canonical = Bam.Encryption.DeviceKeys.CanonicalSpki.Canonicalize(envelope.SignerSpki);
        if (!canonical.Succeeded || !canonical.Value!.AsSpan().SequenceEqual(envelope.SignerSpki) || AccessText.Sha256Hex(envelope.SignerSpki) != statement.Signer)
        {
            return Refuse(AccessRefusal.WrongSignerKey, seq, "The envelope's key isn't a canonical P-256 key whose fingerprint is the statement's signer.");
        }
        if (!Bam.Protocol.Accounts.AccountKeyDerSignature.IsCanonical(envelope.Signature))
        {
            return Refuse(AccessRefusal.NonCanonicalSignature, seq, "The signature isn't strict DER with a low S.");
        }
        IPublicKey key = new EccPublicKey(PublicKeyFactory.CreateKey(envelope.SignerSpki));
        if (!Signatures.Verify(envelope.Payload, envelope.Signature, key, SignatureAlgorithm).Success)
        {
            return Refuse(AccessRefusal.BadSignature, seq, "The signature doesn't verify over the payload with the signer's key.");
        }
        return null;
    }

    internal static AccessVerification.Refused Refuse(AccessRefusal code, long seq, string message) => new AccessVerification.Refused(code, seq, message);
}

/// <summary>The outcome of <see cref="AccessStatementLog.Load"/>: a verified log, or the refusal.</summary>
/// <param name="Log">The verified log, or null.</param>
/// <param name="Refusal">The refusal, or null.</param>
public sealed record AccessLogResult(AccessStatementLog? Log, AccessVerification.Refused? Refusal)
{
    /// <summary>Whether the log verified.</summary>
    public bool Verified => Log is not null;
}
