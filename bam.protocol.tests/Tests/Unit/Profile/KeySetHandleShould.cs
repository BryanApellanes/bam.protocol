using Bam.Encryption;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Profile;
using Bam.Protocol.Profile;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Profile;

/// <summary>
/// bam.protocol#158: a key set handle is registrable only if it matches <see cref="KeySetHandles.Pattern"/>.
/// </summary>
[UnitTestMenu("KeySetHandle Should", Selector = "ksh")]
public class KeySetHandleShould : UnitTestMenuContainer
{
    private static readonly string[] Registrable =
    {
        "a",
        "alice",
        "Alice-2",
        "a.b_c-d",
        "0day",
        new string('a', 64),
    };

    private static readonly string[] Refused =
    {
        "",
        "-alice",
        ".alice",
        "_alice",
        "owner:alice",
        "ali ce",
        " alice",
        "alice\n",
        "alice\t",
        "a/b",
        "a@b",
        "a\\b",
        "ａlice",      // fullwidth Latin small a
        "аlice",      // Cyrillic small a
        "alicé",      // e with acute
        "alice​",     // zero-width space
        "ｏwner:alice",// fullwidth o, the lookalike of a reserved prefix
        new string('a', 65),
    };

    [UnitTest]
    public void AcceptOnlyHandlesMatchingThePattern()
    {
        When.A<KeySetHandleShould>("checks registrable and refused handles against the pattern",
            () => this,
            _ => new PatternOutcome(
                Registrable.Where(handle => !KeySetHandles.IsValid(handle)).ToArray(),
                Refused.Where(KeySetHandles.IsValid).ToArray(),
                KeySetHandles.IsValid(null)))
            .TheTest
            .ShouldPass<PatternOutcome>((because, outcome) =>
            {
                because.ItsTrue($"every registrable handle passes ({string.Join(", ", outcome.WronglyRefused)})", outcome.WronglyRefused.Length == 0);
                because.ItsTrue($"every refused handle fails ({string.Join(", ", outcome.WronglyAccepted.Select(Escape))})", outcome.WronglyAccepted.Length == 0);
                because.ItsTrue("null fails", !outcome.NullAccepted);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAnInvalidHandleAtRegistrationAndStoreNothing()
    {
        RsaPublicPrivateKeyPair keyPair = new RsaPublicPrivateKeyPair();

        When.A<PublicKeySetRegistrar>("registers key sets under owner:alice, a lookalike, and a.b_c-d",
            () => new PublicKeySetRegistrar(PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RefuseAnInvalidHandleAtRegistrationAndStoreNothing)),
                new RsaKeySetRotationVerifier(new RsaSignatureProvider())),
            registrar =>
            {
                string reserved = Refusal(() => registrar.Register(new PublicKeySetData { KeySetHandle = "owner:alice", PublicRsaKey = keyPair.PublicKeyPem }));
                string lookalike = Refusal(() => registrar.Register(new PublicKeySetData { KeySetHandle = "аlice", PublicRsaKey = keyPair.PublicKeyPem }));
                PublicKeySetData registered = registrar.Register(new PublicKeySetData { KeySetHandle = "a.b_c-d", PublicRsaKey = new RsaPublicPrivateKeyPair().PublicKeyPem });
                return new RegistrarOutcome(reserved, lookalike, registrar.Resolve("owner:alice") is null, registrar.Resolve("аlice") is null, registered.KeySetHandle);
            })
            .TheTest
            .ShouldPass<RegistrarOutcome>((because, outcome) =>
            {
                because.ItsTrue($"owner:alice is refused as an invalid handle ({outcome.Reserved})", outcome.Reserved == nameof(InvalidKeySetHandleException));
                because.ItsTrue($"so is a Cyrillic lookalike of alice ({outcome.Lookalike})", outcome.Lookalike == nameof(InvalidKeySetHandleException));
                because.ItsTrue("neither was stored", outcome.ReservedAbsent && outcome.LookalikeAbsent);
                because.ItsTrue($"a.b_c-d registers ({outcome.Registered})", outcome.Registered == "a.b_c-d");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static string Refusal(Action register)
    {
        try
        {
            register();
            return "accepted";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    private static string Escape(string handle) => string.Concat(handle.Select(character => character < 32 || character > 126 ? $"\\u{(int)character:X4}" : character.ToString()));

    private sealed record PatternOutcome(string[] WronglyRefused, string[] WronglyAccepted, bool NullAccepted);

    private sealed record RegistrarOutcome(string Reserved, string Lookalike, bool ReservedAbsent, bool LookalikeAbsent, string Registered);
}
