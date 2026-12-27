namespace Bam.Protocol.Client;

/// <summary>The settings of an <see cref="ActorAuthRequestDecorator"/>.</summary>
public sealed class ActorAuthRequestDecoratorOptions
{
    /// <summary>
    /// Gets or sets the audience the host requires in a client token (its <c>aud</c> claim): something the
    /// host's operator tells you, usually the host's public origin. Null sends no audience, which only a host
    /// that opted out of one accepts.
    /// </summary>
    public string? Audience { get; set; }

    /// <summary>
    /// Gets or sets the path of the host's token endpoint, resolved against the host address. A rooted path
    /// (the default) ignores any path base in that address: for a host served under
    /// <c>https://gateway.test/app/</c>, set <c>app/actor/token</c> or <c>/app/actor/token</c>.
    /// </summary>
    public string TokenPath { get; set; } = "/actor/token";

    /// <summary>Gets or sets the issuer written into client tokens. The host does not check it.</summary>
    public string ClientTokenIssuer { get; set; } = "client";

    /// <summary>
    /// Gets or sets how long a client token lives. It is used once, to get a server token; hosts refuse one
    /// that lives longer than five minutes by default, and the decorator refuses a longer setting.
    /// </summary>
    public TimeSpan ClientTokenLifetime { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Gets or sets how long before a server token expires a new one is fetched. It cannot be negative.</summary>
    public TimeSpan RenewBefore { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets or sets the signature algorithm of the request proof; it must be on the host's allow-list.</summary>
    public string ProofAlgorithm { get; set; } = CanonicalRequest.DefaultAlgorithm;

    /// <summary>
    /// Gets or sets the canonical-request version of the request proof: 1 (the default) or 2, which names the host
    /// (bam.protocol#112). Set it to what the host's operator says the host accepts. It is a setting on purpose: the
    /// decorator never lowers it because a host's answer (its <c>Bam-Proof-Versions</c> header) asks, since an unsigned
    /// answer must not be able to weaken a proof.
    /// </summary>
    public int ProofVersion { get; set; } = 1;

    /// <summary>
    /// Gets or sets the audience a version 2 proof is signed for: the host's canonical origin, as its operator configured
    /// it (<c>ActorAuth:RequestProofAudience</c>, or the entry of <c>ActorAuth:RequestProofAudiences</c> for the name
    /// this client calls the host by). Null uses the origin of the host address the decorator was built with, which is
    /// right unless the host is reached through an address other than its public origin. Ignored for version 1.
    /// </summary>
    public string? ProofAudience { get; set; }

    /// <summary>Gets or sets the clock. Tests replace it.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    /// Gets or sets the client used for the token endpoint. Null makes one that does not follow redirects. It is
    /// never the client the decorated requests go through, so a token request is not itself decorated.
    /// </summary>
    /// <remarks>
    /// A client given here must not follow redirects either (<c>HttpClientHandler.AllowAutoRedirect = false</c>):
    /// a 307 or 308 from the token endpoint would resend the signed client token to another origin. A redirect
    /// that reaches this class is refused. The same holds for the <c>HttpClient</c> of the <c>BamClient</c> the
    /// decorator is attached to, whose requests carry the server token and the request proof: the one a
    /// <c>BamClient</c> makes for itself doesn't follow redirects (bam.protocol#136), and one set on it is used as given.
    /// </remarks>
    public HttpClient? TokenClient { get; set; }
}
