namespace Bam.Protocol.Data;

/// <summary>
/// Thrown when a bounded key-set store already holds as many live key sets as it allows, so a new registration
/// is refused until one expires or is removed. Unlike the other registration refusals it says nothing about the
/// handle or its key material, so a host can answer it with 429 Too Many Requests.
/// </summary>
public class KeySetCapacityExceededException : KeySetRegistrationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="KeySetCapacityExceededException"/> class.
    /// </summary>
    /// <param name="keySetHandle">The handle whose registration was refused.</param>
    /// <param name="capacity">The store's limit on live key sets.</param>
    public KeySetCapacityExceededException(string keySetHandle, int capacity)
        : this(keySetHandle, capacity, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="KeySetCapacityExceededException"/> class, saying when a slot frees up.
    /// </summary>
    /// <param name="keySetHandle">The handle whose registration was refused.</param>
    /// <param name="capacity">The store's limit on live key sets.</param>
    /// <param name="retryAfter">How long until the earliest live key set expires; null when the store can't say.</param>
    public KeySetCapacityExceededException(string keySetHandle, int capacity, TimeSpan? retryAfter)
        : base(keySetHandle, $"The key-set store is full ({capacity} live key sets); try again once one expires.")
    {
        Capacity = capacity;
        RetryAfter = retryAfter;
    }

    /// <summary>
    /// Gets how long until the earliest live key set expires, so a slot is free; null when the store can't say.
    /// </summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>
    /// Gets the store's limit on live key sets.
    /// </summary>
    public int Capacity { get; }
}
