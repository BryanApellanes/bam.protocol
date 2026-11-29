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

    /// <summary>Gets or sets the path of the host's token endpoint.</summary>
    public string TokenPath { get; set; } = "/actor/token";

    /// <summary>Gets or sets the issuer written into client tokens. The host does not check it.</summary>
    public string ClientTokenIssuer { get; set; } = "client";

    /// <summary>
    /// Gets or sets how long a client token lives. It is used once, to get a server token; hosts refuse one
    /// that lives longer than five minutes by default.
    /// </summary>
    public TimeSpan ClientTokenLifetime { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Gets or sets how long before a server token expires a new one is fetched.</summary>
    public TimeSpan RenewBefore { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets or sets the signature algorithm of the request proof; it must be on the host's allow-list.</summary>
    public string ProofAlgorithm { get; set; } = CanonicalRequest.DefaultAlgorithm;

    /// <summary>Gets or sets the clock. Tests replace it.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    /// Gets or sets the client used for the token endpoint. Null makes one. It is never the client the
    /// decorated requests go through, so a token request is not itself decorated.
    /// </summary>
    public HttpClient? TokenClient { get; set; }
}
