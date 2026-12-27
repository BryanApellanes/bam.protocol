using System.Reflection;
using Bam.Protocol.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// The account key chain's own assembly (bam.protocol#333): an app can use the chain without bam.protocol's data,
/// storage and server layers, which bring native database drivers an Android build can't take.
/// </summary>
[UnitTestMenu("AccountKey Assembly Should", Selector = "akas")]
public class AccountKeyAssemblyShould : UnitTestMenuContainer
{
    [UnitTest]
    public void ReferenceNoDataStorageOrProtocolAssembly()
    {
        When.A<AccountKeyAssemblyShould>("reads what the chain's assembly references, and where the chain's types live",
            () => this,
            _ =>
            {
                Assembly chain = typeof(AccountKeyChainVerifier).Assembly;
                List<string> references = chain.GetReferencedAssemblies().Select(name => name.Name ?? string.Empty).ToList();
                List<string> heavy = references.Where(name => name.StartsWith("bam.data", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("bam.storage", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("bam.protocol", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("SQLite", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("SqlClient", StringComparison.OrdinalIgnoreCase)).ToList();
                List<string> elsewhere = new[]
                {
                    typeof(AccountKeyChainAppender), typeof(AccountKeyEnvelopeCodec), typeof(AccountKeyEntryCodec), typeof(AccountKeyDerSignature),
                    typeof(AccountKeyChain), typeof(AccountKeyState), typeof(AccountChainRef), typeof(KeyHistoryDocument)
                }.Where(type => type.Assembly != chain).Select(type => type.Name).ToList();
                RestoreGraph.DependencyClosure closure = RestoreGraph.Closure("bam.protocol.accounts");
                List<string> heavyInClosure = closure.Libraries.Where(RestoreGraph.IsHeavy).ToList();
                return new AssemblyOutcome(chain.GetName().Name ?? string.Empty, heavy, elsewhere, typeof(AccountChainRefCodec).Assembly.GetName().Name ?? string.Empty,
                    closure.Found, closure.Libraries.Count, heavyInClosure);
            })
            .TheTest
            .ShouldPass<AssemblyOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the chain has its own assembly ({outcome.Name})", outcome.Name == "bam.protocol.accounts");
                because.ItsTrue($"which references no data, storage, database or bam.protocol assembly ({string.Join(", ", outcome.Heavy)})", outcome.Heavy.Count == 0);
                because.ItsTrue($"the chain's types all live there, AccountKeyDerSignature included ({string.Join(", ", outcome.Elsewhere)})", outcome.Elsewhere.Count == 0);
                because.ItsTrue($"the certificate codec stays in bam.protocol ({outcome.CodecAssembly})", outcome.CodecAssembly == "bam.protocol");
                // What a consuming app restores is the closure in deps.json, not the assemblies the compiled code uses: a
                // project reference brings its packages (SQLite's native interop, bam.protocol#333) whether or not any
                // type from it is used.
                because.ItsTrue($"the restore graph has the project ({outcome.ClosureFound}, {outcome.ClosureSize} libraries)", outcome.ClosureFound && outcome.ClosureSize > 1);
                because.ItsTrue($"and nothing it restores is a data, storage, protocol or database package ({string.Join(", ", outcome.HeavyInClosure)})", outcome.HeavyInClosure.Count == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private sealed record AssemblyOutcome(string Name, List<string> Heavy, List<string> Elsewhere, string CodecAssembly, bool ClosureFound, int ClosureSize, List<string> HeavyInClosure);
}
