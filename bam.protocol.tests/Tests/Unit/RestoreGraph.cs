using System.Text.Json;

namespace Bam.Protocol.Tests.Unit;

/// <summary>
/// The test host's restore graph (its deps.json), for the guard tests that keep a light project light
/// (bam.protocol#333, bam.protocol#346). What a consuming app restores is the closure in deps.json, not the assemblies
/// the compiled code uses: a project reference brings its packages whether or not any type from it is used.
/// </summary>
internal static class RestoreGraph
{
    private static readonly string[] HeavyPrefixes = { "bam.data", "bam.storage" };

    private static readonly string[] DatabaseWords = { "sqlite", "sqlclient", "mysql", "npgsql", "oracle", "firebird", "mongodb" };

    /// <summary>Whether a library is a data, storage, protocol or database package a phone app shouldn't take.</summary>
    /// <param name="library">The library's name.</param>
    /// <returns>True for a heavy library.</returns>
    public static bool IsHeavy(string library)
    {
        string name = library.ToLowerInvariant();
        return HeavyPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)) || name == "bam.protocol"
            || DatabaseWords.Any(word => name.Contains(word, StringComparison.Ordinal));
    }

    /// <summary>Walks the test host's deps.json from a project's entry through every dependency, by library name.</summary>
    /// <param name="project">The project's library name.</param>
    /// <returns>Whether the project was found, and every library it restores.</returns>
    public static DependencyClosure Closure(string project)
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

    /// <summary>A project's restore closure.</summary>
    /// <param name="Found">Whether the project is in the graph.</param>
    /// <param name="Libraries">Every library it restores, sorted.</param>
    public sealed record DependencyClosure(bool Found, List<string> Libraries);
}
