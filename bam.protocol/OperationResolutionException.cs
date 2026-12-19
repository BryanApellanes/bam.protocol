namespace Bam.Protocol;

/// <summary>
/// Thrown when an operation identifier, or a type and method name, doesn't resolve to exactly one method:
/// the type or method isn't there, or the method name is overloaded (bam.protocol#239).
/// </summary>
public class OperationResolutionException : BamProtocolException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="OperationResolutionException"/> class.
    /// </summary>
    /// <param name="typeName">The full name of the type that was searched.</param>
    /// <param name="methodName">The method name that was looked up.</param>
    /// <param name="matchCount">How many public methods have that name: 0 when none, more than 1 when overloaded.</param>
    /// <param name="message">The message.</param>
    public OperationResolutionException(string typeName, string methodName, int matchCount, string message) : base(message)
    {
        TypeName = typeName;
        MethodName = methodName;
        MatchCount = matchCount;
    }

    /// <summary>
    /// Gets the full name of the type that was searched.
    /// </summary>
    public string TypeName { get; }

    /// <summary>
    /// Gets the method name that was looked up.
    /// </summary>
    public string MethodName { get; }

    /// <summary>
    /// Gets how many public methods have the name: 0 when none, more than 1 when overloaded.
    /// </summary>
    public int MatchCount { get; }
}
