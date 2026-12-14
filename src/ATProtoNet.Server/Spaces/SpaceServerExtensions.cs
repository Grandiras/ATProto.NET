using ATProtoNet.Auth;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Server.Authentication;
using ATProtoNet.Server.Xrpc;
using ATProtoNet.Spaces;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace ATProtoNet.Server.Spaces;

/// <summary>Registers the space server: the credential verifiers, and the XRPC endpoints for a space authority, a repo host, and a syncer.</summary>
/// <remarks>
/// <para>The parts are registered separately because they are separate services in
/// practice. A PDS is a repo host for its accounts and an authority for the spaces anchored on them,
/// a dedicated space service is an authority and nothing else, and an application that syncs spaces is
/// neither and needs only <see cref="AddSpaceNotificationReceiver{THandler}"/>. Register only what a
/// service actually implements: a route that answers is a route that has to be secured.</para>
/// <para>Endpoints are registered through the ordinary XRPC handler routing, so
/// <c>MapXrpcEndpoints()</c> maps them alongside an application's own.</para>
/// </remarks>
/// <example>
/// <code>
/// builder.Services
///     .AddAtProtoSpaces(options =>
///     {
///         options.ServiceDid = Did.Parse("did:web:pds.example.com");
///     })
///     .AddSpaceAuthority&lt;MyAuthorityStore&gt;(signingKey)
///     .AddSpaceManagement&lt;MyManagementStore&gt;()
///     .AddSpaceRepoHost&lt;MyRepoHost&gt;();
///
/// app.MapXrpcEndpoints();
/// </code>
/// </example>
public static class SpaceServerExtensions
{
    /// <summary>The named <see cref="HttpClient"/> the space server's outbound calls use.</summary>
    public const string HttpClientName = "AtProtoSpaces";

    /// <summary>The service key of the <see cref="IDidResolver"/> the space server resolves DID documents through: a cache of its own, configured by <see cref="SpaceServerOptions.DidCache"/>.</summary>
    public const string DidResolverKey = "ATProtoNet.Server.Spaces";

    /// <summary>Registers the credential verification layer: delegation token, space credential, HTTP message signature and client attestation verification.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures <see cref="SpaceServerOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// <para>This is the half that has to be right, and it is registered on its own so a service
    /// that only needs to <em>verify</em> — a moderation service, a proxy, a test harness — can
    /// take it without also standing up an endpoint surface.</para>
    /// <para>The options go through <see cref="Microsoft.Extensions.Options.IOptions{TOptions}"/>:
    /// every call's <paramref name="configure"/> applies, they bind from configuration with
    /// <c>services.Configure&lt;SpaceServerOptions&gt;(section)</c> (all but
    /// <see cref="SpaceServerOptions.ServiceDid"/>, which is set in code), and they are validated
    /// when the host starts.</para>
    /// </remarks>
    public static IServiceCollection AddAtProtoSpaces(
        this IServiceCollection services, Action<SpaceServerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddValidatedOptions(configure, ValidateOptions);

        services.AddHttpClient(HttpClientName, client =>
        {
            // Fetching a client's metadata, asking a managing app and confirming a registration all
            // sit on the critical path of a credential request, so they fail fast rather than
            // holding it open, and no answer to any of them is large.
            client.Timeout = TimeSpan.FromSeconds(10);
            client.MaxResponseContentBufferSize = 256 * 1024;
        })
            // Every URL this client reaches comes from a party the service does not control: a
            // syncer's registration, a managing app's DID document, a client ID. So it connects only to
            // public addresses, follows no redirects, and honours the identity development opt-out.
            .ConfigurePrimaryHttpMessageHandler(sp =>
                IdentityNetworkPolicy.CreateHandler(sp.GetRequiredService<IdentityResolverOptions>().AllowPrivateNetworks));

        InMemoryDefaultsWarning.TryAdd<IJtiReplayStore, InMemoryJtiReplayStore>(services);
        InMemoryDefaultsWarning.TryAdd<ISpaceCredentialRevocationStore, InMemorySpaceCredentialRevocationStore>(services);

        // Every authenticated request resolves a DID document. The space server keeps a cache of
        // its own, with a lifetime short enough that a rotated key stops verifying quickly, and
        // fetches under the shared identity options.
        services.AddAtProtoIdentity();
        services.TryAddKeyedSingleton<IDidResolver>(DidResolverKey, (sp, _) =>
        {
            var cache = sp.GetRequiredService<SpaceServerOptions>().DidCache;
            return new CachingDidResolver(
                new DidResolver(sp.GetRequiredService<IdentityResolverOptions>()),
                cache,
                cache.UseDistributedCache ? sp.GetRequiredService<IDistributedCache>() : null,
                sp.GetService<TimeProvider>(),
                sp.GetService<ILogger<CachingDidResolver>>(),
                ownsInner: true);
        });
        services.TryAddSingleton<ISpaceCallerResolver, ClaimsSpaceCallerResolver>();

        // The one outbound fetch that needs the named, SSRF-safe client.
        services.TryAddSingleton<ISpaceClientMetadataResolver>(sp => new HttpSpaceClientMetadataResolver(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName),
            sp.GetRequiredService<SpaceServerOptions>()));

        // The verifiers take the space server's own resolver through [FromKeyedServices], and a
        // registered TimeProvider when there is one.
        services.TryAddSingleton<SpaceDelegationTokenVerifier>();
        services.TryAddSingleton<SpaceCredentialVerifier>();
        services.TryAddSingleton<SpaceClientAttestationVerifier>();
        services.TryAddSingleton<SpaceRequestAuthenticator>();

        return services;
    }

    // The checks AddAtProtoSpaces runs on the options when the host starts.
    internal static void ValidateOptions(SpaceServerOptions options)
    {
        RequirePositive(options.MaxSingleUseTokenLifetime, nameof(options.MaxSingleUseTokenLifetime));
        RequirePositive(options.CredentialLifetime, nameof(options.CredentialLifetime));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            options.CredentialLifetime, SpaceTokens.MaxCredentialLifetime, nameof(options.CredentialLifetime));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ClockSkew, TimeSpan.Zero, nameof(options.ClockSkew));
        ArgumentNullException.ThrowIfNull(options.DidCache, nameof(options.DidCache));
        options.DidCache.Validate();

        static void RequirePositive(TimeSpan value, string name) =>
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero, name);
    }

    /// <summary>Registers the space-authority endpoints: <c>authorizeSpaceSync</c>, <c>listWriters</c> and <c>notifyRepoUpdate</c>, with the <see cref="SpaceSyncerNotifier"/> and the <see cref="SpaceCredentialRevoker"/>.</summary>
    /// <typeparam name="TStore">The authority's state store.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="signingKey">
    /// The authority's <c>#atproto</c> key, as its DID document publishes it. It signs the credentials, and
    /// outbound service auth as <see cref="SpaceServerOptions.ServiceDid"/>.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// <para>An access policy must also be registered — <see cref="AddSpaceManagement{TStore}"/>
    /// supplies the baseline one, or register your own <see cref="ISpaceAccessPolicy"/> as a singleton.</para>
    /// <para>When an <see cref="ISpaceManagementStore"/> is also registered — in either order — the
    /// authority store is wrapped in a <see cref="SpaceManagementAuthorityStore"/>, so which spaces exist
    /// is read from there. A store registered as
    /// <see cref="ISpaceAuthorityStore"/> before this call is left exactly as registered; wrap it
    /// yourself if it needs the same bridge.</para>
    /// <para><see cref="SpaceServerOptions.ServiceDid"/> is required: without it the host fails to
    /// start with an <see cref="Microsoft.Extensions.Options.OptionsValidationException"/>.</para>
    /// </remarks>
    public static IServiceCollection AddSpaceAuthority<TStore>(this IServiceCollection services, AtProtoKey signingKey)
        where TStore : class, ISpaceAuthorityStore
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(signingKey);

        // An authority signs credentials and service auth as its own DID; a verifier or a repo
        // host does without one.
        services.AddOptions<SpaceServerOptions>()
            .Validate(
                options => options.ServiceDid is not null,
                SpaceServerOptions.ServiceDidRequired)
            .ValidateOnStart();

        services.TryAddSingleton<TStore>();

        // Resolved rather than decided here, so the two registrations can be made in either order.
        services.TryAddSingleton<ISpaceAuthorityStore>(sp =>
        {
            var store = sp.GetRequiredService<TStore>();

            return sp.GetService<ISpaceManagementStore>() is { } spaces
                ? new SpaceManagementAuthorityStore(store, spaces)
                : store;
        });

        services.TryAddSingleton(sp => new SpaceCredentialIssuer(signingKey, sp.GetRequiredService<SpaceServerOptions>()));
        services.TryAddSingleton(sp => new ServiceAuthGenerator(
            sp.GetRequiredService<SpaceServerOptions>().ServiceDid
                ?? throw new InvalidOperationException(SpaceServerOptions.ServiceDidRequired),
            signingKey));

        services.TryAddSingleton(sp => new SpaceSyncerNotifier(
            sp.GetRequiredService<ISpaceAuthorityStore>(),
            CreateHttpClient(sp),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<SpaceSyncerNotifier>>()));
        services.TryAddSingleton<SpaceRepoUpdateProcessor>();

        services.TryAddSingleton(sp => new SpaceCredentialRevoker(
            sp.GetRequiredService<ISpaceAuthorityStore>(),
            sp.GetRequiredService<ISpaceCredentialRevocationStore>(),
            sp.GetRequiredKeyedService<IDidResolver>(DidResolverKey),
            sp.GetRequiredService<ServiceAuthGenerator>(),
            CreateHttpClient(sp),
            sp.GetRequiredService<SpaceServerOptions>(),
            sp.GetService<ISpaceAccountSigner>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<SpaceCredentialRevoker>>()));

        services.AddXrpcEndpoint<AuthorizeSpaceSyncEndpoint>();
        services.AddXrpcEndpoint<ListSpaceWritersEndpoint>();
        services.AddXrpcEndpoint<NotifyRepoUpdateEndpoint>();

        return services;
    }

    private static HttpClient CreateHttpClient(IServiceProvider services) =>
        services.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);

    /// <summary>Registers the methods a space's authority manages it with, and the access rules of the three baseline policies every PDS must support.</summary>
    /// <typeparam name="TStore">The store holding the spaces and their member lists.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// <para>The methods are <c>com.atproto.space.createSpace</c>, <c>getSpace</c>, <c>updateSpace</c>,
    /// <c>deleteSpace</c> and <c>removeWriter</c>, and <c>com.atproto.memberspace.putMembers</c>,
    /// <c>removeMembers</c> and <c>listMembers</c>. They need <see cref="AddSpaceAuthority{TStore}"/> as
    /// well, in either order.</para>
    /// <para>Registering this also supplies the <see cref="ISpaceAccessPolicy"/> the authority consults. A
    /// service with a policy of its own registers that instead and skips this entirely.</para>
    /// <para>A policy that asks for itself or its member list to be published to readers is refused with
    /// <c>UnsupportedPolicy</c>: that takes writing records into the authority's repo.</para>
    /// </remarks>
    public static IServiceCollection AddSpaceManagement<TStore>(this IServiceCollection services)
        where TStore : class, ISpaceManagementStore
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<ISpaceManagementStore, TStore>();

        services.TryAddSingleton<ISpaceManagingAppClient>(sp => new SpaceManagingAppClient(
            sp.GetRequiredKeyedService<IDidResolver>(DidResolverKey),
            sp.GetRequiredService<ServiceAuthGenerator>(),
            CreateHttpClient(sp),
            sp.GetService<ISpaceAccountSigner>(),
            sp.GetService<ILogger<SpaceManagingAppClient>>()));

        services.TryAddSingleton<ISpaceAccessPolicy, BaselineSpaceAccessPolicy>();
        services.TryAddSingleton<SpaceAdministration>();
        services.TryAddSingleton<SpaceWriterRemover>();

        services.AddXrpcEndpoint<CreateSpaceEndpoint>();
        services.AddXrpcEndpoint<GetSpaceEndpoint>();
        services.AddXrpcEndpoint<UpdateSpaceEndpoint>();
        services.AddXrpcEndpoint<DeleteSpaceEndpoint>();
        services.AddXrpcEndpoint<RemoveSpaceWriterEndpoint>();
        services.AddXrpcEndpoint<PutSpaceMembersEndpoint>();
        services.AddXrpcEndpoint<RemoveSpaceMembersEndpoint>();
        services.AddXrpcEndpoint<ListSpaceMembersEndpoint>();

        return services;
    }

    /// <summary>Registers the methods a space host calls on a syncer: <c>confirmRegistration</c> and <c>notifySpaceUpdate</c>.</summary>
    /// <typeparam name="THandler">What knows the tokens this service registered with, and handles the updates.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>It stands on its own: an application that only syncs spaces calls neither <see cref="AddAtProtoSpaces"/> nor anything else here.</remarks>
    public static IServiceCollection AddSpaceNotificationReceiver<THandler>(this IServiceCollection services)
        where THandler : class, ISpaceNotificationHandler
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<ISpaceNotificationHandler, THandler>();
        services.AddXrpcEndpoint<ConfirmSpaceRegistrationEndpoint>();
        services.AddXrpcEndpoint<NotifySpaceUpdateEndpoint>();

        return services;
    }

    /// <summary>Registers the repo-host endpoints: <c>getRecord</c>, <c>listRecords</c>, <c>getLatestCommit</c>, <c>getRepo</c>, <c>listRepoOps</c>, <c>getBlob</c>, <c>listBlobs</c>, and <c>notifyCredentialsRevoked</c>, with the <see cref="SpaceRepoUpdateNotifier"/>.</summary>
    /// <typeparam name="THost">The implementation serving this host's permissioned repos.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// Call <see cref="SpaceRepoUpdateNotifier.NotifyInBackground"/> after each write into a space. For a
    /// space under another authority that takes an <see cref="ISpaceAccountSigner"/>, which is also to be
    /// registered.
    /// </remarks>
    public static IServiceCollection AddSpaceRepoHost<THost>(this IServiceCollection services)
        where THost : class, ISpaceRepoHost
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<ISpaceRepoHost, THost>();
        services.TryAddSingleton(sp => new SpaceRepoUpdateNotifier(
            sp.GetRequiredKeyedService<IDidResolver>(DidResolverKey),
            CreateHttpClient(sp),
            sp.GetService<ISpaceAccountSigner>(),
            sp.GetService<SpaceRepoUpdateProcessor>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<SpaceRepoUpdateNotifier>>()));

        services.AddXrpcEndpoint<GetSpaceRecordEndpoint>();
        services.AddXrpcEndpoint<ListSpaceRecordsEndpoint>();
        services.AddXrpcEndpoint<GetSpaceLatestCommitEndpoint>();
        services.AddXrpcEndpoint<GetSpaceRepoEndpoint>();
        services.AddXrpcEndpoint<ListSpaceRepoOpsEndpoint>();
        services.AddXrpcEndpoint<GetSpaceBlobEndpoint>();
        services.AddXrpcEndpoint<ListSpaceBlobsEndpoint>();
        services.AddXrpcEndpoint<NotifyCredentialsRevokedEndpoint>();

        return services;
    }
}
