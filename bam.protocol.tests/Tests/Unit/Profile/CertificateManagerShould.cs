using Bam;
using Bam.Data.Dynamic.Objects;
using Bam.Data.Objects;
using Bam.Encryption;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Profile;
using Bam.Protocol.Profile;
using Bam.Storage;
using Bam.Test;
using NSubstitute;
using Org.BouncyCastle.X509;

namespace Bam.Protocol.Tests.Unit.Profile;

[UnitTestMenu("CertificateManager Should", Selector = "certms")]
public class CertificateManagerShould : UnitTestMenuContainer
{
    private static IProfileRepository CreateRepository(string testName)
    {
        string rootPath = $"./.bam/tests/{testName}";
        // key-set registration is first-registration-wins; a store left over from a prior
        // run would reject this run's SavePublicKeySet, so each run starts from a clean store
        if (Directory.Exists(rootPath))
        {
            Directory.Delete(rootPath, true);
        }
        AesKey aesKey = new AesKey();
        ICompositeKeyCalculator compositeKeyCalculator = new CompositeKeyCalculator();
        IObjectDataIdentityCalculator identityCalculator = new ObjectDataIdentityCalculator();
        IObjectDataLocatorFactory locatorFactory = new ObjectDataLocatorFactory(identityCalculator);
        IObjectEncoderDecoder encoderDecoder = new JsonObjectDataEncoder();
        IObjectDataFactory factory = new ObjectDataFactory(locatorFactory, encoderDecoder);
        IRootStorageHolder rootStorage = new RootStorageHolder(rootPath);
        IObjectDataStorageManager storageManager = new EncryptedFsObjectDataStorageManager(rootStorage, factory, new AesEncryptor(aesKey), new AesDecryptor(aesKey));
        IObjectDataWriter writer = new ObjectDataWriter(factory, storageManager);
        IObjectDataReader reader = new ObjectDataReader(storageManager);
        IObjectDataIndexer indexer = new ObjectDataIndexer(storageManager, compositeKeyCalculator);
        IObjectDataSearchIndexer searchIndexer = new ObjectDataSearchIndexer(storageManager, indexer);
        IObjectDataSearcher searcher = new ObjectDataSearcher(searchIndexer, reader, indexer);
        IObjectDataDeleter deleter = new ObjectDataDeleter(factory, storageManager, compositeKeyCalculator);
        IObjectDataArchiver archiver = new ObjectDataArchiver(factory, storageManager, compositeKeyCalculator);
        ObjectDataRepository repo = new ObjectDataRepository(factory, writer, indexer, deleter, archiver, reader, searcher, searchIndexer, compositeKeyCalculator);
        return new EncryptedProfileRepository(repo);
    }

    private static CertificateAuthority CreateCertificateAuthority(
        IActor issuer,
        IKeyManager keyManager)
    {
        return new CertificateAuthority(
            issuer,
            keyManager,
            new BamX509NameProvider(),
            new CompositeKeyCalculator(),
            new CertificateSerialNumberProvider()
        );
    }

    [UnitTest]
    public void CreateRootCACertificate()
    {
        RsaKeyPair issuerKeyPair = new RsaKeyPair();

        IActor issuer = Substitute.For<IActor>();
        issuer.Handle.Returns("rootCaActor");
        issuer.Name.Returns("Root CA Actor");

        IKeyManager keyManager = Substitute.For<IKeyManager>();
        keyManager.GetSigningKey(issuer).Returns(issuerKeyPair.PrivateKey);

        When.A<CertificateManager>("creates a root CA certificate",
            () =>
            {
                IProfileRepository repo = CreateRepository(nameof(CreateRootCACertificate));
                repo.SavePublicKeySet(new PublicKeySetData
                {
                    KeySetHandle = "rootCaActor",
                    PublicRsaKey = issuerKeyPair.PublicPem,
                });

                CertificateAuthority ca = CreateCertificateAuthority(issuer, keyManager);
                return new CertificateManager(repo, ca);
            },
            (certManager) =>
            {
                X509Certificate cert = certManager.CreateRootCACertificate(issuer);
                return cert;
            })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult
                .IsNotNull()
                .As<X509Certificate>("subject contains actor name", cert => cert.SubjectDN.ToString().Contains("Root CA Actor"));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void CreateAndLoadRootCACertificate()
    {
        RsaKeyPair issuerKeyPair = new RsaKeyPair();

        IActor issuer = Substitute.For<IActor>();
        issuer.Handle.Returns("loadCaActor");
        issuer.Name.Returns("Load CA Actor");

        IKeyManager keyManager = Substitute.For<IKeyManager>();
        keyManager.GetSigningKey(issuer).Returns(issuerKeyPair.PrivateKey);

        When.A<CertificateManager>("creates then loads a root CA certificate",
            () =>
            {
                IProfileRepository repo = CreateRepository(nameof(CreateAndLoadRootCACertificate));
                repo.SavePublicKeySet(new PublicKeySetData
                {
                    KeySetHandle = "loadCaActor",
                    PublicRsaKey = issuerKeyPair.PublicPem,
                });

                CertificateAuthority ca = CreateCertificateAuthority(issuer, keyManager);
                return new CertificateManager(repo, ca);
            },
            (certManager) =>
            {
                X509Certificate created = certManager.CreateRootCACertificate(issuer);
                X509Certificate loaded = certManager.LoadRootCACertificate(issuer);
                return new RoundTripOutcome(created, loaded);
            })
        .TheTest
        .ShouldPass<RoundTripOutcome>((because, outcome) =>
        {
            because.ItsTrue("loaded is not null", outcome.Loaded is not null);
            because.ItsTrue("loaded subject matches created subject", outcome.Loaded.SubjectDN.ToString() == outcome.Created.SubjectDN.ToString());
            because.ItsTrue("loaded serial matches created serial", outcome.Loaded.SerialNumber.Equals(outcome.Created.SerialNumber));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void CreateSignedCertificate()
    {
        RsaKeyPair issuerKeyPair = new RsaKeyPair();

        IActor issuer = Substitute.For<IActor>();
        issuer.Handle.Returns("signerActor");
        issuer.Name.Returns("Signer Actor");

        IActor subject = Substitute.For<IActor>();
        subject.Handle.Returns("signedActor");
        subject.Name.Returns("Signed Actor");

        RsaKeyPair subjectKeyPair = new RsaKeyPair();

        IKeyManager keyManager = Substitute.For<IKeyManager>();
        keyManager.GetSigningKey(issuer).Returns(issuerKeyPair.PrivateKey);

        When.A<CertificateManager>("creates a signed certificate",
            () =>
            {
                IProfileRepository repo = CreateRepository(nameof(CreateSignedCertificate));
                repo.SavePublicKeySet(new PublicKeySetData
                {
                    KeySetHandle = "signedActor",
                    PublicRsaKey = subjectKeyPair.PublicPem,
                });

                CertificateAuthority ca = CreateCertificateAuthority(issuer, keyManager);
                return new CertificateManager(repo, ca);
            },
            (certManager) =>
            {
                X509Certificate cert = certManager.CreateSignedCertificate(subject);
                return cert;
            })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult
                .IsNotNull()
                .As<X509Certificate>("subject contains signed actor name", cert => cert.SubjectDN.ToString().Contains("Signed Actor"))
                .As<X509Certificate>("issuer contains signer actor name", cert => cert.IssuerDN.ToString().Contains("Signer Actor"));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void SignedCertificateIsEndEntityWhileRootIsCertificateAuthority()
    {
        RsaKeyPair issuerKeyPair = new RsaKeyPair();

        IActor issuer = Substitute.For<IActor>();
        issuer.Handle.Returns("leafVsCaIssuer");
        issuer.Name.Returns("Leaf Vs Ca Issuer");

        IActor subject = Substitute.For<IActor>();
        subject.Handle.Returns("leafVsCaSubject");
        subject.Name.Returns("Leaf Vs Ca Subject");

        RsaKeyPair subjectKeyPair = new RsaKeyPair();

        IKeyManager keyManager = Substitute.For<IKeyManager>();
        keyManager.GetSigningKey(issuer).Returns(issuerKeyPair.PrivateKey);

        When.A<CertificateManager>("issues a CA root and a leaf signed certificate",
            () =>
            {
                IProfileRepository repo = CreateRepository(nameof(SignedCertificateIsEndEntityWhileRootIsCertificateAuthority));
                repo.SavePublicKeySet(new PublicKeySetData
                {
                    KeySetHandle = "leafVsCaIssuer",
                    PublicRsaKey = issuerKeyPair.PublicPem,
                });
                repo.SavePublicKeySet(new PublicKeySetData
                {
                    KeySetHandle = "leafVsCaSubject",
                    PublicRsaKey = subjectKeyPair.PublicPem,
                });

                CertificateAuthority ca = CreateCertificateAuthority(issuer, keyManager);
                return new CertificateManager(repo, ca);
            },
            (certManager) =>
            {
                X509Certificate root = certManager.CreateRootCACertificate(issuer);
                X509Certificate signed = certManager.CreateSignedCertificate(subject);
                // GetBasicConstraints(): >= 0 (int.MaxValue when no path length) for a cA=true
                // certificate, -1 when the certificate is not a certificate authority.
                return new LeafVsCaOutcome(root.GetBasicConstraints(), signed.GetBasicConstraints());
            })
        .TheTest
        .ShouldPass<LeafVsCaOutcome>((because, outcome) =>
        {
            because.ItsTrue("the root CA certificate is a certificate authority", outcome.RootBasicConstraints != -1);
            because.ItsTrue("the signed certificate is an end-entity (not a certificate authority)", outcome.SignedBasicConstraints == -1);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void LoadReturnsNullWhenNoCertificateExists()
    {
        When.A<CertificateManager>("returns null for unknown actor",
            () =>
            {
                IProfileRepository repo = CreateRepository(nameof(LoadReturnsNullWhenNoCertificateExists));
                return new CertificateManager(repo, null!);
            },
            (certManager) =>
            {
                IActor actor = Substitute.For<IActor>();
                actor.Handle.Returns("unknownActor");
                X509Certificate cert = certManager.LoadRootCACertificate(actor);
                return cert;
            })
        .TheTest
        .ShouldPass(because =>
        {
            because.ItsTrue("result is null", because.Result == null);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void ThrowsWhenActorHasNoPublicKey()
    {
        When.A<CertificateManager>("throws when actor has no RSA key",
            () =>
            {
                IProfileRepository repo = CreateRepository(nameof(ThrowsWhenActorHasNoPublicKey));

                IActor issuer = Substitute.For<IActor>();
                issuer.Handle.Returns("noKeyIssuer");
                issuer.Name.Returns("No Key Issuer");

                IKeyManager keyManager = Substitute.For<IKeyManager>();
                CertificateAuthority ca = CreateCertificateAuthority(issuer, keyManager);
                return new CertificateManager(repo, ca);
            },
            (certManager) =>
            {
                IActor actor = Substitute.For<IActor>();
                actor.Handle.Returns("noKeyActor");
                try
                {
                    certManager.CreateRootCACertificate(actor);
                    return false;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            })
        .TheTest
        .ShouldPass(because =>
        {
            because.TheResult.As<bool>("threw InvalidOperationException", b => b);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAStoredCertificateThatIsNotOneShallowPemCertificate()
    {
        // bam.protocol#191: stored PEM is screened before BouncyCastle's recursive parser sees it.
        When.A<CertificateManager>("loads stored certificates that are nested 20,000 levels deep, nested 1,000 levels within the size bound, carrying 5,000 BER levels in an extension within the size bound, two certificates, prefixed with text, the wrong label, and over the size bound",
            () => new CertificateManager(Substitute.For<IProfileRepository>(), null!),
            _ => new StoredPemOutcome(
                LoadStored(Pem("CERTIFICATE", NestedSequences(20_000))),
                LoadStored(Pem("CERTIFICATE", NestedSequences(1_000))),
                LoadStored(Pem("CERTIFICATE", Bam.Protocol.Tests.Unit.DerNestingShould.CertificateWithExtension(Bam.Protocol.Tests.Unit.DerNestingShould.IndefiniteSequences(5_000)))),
                Pem("CERTIFICATE", Bam.Protocol.Tests.Unit.DerNestingShould.CertificateWithExtension(Bam.Protocol.Tests.Unit.DerNestingShould.IndefiniteSequences(5_000))).Length,
                LoadStored(Pem("CERTIFICATE", NestedSequences(3)) + Pem("CERTIFICATE", NestedSequences(3))),
                LoadStored("junk\n" + Pem("CERTIFICATE", NestedSequences(3))),
                LoadStored(Pem("PRIVATE KEY", NestedSequences(3))),
                LoadStored(new string(' ', CertificateManager.MaximumPemLength) + Pem("CERTIFICATE", NestedSequences(3))),
                CertificateManager.CertificateDer(Pem("CERTIFICATE", NestedSequences(3)) + "\n\n") is not null))
        .TheTest
        .ShouldPass<StoredPemOutcome>((because, outcome) =>
        {
            because.ItsTrue($"a deeply nested certificate is refused cleanly, and the process lives ({outcome.Nested})", outcome.Nested == nameof(InvalidOperationException));
            because.ItsTrue($"1,000 levels within the size bound are refused for depth ({outcome.NestedWithinSize})", outcome.NestedWithinSize == nameof(InvalidOperationException));
            because.ItsTrue($"BER nesting in an extension within the size bound ({outcome.BerPemLength} of {CertificateManager.MaximumPemLength} characters) is refused, and the process lives ({outcome.BerInExtension})",
                outcome.BerPemLength <= CertificateManager.MaximumPemLength && outcome.BerInExtension == nameof(InvalidOperationException));
            because.ItsTrue($"two certificates are refused ({outcome.Two})", outcome.Two == nameof(InvalidOperationException));
            because.ItsTrue($"text before the block is refused ({outcome.Prefixed})", outcome.Prefixed == nameof(InvalidOperationException));
            because.ItsTrue($"another label is refused ({outcome.WrongLabel})", outcome.WrongLabel == nameof(InvalidOperationException));
            because.ItsTrue($"PEM over the size bound is refused ({outcome.Oversized})", outcome.Oversized == nameof(InvalidOperationException));
            because.ItsTrue("trailing whitespace is allowed", outcome.TrailingWhitespaceAccepted);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void SayWhichRuleRefusedCertificatePem()
    {
        // bam.protocol#208: ReadCertificateDer reports why it refused, checking length, then shape, then one complete DER
        // element, then nesting.
        When.A<CertificateManager>("reads null, empty, over-long, over-long and deep, wrong-label, wrong-label and deep, prefixed, doubled, bad-base64, a real certificate missing a line, an empty block, a non-DER block, a trailing byte, deep, shallow and real certificate PEM",
            () => new CertificateManager(Substitute.For<IProfileRepository>(), null!),
            _ =>
            {
                byte[] shallow = NestedSequences(3);
                string real = SelfSignedPem("CN=read");
                return new RefusalOutcome(
                    Read(null),
                    Read(string.Empty),
                    Read(new string(' ', CertificateManager.MaximumPemLength) + Pem("CERTIFICATE", shallow)),
                    Read(Pem("CERTIFICATE", NestedSequences(20_000))),
                    Read(Pem("PRIVATE KEY", shallow)),
                    Read(Pem("PRIVATE KEY", NestedSequences(1_000))),
                    Read("junk\n" + Pem("CERTIFICATE", shallow)),
                    Read(Pem("CERTIFICATE", shallow) + Pem("CERTIFICATE", shallow)),
                    Read("-----BEGIN CERTIFICATE-----\nMA@=\n-----END CERTIFICATE-----\n"),
                    Read(WithoutSecondBase64Line(real)),
                    Read("-----BEGIN CERTIFICATE-----\n-----END CERTIFICATE-----\n"),
                    Read(Pem("CERTIFICATE", System.Text.Encoding.ASCII.GetBytes("hello"))),
                    Read(Pem("CERTIFICATE", shallow.Append((byte)0x00).ToArray())),
                    Read(Pem("CERTIFICATE", NestedSequences(1_000))),
                    Read(Pem("CERTIFICATE", shallow)),
                    CertificateManager.ReadCertificateDer(Pem("CERTIFICATE", shallow), out byte[]? shallowDer) == CertificatePemRefusal.None && shallowDer is not null && shallowDer.AsSpan().SequenceEqual(shallow),
                    Read(real),
                    CertificateManager.CertificateDer(real) is not null);
            })
        .TheTest
        .ShouldPass<RefusalOutcome>((because, outcome) =>
        {
            PemRead notOneBlock = new PemRead(CertificatePemRefusal.NotOneCertificateBlock, false);
            PemRead notDer = new PemRead(CertificatePemRefusal.NotDer, false);
            because.ItsTrue($"null is not one certificate block ({outcome.Null})", outcome.Null == notOneBlock);
            because.ItsTrue($"empty is not one certificate block ({outcome.Empty})", outcome.Empty == notOneBlock);
            because.ItsTrue($"PEM over the size bound is too long ({outcome.TooLong})", outcome.TooLong == new PemRead(CertificatePemRefusal.TooLong, false));
            because.ItsTrue($"deep PEM over the size bound is too long, not nesting ({outcome.TooLongAndDeep})", outcome.TooLongAndDeep == new PemRead(CertificatePemRefusal.TooLong, false));
            because.ItsTrue($"another label is not one certificate block ({outcome.WrongLabel})", outcome.WrongLabel == notOneBlock);
            because.ItsTrue($"another label holding deep nesting is a shape refusal, not nesting ({outcome.WrongLabelAndDeep})", outcome.WrongLabelAndDeep == notOneBlock);
            because.ItsTrue($"text before the block is not one certificate block ({outcome.Prefixed})", outcome.Prefixed == notOneBlock);
            because.ItsTrue($"two blocks are not one certificate block ({outcome.Two})", outcome.Two == notOneBlock);
            because.ItsTrue($"bad base64 is not one certificate block ({outcome.BadBase64})", outcome.BadBase64 == notOneBlock);
            because.ItsTrue($"a real certificate missing a base64 line is not DER, not nesting ({outcome.MissingLine})", outcome.MissingLine == notDer);
            because.ItsTrue($"an empty block is not DER ({outcome.EmptyBlock})", outcome.EmptyBlock == notDer);
            because.ItsTrue($"a block of non-DER bytes is not DER ({outcome.NotDerBytes})", outcome.NotDerBytes == notDer);
            because.ItsTrue($"a trailing byte after the element is not DER ({outcome.TrailingByte})", outcome.TrailingByte == notDer);
            because.ItsTrue($"1,000 levels are refused for nesting ({outcome.Deep})", outcome.Deep == new PemRead(CertificatePemRefusal.Nesting, false));
            because.ItsTrue($"shallow DER is read ({outcome.Shallow})", outcome.Shallow == new PemRead(CertificatePemRefusal.None, true));
            because.ItsTrue("the DER read is the DER written", outcome.ShallowDerMatches);
            because.ItsTrue($"a real certificate is read ({outcome.Real})", outcome.Real == new PemRead(CertificatePemRefusal.None, true));
            because.ItsTrue("CertificateDer still returns a real certificate's DER", outcome.CertificateDerReadsReal);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static PemRead Read(string? pem)
    {
        CertificatePemRefusal refusal = CertificateManager.ReadCertificateDer(pem, out byte[]? der);
        return new PemRead(refusal, der is not null);
    }

    /// <summary>The PEM with its second base64 line removed: 64 characters, so the base64 stays well formed.</summary>
    private static string WithoutSecondBase64Line(string pem)
    {
        List<string> lines = pem.Split('\n').ToList();
        lines.RemoveAt(2);
        return string.Join('\n', lines);
    }

    private sealed record PemRead(CertificatePemRefusal Refusal, bool HasDer);

    private sealed record RefusalOutcome(PemRead Null, PemRead Empty, PemRead TooLong, PemRead TooLongAndDeep, PemRead WrongLabel, PemRead WrongLabelAndDeep, PemRead Prefixed, PemRead Two, PemRead BadBase64, PemRead MissingLine, PemRead EmptyBlock, PemRead NotDerBytes, PemRead TrailingByte, PemRead Deep, PemRead Shallow, bool ShallowDerMatches, PemRead Real, bool CertificateDerReadsReal);

    private static string LoadStored(string pem)
    {
        IProfileRepository repo = Substitute.For<IProfileRepository>();
        // Stored under its real hash, so the load reaches the PEM screen (bam.protocol#206 checks the hash first).
        StoreRows(repo, pem, pem.Sha256(), "SHA256");
        IActor actor = Substitute.For<IActor>();
        actor.Handle.Returns("stored");
        try
        {
            new CertificateManager(repo, null!).LoadRootCACertificate(actor);
            return "loaded";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    private static string Pem(string label, byte[] der)
    {
        return new string(System.Security.Cryptography.PemEncoding.Write(label, der)) + "\n";
    }

    private static byte[] NestedSequences(int depth)
    {
        System.Formats.Asn1.AsnWriter writer = new System.Formats.Asn1.AsnWriter(System.Formats.Asn1.AsnEncodingRules.DER);
        for (int level = 0; level < depth; level++)
        {
            writer.PushSequence();
        }
        for (int level = 0; level < depth; level++)
        {
            writer.PopSequence();
        }
        return writer.Encode();
    }

    private sealed record StoredPemOutcome(string Nested, string NestedWithinSize, string BerInExtension, int BerPemLength, string Two, string Prefixed, string WrongLabel, string Oversized, bool TrailingWhitespaceAccepted);

    [UnitTest]
    public void SurviveNestingTheScreenMissesWithinTheSizeBound()
    {
        // Defence in depth (#204 review): even if the depth screen missed something, the parse runs on a stack sized
        // for the deepest nesting a PEM within MaximumPemLength can hold, so it fails cleanly instead of crashing.
        When.A<CertificateManager>("parses, past the screen, a certificate carrying 6,000 indefinite-length levels in BasicConstraints",
            () => new CertificateManager(Substitute.For<IProfileRepository>(), null!),
            _ =>
            {
                byte[] der = Bam.Protocol.Tests.Unit.DerNestingShould.CertificateWithExtension(Bam.Protocol.Tests.Unit.DerNestingShould.IndefiniteSequences(6_000));
                try
                {
                    CertificateManager.ReadOnBoundedStack(der);
                    return new BoundedStackOutcome(der.Length, "returned");
                }
                catch (Exception exception)
                {
                    return new BoundedStackOutcome(der.Length, exception.GetType().Name);
                }
            })
            .TheTest
            .ShouldPass<BoundedStackOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the DER ({outcome.DerLength} bytes) is at least what a PEM within the size bound can carry (16,384 characters of Base64 is about 12,000 bytes)", outcome.DerLength >= 12_000);
                because.ItsTrue($"the parse ended without crashing the process ({outcome.Result})", outcome.Result.Length > 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void WrapWhatBouncyCastleRefusesPastTheScreen()
    {
        // #204 round 5: a certificate within the depth limit that BouncyCastle still refuses (BasicConstraints is an
        // INTEGER, not a SEQUENCE) reaches the parse; the caller must still see the one documented exception.
        When.A<CertificateManager>("loads a stored certificate whose BasicConstraints value is 02 01 05",
            () => new CertificateManager(Substitute.For<IProfileRepository>(), null!),
            _ =>
            {
                byte[] der = Bam.Protocol.Tests.Unit.DerNestingShould.CertificateWithExtension(new byte[] { 0x02, 0x01, 0x05 });
                Exception? failure = LoadStoredFailure(Pem("CERTIFICATE", der));
                return new WrapOutcome(DerNesting.IsWithin(der), failure?.GetType().Name ?? "loaded", failure?.InnerException?.GetType().Name ?? "none");
            })
            .TheTest
            .ShouldPass<WrapOutcome>((because, outcome) =>
            {
                because.ItsTrue("the certificate passes the depth screen, so the parse is reached", outcome.PassesScreen);
                because.ItsTrue($"the load throws InvalidOperationException ({outcome.Thrown})", outcome.Thrown == nameof(InvalidOperationException));
                because.ItsTrue($"wrapping BouncyCastle's CertificateParsingException ({outcome.Inner})", outcome.Inner == "CertificateParsingException");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static Exception? LoadStoredFailure(string pem)
    {
        IProfileRepository repo = Substitute.For<IProfileRepository>();
        // Stored under its real hash, so the load reaches the PEM screen (bam.protocol#206 checks the hash first).
        StoreRows(repo, pem, pem.Sha256(), "SHA256");
        IActor actor = Substitute.For<IActor>();
        actor.Handle.Returns("stored");
        try
        {
            new CertificateManager(repo, null!).LoadRootCACertificate(actor);
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    [UnitTest]
    public void RefuseAStoredCertificateThatDoesNotHashToItsRecordedHash()
    {
        // bam.protocol#206: a certificate row rewritten after it was saved is refused, not loaded.
        When.A<CertificateManager>("loads a saved certificate, the same row with its PEM swapped for another certificate, and rows naming another hash algorithm",
            () => new CertificateManager(Substitute.For<IProfileRepository>(), null!),
            _ =>
            {
                string saved = SelfSignedPem("CN=saved");
                string swapped = SelfSignedPem("CN=swapped");
                return new TamperOutcome(
                    LoadRows(saved, saved.Sha256(), "SHA256", "SHA256"),
                    LoadRows(swapped, saved.Sha256(), "SHA256", "SHA256"),
                    LoadRows(saved, saved.Sha256().ToUpperInvariant(), "sha256", "SHA256"),
                    LoadRows(saved, saved.Sha256(), "SHA1", "SHA256"),
                    LoadRows(saved, saved.Sha256(), "SHA256", "MD5"));
            })
        .TheTest
        .ShouldPass<TamperOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the untouched row loads ({outcome.Untouched})", outcome.Untouched == "loaded");
            because.ItsTrue($"the row whose PEM was swapped after saving is refused ({outcome.Swapped})", outcome.Swapped == "InvalidOperationException: The stored certificate doesn't hash to the hash its actor's certificate row names.");
            because.ItsTrue($"hex case and algorithm-name case don't matter ({outcome.CaseDiffers})", outcome.CaseDiffers == "loaded");
            because.ItsTrue($"an actor row naming another algorithm is refused ({outcome.OtherActorAlgorithm})", outcome.OtherActorAlgorithm.StartsWith("InvalidOperationException: The stored certificate's hash algorithm", StringComparison.Ordinal));
            because.ItsTrue($"a certificate row naming another algorithm is refused ({outcome.OtherCertificateAlgorithm})", outcome.OtherCertificateAlgorithm.StartsWith("InvalidOperationException: The stored certificate's hash algorithm", StringComparison.Ordinal));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private static string SelfSignedPem(string subject)
    {
        using System.Security.Cryptography.RSA key = System.Security.Cryptography.RSA.Create(2048);
        System.Security.Cryptography.X509Certificates.CertificateRequest request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            subject, key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using System.Security.Cryptography.X509Certificates.X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        return certificate.ExportCertificatePem() + "\n";
    }

    private static string LoadRows(string pem, string hash, string actorAlgorithm, string certificateAlgorithm)
    {
        IProfileRepository repo = Substitute.For<IProfileRepository>();
        repo.FindAgentCertificateByHandle("stored").Returns(new AgentCertificateData { AgentHandle = "stored", CertificateHash = hash, CertificateHashAlgorithm = actorAlgorithm });
        repo.FindCertificateByHash(hash).Returns(new CertificateData { Pem = pem, Hash = hash, HashAlgorithm = certificateAlgorithm });
        IActor actor = Substitute.For<IActor>();
        actor.Handle.Returns("stored");
        try
        {
            return new CertificateManager(repo, null!).LoadRootCACertificate(actor) is null ? "null" : "loaded";
        }
        catch (Exception exception)
        {
            return $"{exception.GetType().Name}: {exception.Message}";
        }
    }

    private static void StoreRows(IProfileRepository repo, string pem, string hash, string algorithm)
    {
        repo.FindAgentCertificateByHandle("stored").Returns(new AgentCertificateData { AgentHandle = "stored", CertificateHash = hash, CertificateHashAlgorithm = algorithm });
        repo.FindCertificateByHash(hash).Returns(new CertificateData { Pem = pem, Hash = hash, HashAlgorithm = algorithm });
    }

    private sealed record TamperOutcome(string Untouched, string Swapped, string CaseDiffers, string OtherActorAlgorithm, string OtherCertificateAlgorithm);

    private sealed record WrapOutcome(bool PassesScreen, string Thrown, string Inner);

    private sealed record RoundTripOutcome(X509Certificate Created, X509Certificate Loaded);

    private sealed record BoundedStackOutcome(int DerLength, string Result);

    private sealed record LeafVsCaOutcome(int RootBasicConstraints, int SignedBasicConstraints);
}
