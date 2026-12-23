namespace Bam.Protocol.Data;

/// <summary>
/// Thrown when an agent registration names a handle another agent already has (bam.protocol#294). Certificates and key
/// sets are found by handle, so two agents with one handle would share a key and a certificate.
/// </summary>
public class AgentHandleTakenException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AgentHandleTakenException"/> class.
    /// </summary>
    /// <param name="handle">The handle that's taken.</param>
    public AgentHandleTakenException(string handle)
        : base("That agent handle is taken.")
    {
        Handle = handle;
    }

    /// <summary>
    /// Gets the handle that's taken.
    /// </summary>
    public string Handle { get; }
}
