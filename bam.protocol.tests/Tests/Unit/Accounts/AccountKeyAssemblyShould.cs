using System.Reflection;
using System.Text.Json;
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
                DependencyClosure closure = Closure("bam.protocol.accounts");
                List<string> heavyInClosure = closure.Libraries.Where(IsHeavy).ToList();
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

    private static readonly string[] HeavyPrefixes = { "bam.data", "bam.storage" };

    private static readonly string[] DatabaseWords = { "sqlite", "sqlclient", "mysql", "npgsql", "oracle", "firebird" };

    private static bool IsHeavy(string library)
    {
        string name = library.ToLowerInvariant();
        return HeavyPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)) || name == "bam.protocol"
            || DatabaseWords.Any(word => name.Contains(word, StringComparison.Ordinal));
    }

    // Walks the test host's deps.json from a project's entry through every dependency, by library name.
    private static DependencyClosure Closure(string project)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "bam.protocol.tests.deps.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        Dictionary<string, List<string>> graph = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty target in document.RootElement.GetProperty("targets").EnumerateObject())
        {
            foreach (JsonProperty library in target.Value.EnumerateObject())
            {
                string name = library.Name.Split('/')[0];
                List<string> dependencies = library.Value.TryGetProperty("dependencies", out JsonElement deps)
                    ? deps.EnumerateObject().Select(dependency => dependency.Name).ToList()
                    : new List<string>();
                graph[name] = graph.TryGetValue(name, out List<string>? known) ? known.Union(dependencies, StringComparer.OrdinalIgnoreCase).ToList() : dependencies;
            }
        }
        if (!graph.ContainsKey(project))
        {
            return new DependencyClosure(false, new List<string>());
        }
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { project };
        Queue<string> pending = new Queue<string>(new[] { project });
        while (pending.Count > 0)
        {
            foreach (string dependency in graph.TryGetValue(pending.Dequeue(), out List<string>? next) ? next : new List<string>())
            {
                if (seen.Add(dependency))
                {
                    pending.Enqueue(dependency);
                }
            }
        }
        seen.Remove(project);
        return new DependencyClosure(true, seen.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private sealed record DependencyClosure(bool Found, List<string> Libraries);

    private sealed record AssemblyOutcome(string Name, List<string> Heavy, List<string> Elsewhere, string CodecAssembly, bool ClosureFound, int ClosureSize, List<string> HeavyInClosure);
}
