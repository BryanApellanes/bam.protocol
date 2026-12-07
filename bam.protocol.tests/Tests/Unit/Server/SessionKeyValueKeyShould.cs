using System.Data;
using System.Data.Common;
using Bam;
using Bam.Data;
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
        When.A<ServerSessionSchemaRepository>("saves two sessions that each hold a value named theme to a fresh database, then reads the stored value keys",
            () => new ServerSessionSchemaRepository
            {
                Database = new SQLiteDatabase(Path.Combine(Path.GetTempPath(), "bam_protocol_tests", Guid.NewGuid().ToString()), "SessionKeyValueKey")
            },
            repository =>
            {
                try
                {
                    ServerSession first = new ServerSession { SessionId = 16.RandomLetters() };
                    first.KeyValues.Add(new ServerSessionKeyValuePair { Key = "theme", Value = "dark" });
                    ServerSession second = new ServerSession { SessionId = 16.RandomLetters() };
                    second.KeyValues.Add(new ServerSessionKeyValuePair { Key = "theme", Value = "dark" });
                    first = repository.Save(first);
                    second = repository.Save(second);

                    // The stored columns, not the reloaded objects: CompositeKeyId recomputes on read, so only the row
                    // shows the key that was written.
                    DataTable rows = ((SQLiteDatabase)repository.Database).GetDataTableFromReader(
                        "SELECT ServerSessionId, CompositeKey, CompositeKeyId FROM ServerSessionKeyValuePair ORDER BY ServerSessionId", Array.Empty<DbParameter>());
                    StoredKey[] stored = rows.Rows.Cast<DataRow>()
                        .Select(row => new StoredKey(
                            Convert.ToUInt64(row["ServerSessionId"]),
                            Convert.ToString(row["CompositeKey"]) ?? string.Empty,
                            // A ulong column is stored as a long offset by long.MinValue (Dao.MapUlongToLong).
                            Dao.MapLongToUlong(Convert.ToInt64(row["CompositeKeyId"]))))
                        .ToArray();
                    return new StoredOutcome(stored, Expected(first.Id), Expected(second.Id));
                }
                finally
                {
                    Cleanup(repository);
                }
            })
            .TheTest
            .ShouldPass<StoredOutcome>((because, outcome) =>
            {
                because.ItsTrue($"two values are stored ({outcome.Stored.Length})", outcome.Stored.Length == 2);
                if (outcome.Stored.Length == 2)
                {
                    because.ItsTrue($"the first stored key is the one its session gives ({outcome.Stored[0]} vs {outcome.ExpectedFirst})", outcome.Stored[0] == outcome.ExpectedFirst);
                    because.ItsTrue($"so is the second ({outcome.Stored[1]} vs {outcome.ExpectedSecond})", outcome.Stored[1] == outcome.ExpectedSecond);
                    because.ItsTrue("the two stored keys differ",
                        outcome.Stored[0].CompositeKey != outcome.Stored[1].CompositeKey && outcome.Stored[0].CompositeKeyId != outcome.Stored[1].CompositeKeyId);
                }
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static StoredKey Expected(ulong sessionId)
    {
        ServerSessionKeyValuePair value = new ServerSessionKeyValuePair { ServerSessionId = sessionId, Key = "theme" };
        return new StoredKey(sessionId, value.CompositeKey, value.CompositeKeyId);
    }

    private static void Cleanup(ServerSessionSchemaRepository repository)
    {
        try
        {
            string directory = Path.GetDirectoryName((repository.Database as SQLiteDatabase)?.DatabaseFile?.FullName) ?? string.Empty;
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
        catch (IOException)
        {
            // best effort: SQLite may still hold the file briefly
        }
    }

    private static void AssertKeys(Bam.Test.Because because, KeyOutcome outcome)
    {
        because.ItsTrue("the same name in another session has a different key", outcome.OtherSessionKeyDiffers);
        because.ItsFalse("is not equal either", outcome.OtherSessionEquals);
        because.ItsTrue("the same name in the same session has the same key", outcome.SameSessionKeyMatches);
        because.ItsTrue("is equal too", outcome.SameSessionEquals);
    }

    private sealed record KeyOutcome(bool OtherSessionKeyDiffers, bool OtherSessionEquals, bool SameSessionKeyMatches, bool SameSessionEquals);

    private sealed record StoredKey(ulong SessionId, string CompositeKey, ulong CompositeKeyId);

    private sealed record StoredOutcome(StoredKey[] Stored, StoredKey ExpectedFirst, StoredKey ExpectedSecond);
}
