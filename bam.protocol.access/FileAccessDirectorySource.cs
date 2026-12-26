using System.Text;

namespace Bam.Protocol.Access;

/// <summary>
/// What a host knows about its directory right now. <see cref="Directory"/> is null when there's no verified copy to
/// use: never loaded, refused, rolled back, or unreadable for longer than the grace period. Callers fail closed then,
/// falling back to the host's owner pin (design Q10).
/// </summary>
/// <param name="Directory">The verified directory, or null.</param>
/// <param name="VerifiedAt">When the copy in use was last verified, or null.</param>
/// <param name="Problem">Why there's no directory, or what went wrong on the last refresh while the grace period lasts; null when fine.</param>
public sealed record AccessDirectorySnapshot(AccessDirectory? Directory, DateTimeOffset? VerifiedAt, string? Problem);

/// <summary>Loads and refreshes a level's access directory (bam.protocol#242).</summary>
public interface IAccessDirectorySource
{
    /// <summary>The directory to check against now, refreshed when it's due.</summary>
    AccessDirectorySnapshot Current { get; }
}

/// <summary>Where and how a <see cref="FileAccessDirectorySource"/> reads its log.</summary>
public sealed class FileAccessDirectoryOptions
{
    /// <summary>The log file: one envelope per line, base64url without padding (<see cref="AccessLogFile"/>).</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>The level this host runs at; required, with no default.</summary>
    public string Level { get; set; } = string.Empty;

    /// <summary>How often the file is read again (design Q4: 30 seconds).</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the last verified copy keeps serving when the file can't be read (design: 10 minutes).</summary>
    public TimeSpan GracePeriod { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The most statements accepted.</summary>
    public int MaximumStatements { get; set; } = AccessStatementLog.DefaultMaximumStatements;
}

/// <summary>
/// An <see cref="IAccessDirectorySource"/> over a file, for dev and test (design Q7). Each refresh re-verifies the whole
/// log from genesis. It fails closed:
/// <list type="bullet">
/// <item>a log that doesn't verify gives no directory at once, so a tampered or re-ordered file can't be used;</item>
/// <item>a log that doesn't extend the one in use (fewer statements, or a different history) gives no directory, so
/// replaying an older file can't bring back a removed member;</item>
/// <item>a file that can't be read keeps the last verified copy only for <see cref="FileAccessDirectoryOptions.GracePeriod"/>.</item>
/// </list>
/// </summary>
public sealed class FileAccessDirectorySource : IAccessDirectorySource
{
    private readonly FileAccessDirectoryOptions _options;
    private readonly TimeProvider _clock;
    private readonly object _lock = new object();
    private AccessDirectory? _verified;
    private DateTimeOffset? _verifiedAt;
    private DateTimeOffset? _lastRead;
    private string? _problem;
    private bool _poisoned;

    /// <summary>Reads the file described by <paramref name="options"/>.</summary>
    /// <param name="options">The file, level and timings.</param>
    /// <param name="clock">The clock; <see cref="TimeProvider.System"/> in production.</param>
    /// <exception cref="ArgumentException">The path is empty or the level isn't dev, test or prod.</exception>
    public FileAccessDirectorySource(FileAccessDirectoryOptions options, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        if (string.IsNullOrWhiteSpace(options.Path) || !AccessDirectoryLevel.IsValid(options.Level))
        {
            throw new ArgumentException("An access directory file needs a path and a level (dev, test or prod).", nameof(options));
        }
        _options = options;
        _clock = clock;
    }

    /// <inheritdoc />
    public AccessDirectorySnapshot Current
    {
        get
        {
            lock (_lock)
            {
                DateTimeOffset now = _clock.GetUtcNow();
                if (_lastRead is null || now - _lastRead.Value >= _options.RefreshInterval)
                {
                    Refresh(now);
                }
                return new AccessDirectorySnapshot(_poisoned ? null : _verified, _poisoned ? null : _verifiedAt, _problem);
            }
        }
    }

    private void Refresh(DateTimeOffset now)
    {
        _lastRead = now;
        IReadOnlyList<byte[]> envelopes;
        try
        {
            envelopes = AccessLogFile.Read(_options.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            bool stale = _verifiedAt is null || now - _verifiedAt.Value > _options.GracePeriod;
            _problem = $"The access directory file can't be read ({ex.GetType().Name}){(stale ? "; no verified copy is in date" : "; the last verified copy serves until the grace period ends")}.";
            if (stale)
            {
                _verified = null;
                _verifiedAt = null;
            }
            return;
        }
        AccessLogResult loaded = AccessStatementLog.Load(envelopes, _options.Level, _options.MaximumStatements);
        if (!loaded.Verified)
        {
            Poison($"The access directory doesn't verify: {loaded.Refusal!.Code} at seq {loaded.Refusal.Seq}: {loaded.Refusal.Message}");
            return;
        }
        AccessDirectory next = loaded.Log!.Directory;
        if (_verified is not null && !Extends(loaded.Log, _verified))
        {
            Poison("The access directory file doesn't extend the copy in use: it has fewer statements or a different history.");
            return;
        }
        _verified = next;
        _verifiedAt = now;
        _poisoned = false;
        _problem = null;
    }

    // A refused or rolled-back log is a sign of tampering, so nothing is served until a log that verifies and extends
    // the last good copy appears.
    private void Poison(string problem)
    {
        _poisoned = true;
        _problem = problem;
    }

    private static bool Extends(AccessStatementLog log, AccessDirectory current)
    {
        if (log.Directory.Count < current.Count)
        {
            return false;
        }
        return current.Count == 0 || AccessEnvelopeCodec.Hash(log.Envelopes[(int)current.Count - 1]) == current.Head;
    }
}

/// <summary>The text file a log is kept in: one envelope per line, base64url without padding, lines ended by a line feed.</summary>
public static class AccessLogFile
{
    /// <summary>Writes a log's envelopes to a file, replacing it.</summary>
    /// <param name="path">The file.</param>
    /// <param name="envelopes">The encoded envelopes, from genesis.</param>
    public static void Write(string path, IEnumerable<byte[]> envelopes)
    {
        ArgumentNullException.ThrowIfNull(envelopes);
        StringBuilder text = new StringBuilder();
        foreach (byte[] envelope in envelopes)
        {
            text.Append(Base64Url(envelope)).Append('\n');
        }
        File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
    }

    /// <summary>Reads a log's envelopes from a file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The encoded envelopes.</returns>
    /// <exception cref="FormatException">A line isn't base64url in its one spelling.</exception>
    /// <exception cref="IOException">The file can't be read.</exception>
    public static IReadOnlyList<byte[]> Read(string path)
    {
        string text = File.ReadAllText(path, new UTF8Encoding(false, true));
        List<byte[]> envelopes = new List<byte[]>();
        foreach (string line in text.Split('\n'))
        {
            if (line.Length == 0)
            {
                continue;
            }
            byte[] bytes = FromBase64Url(line);
            if (Base64Url(bytes) != line)
            {
                throw new FormatException("A line isn't base64url without padding in its one spelling.");
            }
            envelopes.Add(bytes);
        }
        return envelopes;
    }

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        if (text.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            throw new FormatException("A line has a character base64url doesn't use.");
        }
        string padded = text.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
        return Convert.FromBase64String(padded);
    }
}
