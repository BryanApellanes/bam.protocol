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

    internal static readonly Uri Home = new Uri("https://dev.whoiam.example/");

    internal static RepositoryLevel HomeLevel() => new RepositoryLevel(ProcessModes.Dev, Home, Array.Empty<string>());

    internal static HttpAccountChainSource SourceWithHome(ScriptedRepository repository, ManualClock clock, HttpAccountChainSourceOptions? options = null) =>
        new HttpAccountChainSource(new HttpClient(repository), DevLevel(), HomeLevel(), new Bam.Encryption.DetachedSignatureVerifier(), options ?? new HttpAccountChainSourceOptions(), clock);

    /// <summary>Whether a request went to the home domain rather than the repository.</summary>
    internal static bool ToHome(HttpRequestMessage request) => request.RequestUri!.Host == Home.Host;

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

    internal static HttpResponseMessage Bytes(byte[] body) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    /// <summary>A 200 whose body is the given stream, sent after the headers.</summary>
    internal static HttpResponseMessage Streamed(Stream body) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };

    /// <summary>
    /// A second account's document: the refused vector that serves device x's valid genesis under the vector account,
    /// with its account id set to its own (device x's fingerprint), which makes it valid.
    /// </summary>
    internal static string OtherAccountDocument()
    {
        using JsonDocument vectors = Load();
        string json = vectors.RootElement.GetProperty("refusedDocuments").EnumerateArray()
            .Single(item => item.GetProperty("name").GetString()!.StartsWith("another account", StringComparison.Ordinal))
            .GetProperty("documentJson").GetString()!;
        System.Text.Json.Nodes.JsonObject document = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        document["accountId"] = document["keys"]![0]!["fingerprint"]!.GetValue<string>();
        return document.ToJsonString();
    }

    /// <summary>The account id of <see cref="OtherAccountDocument"/>.</summary>
    internal static string OtherAccountId()
    {
        using JsonDocument document = JsonDocument.Parse(OtherAccountDocument());
        return document.RootElement.GetProperty("accountId").GetString()!;
    }

    /// <summary>The envelope bytes of a vector document: what the cache counts against its budget.</summary>
    internal static long EnvelopeBytes(string documentJson)
    {
        using JsonDocument document = JsonDocument.Parse(documentJson);
        return document.RootElement.GetProperty("envelopes").EnumerateArray().Sum(item => (long)Convert.FromBase64String(item.GetString()!).Length);
    }

    /// <summary>The forked vector document: the same account, a different entry at seq 7.</summary>
    internal static string ForkedDocument()
    {
        using JsonDocument vectors = Load();
        return vectors.RootElement.GetProperty("forkedDocument").GetProperty("documentJson").GetString()!;
    }
}

/// <summary>
/// A body that sends <see cref="PrefixBytes"/> bytes and then either never finishes (until cancelled) or fails as a
/// dropped connection does.
/// </summary>
internal sealed class BrokenBodyStream : Stream
{
    private readonly bool _stall;
    private int _sent;

    internal BrokenBodyStream(bool stall)
    {
        _stall = stall;
    }

    internal const int PrefixBytes = 8;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_sent < PrefixBytes)
        {
            int count = Math.Min(PrefixBytes - _sent, buffer.Length);
            buffer.Span[..count].Fill((byte)'{');
            _sent += count;
            return count;
        }

        if (_stall)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }

        throw new IOException("The connection was reset.");
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// A repository whose answers the test releases one by one, in any order, so two lookups can overlap.
/// </summary>
internal sealed class GatedRepository : HttpMessageHandler
{
    private readonly List<TaskCompletionSource<HttpResponseMessage>> _pending = new List<TaskCompletionSource<HttpResponseMessage>>();
    private readonly SemaphoreSlim _arrived = new SemaphoreSlim(0);

    /// <summary>Waits until another request has arrived.</summary>
    internal void WaitForRequest()
    {
        if (!_arrived.Wait(TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException("No request arrived.");
        }
    }

    /// <summary>How many requests have arrived.</summary>
    internal int Arrived
    {
        get
        {
            lock (_pending)
            {
                return _pending.Count;
            }
        }
    }

    /// <summary>Answers the request that arrived in position <paramref name="index"/>.</summary>
    internal void Answer(int index, HttpResponseMessage response)
    {
        lock (_pending)
        {
            _pending[index].SetResult(response);
        }
    }

    /// <summary>Fails the request that arrived in position <paramref name="index"/> with <paramref name="exception"/>.</summary>
    internal void Fail(int index, Exception exception)
    {
        lock (_pending)
        {
            _pending[index].SetException(exception);
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        TaskCompletionSource<HttpResponseMessage> answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending)
        {
            _pending.Add(answer);
        }

        _arrived.Release();
        return answer.Task;
    }
}

/// <summary>A clock the tests move by hand.</summary>
/// <summary>
/// A clock tests move by hand. <see cref="Advance"/> lets time pass: the wall clock and the monotonic timestamp both
/// move forward. <see cref="MoveWallBy"/> sets the wall clock back or forward with no time passing, as a host's clock
/// change does; the timestamp doesn't move (bam.protocol#283).
/// </summary>
internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now;
    private long _elapsedTicks;

    internal ManualClock(DateTimeOffset now)
    {
        _now = now;
    }

    public override DateTimeOffset GetUtcNow() => _now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _elapsedTicks;

    internal void Advance(TimeSpan by)
    {
        if (by < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(by), by, "Time only passes forward; use MoveWallBy to set the wall clock back.");
        }

        _now += by;
        _elapsedTicks += by.Ticks;
    }

    internal void MoveWallBy(TimeSpan by)
    {
        _now += by;
    }

    /// <summary>Moves both clocks back, as a broken injected provider would; a real timestamp never does this.</summary>
    internal void BreakBackwardsBy(TimeSpan by)
    {
        _now -= by;
        _elapsedTicks -= by.Ticks;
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
