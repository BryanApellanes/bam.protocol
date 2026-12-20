using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Bam.Encryption;
using Bam.Protocol.Accounts;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// What the key history tests share: spec/vectors/key-history.json, a scripted repository and a clock the tests move.
/// </summary>
internal static class KeyHistoryFixture
{
    internal static readonly Uri Repository = new Uri("https://dev.keys.example/");

    internal static JsonDocument Load() => JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "vectors", "key-history.json")));

    internal static string AccountId()
    {
        using JsonDocument vectors = Load();
        return vectors.RootElement.GetProperty("accountId").GetString()!;
    }

    /// <summary>The vector document at a head seq.</summary>
    internal static string DocumentAt(long headSeq)
    {
        using JsonDocument vectors = Load();
        return vectors.RootElement.GetProperty("documents").EnumerateArray()
            .Single(item => item.GetProperty("headSeq").GetInt64() == headSeq)
            .GetProperty("documentJson").GetString()!;
    }

    internal static RepositoryLevel DevLevel() => new RepositoryLevel(ProcessModes.Dev, Repository, Array.Empty<string>());

    internal static HttpAccountChainSource Source(ScriptedRepository repository, ManualClock clock, HttpAccountChainSourceOptions? options = null) =>
        new HttpAccountChainSource(new HttpClient(repository), DevLevel(), new DetachedSignatureVerifier(), options ?? new HttpAccountChainSourceOptions(), clock);

    internal static HttpResponseMessage Json(string json, string? etag = null)
    {
        HttpResponseMessage response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (etag is not null)
        {
            response.Headers.ETag = new EntityTagHeaderValue(etag);
        }

        return response;
    }

    internal static HttpResponseMessage Status(HttpStatusCode status) => new HttpResponseMessage(status);
}

/// <summary>A clock the tests move by hand.</summary>
internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now;

    internal ManualClock(DateTimeOffset now)
    {
        _now = now;
    }

    public override DateTimeOffset GetUtcNow() => _now;

    internal void Advance(TimeSpan by)
    {
        _now += by;
    }
}

/// <summary>
/// Stands in for a key repository: answers each request with the next scripted answer (the last one repeats) and
/// records what was asked. An answer of null throws <see cref="HttpRequestException"/>, as an unreachable host does.
/// </summary>
internal sealed class ScriptedRepository : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage?>> _answers = new Queue<Func<HttpRequestMessage, HttpResponseMessage?>>();
    private readonly List<SeenRequest> _seen = new List<SeenRequest>();
    private Func<HttpRequestMessage, HttpResponseMessage?>? _last;

    internal IReadOnlyList<SeenRequest> Seen => _seen;

    internal ScriptedRepository Then(Func<HttpRequestMessage, HttpResponseMessage?> answer)
    {
        _answers.Enqueue(answer);
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _seen.Add(new SeenRequest(request.RequestUri!, string.Join(",", request.Headers.IfNoneMatch.Select(tag => tag.Tag))));
        _last = _answers.Count > 0 ? _answers.Dequeue() : _last;
        HttpResponseMessage? response = _last?.Invoke(request);
        return response is null ? throw new HttpRequestException("The repository is unreachable.") : Task.FromResult(response);
    }
}

/// <summary>One request the scripted repository saw.</summary>
/// <param name="Uri">Where it went.</param>
/// <param name="IfNoneMatch">The entity tags it sent, comma-separated.</param>
internal sealed record SeenRequest(Uri Uri, string IfNoneMatch);
