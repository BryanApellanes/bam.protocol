using System.Reflection;
using Bam.Protocol.Client.Oauth;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Oauth;

/// <summary>
/// The OAuth and DPoP client's own assembly (bam.protocol#346): a phone app can sign in without bam.protocol's server,
/// data and storage layers, which bring every database driver and native binaries an Android build can't take.
/// </summary>
[UnitTestMenu("Oauth Assembly Should", Selector = "oaas")]
public class OauthAssemblyShould : UnitTestMenuContainer
{
    private static readonly string[] Allowed = { "bam.encryption", "bam.protocol.accounts", "bam.base" };

    private static readonly string[] HeavyBam = { "bam.protocol.client", "bam.protocol.server", "bam.protocol.data", "bam.configuration", "bam.logging", "bam.base.compilation" };

    [UnitTest]
    public void ReferenceOnlyEncryptionAndTheAccountChain()
    {
        When.A<OauthAssemblyShould>("reads what the OAuth assembly references, restores, and where its types live",
            () => this,
            _ =>
            {
                Assembly oauth = typeof(DpopTokenClient).Assembly;
                List<string> bamReferences = oauth.GetReferencedAssemblies().Select(name => name.Name ?? string.Empty)
                    .Where(name => name.StartsWith("bam.", StringComparison.OrdinalIgnoreCase)).ToList();
                List<string> unexpected = bamReferences.Where(name => !Allowed.Contains(name, StringComparer.OrdinalIgnoreCase)).ToList();
                List<string> elsewhere = new[]
                {
                    typeof(DpopTokenSession), typeof(DpopHttpHandler), typeof(OauthDiscovery), typeof(AuthorizationServerMetadata), typeof(OauthTokens),
                    typeof(PkceChallenge), typeof(PublicClientRegistrar), typeof(LoopbackSignIn), typeof(AppLinkSignIn), typeof(AppLinkSignInResult), typeof(OauthClientException),
                    typeof(DpopProofSigner), typeof(IDpopProofSigner), typeof(DeviceKeyDpopProofSigner), typeof(DpopProof), typeof(DpopProofResult), typeof(DpopProofStatus), typeof(DpopProofOptions), typeof(Jwk), typeof(CompactJws), typeof(Es256CompactJws), typeof(EcdsaSignatureEncoding)
                }.Where(type => type.Assembly != oauth).Select(type => type.Name).ToList();
                string verifierAssembly = typeof(DpopProofVerifier).Assembly.GetName().Name ?? string.Empty;
                RestoreGraph.DependencyClosure closure = RestoreGraph.Closure("bam.protocol.oauth");
                List<string> heavy = closure.Libraries.Where(library => RestoreGraph.IsHeavy(library)
                    || HeavyBam.Contains(library, StringComparer.OrdinalIgnoreCase)
                    || library.StartsWith("Microsoft.CodeAnalysis", StringComparison.OrdinalIgnoreCase)).ToList();
                return new OauthAssemblyOutcome(oauth.GetName().Name ?? string.Empty, unexpected, elsewhere, verifierAssembly, closure.Found, closure.Libraries, heavy);
            })
            .TheTest
            .ShouldPass<OauthAssemblyOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the client has its own assembly ({outcome.Name})", outcome.Name == "bam.protocol.oauth");
                because.ItsTrue($"which references only bam.encryption, the account chain and bam.base ({string.Join(", ", outcome.Unexpected)})", outcome.Unexpected.Count == 0);
                because.ItsTrue($"the OAuth client and the JOSE types all live there, in their old namespaces ({string.Join(", ", outcome.Elsewhere)})", outcome.Elsewhere.Count == 0);
                because.ItsTrue($"the proof verifier, which needs the host's nonce store, stays with the server side in bam.protocol ({outcome.VerifierAssembly})", outcome.VerifierAssembly == "bam.protocol");
                because.ItsTrue($"the restore graph has the project ({outcome.ClosureFound}, {outcome.Closure.Count} libraries)", outcome.ClosureFound && outcome.Closure.Count > 1);
                because.ItsTrue($"and nothing it restores is server, data, storage, database or compiler ({string.Join(", ", outcome.Heavy)})", outcome.Heavy.Count == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private sealed record OauthAssemblyOutcome(string Name, List<string> Unexpected, List<string> Elsewhere, string VerifierAssembly, bool ClosureFound, List<string> Closure, List<string> Heavy);
}
