namespace Bam.Protocol.Data;

/// <summary>
/// Thrown when an organization is saved or registered under a handle a deleted organization held (bam.protocol#345).
/// Groups, grants and links elsewhere may still name the handle, so it is never registered again, in any case. Check
/// first with <see cref="IProfileManager.IsRetiredOrganizationHandle"/>.
/// </summary>
public class OrganizationHandleRetiredException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="OrganizationHandleRetiredException"/> class.
    /// </summary>
    /// <param name="handle">The retired handle.</param>
    public OrganizationHandleRetiredException(string handle)
        : base($"The handle '{handle}' belonged to a deleted organization and can't be registered again.")
    {
        Handle = handle;
    }

    /// <summary>
    /// Gets the retired handle.
    /// </summary>
    public string Handle { get; }
}
