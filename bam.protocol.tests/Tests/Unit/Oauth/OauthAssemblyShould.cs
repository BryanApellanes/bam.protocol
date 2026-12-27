using System.Reflection;
using System.Runtime.CompilerServices;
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
    // What the assembly may reference: the two light projects, bam.base under them, BouncyCastle, and the base library.
    private static readonly string[] Allowed = { "bam.encryption", "bam.protocol.accounts", "bam.base", "BouncyCastle.Cryptography", "netstandard", "mscorlib" };

    // Everything the project restores today (bam.protocol#346). The check is an allowlist, so a heavy package nobody
    // thought to name fails it too; growing the list is a decision a reviewer sees in the diff.
    private static readonly string[] Restores =
    {
        "bam.base.transformers", "bam.encryption", "bam.protocol.accounts", "bamtoolkit.base", "BouncyCastle.Cryptography",
        "Microsoft.Extensions.Configuration.Abstractions", "Microsoft.Extensions.Primitives", "Newtonsoft.Json", "Newtonsoft.Json.Bson",
        "System.Configuration.ConfigurationManager", "System.Diagnostics.EventLog", "System.Security.Cryptography.ProtectedData", "YamlDotNet"
    };

    [UnitTest]
    public void ReferenceOnlyEncryptionAndTheAccountChain()
    {
        When.A<OauthAssemblyShould>("reads what the OAuth assembly references, restores, and where its types live",
            () => this,
            _ =>
            {
                Assembly oauth = typeof(DpopTokenClient).Assembly;
                List<string> unexpected = oauth.GetReferencedAssemblies().Select(name => name.Name ?? string.Empty)
                    .Where(name => !Allowed.Contains(name, StringComparer.OrdinalIgnoreCase) && !name.Equals("System", StringComparison.Ordinal)
                        && !name.StartsWith("System.", StringComparison.Ordinal) && !name.StartsWith("Microsoft.Win32.", StringComparison.Ordinal)).ToList();
                List<string> elsewhere = new[]
                {
                    typeof(DpopTokenSession), typeof(DpopHttpHandler), typeof(OauthDiscovery), typeof(AuthorizationServerMetadata), typeof(OauthTokens),
                    typeof(PkceChallenge), typeof(PublicClientRegistrar), typeof(LoopbackSignIn), typeof(AppLinkSignIn), typeof(AppLinkSignInResult), typeof(OauthClientException),
                    typeof(DpopProofSigner), typeof(IDpopProofSigner), typeof(DeviceKeyDpopProofSigner), typeof(DpopProof), typeof(DpopProofResult), typeof(DpopProofStatus), typeof(DpopProofOptions), typeof(Jwk), typeof(CompactJws), typeof(Es256CompactJws), typeof(EcdsaSignatureEncoding)
                }.Where(type => type.Assembly != oauth).Select(type => type.Name).ToList();
                string verifierAssembly = typeof(DpopProofVerifier).Assembly.GetName().Name ?? string.Empty;
                RestoreGraph.DependencyClosure closure = RestoreGraph.Closure("bam.protocol.oauth");
                List<string> beyond = closure.Libraries.Where(library => !Restores.Contains(library, StringComparer.OrdinalIgnoreCase)).ToList();
                List<string> frameworks = FrameworkReferences();
                return new OauthAssemblyOutcome(oauth.GetName().Name ?? string.Empty, unexpected, elsewhere, verifierAssembly, closure.Found, closure.Libraries, beyond, frameworks);
            })
            .TheTest
            .ShouldPass<OauthAssemblyOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the client has its own assembly ({outcome.Name})", outcome.Name == "bam.protocol.oauth");
                because.ItsTrue($"which references only bam.encryption, the account chain, bam.base, BouncyCastle and the base library ({string.Join(", ", outcome.Unexpected)})", outcome.Unexpected.Count == 0);
                because.ItsTrue($"the OAuth client and the JOSE types all live there, in their old namespaces ({string.Join(", ", outcome.Elsewhere)})", outcome.Elsewhere.Count == 0);
                because.ItsTrue($"the proof verifier, which needs the host's nonce store, stays with the server side in bam.protocol ({outcome.VerifierAssembly})", outcome.VerifierAssembly == "bam.protocol");
                because.ItsTrue($"the restore graph has the project ({outcome.ClosureFound}, {outcome.Closure.Count} libraries)", outcome.ClosureFound && outcome.Closure.Count > 1);
                because.ItsTrue($"and it restores nothing beyond today's {Restores.Length} libraries ({string.Join(", ", outcome.Beyond)})", outcome.Beyond.Count == 0);
                // An unused FrameworkReference (ASP.NET Core, say) shows in neither the references nor deps.json, and has no
                // Android runtime, so the project file is read for one.
                because.ItsTrue($"and the project declares no framework reference ({string.Join(", ", outcome.Frameworks)})", outcome.Frameworks.Count == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    // The project file, found from this source file's path: build output may live outside the repository.
    private static List<string> FrameworkReferences([CallerFilePath] string source = "")
    {
        string project = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "..", "..", "bam.protocol.oauth", "bam.protocol.oauth.csproj"));
        if (!File.Exists(project))
        {
            return new List<string> { "project file not found: " + project };
        }
        System.Xml.Linq.XDocument document = System.Xml.Linq.XDocument.Load(project);
        return document.Descendants().Where(element => element.Name.LocalName == "FrameworkReference")
            .Select(element => (string?)element.Attribute("Include") ?? "(unnamed)").ToList();
    }

    private sealed record OauthAssemblyOutcome(string Name, List<string> Unexpected, List<string> Elsewhere, string VerifierAssembly, bool ClosureFound, List<string> Closure,
        List<string> Beyond, List<string> Frameworks);
}
