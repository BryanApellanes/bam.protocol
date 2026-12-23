namespace Bam.Protocol.Data;

/// <summary>
/// Thrown when a person registration names a handle another person already has (bam.protocol#295). Group memberships
/// and agent links are keyed on the person handle, so a second person row with the handle would share them.
/// </summary>
public class PersonHandleTakenException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PersonHandleTakenException"/> class.
    /// </summary>
    /// <param name="handle">The handle that's taken.</param>
    public PersonHandleTakenException(string handle)
        : base("That person handle is taken.")
    {
        Handle = handle;
    }

    /// <summary>
    /// Gets the handle that's taken.
    /// </summary>
    public string Handle { get; }
}
