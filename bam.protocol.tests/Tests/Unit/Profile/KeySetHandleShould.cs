using Bam.Data.Objects;
using Bam.Encryption;
using Bam.Protocol.Client.Enrollment;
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
    public void AgreeWithTheClientsHandleCheck()
    {
        // bam.protocol#189: ActorKeys.IsValidHandle delegates to KeySetHandles.IsValid; pin that they agree on every case.
        When.A<KeySetHandleShould>("asks ActorKeys.IsValidHandle and KeySetHandles.IsValid about the same handles",
            () => this,
            _ => new AgreementOutcome(
                Registrable.Concat(Refused).Where(handle => ActorKeys.IsValidHandle(handle) != KeySetHandles.IsValid(handle)).ToArray(),
                ActorKeys.IsValidHandle(null) == KeySetHandles.IsValid(null)))
            .TheTest
            .ShouldPass<AgreementOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the two checks agree on every handle ({string.Join(", ", outcome.Disagreements.Select(Escape))})", outcome.Disagreements.Length == 0);
                because.ItsTrue("the two checks agree on null", outcome.AgreeOnNull);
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

    [UnitTest]
    public void TellCaseVariantsApart()
    {
        When.A<KeySetHandleShould>("compares handle pairs for case variance",
            () => this,
            _ => new CaseVariantOutcome(
                KeySetHandles.AreCaseVariants("alice", "Alice"),
                KeySetHandles.AreCaseVariants("a.B_c-D", "A.b_C-d"),
                KeySetHandles.AreCaseVariants("alice", "alice"),
                KeySetHandles.AreCaseVariants("alice", "alicE2"),
                KeySetHandles.AreCaseVariants(null, "alice")))
            .TheTest
            .ShouldPass<CaseVariantOutcome>((because, outcome) =>
            {
                because.ItsTrue("alice and Alice are case variants", outcome.AliceAlice);
                because.ItsTrue("so are a.B_c-D and A.b_C-d", outcome.Punctuated);
                because.ItsFalse("a handle is not a case variant of itself", outcome.Same);
                because.ItsFalse("handles that differ otherwise are not", outcome.Different);
                because.ItsFalse("null is not", outcome.Null);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseACaseVariantOfARegisteredHandleAndKeepLookupsExact()
    {
        ObjectDataRepository repository = PublicKeySetRegistrarShould.CreateObjectDataRepository(nameof(RefuseACaseVariantOfARegisteredHandleAndKeepLookupsExact));

        When.A<PublicKeySetRegistrar>("registers alice, then Alice and ALICE; plants a successor-bound tombstone for Bound and an unbound one for Free, then registers bound and free",
            () => new PublicKeySetRegistrar(repository,
                new RsaKeySetRotationVerifier(new RsaSignatureProvider())),
            registrar =>
            {
                registrar.Register(new PublicKeySetData { KeySetHandle = "alice", PublicRsaKey = new RsaPublicPrivateKeyPair().PublicKeyPem });
                string upper = Refusal(() => registrar.Register(new PublicKeySetData { KeySetHandle = "Alice", PublicRsaKey = new RsaPublicPrivateKeyPair().PublicKeyPem }));
                string shouting = Refusal(() => registrar.Register(new PublicKeySetData { KeySetHandle = "ALICE", PublicRsaKey = new RsaPublicPrivateKeyPair().PublicKeyPem }));
                PlantTombstone(repository, "Bound", "successor-fingerprint");
                PlantTombstone(repository, "Free", null);
                string bound = Refusal(() => registrar.Register(new PublicKeySetData { KeySetHandle = "bound", PublicRsaKey = new RsaPublicPrivateKeyPair().PublicKeyPem }));
                string free = Refusal(() => registrar.Register(new PublicKeySetData { KeySetHandle = "free", PublicRsaKey = new RsaPublicPrivateKeyPair().PublicKeyPem }));
                return new CaseRegistrationOutcome(upper, shouting, registrar.Resolve("Alice") is null, registrar.Resolve("alice")?.KeySetHandle, bound, free);
            })
            .TheTest
            .ShouldPass<CaseRegistrationOutcome>((because, outcome) =>
            {
                because.ItsTrue($"Alice is refused like a taken handle ({outcome.Upper})", outcome.Upper == nameof(PublicKeySetConflictException));
                because.ItsTrue($"so is ALICE ({outcome.Shouting})", outcome.Shouting == nameof(PublicKeySetConflictException));
                because.ItsTrue("Alice still resolves to nothing", outcome.AliceAbsent);
                because.ItsTrue($"alice resolves as typed ({outcome.Resolved})", outcome.Resolved == "alice");
                because.ItsTrue($"bound is refused while Bound is reserved for its successor ({outcome.Bound})", outcome.Bound == nameof(PublicKeySetConflictException));
                because.ItsTrue($"free registers, since Free's revocation bound no successor ({outcome.Free})", outcome.Free == "accepted");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseACaseVariantInTheBoundedStore()
    {
        When.A<BoundedMemoryKeySetStore>("registers alice, then Alice, then alice2",
            () => new BoundedMemoryKeySetStore(),
            store =>
            {
                store.Register(new PublicKeySetData { KeySetHandle = "alice", PublicRsaKey = new RsaPublicPrivateKeyPair().PublicKeyPem });
                string upper = Refusal(() => store.Register(new PublicKeySetData { KeySetHandle = "Alice", PublicRsaKey = new RsaPublicPrivateKeyPair().PublicKeyPem }));
                string other = Refusal(() => store.Register(new PublicKeySetData { KeySetHandle = "alice2", PublicRsaKey = new RsaPublicPrivateKeyPair().PublicKeyPem }));
                return new BoundedCaseOutcome(upper, other, store.Resolve("Alice") is null);
            })
            .TheTest
            .ShouldPass<BoundedCaseOutcome>((because, outcome) =>
            {
                because.ItsTrue($"Alice is refused like a taken handle ({outcome.Upper})", outcome.Upper == nameof(PublicKeySetConflictException));
                because.ItsTrue($"alice2 registers ({outcome.Other})", outcome.Other == "accepted");
                because.ItsTrue("Alice wasn't stored", outcome.UpperAbsent);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static void PlantTombstone(ObjectDataRepository repository, string handle, string? successorFingerprint)
    {
        repository.Create(new PublicKeySetData
        {
            KeySetHandle = handle,
            PublicRsaKey = new RsaPublicPrivateKeyPair().PublicKeyPem,
            Created = DateTime.UtcNow,
            RevokedUtc = DateTime.UtcNow,
            RevokedBy = "admin",
            AuthorizedSuccessorFingerprint = successorFingerprint,
            Uuid = Guid.NewGuid().ToString(),
            Cuid = Bam.Cuid.Generate(),
        });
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

    private sealed record AgreementOutcome(string[] Disagreements, bool AgreeOnNull);

    private sealed record CaseVariantOutcome(bool AliceAlice, bool Punctuated, bool Same, bool Different, bool Null);

    private sealed record CaseRegistrationOutcome(string Upper, string Shouting, bool AliceAbsent, string? Resolved, string Bound, string Free);

    private sealed record BoundedCaseOutcome(string Upper, string Other, bool UpperAbsent);

    private sealed record RegistrarOutcome(string Reserved, string Lookalike, bool ReservedAbsent, bool LookalikeAbsent, string Registered);
}
