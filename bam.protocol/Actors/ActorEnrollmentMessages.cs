namespace Bam.Protocol.AspNetCore;

// The bodies of /actor/register, /actor/challenge and /actor/confirm, and the shared refusal body (spec/actor-auth.md).
// They live in bam.protocol, the platform-free base that both the host (bam.protocol.aspnetcore) and the client
// (bam.protocol.client) reference, and keep the namespace they were first published under (bam.protocol#117).
// bam.protocol.aspnetcore forwards them here for callers built against it.

/// <summary>Registers a key set for a handle.</summary>
public sealed record ActorRegistrationRequest
{
    /// <summary>Gets the handle the key set is registered under.</summary>
    public required string KeySetHandle { get; init; }

    /// <summary>Gets the RSA public key PEM (used by the confirmation flow).</summary>
    public required string PublicRsaKeyPem { get; init; }

    /// <summary>Gets the ECC public key PEM (used for tokens and body signatures).</summary>
    public required string PublicEccKeyPem { get; init; }
}

/// <summary>The registration response.</summary>
public sealed record ActorRegistrationResponse
{
    /// <summary>Gets the registered handle.</summary>
    public required string KeySetHandle { get; init; }
}

/// <summary>Requests a confirmation challenge.</summary>
public sealed record ActorChallengeRequest
{
    /// <summary>Gets the handle to challenge.</summary>
    public required string PersonHandle { get; init; }
}

/// <summary>The challenge to sign.</summary>
public sealed record ActorChallengeResponse
{
    /// <summary>Gets the challenge bytes, base64 encoded; sign the base64 TEXT per the confirmation convention.</summary>
    public required string ChallengeBase64 { get; init; }

    /// <summary>Gets when the challenge expires.</summary>
    public required DateTime ExpiresUtc { get; init; }
}

/// <summary>Confirms a challenge.</summary>
public sealed record ActorConfirmRequest
{
    /// <summary>Gets the handle being confirmed.</summary>
    public required string PersonHandle { get; init; }

    /// <summary>Gets the signature over the challenge, base64 encoded.</summary>
    public required string SignatureBase64 { get; init; }
}

/// <summary>The confirmation response.</summary>
public sealed record ActorConfirmResponse
{
    /// <summary>Gets whether the handle was confirmed.</summary>
    public required bool Confirmed { get; init; }
}

/// <summary>A failed authentication or enrollment step, with reasons.</summary>
public sealed record ActorAuthFailure
{
    /// <summary>Gets the failure reasons.</summary>
    public required IReadOnlyList<string> Messages { get; init; }
}
