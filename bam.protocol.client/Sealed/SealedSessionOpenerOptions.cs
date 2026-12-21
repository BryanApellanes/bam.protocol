namespace Bam.Protocol.Client.Sealed;

/// <summary>Settings for a <see cref="SealedSessionOpener"/> (spec/sealed-frames.md, sections 1 to 4).</summary>
public sealed class SealedSessionOpenerOptions
{
    /// <summary>
    /// Gets or sets the host's canonical origin, the audience line of the transcript. Null uses the host address's origin,
    /// written as <see cref="CanonicalRequest.CanonicalOrigin"/> writes it. Set it to the same value the decorator's
    /// proof audience uses. The transcript is always built from this value, never from anything the host sends.
    /// </summary>
    public string? Audience { get; set; }

    /// <summary>
    /// Gets the fingerprints (64 lower-case hex) of the host keys this client trusts, given by the host's operator out of
    /// band. When it is empty, the client accepts the keys the host publishes, which protects against someone who can
    /// read the traffic but not against someone who can stand in for the host.
    /// </summary>
    public ISet<string> PinnedHostKeys { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Gets or sets the path of the host-key endpoint. Defaults to <c>/actor/server-key</c>.</summary>
    public string ServerKeyPath { get; set; } = "/actor/server-key";

    /// <summary>Gets or sets the path of the session endpoint. Defaults to <c>/actor/session</c>.</summary>
    public string SessionPath { get; set; } = "/actor/session";

    /// <summary>
    /// Gets or sets the furthest ahead a session's expiry may be for this client to use it. The spec bounds a session by
    /// the bearer token's expiry and the host's session lifetime (30 minutes unless the host is configured otherwise;
    /// spec/sealed-frames.md section 2); this is the client's own cap on what it trusts, so a host can't hand it a
    /// session that outlives every rotation. Defaults to one hour, which leaves room for a host that lengthens its
    /// lifetime. Must be positive.
    /// </summary>
    public TimeSpan MaximumSessionLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets or sets how far the host's clock may be ahead of this one when the session's expiry is checked against
    /// <see cref="MaximumSessionLifetime"/>. Defaults to one minute.
    /// </summary>
    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets or sets the clock. Defaults to the system clock.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;
}
