namespace Bam.Protocol.Client.Enrollment;

/// <summary>Settings for an <see cref="ActorEnrollmentClient"/>.</summary>
public sealed class ActorEnrollmentClientOptions
{
    /// <summary>
    /// Gets or sets the path the enrollment endpoints are under, resolved against the host's origin (any path in the
    /// host address is ignored); <c>register</c>, <c>challenge</c> and <c>confirm</c> are resolved against it in turn.
    /// The default is <c>/actor/</c>. For a host served under <c>https://gateway.test/app/</c>, set <c>app/actor/</c> or
    /// <c>/app/actor/</c>. It must resolve to the host's own origin.
    /// </summary>
    public string EnrollmentPath { get; set; } = "/actor/";
}
