using System.Text.Json;
using Bam.Encryption;
using Bam.Protocol.Profile;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Jose;

[UnitTestMenu("Jwk should")]
public class JwkShould : UnitTestMenuContainer
{
    private const string VectorX = "l8tFrhx-34tV3hRICRDY9zCkDlpBhF42UQUfWVAWBFs";
    private const string VectorY = "9VE4jf_Ok_o64zbTTlcuNJajHmt6v9TDVrU0CdvGRDA";

    // RFC 9449's example proof key and its cnf.jkt.
    private const string VectorJkt = "0ZcOCORZNYy-DWpqq30jZyJGHTN0d2HglBV3uiguA4I";

    [UnitTest]
    public void MatchTheRfcThumbprintAndBindBothNames()
    {
        When.A<EccPublicPrivateKeyPair>("computes thumbprints and fingerprints for one key (bam.protocol#315)",
            () => new EccPublicPrivateKeyPair(),
            keyPair =>
            {
                Jwk vector = Parse($"{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"{VectorX}\",\"y\":\"{VectorY}\",\"use\":\"sig\"}}")!;
                Jwk fromPem = Jwk.FromPem(keyPair.PublicKeyPem);
                Jwk roundTripped = Jwk.FromPem(fromPem.ToPem());
                KeyBinding binding = KeyBinding.Of(keyPair.PublicKeyPem);
                return new ThumbprintOutcome(
                    vector.Thumbprint(),
                    fromPem == roundTripped,
                    binding.Jkt == fromPem.Thumbprint(),
                    binding.Kfp == PublicKeyFingerprint.Of(keyPair.PublicKeyPem),
                    fromPem.X.Length == 43 && fromPem.Y.Length == 43);
            })
        .TheTest
        .ShouldPass<ThumbprintOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the RFC 9449 example key's thumbprint matches ({outcome.VectorThumbprint})", outcome.VectorThumbprint == VectorJkt);
            because.ItsTrue("a key survives PEM and back", outcome.PemRoundTrips);
            because.ItsTrue("KeyBinding's jkt is the thumbprint", outcome.JktMatches);
            because.ItsTrue("KeyBinding's kfp is PublicKeyFingerprint.Of the same key", outcome.KfpMatches);
            because.ItsTrue("coordinates are 32 bytes each, unpadded", outcome.CoordinatesFixedLength);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseKeysThatArentPublicP256Points()
    {
        When.A<string[]>("parses JWKs that must be refused (bam.protocol#315)",
            () => new[]
            {
                $"{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"{VectorX}\",\"y\":\"{VectorY}\",\"d\":\"AAAA\"}}",
                $"{{\"kty\":\"EC\",\"crv\":\"P-384\",\"x\":\"{VectorX}\",\"y\":\"{VectorY}\"}}",
                $"{{\"kty\":\"RSA\",\"crv\":\"P-256\",\"x\":\"{VectorX}\",\"y\":\"{VectorY}\"}}",
                $"{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"{VectorX}\",\"y\":\"{VectorX}\"}}",
                $"{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"{VectorX}=\",\"y\":\"{VectorY}\"}}",
                $"{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"AAAA\",\"y\":\"{VectorY}\"}}",
                $"{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"{VectorX}\"}}",
                "[]",
                $"{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"\\ud800\",\"y\":\"{VectorY}\"}}",
                $"{{\"kty\":\"\\ud800\",\"crv\":\"P-256\",\"x\":\"{VectorX}\",\"y\":\"{VectorY}\"}}",
                $"{{\"\\ud800\":1,\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"{VectorX}\",\"y\":\"{VectorY}\"}}",
                $"{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"{VectorX}\",\"y\":\"{VectorY}\",\"ext\":[\"\\udc00\"]}}",
            },
            samples => samples.Count(sample => Parse(sample) is not null))
        .TheTest
        .ShouldPass<int>((because, accepted) =>
        {
            because.ItsTrue($"none parse: private, wrong curve or type, off the curve, padded, short, missing ({accepted} did)", accepted == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static Jwk? Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return Jwk.TryParse(document.RootElement, out Jwk? jwk) ? jwk : null;
    }

    private sealed record ThumbprintOutcome(string VectorThumbprint, bool PemRoundTrips, bool JktMatches, bool KfpMatches, bool CoordinatesFixedLength);
}
