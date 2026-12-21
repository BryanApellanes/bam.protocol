namespace Bam.Protocol.Data;

/// <summary>
/// Thrown when a key set is presented for registration under a handle that doesn't match
/// <see cref="KeySetHandles.Pattern"/> (bam.protocol#158).
/// </summary>
public class InvalidKeySetHandleException : KeySetRegistrationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="InvalidKeySetHandleException"/> class.
    /// </summary>
    /// <param name="keySetHandle">The refused handle.</param>
    public InvalidKeySetHandleException(string keySetHandle)
        : base(keySetHandle, $"A key set handle must match {KeySetHandles.Pattern}: an ASCII letter or digit, then up to {KeySetHandles.MaxLength - 1} ASCII letters, digits, dots, underscores or hyphens.")
    {
    }
}
