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

    /// <summary>The level this host runs at: dev or test, since prod doesn't load from a file (design Q7). Required, with no default.</summary>
    public string Level { get; set; } = string.Empty;

    /// <summary>The fingerprint of the owner's key, which must have signed the log's genesis: the host's owner pin.
    /// Required, with no default, so a log someone else started is never trusted.</summary>
    public string Owner { get; set; } = string.Empty;

    /// <summary>How often the file is read again (design Q4: 30 seconds).</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the last verified copy keeps serving when the file can't be read (design: 10 minutes).</summary>
    public TimeSpan GracePeriod { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The most statements accepted.</summary>
    public int MaximumStatements { get; set; } = AccessStatementLog.DefaultMaximumStatements;
}

/// <summary>
/// An <see cref="IAccessDirectorySource"/> over a file, for dev and test (design Q7). A changed file is re-verified from
/// genesis, against the owner in <see cref="FileAccessDirectoryOptions.Owner"/>; an unchanged one isn't verified again.
/// It fails closed:
/// <list type="bullet">
/// <item>a log that doesn't verify, or a file whose content can't be decoded, gives no directory at once, so a tampered
/// or re-ordered file can't be used;</item>
/// <item>a log that doesn't extend the last one verified (fewer statements, or a different history) gives no
/// directory, so replaying an older file can't bring back a removed member. That check holds even after the grace
/// period ends; it's kept in memory only, so a restarted host accepts any log that verifies, as
/// <c>HttpAccountChainSource</c> does;</item>
/// <item>a file that can't be read keeps the last verified copy only for <see cref="FileAccessDirectoryOptions.GracePeriod"/>.</item>
/// </list>
/// Timing uses the clock's monotonic timestamp, so setting the wall clock back doesn't delay a refresh.
/// </summary>
public sealed class FileAccessDirectorySource : IAccessDirectorySource
{
    private readonly FileAccessDirectoryOptions _options;
    private readonly TimeProvider _clock;
    private readonly object _lock = new object();
    private AccessDirectory? _verified;
    private DateTimeOffset? _verifiedAt;
    private long? _verifiedTimestamp;
    private long? _lastReadTimestamp;
    private string? _problem;
    private bool _poisoned;
    private long _anchorCount;
    private string? _anchorHead;
    private string? _verifiedFileHash;
    private string? _refusedFileHash;

    /// <summary>Reads the file described by <paramref name="options"/>.</summary>
    /// <param name="options">The file, level, owner and timings.</param>
    /// <param name="clock">The clock; <see cref="TimeProvider.System"/> in production.</param>
    /// <exception cref="ArgumentException">The path is empty, the level isn't dev or test, or the owner isn't a fingerprint.</exception>
    public FileAccessDirectorySource(FileAccessDirectoryOptions options, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        if (string.IsNullOrWhiteSpace(options.Path) || options.Level is not (AccessDirectoryLevel.Dev or AccessDirectoryLevel.Test))
        {
            throw new ArgumentException("An access directory file needs a path and a level, dev or test; prod doesn't load from a file.", nameof(options));
        }
        if (options.Owner is null || !AccessText.IsHex64(options.Owner))
        {
            throw new ArgumentException("An access directory file needs the owner's key fingerprint (64 lowercase hex).", nameof(options));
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
                long now = _clock.GetTimestamp();
                if (_lastReadTimestamp is null || _clock.GetElapsedTime(_lastReadTimestamp.Value, now) >= _options.RefreshInterval)
                {
                    _lastReadTimestamp = now;
                    try
                    {
                        Refresh(now);
                    }
                    catch (Exception ex)
                    {
                        // Refresh shouldn't throw; if it does, serve nothing rather than a copy whose state is unknown.
                        Poison($"The access directory couldn't be refreshed ({ex.GetType().Name}).");
                    }
                }
                return new AccessDirectorySnapshot(_poisoned ? null : _verified, _poisoned ? null : _verifiedAt, _problem);
            }
        }
    }

    private void Refresh(long now)
    {
        byte[] content;
        try
        {
            content = File.ReadAllBytes(_options.Path);
        }
        catch (Exception ex)
        {
            Unreadable(now, ex);
            return;
        }
        string fileHash = AccessText.Sha256Hex(content);
        if (fileHash == _refusedFileHash)
        {
            return;
        }
        if (fileHash == _verifiedFileHash && !_poisoned)
        {
            Verified(_verified!, now, fileHash);
            return;
        }
        IReadOnlyList<byte[]> envelopes;
        try
        {
            envelopes = AccessLogFile.Parse(content);
        }
        catch (FormatException ex)
        {
            Refused(fileHash, $"The access directory file can't be decoded: {ex.Message}");
            return;
        }
        AccessLogResult loaded = AccessStatementLog.Load(envelopes, _options.Level, _options.Owner, _options.MaximumStatements);
        if (!loaded.Verified)
        {
            Refused(fileHash, $"The access directory doesn't verify: {loaded.Refusal!.Code} at seq {loaded.Refusal.Seq}: {loaded.Refusal.Message}");
            return;
        }
        AccessStatementLog log = loaded.Log!;
        if (log.Directory.Count < _anchorCount || (_anchorHead is not null && log.HashAt(_anchorCount - 1) != _anchorHead))
        {
            Refused(fileHash, "The access directory file doesn't extend the last verified copy: it has fewer statements or a different history.");
            return;
        }
        _anchorCount = log.Directory.Count;
        _anchorHead = log.Directory.Head;
        Verified(log.Directory, now, fileHash);
    }

    private void Verified(AccessDirectory directory, long now, string fileHash)
    {
        _verified = directory;
        _verifiedAt = _clock.GetUtcNow();
        _verifiedTimestamp = now;
        _verifiedFileHash = fileHash;
        _refusedFileHash = null;
        _poisoned = false;
        _problem = null;
    }

    // The file couldn't be read at all: keep the last verified copy for the grace period. The rollback anchor stays.
    private void Unreadable(long now, Exception ex)
    {
        bool stale = _verifiedTimestamp is null || _clock.GetElapsedTime(_verifiedTimestamp.Value, now) > _options.GracePeriod;
        if (!_poisoned)
        {
            // While a refused file is the latest seen, nothing is served and its refusal stays the reason given.
            _problem = $"The access directory file can't be read ({ex.GetType().Name}){(stale ? "; no verified copy is in date" : "; the last verified copy serves until the grace period ends")}.";
        }
        if (stale)
        {
            _verified = null;
            _verifiedAt = null;
            _verifiedTimestamp = null;
            _verifiedFileHash = null;
        }
    }

    // A refused, undecodable or rolled-back log is a sign of tampering, so nothing is served until a log that verifies
    // and extends the last good copy appears. The same bytes aren't verified again.
    private void Refused(string fileHash, string problem)
    {
        _refusedFileHash = fileHash;
        Poison(problem);
    }

    private void Poison(string problem)
    {
        _poisoned = true;
        _problem = problem;
    }
}

/// <summary>The text file a log is kept in: one envelope per line, base64url without padding, lines ended by a line feed.</summary>
public static class AccessLogFile
{
    /// <summary>Writes a log's envelopes to a file, replacing it. The text is written to a temporary file beside it and
    /// moved into place, so a reader sees the old log or the new one, never part of one.</summary>
    /// <param name="path">The file.</param>
    /// <param name="envelopes">The encoded envelopes, from genesis.</param>
    public static void Write(string path, IEnumerable<byte[]> envelopes)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(envelopes);
        StringBuilder text = new StringBuilder();
        foreach (byte[] envelope in envelopes)
        {
            text.Append(Base64Url(envelope)).Append('\n');
        }
        string full = System.IO.Path.GetFullPath(path);
        string temporary = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(full)!, "." + System.IO.Path.GetFileName(full) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, text.ToString(), new UTF8Encoding(false));
            File.Move(temporary, full, true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>Reads a log's envelopes from a file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The encoded envelopes.</returns>
    /// <exception cref="FormatException">The file isn't UTF-8, or a line isn't base64url in its one spelling.</exception>
    /// <exception cref="IOException">The file can't be read.</exception>
    public static IReadOnlyList<byte[]> Read(string path) => Parse(File.ReadAllBytes(path));

    /// <summary>Decodes a log file's content.</summary>
    /// <param name="content">The file's bytes.</param>
    /// <returns>The encoded envelopes.</returns>
    /// <exception cref="FormatException">The content isn't UTF-8, or a line isn't base64url in its one spelling.</exception>
    public static IReadOnlyList<byte[]> Parse(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(content);
        }
        catch (DecoderFallbackException ex)
        {
            throw new FormatException("The file isn't UTF-8.", ex);
        }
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
