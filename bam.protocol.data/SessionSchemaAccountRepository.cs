using Bam.Protocol;
using Bam.Protocol.Data.Server;
using Bam.Protocol.Data.Server.Dao.Repository;

namespace Bam.Protocol.Data;

public class SessionSchemaAccountRepository : IAccountRepository
{
    private readonly ServerSessionSchemaRepository _repository;

    public SessionSchemaAccountRepository(ServerSessionSchemaRepository repository)
    {
        _repository = repository;
    }

    public ServerAccountData Save(ServerAccountData data)
    {
        return (ServerAccountData)_repository.Save((object)data)!;
    }

    /// <inheritdoc />
    public int DeleteByProfileHandle(string profileHandle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileHandle);
        List<ServerAccountData> accounts = _repository.ServerAccountDatasWhere(c => c.ProfileHandle == profileHandle).ToList();
        foreach (ServerAccountData account in accounts)
        {
            if (!_repository.Delete(account))
            {
                throw new InvalidOperationException($"The session store refused to delete server account {account.Uuid}.");
            }
        }

        return accounts.Count;
    }
}
