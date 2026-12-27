namespace Bam.Protocol.Accounts;

/// <summary>
/// Checks a bound key's own signature over its possession statement
/// (<see cref="KeyBindingEntry.PossessionStatement"/>). Adapters over plain verifiers implement it, such as
/// <c>SshPossessionProof</c> over bam.ssh's SSHSIG verifier, in <c>bam.protocol.keybindings</c>.
/// </summary>
public interface IPossessionProofVerifier
{
    /// <summary>The kind of key this verifier checks.</summary>
    KeyBindingKind Kind { get; }

    /// <summary>Whether <paramref name="proof"/> is the key's signature over <paramref name="statement"/>.</summary>
    /// <param name="publicKey">The bound key's blob.</param>
    /// <param name="statement">The possession statement.</param>
    /// <param name="proof">The proof the entry carries.</param>
    /// <returns>True when the proof verifies.</returns>
    /// <remarks>Return false for a proof that doesn't verify, malformed blobs included; don't throw. The log treats any
    /// exception as an invalid proof, so one bad entry can't stop an account being judged.</remarks>
    bool Verify(byte[] publicKey, string statement, byte[] proof);
}

/// <summary>The composed list of possession proof verifiers, one per kind. A kind with none fails closed.</summary>
public sealed record PossessionProofVerifiers
{
    private readonly IReadOnlyDictionary<KeyBindingKind, IPossessionProofVerifier> _byKind;

    /// <summary>The verifiers; at most one per kind.</summary>
    /// <param name="verifiers">The verifiers.</param>
    /// <exception cref="ArgumentException">Two verifiers have the same kind.</exception>
    public PossessionProofVerifiers(params IPossessionProofVerifier[] verifiers)
    {
        ArgumentNullException.ThrowIfNull(verifiers);
        Dictionary<KeyBindingKind, IPossessionProofVerifier> byKind = new Dictionary<KeyBindingKind, IPossessionProofVerifier>();
        foreach (IPossessionProofVerifier verifier in verifiers)
        {
            ArgumentNullException.ThrowIfNull(verifier);
            if (!byKind.TryAdd(verifier.Kind, verifier))
            {
                throw new ArgumentException($"Two possession proof verifiers are for {verifier.Kind}.", nameof(verifiers));
            }
        }

        _byKind = byKind;
    }

    /// <summary>The verifier for a kind, or null when there is none.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>Its verifier, or null.</returns>
    public IPossessionProofVerifier? For(KeyBindingKind kind) => _byKind.TryGetValue(kind, out IPossessionProofVerifier? verifier) ? verifier : null;
}
