namespace Bam.Protocol.Profile;

/// <summary>
/// Bounds for a <see cref="BoundedMemoryKeySetStore"/>: how many key sets it holds at once, how long each one
/// lives after it is registered, and how long a handle and each key may be. Together they bound the store's memory:
/// at most <see cref="Capacity"/> × (<see cref="MaxHandleLength"/> + 2 × <see cref="MaxKeyLength"/>) characters of
/// caller-supplied text.
/// </summary>
public sealed class BoundedMemoryKeySetStoreOptions
{
    /// <summary>The default <see cref="Capacity"/>.</summary>
    public const int DefaultCapacity = 1000;

    /// <summary>The default <see cref="KeySetLifetime"/>.</summary>
    public static readonly TimeSpan DefaultKeySetLifetime = TimeSpan.FromMinutes(30);

    /// <summary>The default <see cref="MaxHandleLength"/>.</summary>
    public const int DefaultMaxHandleLength = 256;

    /// <summary>The default <see cref="MaxKeyLength"/>: 16 KB, several times a 16384-bit RSA public key's PEM.</summary>
    public const int DefaultMaxKeyLength = 16 * 1024;

    /// <summary>
    /// Gets the most live key sets the store holds. A registration past it throws
    /// <see cref="Bam.Protocol.Data.KeySetCapacityExceededException"/>. Must be at least 1.
    /// </summary>
    public int Capacity { get; init; } = DefaultCapacity;

    /// <summary>
    /// Gets how long a key set lives, measured from its registration. Once it has passed the key set never
    /// resolves again and its handle and key material are free. Must be positive.
    /// </summary>
    public TimeSpan KeySetLifetime { get; init; } = DefaultKeySetLifetime;

    /// <summary>
    /// Gets the longest handle, in characters, the store accepts. A longer one is refused before anything is parsed.
    /// Must be at least 1.
    /// </summary>
    public int MaxHandleLength { get; init; } = DefaultMaxHandleLength;

    /// <summary>
    /// Gets the longest public key PEM, in characters, the store accepts in each slot. A longer one is refused before
    /// it is parsed, so text padded around a valid key can't inflate a stored entry. Must be at least 1.
    /// </summary>
    public int MaxKeyLength { get; init; } = DefaultMaxKeyLength;
}
