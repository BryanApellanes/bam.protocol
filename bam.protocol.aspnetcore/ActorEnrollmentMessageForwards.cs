using System.Runtime.CompilerServices;
using Bam.Protocol.AspNetCore;

// The enrollment bodies moved to bam.protocol so a client can use them without ASP.NET Core (bam.protocol#117). These
// forwards keep assemblies built against bam.protocol.aspnetcore working without a rebuild.
[assembly: TypeForwardedTo(typeof(ActorRegistrationRequest))]
[assembly: TypeForwardedTo(typeof(ActorRegistrationResponse))]
[assembly: TypeForwardedTo(typeof(ActorChallengeRequest))]
[assembly: TypeForwardedTo(typeof(ActorChallengeResponse))]
[assembly: TypeForwardedTo(typeof(ActorConfirmRequest))]
[assembly: TypeForwardedTo(typeof(ActorConfirmResponse))]
[assembly: TypeForwardedTo(typeof(ActorAuthFailure))]
