using Bam.Protocol.Sealed;

namespace Bam.Protocol.Client.Sealed;

/// <summary>
/// A sealed session the client opened and verified: the client end of its <see cref="SealedChannel"/>, when it expires,
/// and which host key signed it.
/// </summary>
public sealed class SealedSession : IDisposable
{
    /// <summary>Creates the session.</summary>
    /// <param name="channel">The client end of the channel. The session owns it.</param>
    /// <param name="expires">When the host stops accepting frames.</param>
    /// <param name="hostKeyFingerprint">The fingerprint of the host key that signed the transcript.</param>
    public SealedSession(SealedChannel channel, DateTimeOffset expires, string hostKeyFingerprint)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentException.ThrowIfNullOrEmpty(hostKeyFingerprint);
        Channel = channel;
        Expires = expires;
        HostKeyFingerprint = hostKeyFingerprint;
    }

    /// <summary>Gets the session id the host chose.</summary>
    public string SessionId => Channel.SessionId;

    /// <summary>Gets the client end of the channel: it seals requests and opens answers.</summary>
    public SealedChannel Channel { get; }

    /// <summary>Gets when the host stops accepting frames for this session.</summary>
    public DateTimeOffset Expires { get; }

    /// <summary>Gets the fingerprint of the host key that signed the session's transcript.</summary>
    public string HostKeyFingerprint { get; }

    /// <summary>Gets whether the session can still be used at <paramref name="now"/>: not ended and not expired.</summary>
    /// <param name="now">The current time.</param>
    /// <returns>True when frames may still be sent.</returns>
    public bool IsUsableAt(DateTimeOffset now)
    {
        return !Channel.Ended && now < Expires;
    }

    /// <summary>Ends the session and forgets its keys.</summary>
    public void Dispose()
    {
        Channel.Dispose();
    }
}
