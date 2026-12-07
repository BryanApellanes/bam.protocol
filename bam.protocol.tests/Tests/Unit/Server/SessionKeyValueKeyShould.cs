using Bam;
using Bam.Data.SQLite;
using Bam.Protocol.Data.Client;
using Bam.Protocol.Data.Server;
using Bam.Protocol.Data.Server.Dao.Repository;
using Bam.Test;

/// <summary>
/// Covers bam.protocol#129: a session's named value is keyed by its session and its name, so two sessions' values with
/// the same name neither share a key nor compare equal.
/// </summary>
[UnitTestMenu("Session key value key should")]
public class SessionKeyValueKeyShould : UnitTestMenuContainer
{
    [UnitTest]
    public void KeyAServerSessionValueBySessionAndName()
    {
        When.A<ServerSessionKeyValuePair>("is keyed in session 1 and compared with the same name in session 2 and in session 1",
            () => new ServerSessionKeyValuePair { ServerSessionId = 1, Key = "theme", Value = "dark" },
            value =>
            {
                ServerSessionKeyValuePair otherSession = new ServerSessionKeyValuePair { ServerSessionId = 2, Key = "theme", Value = "dark" };
                ServerSessionKeyValuePair sameSession = new ServerSessionKeyValuePair { ServerSessionId = 1, Key = "theme", Value = "light" };
                return new KeyOutcome(
                    value.CompositeKey != otherSession.CompositeKey && value.CompositeKeyId != otherSession.CompositeKeyId,
                    value.Equals(otherSession),
                    value.CompositeKey == sameSession.CompositeKey && value.CompositeKeyId == sameSession.CompositeKeyId,
                    value.Equals(sameSession));
            })
            .TheTest
            .ShouldPass<KeyOutcome>((because, outcome) => AssertKeys(because, outcome))
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeyAClientSessionValueBySessionAndName()
    {
        When.A<ClientSessionKeyValue>("is keyed in session 1 and compared with the same name in session 2 and in session 1",
            () => new ClientSessionKeyValue { ClientSessionDataId = 1, Key = "theme", Value = "dark" },
            value =>
            {
                ClientSessionKeyValue otherSession = new ClientSessionKeyValue { ClientSessionDataId = 2, Key = "theme", Value = "dark" };
                ClientSessionKeyValue sameSession = new ClientSessionKeyValue { ClientSessionDataId = 1, Key = "theme", Value = "light" };
                return new KeyOutcome(
                    value.CompositeKey != otherSession.CompositeKey && value.CompositeKeyId != otherSession.CompositeKeyId,
                    value.Equals(otherSession),
                    value.CompositeKey == sameSession.CompositeKey && value.CompositeKeyId == sameSession.CompositeKeyId,
                    value.Equals(sameSession));
            })
            .TheTest
            .ShouldPass<KeyOutcome>((because, outcome) => AssertKeys(because, outcome))
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void StoreDifferentKeysForTwoSessionsValuesWithTheSameName()
    {
        When.A<ServerSessionSchemaRepository>("saves two sessions that each hold a value named theme, then reloads them",
            () => new ServerSessionSchemaRepository
            {
                Database = new SQLiteDatabase(new FileInfo($"./.bam/tests/{nameof(StoreDifferentKeysForTwoSessionsValuesWithTheSameName)}.sqlite"))
            },
            repository =>
            {
                ServerSession first = new ServerSession { SessionId = 16.RandomLetters() };
                first.KeyValues.Add(new ServerSessionKeyValuePair { Key = "theme", Value = "dark" });
                ServerSession second = new ServerSession { SessionId = 16.RandomLetters() };
                second.KeyValues.Add(new ServerSessionKeyValuePair { Key = "theme", Value = "dark" });
                first = repository.Save(first);
                second = repository.Save(second);
                ServerSessionKeyValuePair? firstValue = repository.Retrieve<ServerSession>(first.Id)?.KeyValues.SingleOrDefault();
                ServerSessionKeyValuePair? secondValue = repository.Retrieve<ServerSession>(second.Id)?.KeyValues.SingleOrDefault();
                return new StoredOutcome(
                    firstValue?.ServerSessionId ?? 0,
                    secondValue?.ServerSessionId ?? 0,
                    firstValue?.CompositeKeyId ?? 0,
                    secondValue?.CompositeKeyId ?? 0);
            })
            .TheTest
            .ShouldPass<StoredOutcome>((because, outcome) =>
            {
                because.ItsTrue($"each stored value belongs to its own session ({outcome.FirstSession}, {outcome.SecondSession})",
                    outcome.FirstSession != 0 && outcome.SecondSession != 0 && outcome.FirstSession != outcome.SecondSession);
                because.ItsTrue($"their keys differ ({outcome.FirstKey}, {outcome.SecondKey})",
                    outcome.FirstKey != 0 && outcome.FirstKey != outcome.SecondKey);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static void AssertKeys(Bam.Test.Because because, KeyOutcome outcome)
    {
        because.ItsTrue("the same name in another session has a different key", outcome.OtherSessionKeyDiffers);
        because.ItsFalse("is not equal either", outcome.OtherSessionEquals);
        because.ItsTrue("the same name in the same session has the same key", outcome.SameSessionKeyMatches);
        because.ItsTrue("is equal too", outcome.SameSessionEquals);
    }

    private sealed record KeyOutcome(bool OtherSessionKeyDiffers, bool OtherSessionEquals, bool SameSessionKeyMatches, bool SameSessionEquals);

    private sealed record StoredOutcome(ulong FirstSession, ulong SecondSession, ulong FirstKey, ulong SecondKey);
}
