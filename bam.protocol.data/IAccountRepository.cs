using Bam.Protocol.Data.Server;

namespace Bam.Protocol;

public interface IAccountRepository
{
    ServerAccountData Save(ServerAccountData data);

    /// <summary>
    /// Deletes every server account for a profile handle, for account deletion (bam.useraccounts#41). Safe to call
    /// again: a repeat finds what is left.
    /// </summary>
    /// <param name="profileHandle">The profile handle the accounts were created for.</param>
    /// <returns>How many accounts were deleted; 0 when none were left.</returns>
    /// <exception cref="ArgumentException">The handle is null, empty or whitespace.</exception>
    /// <exception cref="InvalidOperationException">The store refused to delete an account.</exception>
    int DeleteByProfileHandle(string profileHandle);
}
