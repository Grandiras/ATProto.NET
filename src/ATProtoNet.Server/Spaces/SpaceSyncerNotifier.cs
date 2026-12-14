using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using ATProtoNet.Http;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Serialization;
using ATProtoNet.Spaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ATProtoNet.Server.Spaces;

/// <summary>Tells the syncers registered for a space about updates to it, on behalf of the space's authority.</summary>
/// <remarks>
/// <para>A notification carries no record data, only that a repo advanced or left the writer set, and is
/// best-effort: each registered syncer is called once, and one that misses a call finds the gap in
/// <c>prevSpaceRev</c> and catches up through <c>listWriters</c>.</para>
/// <para>Two notices are delivered reliably instead, retried with backoff for <see cref="RetryWindow"/>:
/// that a registration expired, sent once in place of the first update after it lapsed, and that the space
/// was deleted. A syncer that refuses its expiry notice, or cannot be reached in that time, is
/// unregistered.</para>
/// <para>The retries live in this process. A restart drops them: an undelivered expiry notice is sent
/// again with the space's next update, and a syncer that never hears of a deletion learns of it when it
/// next asks for a credential.</para>
/// <para>The calls carry no authentication but the token the syncer registered with.</para>
/// </remarks>
public sealed class SpaceSyncerNotifier
{
    // How many endpoints one update is delivered to at once.
    private const int Concurrency = 50;

    private readonly ISpaceAuthorityStore _store;
    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    // Expiry notices being delivered, so that further updates meanwhile do not send another.
    private readonly ConcurrentDictionary<(SpaceUri Space, SpaceNotifyRegistration Registration), bool> _expiring = new();

    /// <summary>How long the delivery of an expiry or deletion notice is retried. Defaults to 72 hours, the least the protocol asks for.</summary>
    public TimeSpan RetryWindow { get; set; } = TimeSpan.FromHours(72);

    /// <summary>The delay before the first retry of such a notice, which doubles with each further one up to twelve hours, with jitter. Defaults to one minute.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Creates a notifier.</summary>
    /// <param name="store">The authority's state, which holds the registrations.</param>
    /// <param name="httpClient">The client used for delivery. The endpoints are chosen by whoever registers them, so it should connect to public addresses only.</param>
    /// <param name="timeProvider">The clock. Defaults to the system clock.</param>
    /// <param name="logger">Optional logger.</param>
    public SpaceSyncerNotifier(
        ISpaceAuthorityStore store,
        HttpClient httpClient,
        TimeProvider? timeProvider = null,
        ILogger<SpaceSyncerNotifier>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(httpClient);

        _store = store;
        _httpClient = httpClient;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    /// <summary>Sends a change of the writer set to the syncers registered for the space, in the background.</summary>
    /// <param name="update">The change, with the <c>spaceRev</c> the store assigned it and the one before.</param>
    /// <returns>The fan-out, which never faults: it resolves to the number of syncers reached. There is no need to await it.</returns>
    public Task<int> NotifyUpdateAsync(SpaceUri space, SpaceWriterUpdate update)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(update);

        // Off the caller's path, and with no cancellation token: the request that triggered this
        // completes before the deliveries do, and cancelling them with it would drop them all.
        return Task.Run(async () =>
        {
            try
            {
                var now = _timeProvider.GetUtcNow();
                var registrations = await _store.ListRegistrationsAsync(space).ConfigureAwait(false);

                foreach (var lapsed in registrations.Where(r => r.ExpiresAt <= now && !r.ExpiryNotified))
                    _ = NotifyExpiredAsync(space, lapsed, new SpaceRegistrationExpired { SpaceRev = update.SpaceRev });

                var delivered = 0;
                await Parallel.ForEachAsync(
                    registrations.Where(r => r.ExpiresAt > now),
                    new ParallelOptions { MaxDegreeOfParallelism = Concurrency },
                    async (registration, ct) =>
                    {
                        if (await DeliverAsync(space, registration.Endpoint, update, ct).ConfigureAwait(false) == SpaceDeliveryOutcome.Delivered)
                            Interlocked.Increment(ref delivered);
                    }).ConfigureAwait(false);
                return delivered;
            }
            catch (Exception ex)
            {
                // A failure to even read the registrations costs latency, not correctness.
                _logger.LogWarning(ex, "Notifying the syncers of {Space} failed.", space);
                return 0;
            }
        });
    }

    /// <summary>Tells syncers that a space was deleted, in the background, retrying what fails.</summary>
    /// <param name="space">The deleted space.</param>
    /// <param name="registrations">The registrations it had, lapsed ones included, read before <see cref="ISpaceAuthorityStore.ClearSpaceAsync"/> dropped them.</param>
    /// <returns>The deliveries, retries included, which never fault. There is no need to await them.</returns>
    public Task NotifyDeletedAsync(SpaceUri space, IEnumerable<SpaceNotifyRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(registrations);

        return Task.WhenAll(registrations.Select(registration => Task.Run(() => DeliverReliablyAsync(
            space,
            registration.Endpoint,
            new SpaceDeletedUpdate(),
            // Not owed any more once the space has been created again.
            async () => await _store.GetSpaceStateAsync(space).ConfigureAwait(false) == SpaceAccessOutcome.SpaceDeleted))));
    }

    private async Task NotifyExpiredAsync(SpaceUri space, SpaceNotifyRegistration registration, SpaceRegistrationExpired notice)
    {
        if (!_expiring.TryAdd((space, registration), true))
            return;

        // Not owed any more once the syncer has been told or has renewed, or is gone.
        async Task<bool> IsOwedAsync() => (await _store.ListRegistrationsAsync(space).ConfigureAwait(false)).Contains(registration);

        try
        {
            // Another update may have seen to it since the registrations were read.
            if (!await IsOwedAsync().ConfigureAwait(false))
                return;

            var outcome = await DeliverReliablyAsync(space, registration.Endpoint, notice, IsOwedAsync).ConfigureAwait(false);

            if (outcome == SpaceDeliveryOutcome.Delivered)
                await _store.MarkExpiryNotifiedAsync(space, registration).ConfigureAwait(false);
            else if (outcome is not null)
                await _store.RemoveRegistrationAsync(space, registration.Endpoint, registration.ExpiresAt).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Recording that {Endpoint} was told its registration for {Space} expired failed.", registration.Endpoint, space);
        }
        finally
        {
            _expiring.TryRemove((space, registration), out _);
        }
    }

    // Delivers a notice until it succeeds, is refused, the window closes, or it is no longer owed.
    //
    // Returns: How the last attempt ended, or null when the notice was no longer owed.
    private async Task<SpaceDeliveryOutcome?> DeliverReliablyAsync(
        SpaceUri space, SpaceNotifyEndpoint endpoint, SpaceUpdate notice, Func<Task<bool>> isOwed)
    {
        var deadline = _timeProvider.GetUtcNow() + RetryWindow;
        for (var attempt = 0; ; attempt++)
        {
            var outcome = await DeliverAsync(space, endpoint, notice, CancellationToken.None).ConfigureAwait(false);
            if (outcome != SpaceDeliveryOutcome.Retry || _timeProvider.GetUtcNow() >= deadline)
                return outcome;

            await Task.Delay(SpaceDelivery.Backoff(attempt, RetryBaseDelay, TimeSpan.FromHours(12)), _timeProvider).ConfigureAwait(false);
            try
            {
                if (!await isOwed().ConfigureAwait(false))
                    return null;
            }
            catch (Exception ex)
            {
                // The store may answer by the next attempt; until then the notice still stands.
                _logger.LogWarning(ex, "Checking whether {Endpoint} is still owed a notice for {Space} failed.", endpoint, space);
            }
        }
    }

    private Task<SpaceDeliveryOutcome> DeliverAsync(
        SpaceUri space, SpaceNotifyEndpoint endpoint, SpaceUpdate update, CancellationToken cancellationToken) =>
        SpaceDelivery.PostAsync(
            _httpClient,
            MethodUrl(endpoint, SpaceNsids.NotifySpaceUpdate),
            new NotifySpaceUpdateRequest { Space = space, Token = endpoint.Token, Update = update },
            sign: null,
            _logger,
            cancellationToken);

    // Asks an endpoint to confirm that it wants to be registered for a space: it must recognize the token as
    // one it issued for that space, and echo a random challenge.
    internal async Task<bool> ConfirmAsync(SpaceUri space, SpaceNotifyEndpoint endpoint, CancellationToken cancellationToken)
    {
        var challenge = RandomNumberGenerator.GetHexString(32, lowercase: true);
        try
        {
            using var content = JsonContent.Create(
                new ConfirmSpaceRegistrationRequest { Space = space, Token = endpoint.Token, Challenge = challenge },
                options: AtProtoJsonDefaults.Options);
            using var response = await _httpClient.PostAsync(
                MethodUrl(endpoint, SpaceNsids.ConfirmRegistration), content, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var answer = await response.Content.ReadFromJsonAsync<ConfirmSpaceRegistrationResponse>(cancellationToken).ConfigureAwait(false);
            return answer?.Challenge == challenge;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "{Endpoint} did not confirm its registration for {Space}.", endpoint, space);
            return false;
        }
    }

    private static Uri MethodUrl(SpaceNotifyEndpoint endpoint, string nsid) =>
        new(AtProtoHttp.NormalizeBaseUrl(endpoint.Endpoint), $"xrpc/{nsid}");
}
