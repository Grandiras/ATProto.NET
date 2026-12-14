using ATProtoNet.Auth;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ATProtoNet.Server.Spaces;

/// <summary>A space authority's way of revoking credentials it issued before they expire.</summary>
/// <remarks>
/// <para>Credentials last ten minutes by default, and that is the primary limit on a reader whose access
/// ended; revoking is the early exit for the cases where waiting is too long, and it is optional. Removing
/// a member does not revoke anything by itself: call <see cref="RevokeAsync"/> with the <c>jti</c> of the
/// credentials to cut off (<see cref="SpaceToken.TokenId"/>; the authority keeps no record of what it issued).</para>
/// <para>It records the revocation on this service, which then refuses the credentials on its own authority
/// endpoints, and tells the repo host of every writer in the space with
/// <c>notifyCredentialsRevoked</c>: one request per writer, signed as the space's authority and addressed to
/// that writer's DID, which is how the receiving host knows it is meant for it. Writers are the only repos
/// that can hold the space's data, so no other host needs telling.</para>
/// <para>A syncer whose latest credential is among them is no longer notified of updates.</para>
/// <para>Best-effort, one attempt, no retry: a host that misses it keeps accepting the credential until it
/// expires, at most an hour later.</para>
/// </remarks>
public sealed class SpaceCredentialRevoker
{
    private static readonly Nsid NotifyCredentialsRevoked = Nsid.Parse(SpaceNsids.NotifyCredentialsRevoked);

    private readonly ISpaceAuthorityStore _authorityStore;
    private readonly ISpaceCredentialRevocationStore _revocations;
    private readonly IDidResolver _resolver;
    private readonly ServiceAuthGenerator _serviceAuth;
    private readonly HttpClient _httpClient;
    private readonly SpaceServerOptions _options;
    private readonly ISpaceAccountSigner? _accountSigner;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    /// <summary>Creates a revoker.</summary>
    /// <param name="authorityStore">The authority's state, which holds the writer set.</param>
    /// <param name="revocations">Records the revocation for this service's own endpoints.</param>
    /// <param name="resolver">Resolves the writers' repo hosts.</param>
    /// <param name="serviceAuth">Signs the calls as this service, when <paramref name="accountSigner"/> cannot sign as the space's authority.</param>
    /// <param name="httpClient">The client used for delivery.</param>
    /// <param name="options">Server options.</param>
    /// <param name="accountSigner">Signs as the space's authority when this service hosts it. Optional.</param>
    /// <param name="timeProvider">The clock. Defaults to the system clock.</param>
    /// <param name="logger">Optional logger.</param>
    public SpaceCredentialRevoker(
        ISpaceAuthorityStore authorityStore,
        ISpaceCredentialRevocationStore revocations,
        IDidResolver resolver,
        ServiceAuthGenerator serviceAuth,
        HttpClient httpClient,
        SpaceServerOptions options,
        ISpaceAccountSigner? accountSigner = null,
        TimeProvider? timeProvider = null,
        ILogger<SpaceCredentialRevoker>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(authorityStore);
        ArgumentNullException.ThrowIfNull(revocations);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(serviceAuth);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);

        _authorityStore = authorityStore;
        _revocations = revocations;
        _resolver = resolver;
        _serviceAuth = serviceAuth;
        _httpClient = httpClient;
        _options = options;
        _accountSigner = accountSigner;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    /// <summary>Revokes credentials issued for a space.</summary>
    /// <param name="space">The space the credentials grant access to; this service must be its authority.</param>
    /// <param name="credentialIds">The <c>jti</c> of each credential to revoke. Any number; sent in batches of 100.</param>
    /// <returns>The number of deliveries to repo hosts that succeeded (one per writer and batch).</returns>
    /// <exception cref="ArgumentException">An identifier is blank, or <paramref name="space"/> is another authority's.</exception>
    public async Task<int> RevokeAsync(
        SpaceUri space, IReadOnlyCollection<string> credentialIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(credentialIds);

        if (credentialIds.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("A credential is revoked by its non-blank jti.", nameof(credentialIds));
        if (_options.ServiceDid is { } serviceDid && space.Authority != serviceDid)
            throw new ArgumentException($"This service is not the authority for {space}.", nameof(space));
        if (credentialIds.Count == 0)
            return 0;

        await _revocations.RevokeAsync(
            space, credentialIds, SpaceCredentialRevocation.RetainUntil(_timeProvider.GetUtcNow(), _options), cancellationToken).ConfigureAwait(false);

        // A syncer cut off from the space is cut off from its notifications too.
        foreach (var registration in await _authorityStore.ListRegistrationsAsync(space, cancellationToken).ConfigureAwait(false))
            if (registration.CredentialId is { } id && credentialIds.Contains(id, StringComparer.Ordinal))
                await _authorityStore.RemoveRegistrationAsync(space, registration.Endpoint, registration.ExpiresAt, cancellationToken).ConfigureAwait(false);

        var batches = credentialIds.Distinct(StringComparer.Ordinal)
            .Chunk(NotifyCredentialsRevokedRequest.MaxCredentials)
            .Select(batch => new NotifyCredentialsRevokedRequest(space, batch))
            .ToList();
        var signer = await SpaceAccountSigning.ChooseAsync(_accountSigner, _serviceAuth, space.Authority, _logger, cancellationToken).ConfigureAwait(false);
        var delivered = 0;

        string? cursor = null;
        do
        {
            var page = await _authorityStore.ListWritersAsync(space, 1000, cursor, cancellationToken).ConfigureAwait(false);
            cursor = page.Cursor;

            await Parallel.ForEachAsync(
                page.Repos.OfType<SpaceRepoWrite>().SelectMany(writer => batches.Select(batch => (writer.Repo, batch))),
                new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
                async (target, ct) =>
                {
                    if (await DeliverAsync(target.Repo, target.batch, signer, ct).ConfigureAwait(false))
                        Interlocked.Increment(ref delivered);
                }).ConfigureAwait(false);
        }
        while (cursor is not null);

        return delivered;
    }

    private async Task<bool> DeliverAsync(
        Did repo, NotifyCredentialsRevokedRequest body, ServiceAuthGenerator signer, CancellationToken cancellationToken)
    {
        try
        {
            return await SpaceServiceCall.ResolveAsync(
                    _resolver, SpaceAuthority.HostAudience(repo), NotifyCredentialsRevoked, cancellationToken).ConfigureAwait(false) is { } url &&
                await SpaceDelivery.PostAsync(
                    _httpClient, url, body, request => SpaceServiceCall.Sign(request, signer, repo.Value, NotifyCredentialsRevoked),
                    _logger, cancellationToken).ConfigureAwait(false) == SpaceDeliveryOutcome.Delivered;
        }
        catch (SpaceVerificationException ex)
        {
            _logger.LogWarning(ex, "Could not resolve the host of {Repo} to revoke credentials for {Space}.", repo, body.Space);
            return false;
        }
    }
}
