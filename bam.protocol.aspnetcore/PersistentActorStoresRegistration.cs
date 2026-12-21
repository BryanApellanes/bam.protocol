using Bam.Data.Objects;
using Bam.Data.Repositories;
using Bam.DependencyInjection;
using Bam.Encryption;
using Bam.Protocol.Data;
using Bam.Protocol.Data.Common;
using Bam.Protocol.Data.Profile;
using Bam.Protocol.Profile;
using Bam.Storage;
using Bam.Storage.Encryption;
using Bam.UserAccounts;
using Microsoft.Extensions.DependencyInjection;

namespace Bam.Protocol.AspNetCore;

/// <summary>
/// Composes everything an actor-auth host has to keep across restarts, and bridges it into ASP.NET, so a host serves
/// <c>/actor/register|challenge|confirm|token</c> and <c>/invoke</c> with two calls instead of hand-wiring the stores.
/// </summary>
/// <remarks>
/// Host wiring:
/// <code>
/// ServiceRegistry actorStores = new ServiceRegistry().AddPersistentActorStores(storeOptions, actorOptions);
/// builder.Services.AddActorAuthentication(actorStores);
/// builder.Services.AddBamInvocation(webServices, invocationOptions);
/// </code>
/// The options instance passed here is the one that runs: nothing is defaulted or overridden, so request-proof settings
/// (audience, accepted versions) flow from the host's configuration. A host that wants its own
/// <see cref="IRequestProofNonceStore"/> or <see cref="IActorAdmission"/> registers it in the registry first; both are
/// kept. Composed from bamgateway's <c>ComposedActorAuthentication</c> (bam.protocol#140).
/// </remarks>
public static class PersistentActorStoresRegistration
{
    /// <summary>The named-key entry holding the encrypted stores' AES key.</summary>
    public const string StoreKeyName = "actor-auth-store-aes-key";

    /// <summary>The named-key entry holding the encrypted stores' AES IV.</summary>
    public const string StoreIvName = "actor-auth-store-aes-iv";

    /// <summary>
    /// Composes the persistent stores (by default under <see cref="ActorStoreOptions.DataRoot"/>; see
    /// <see cref="ActorStoreOptions.ResolveKeysPath"/> and <see cref="ActorStoreOptions.ResolveProfilePath"/>) and
    /// registers actor authentication over them:
    /// <list type="bullet">
    /// <item><description>named key storage in the keys directory, with the stores' AES key created once and kept there (<see cref="LoadOrCreateStoreKey"/>);</description></item>
    /// <item><description>the encrypted profile and key-set store in the profile directory, and an <see cref="ObjectDataRepository"/> over it for challenges and confirmations;</description></item>
    /// <item><description>the issuer's opaque private-key store in the keys directory's <c>private/</c>, its file names keyed by HMAC keys kept in the keys directory (<see cref="NamedKeyStorageHmacKeyProvider"/>);</description></item>
    /// <item><description>the certificate manager, issuing as <see cref="ActorStoreOptions.ServerName"/>, whose key set is provisioned on first start;</description></item>
    /// <item><description>device-key account confirmation, recorded for <see cref="ConfirmedActorAdmission"/> when <see cref="ActorStoreOptions.AdmitConfirmedActors"/> is set;</description></item>
    /// <item><description>the server signing key in Hybrid mode (<see cref="ActorAuthenticationRegistration.EnsureServerKey"/>), then <see cref="ActorAuthenticationRegistration.AddActorAuthentication(ServiceRegistry, ActorAuthenticationOptions?)"/>.</description></item>
    /// </list>
    /// </summary>
    /// <param name="registry">The registry to compose into; normally a new one dedicated to actor authentication.</param>
    /// <param name="storeOptions">Where the stores live and the host's identity.</param>
    /// <param name="actorOptions">The actor-auth options, used as given.</param>
    /// <returns><paramref name="registry"/>.</returns>
    /// <exception cref="ArgumentException"><see cref="ActorStoreOptions.DataRoot"/> or <see cref="ActorStoreOptions.ServerName"/> is blank, or <see cref="ActorStoreOptions.ServerName"/> doesn't match <see cref="KeySetHandles.Pattern"/>.</exception>
    /// <exception cref="InvalidOperationException">Only one of the store key and IV exists, or the issuer's key set exists but its private keys can't be read.</exception>
    public static ServiceRegistry AddPersistentActorStores(this ServiceRegistry registry, ActorStoreOptions storeOptions, ActorAuthenticationOptions actorOptions)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(storeOptions);
        ArgumentNullException.ThrowIfNull(actorOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(storeOptions.DataRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(storeOptions.ServerName);
        // The issuer's key set registers under ServerName, so it is held to the handle pattern (bam.protocol#158).
        // Checked before anything touches the data root, so a bad name fails at startup with the setting named.
        if (!KeySetHandles.IsValid(storeOptions.ServerName))
        {
            throw new ArgumentException(
                $"ActorStoreOptions.ServerName '{storeOptions.ServerName}' must match {KeySetHandles.Pattern}: the issuer's key set registers under it, and key set handles are limited to that pattern.",
                nameof(storeOptions));
        }

        string keysRoot = storeOptions.ResolveKeysPath();
        FileNamedKeyStorage keys = new FileNamedKeyStorage(keysRoot);
        AesKey storeKey = LoadOrCreateStoreKey(keys);

        // The persisted key keeps enrolled key sets readable across restarts; the one-argument overload would make a key
        // for this process only (bam.protocol#42).
        registry.AddEncryptedProfileRepository(storeOptions.ResolveProfilePath(), storeKey);
        if (storeOptions.RotationInterval is TimeSpan interval)
        {
            registry.For<KeySetRotationPolicy>().Use(new KeySetRotationPolicy(interval, TimeProvider.System));
        }

        registry.For<IAdminPublicKeySource>().Use(new StaticAdminPublicKeySource(storeOptions.AdminPublicKeyPem));
        registry.For<IRepository>().UseSingleton<ObjectDataRepository>();

        string privateRoot = Path.Combine(keysRoot, ActorStoreOptions.PrivateDirectory);
        FileNamedKeyStorage.CreatePrivateDirectory(privateRoot);
        registry.For<FsSlottedStorage>().Use(new FsSlottedStorage(privateRoot));
        registry.For<IHmacKeyProvider>().Use(new NamedKeyStorageHmacKeyProvider(keys));
        registry.For<OpaqueFsKeyValuePairStorage>().Use<OpaqueFsKeyValuePairStorage>(
            composed => new OpaqueFsKeyValuePairStorage(composed.Get<FsSlottedStorage>(), storeKey, composed.Get<IHmacKeyProvider>()));
        registry.For<IPrivateKeyManager>().Use<PrivateKeyManager>(
            composed => new PrivateKeyManager(composed.Get<OpaqueFsKeyValuePairStorage>()));
        registry.For<IKeyManager>().Use<KeyManager>(
            composed => new KeyManager(composed.Get<IProfileRepository>(), composed.Get<IPrivateKeyManager>()));

        ActorData issuer = new ActorData { Handle = storeOptions.ServerName, Name = storeOptions.ServerName };
        registry.AddCertificateManager(issuer);
        registry.AddDeviceKeyAccountConfirmation();
        if (storeOptions.AdmitConfirmedActors)
        {
            ThrowIfAllowlisted(actorOptions);
            ConfirmedActorStore confirmations = new ConfirmedActorStore(registry.Get<IRepository>());
            IAccountConfirmation deviceKeys = registry.Get<IAccountConfirmation>();
            registry.For<ConfirmedActorStore>().Use(confirmations);
            registry.For<IAccountConfirmation>().Use(new RecordingAccountConfirmation(deviceKeys, registry.Get<IPublicKeySetResolver>(), confirmations));
            if (!registry.Contains<IActorAdmission>())
            {
                registry.For<IActorAdmission>().Use(new ConfirmedActorAdmission(confirmations));
            }
        }

        registry.For<INamedKeyStorage>().Use(keys);
        if (actorOptions.Mode == ActorAuthenticationMode.Hybrid)
        {
            ActorAuthenticationRegistration.EnsureServerKey(keys, actorOptions);
        }

        registry.AddActorAuthentication(actorOptions);
        ProvisionIssuerIdentity(registry, issuer);
        return registry;
    }

    /// <summary>
    /// Refuses confirmation-gated admission on a host that lists admitted handles. Registration and confirmation are
    /// anonymous, and confirming proves only possession of a key the registrant chose, so confirmation-gated admission is
    /// open enrollment. It would silently replace the allowlist rather than add to it.
    /// </summary>
    private static void ThrowIfAllowlisted(ActorAuthenticationOptions actorOptions)
    {
        if (actorOptions.AdmittedHandles.Any(handle => !string.IsNullOrWhiteSpace(handle)))
        {
            throw new InvalidOperationException(
                "AdmitConfirmedActors admits anyone who registers and confirms a key of their own, which is open enrollment; " +
                "it can't be combined with ActorAuth:AdmittedHandles. A host that admits a fixed list leaves AdmitConfirmedActors off.");
        }
    }

    /// <summary>
    /// Registers actor authentication in <paramref name="services"/> over a registry composed by
    /// <see cref="AddPersistentActorStores"/>: the key-set store, the confirmation flow, named key storage, the admission
    /// check and the nonce store all come from it, so the ASP.NET endpoints and the middleware share one set of stores.
    /// </summary>
    /// <param name="services">The host's service collection.</param>
    /// <param name="actorStores">The composed registry, dedicated to actor authentication: it is claimed for it, and a
    /// registry already claimed for passkey accounts is refused.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="actorStores"/> wasn't composed by <see cref="AddPersistentActorStores"/>,
    /// or it is already used for passkey accounts (<see cref="ActorStoresClaim"/>).</exception>
    public static IServiceCollection AddActorAuthentication(this IServiceCollection services, ServiceRegistry actorStores)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(actorStores);
        if (!actorStores.Contains<ActorAuthenticationOptions>() || !actorStores.Contains<IPublicKeySetResolver>())
        {
            throw new InvalidOperationException("The registry must be composed by AddPersistentActorStores before it is bridged into the service collection.");
        }

        // Claimed before anything is copied: a registry already turned into passkey accounts is refused here, and
        // PasskeyAccountStore.Create refuses this one from now on, whichever order a host calls them in
        // (bam.useraccounts#46).
        ActorStoresClaim.Claim(actorStores, ActorStoresUse.ActorAuthentication);

        ActorAuthenticationOptions options = actorStores.Get<ActorAuthenticationOptions>();
        services.AddSingleton(actorStores.Get<IPublicKeySetResolver>());
        services.AddSingleton(actorStores.Get<IPublicKeySetRegistrar>());
        services.AddSingleton(actorStores.Get<IAccountConfirmation>());
        services.AddSingleton(actorStores.Get<INamedKeyStorage>());
        // Registered before AddActorAuthentication, whose TryAdd then keeps these instead of making a second admission
        // check and a second nonce store beside the registry's.
        services.AddSingleton(actorStores.Get<IActorAdmission>());
        services.AddSingleton(actorStores.Get<IRequestProofNonceStore>());
        return services.AddActorAuthentication(options);
    }

    /// <summary>
    /// Loads the encrypted stores' AES key and IV from <paramref name="keys"/>, or creates and keeps both when neither
    /// exists. Exactly one of them present means the key directory is damaged or half-restored; a fresh pair would
    /// silently orphan the encrypted stores, so this throws instead.
    /// </summary>
    /// <param name="keys">The named key storage.</param>
    /// <returns>The stores' key.</returns>
    /// <exception cref="InvalidOperationException">Only one of the key and the IV exists, or a new pair couldn't be saved.</exception>
    public static AesKey LoadOrCreateStoreKey(INamedKeyStorage keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        byte[]? key = keys.GetNamedKey(StoreKeyName);
        byte[]? iv = keys.GetNamedKey(StoreIvName);
        bool hasKey = key is { Length: > 0 };
        bool hasIv = iv is { Length: > 0 };
        if (hasKey && hasIv)
        {
            return new AesKey(key!, iv!);
        }

        if (hasKey != hasIv)
        {
            string missing = hasKey ? StoreIvName : StoreKeyName;
            throw new InvalidOperationException($"The actor store key directory is incomplete: '{missing}' is missing while its pair exists. Restore both from backup; new ones would orphan the encrypted stores.");
        }

        AesKey created = new AesKey();
        if (!keys.SaveNamedKey(StoreKeyName, created.Key) || !keys.SaveNamedKey(StoreIvName, created.IV))
        {
            throw new InvalidOperationException("The actor store key could not be saved.");
        }

        return created;
    }

    /// <summary>
    /// Registers the issuer's key set (RSA for certificate signing, ECC for key agreement) on first start, keeping the
    /// private halves in the opaque store. On later starts it checks the private keys are still readable, so a damaged or
    /// moved key directory fails start-up with a clear message instead of answering 500 on every confirmation.
    /// </summary>
    private static void ProvisionIssuerIdentity(ServiceRegistry registry, IActor issuer)
    {
        IPublicKeySetResolver resolver = registry.Get<IPublicKeySetResolver>();
        if (resolver.ResolveByHandle(issuer.Handle) is not null)
        {
            try
            {
                registry.Get<IKeyManager>().GetSigningKey(issuer);
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IOException)
            {
                throw new InvalidOperationException($"The issuer '{issuer.Handle}' has a registered key set but its private keys can't be read. Restore the keys directory together with the profile store, or start from an empty data root.", exception);
            }

            return;
        }

        IPrivateKeyManager privateKeys = registry.Get<IPrivateKeyManager>();
        IPublicKey rsa = privateKeys.GeneratePrivateRsaKey();
        IPublicKey ecc = privateKeys.GeneratePrivateEccKey();
        registry.Get<IPublicKeySetRegistrar>().Register(new PublicKeySetData
        {
            KeySetHandle = issuer.Handle,
            PublicRsaKey = rsa.Pem,
            PublicEccKey = ecc.Pem,
        });
    }
}
