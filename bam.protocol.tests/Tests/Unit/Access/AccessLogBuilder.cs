using System.Security.Cryptography;
using Bam.Protocol.Access;

namespace Bam.Protocol.Tests.Unit.Access;

/// <summary>A signing key and the actor ref it stands for.</summary>
internal sealed class TestSigner : IDisposable
{
    public TestSigner(string handle)
    {
        Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Fingerprint = AccessStatementSigner.FingerprintOf(Key);
        Actor = MemberRef.Actor(handle, Fingerprint);
    }

    public ECDsa Key { get; }

    public string Fingerprint { get; }

    public MemberRef Actor { get; }

    public void Dispose() => Key.Dispose();
}

/// <summary>Builds a log statement by statement, signing each with the key given.</summary>
internal sealed class AccessLogBuilder
{
    public AccessLogBuilder(TestSigner owner, string level = AccessDirectoryLevel.Dev)
    {
        Log = AccessStatementLog.Empty(level);
        Time = 1_760_000_000;
        Require(Add(AccessChange.Genesis(owner.Actor), owner));
    }

    public AccessStatementLog Log { get; }

    public long Time { get; set; }

    public AccessDirectory Directory => Log.Directory;

    /// <summary>Signs the next statement without appending it.</summary>
    public byte[] Sign(AccessChange change, TestSigner signer) => AccessStatementSigner.Sign(Log.Next(change, signer.Fingerprint, Time++), signer.Key);

    /// <summary>Signs and appends the next statement.</summary>
    public AccessVerification Add(AccessChange change, TestSigner signer) => Log.Append(Sign(change, signer));

    /// <summary>Signs and appends, failing the test when it's refused.</summary>
    public AccessLogBuilder Must(AccessChange change, TestSigner signer)
    {
        Require(Add(change, signer));
        return this;
    }

    /// <summary>The refusal code of appending, or "ok".</summary>
    public string Try(AccessChange change, TestSigner signer) => Describe(Add(change, signer));

    public static string Describe(AccessVerification verification) => verification is AccessVerification.Refused refused ? refused.Code.ToString() : "ok";

    public static string Describe(AccessLogResult result) => result.Verified ? "ok" : result.Refusal!.Code + "@" + result.Refusal.Seq;

    private static void Require(AccessVerification verification)
    {
        if (verification is AccessVerification.Refused refused)
        {
            throw new InvalidOperationException($"The builder's statement was refused: {refused.Code} at {refused.Seq}: {refused.Message}");
        }
    }
}

/// <summary>A clock the test moves.</summary>
internal sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Now.UtcTicks;
}
