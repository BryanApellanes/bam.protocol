using Bam.Encryption.DeviceKeys;
using Bam.Protocol.Accounts;
using Bam.Test;

namespace Bam.Protocol.Tests.Unit.Accounts;

/// <summary>
/// Client-side append with a key in an <see cref="IDeviceKeyStore"/> (bam.protocol#276).
/// </summary>
[UnitTestMenu("AccountKeyChainAppender Should", Selector = "akap")]
public class AccountKeyChainAppenderShould : UnitTestMenuContainer
{
    [UnitTest]
    public void StartAChainAndAppendWithOnePromptEach()
    {
        When.A<AccountKeyChainAppenderShould>("begins a chain with a store key, then adds a device with it", () => this, _ =>
        {
            using CountingStore store = new CountingStore();
            DeviceKeyInfo phone = store.Create("phone");
            using TestDevice laptop = new TestDevice("Laptop");
            AccountKeyChainAppender appender = new AccountKeyChainAppender(AccountChainBuilder.Verifier(), store);
            AccountKeyAppendResult begun = appender.BeginAsync(Genesis(store, phone, DeviceKeyProtection.Hardware, ProcessModes.Dev), phone.Id, "Start your account").GetAwaiter().GetResult();
            int signsAfterBegin = store.Signs;
            AccountKeyAppendResult.Appended? started = begun as AccountKeyAppendResult.Appended;
            AccountKeyAppendResult added = started == null
                ? begun
                : appender.AppendAsync(started.Chain, Adding(laptop, phone.Fingerprint), phone.Id, "Add your laptop").GetAwaiter().GetResult();
            AccountKeyAppendResult.Appended? appended = added as AccountKeyAppendResult.Appended;
            bool independentlyVerified = appended != null && AccountChainBuilder.Verifier().Verify(new AccountKeyChain(appended.Chain.Envelopes)) is AccountKeyVerification.Verified;
            return new AppendOutcome(Describe(begun), Describe(added), signsAfterBegin, store.Signs, store.Reasons, started?.State.AccountId == phone.Fingerprint,
                appended?.Entry.Seq, appended?.State.HeadSeq, appended?.State.Devices.ContainsKey(laptop.Fingerprint) ?? false,
                appended != null && appended.Chain.Envelopes[^1].AsSpan().SequenceEqual(appended.Envelope), independentlyVerified);
        })
        .TheTest
        .ShouldPass<AppendOutcome>((because, outcome) =>
        {
            because.ItsTrue($"genesis is signed ({outcome.Begun})", outcome.Begun == "appended");
            because.ItsTrue($"the device is added ({outcome.Added})", outcome.Added == "appended");
            because.ItsTrue($"each append prompts exactly once ({outcome.SignsAfterBegin}, {outcome.Signs})", outcome.SignsAfterBegin == 1 && outcome.Signs == 2);
            because.ItsTrue($"the app's prompt text reaches the store ({string.Join(" | ", outcome.Reasons)})", outcome.Reasons.SequenceEqual(new[] { "Start your account", "Add your laptop" }));
            because.ItsTrue("the account id is the genesis key's fingerprint", outcome.AccountIsGenesisKey);
            because.ItsTrue($"the entry is at head+1 and is the new head ({outcome.Seq}, {outcome.HeadSeq})", outcome.Seq == 1 && outcome.HeadSeq == 1);
            because.ItsTrue("the new state lists the added device", outcome.ListsLaptop);
            because.ItsTrue("the envelope handed back is the one appended", outcome.EnvelopeIsLast);
            because.ItsTrue("another verifier accepts the chain", outcome.IndependentlyVerified);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseBeforePromptingWhenTheEntryWouldBeRefused()
    {
        When.A<AccountKeyChainAppenderShould>("tries appends that break a rule, and counts the prompts", () => this, _ =>
        {
            using CountingStore store = new CountingStore();
            DeviceKeyInfo phone = store.Create("phone");
            DeviceKeyInfo stranger = store.Create("stranger");
            DeviceKeyInfo request = store.Create("request");
            DeviceKeyInfo soft = store.Create("soft");
            using TestDevice laptop = new TestDevice("Laptop");
            AccountKeyChainAppender appender = new AccountKeyChainAppender(AccountChainBuilder.Verifier(), store);

            // The phone is listed with the store's "request" key as its request key.
            AccountDeviceKey listed = new AccountDeviceKey(phone.PublicKeySpki, request.PublicKeySpki, "Phone", DeviceKeyProtection.Hardware);
            AccountKeyChain chain = ((AccountKeyAppendResult.Appended)appender.BeginAsync(new GenesisOperation(listed, ProcessModes.Dev, store.Consent(phone, request, listed, phone.Fingerprint, ProcessModes.Dev)), phone.Id).GetAwaiter().GetResult()).Chain;
            AccountKeyChain softChain = ((AccountKeyAppendResult.Appended)appender.BeginAsync(Genesis(store, soft, DeviceKeyProtection.Software, ProcessModes.Dev), soft.Id).GetAwaiter().GetResult()).Chain;
            int before = store.Signs;
            List<byte[]> tampered = chain.Envelopes.ToList();
            tampered[0] = tampered[0].ToArray();
            tampered[0][^1] ^= 0x01;

            List<string> results = new List<string>
            {
                Describe(appender.AppendAsync(chain, Adding(laptop, phone.Fingerprint), stranger.Id).GetAwaiter().GetResult()),
                Describe(appender.AppendAsync(chain, Adding(laptop, phone.Fingerprint), request.Id).GetAwaiter().GetResult()),
                Describe(appender.AppendAsync(softChain, Adding(laptop, soft.Fingerprint), soft.Id).GetAwaiter().GetResult()),
                Describe(appender.AppendAsync(chain, new RemoveDeviceOperation(laptop.Fingerprint, AccountKeyRemovalReason.Retired, null), phone.Id).GetAwaiter().GetResult()),
                Describe(appender.AppendAsync(new AccountKeyChain(tampered), Adding(laptop, phone.Fingerprint), phone.Id).GetAwaiter().GetResult()),
                Describe(appender.AppendAsync(new AccountKeyChain(Array.Empty<byte[]>()), Adding(laptop, phone.Fingerprint), phone.Id).GetAwaiter().GetResult()),
                Describe(appender.AppendAsync(chain, new GenesisOperation(laptop.Key, ProcessModes.Dev, null), phone.Id).GetAwaiter().GetResult()),
                Describe(appender.BeginAsync(new GenesisOperation(laptop.Key, ProcessModes.Dev, null), phone.Id).GetAwaiter().GetResult()),
                Describe(appender.BeginAsync(Genesis(store, phone, DeviceKeyProtection.Hardware, ProcessModes.Prod), phone.Id).GetAwaiter().GetResult()),
                Describe(appender.BeginAsync(Genesis(store, phone, DeviceKeyProtection.Hardware, (ProcessModes)99), phone.Id).GetAwaiter().GetResult()),
                Describe(Limited(store, new AccountKeyChainOptions { ExpectedLevel = ProcessModes.Dev, MaximumEntries = 1 }).AppendAsync(chain, Adding(laptop, phone.Fingerprint), phone.Id).GetAwaiter().GetResult()),
                Describe(Limited(store, new AccountKeyChainOptions { ExpectedLevel = ProcessModes.Dev, MaximumEnvelopeBytes = chain.Envelopes[0].Length }).AppendAsync(chain, Adding(laptop, phone.Fingerprint), phone.Id).GetAwaiter().GetResult()),
                Describe(appender.AppendAsync(chain, new AddDeviceOperation(laptop.Key, null), phone.Id).GetAwaiter().GetResult()),
                Describe(appender.AppendAsync(chain, Adding(laptop, soft.Fingerprint), phone.Id).GetAwaiter().GetResult()),
                Describe(appender.BeginAsync(new GenesisOperation(listed, ProcessModes.Dev, null), phone.Id).GetAwaiter().GetResult()),
            };
            return new RefusalOutcome(results, store.Signs - before);
        })
        .TheTest
        .ShouldPass<RefusalOutcome>((because, outcome) =>
        {
            string[] expected =
            {
                "refused SignerNotCurrent at 1",
                "refused RequestKeyCannotSign at 1",
                "refused SoftwareKeyCannotAddDevice at 1",
                "refused UnknownKey at 1",
                "refused BadSignature at 0",
                "refused EmptyChain at -1",
                "refused SeqOutOfOrder at 1",
                "refused SignerNotCurrent at 0",
                "refused WrongLevel at 0",
                "refused WrongLevel at 0",
                "refused TooManyEntries at 1",
                "refused EnvelopeTooLarge at 1",
                "refused AddedKeyDidNotConsent at 1",
                "refused AddedKeyDidNotConsent at 1",
                "refused AddedKeyDidNotConsent at 0",
            };
            because.ItsTrue($"each is refused with its rule ({string.Join(" | ", outcome.Results)})", outcome.Results.SequenceEqual(expected));
            because.ItsTrue($"and nobody was prompted ({outcome.Prompts})", outcome.Prompts == 0);
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    [UnitTest]
    public void PassTheStoresFailuresThroughUnchanged()
    {
        When.A<AccountKeyChainAppenderShould>("appends while the store fails in each way the app must handle", () => this, _ =>
        {
            using CountingStore store = new CountingStore();
            DeviceKeyInfo phone = store.Create("phone");
            using TestDevice laptop = new TestDevice("Laptop");
            AccountKeyChainAppender appender = new AccountKeyChainAppender(AccountChainBuilder.Verifier(), store);
            AccountKeyChain chain = ((AccountKeyAppendResult.Appended)appender.BeginAsync(Genesis(store, phone, DeviceKeyProtection.Hardware, ProcessModes.Dev), phone.Id).GetAwaiter().GetResult()).Chain;
            List<string> results = new List<string>();
            foreach (DeviceKeyErrorCategory category in new[] { DeviceKeyErrorCategory.Cancelled, DeviceKeyErrorCategory.KeyInvalidated, DeviceKeyErrorCategory.UserVerificationFailed })
            {
                store.FailSign = new DeviceKeyError(category, $"{category} from the platform");
                results.Add(Describe(appender.AppendAsync(chain, Adding(laptop, phone.Fingerprint), phone.Id).GetAwaiter().GetResult()));
            }
            store.FailSign = null;
            results.Add(Describe(appender.AppendAsync(chain, Adding(laptop, phone.Fingerprint), new DeviceKeyId("account", "gone")).GetAwaiter().GetResult()));
            using CancellationTokenSource cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            results.Add(Describe(appender.AppendAsync(chain, Adding(laptop, phone.Fingerprint), phone.Id, null, cancelled.Token).GetAwaiter().GetResult()));
            store.ThrowOnCancel = true;
            results.Add(Describe(appender.AppendAsync(chain, Adding(laptop, phone.Fingerprint), phone.Id, null, cancelled.Token).GetAwaiter().GetResult()));
            store.ThrowOnCancel = false;
            store.SignAs = store.Create("impostor").Id;
            results.Add(Describe(appender.AppendAsync(chain, Adding(laptop, phone.Fingerprint), phone.Id).GetAwaiter().GetResult()));
            store.SignAs = null;
            store.SignatureBytes = new byte[] { 0x30, 0x03, 0x02, 0x01, 0x00 };
            results.Add(Describe(appender.AppendAsync(chain, Adding(laptop, phone.Fingerprint), phone.Id).GetAwaiter().GetResult()));
            store.SignatureBytes = null;
            store.CancelOnItsOwn = true;
            results.Add(Describe(appender.AppendAsync(chain, Adding(laptop, phone.Fingerprint), phone.Id).GetAwaiter().GetResult()));
            return new FailureOutcome(results);
        })
        .TheTest
        .ShouldPass<FailureOutcome>((because, outcome) =>
        {
            string[] expected =
            {
                "failed Cancelled: Cancelled from the platform",
                "failed KeyInvalidated: KeyInvalidated from the platform",
                "failed UserVerificationFailed: UserVerificationFailed from the platform",
            };
            because.ItsTrue($"a sign failure comes back as the store gave it ({string.Join(" | ", outcome.Results)})", outcome.Results.Take(3).SequenceEqual(expected));
            because.ItsTrue($"a missing key is the store's KeyNotFound ({outcome.Results[3]})", outcome.Results[3].StartsWith("failed KeyNotFound", StringComparison.Ordinal));
            because.ItsTrue($"a cancelled token is the store's Cancelled ({outcome.Results[4]})", outcome.Results[4].StartsWith("failed Cancelled", StringComparison.Ordinal));
            because.ItsTrue($"and a store that throws on a cancelled token still gives Cancelled, not an exception ({outcome.Results[5]})", outcome.Results[5] == "failed Cancelled: The request was cancelled.");
            because.ItsTrue($"a store that signs with the wrong key is caught by the check after signing, and flagged ({outcome.Results[6]})", outcome.Results[6] == "refused BadSignature at 1 after signing");
            because.ItsTrue($"a signature that isn't strict DER is a refusal after signing, not an exception ({outcome.Results[7]})", outcome.Results[7] == "refused BadSignature at 1 after signing");
            because.ItsTrue($"a cancellation the store raises on its own is Cancelled, not an exception ({outcome.Results[8]})", outcome.Results[8] == "failed Cancelled: The device key store cancelled the request.");
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    // A genesis listing a store key as its device key, with a fresh store key as its request key, and both keys' consent
    // (bam.protocol#374), signed without counting as prompts. A level outside the three gets no consent.
    private static GenesisOperation Genesis(CountingStore store, DeviceKeyInfo key, DeviceKeyProtection protection, ProcessModes level)
    {
        DeviceKeyInfo request = store.Create("request-" + Guid.NewGuid().ToString("N"));
        AccountDeviceKey listed = new AccountDeviceKey(key.PublicKeySpki, request.PublicKeySpki, "Phone", protection);
        return new GenesisOperation(listed, level, store.Consent(key, request, listed, key.Fingerprint, level));
    }

    // An add-device of a test device, with its consent to join the chain whose id is given, at dev.
    private static AddDeviceOperation Adding(TestDevice device, string chainId) => new AddDeviceOperation(device.Key, device.Consent(chainId));

    private static AccountKeyChainAppender Limited(IDeviceKeyStore store, AccountKeyChainOptions options) => new AccountKeyChainAppender(AccountChainBuilder.Verifier(options), store);

    private static string Describe(AccountKeyAppendResult result) => result switch
    {
        AccountKeyAppendResult.Appended => "appended",
        AccountKeyAppendResult.Refused refused => $"refused {refused.Code} at {refused.Seq}" + (refused.AfterSigning ? " after signing" : string.Empty),
        AccountKeyAppendResult.DeviceKeyFailed failed => $"failed {failed.Error.Category}: {failed.Error.Message}",
        _ => "unknown",
    };

    /// <summary>A software store that counts prompts, records their text, and can be told to fail signing.</summary>
    private sealed class CountingStore : IDeviceKeyStore, IDisposable
    {
        private readonly InMemoryDeviceKeyStore _inner = new InMemoryDeviceKeyStore();

        public int Signs { get; private set; }

        public List<string> Reasons { get; } = new List<string>();

        public DeviceKeyError? FailSign { get; set; }

        public bool ThrowOnCancel { get; set; }

        public DeviceKeyId? SignAs { get; set; }

        public byte[]? SignatureBytes { get; set; }

        public bool CancelOnItsOwn { get; set; }

        /// <summary>Both keys' consent, signed by the inner store so it doesn't count as a prompt; null when the payload
        /// can't be built.</summary>
        public AddedKeyConsent? Consent(DeviceKeyInfo device, DeviceKeyInfo request, AccountDeviceKey listed, string chainId, ProcessModes level)
        {
            string nonce = AddedKeyConsent.NewNonce();
            AccountKeyCodecResult<byte[]> payload = AddedKeyConsent.Payload(level, chainId, listed, nonce);
            if (!payload.Succeeded)
            {
                return null;
            }
            byte[] deviceSignature = _inner.SignAsync(device.Id, payload.Value!).GetAwaiter().GetResult().Value!.Der;
            byte[] requestSignature = _inner.SignAsync(request.Id, payload.Value!).GetAwaiter().GetResult().Value!.Der;
            return AddedKeyConsent.FromSignatures(nonce, deviceSignature, requestSignature).Value;
        }

        public DeviceKeyInfo Create(string alias)
            => _inner.CreateAsync(new DeviceKeyCreateRequest { Scope = "account", Alias = alias, MinimumProtection = DeviceKeyProtection.Software }).GetAwaiter().GetResult().Value!;

        public Task<DeviceKeyCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) => _inner.GetCapabilitiesAsync(cancellationToken);

        public Task<DeviceKeyResult<DeviceKeyInfo>> CreateAsync(DeviceKeyCreateRequest request, CancellationToken cancellationToken = default) => _inner.CreateAsync(request, cancellationToken);

        public Task<DeviceKeyResult<DeviceKeySignature>> SignAsync(DeviceKeyId id, byte[] data, string? promptReason = null, CancellationToken cancellationToken = default)
        {
            Signs++;
            if (ThrowOnCancel)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (CancelOnItsOwn)
            {
                throw new OperationCanceledException("The platform dismissed the prompt.");
            }
            if (SignatureBytes != null)
            {
                return Task.FromResult(DeviceKeyResult<DeviceKeySignature>.Success(new DeviceKeySignature { Id = id, Der = SignatureBytes }));
            }
            if (promptReason != null)
            {
                Reasons.Add(promptReason);
            }
            return FailSign != null
                ? Task.FromResult(DeviceKeyResult<DeviceKeySignature>.Failure(FailSign.Category, FailSign.Message))
                : _inner.SignAsync(SignAs ?? id, data, promptReason, cancellationToken);
        }

        public Task<DeviceKeyResult<DeviceKeyInfo>> GetAsync(DeviceKeyId id, CancellationToken cancellationToken = default)
        {
            if (ThrowOnCancel)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            return _inner.GetAsync(id, cancellationToken);
        }

        public Task<DeviceKeyResult<IReadOnlyList<DeviceKeyInfo>>> ListAsync(string scope, CancellationToken cancellationToken = default) => _inner.ListAsync(scope, cancellationToken);

        public Task<DeviceKeyResult<bool>> DeleteAsync(DeviceKeyId id, CancellationToken cancellationToken = default) => _inner.DeleteAsync(id, cancellationToken);

        public void Dispose() => _inner.Dispose();
    }

    private sealed record AppendOutcome(string Begun, string Added, int SignsAfterBegin, int Signs, List<string> Reasons, bool AccountIsGenesisKey, long? Seq, long? HeadSeq, bool ListsLaptop, bool EnvelopeIsLast, bool IndependentlyVerified);

    private sealed record RefusalOutcome(List<string> Results, int Prompts);

    private sealed record FailureOutcome(List<string> Results);
}
