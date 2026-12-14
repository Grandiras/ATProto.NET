using System.Net;
using ATProtoNet.Auth;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ATProtoNet.Server.Spaces;

/// <summary>Tells a space's authority that a repo hosted here advanced, which is how the repo gets into the space's writer set.</summary>
/// <remarks>
/// <para>A repo host calls <see cref="NotifyInBackground"/> after every write into a space, the first one
/// included: there is nothing to register for. The call goes to the authority's PDS, with service auth
/// signed as the writer, which is the only account an authority accepts it from; so a host needs an
/// <see cref="ISpaceAccountSigner"/> for its accounts.</para>
/// <para>When this service is the authority itself (<see cref="SpaceServerOptions.ServiceDid"/>), the write
/// is recorded here directly, and the space's syncers are told.</para>
/// </remarks>
public sealed class SpaceRepoUpdateNotifier
{
    private static readonly Nsid NotifyRepoUpdate = Nsid.Parse(SpaceNsids.NotifyRepoUpdate);

    private readonly IDidResolver _resolver;
    private readonly HttpClient _httpClient;
    private readonly ISpaceAccountSigner? _accountSigner;
    private readonly SpaceRepoUpdateProcessor? _local;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly Dictionary<(SpaceUri Space, Did Repo), PendingUpdate> _pending = [];

    /// <summary>How long <see cref="NotifyInBackground"/> keeps retrying a failed delivery. A newer revision of the same repo and space starts the window afresh. Defaults to 24 hours.</summary>
    public TimeSpan RetryWindow { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The delay before the first retry, which doubles with each further one up to an hour, with jitter. Defaults to five seconds.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Creates a notifier for a service that is no space authority itself.</summary>
    /// <param name="resolver">Resolves the authority's endpoint.</param>
    /// <param name="httpClient">The client used for delivery.</param>
    /// <param name="accountSigner">Signs as the writer.</param>
    /// <param name="timeProvider">The clock. Defaults to the system clock.</param>
    /// <param name="logger">Optional logger.</param>
    public SpaceRepoUpdateNotifier(
        IDidResolver resolver,
        HttpClient httpClient,
        ISpaceAccountSigner accountSigner,
        TimeProvider? timeProvider = null,
        ILogger<SpaceRepoUpdateNotifier>? logger = null)
        : this(resolver, httpClient, accountSigner, local: null, timeProvider, logger)
    {
        ArgumentNullException.ThrowIfNull(accountSigner);
    }

    // local: Records the updates of the spaces this service is the authority of.
    internal SpaceRepoUpdateNotifier(
        IDidResolver resolver,
        HttpClient httpClient,
        ISpaceAccountSigner? accountSigner,
        SpaceRepoUpdateProcessor? local,
        TimeProvider? timeProvider,
        ILogger<SpaceRepoUpdateNotifier>? logger)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(httpClient);

        _resolver = resolver;
        _httpClient = httpClient;
        _accountSigner = accountSigner;
        _local = local;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    /// <summary>Tells the space's authority of a write once, without retrying.</summary>
    /// <param name="repo">The DID of the account whose repo advanced.</param>
    /// <param name="repoRev">The repo's revision after the write.</param>
    /// <param name="data">The repo's commit digest (<see cref="SpaceCommit.Data"/>) after the write.</param>
    /// <returns>Whether the authority accepted it.</returns>
    public async Task<bool> NotifyAsync(
        SpaceUri space, Did repo, Tid repoRev, byte[] data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(repoRev);
        ArgumentNullException.ThrowIfNull(data);

        return await SendAsync(space, repo, repoRev, data, cancellationToken).ConfigureAwait(false) == SpaceDeliveryOutcome.Delivered;
    }

    /// <summary>Tells the space's authority of a write in the background, retrying what fails.</summary>
    /// <param name="repo">The DID of the account whose repo advanced.</param>
    /// <param name="repoRev">The repo's revision after the write.</param>
    /// <param name="data">The repo's commit digest (<see cref="SpaceCommit.Data"/>) after the write.</param>
    /// <remarks>
    /// <para>A delivery that fails in a way that may pass (a network error, a timeout, a 429 or 503
    /// answer, an authority that does not resolve) is retried with exponential backoff and jitter until
    /// <see cref="RetryWindow"/> runs out; one the authority refused is dropped.</para>
    /// <para>Calls coalesce per repo and space: a newer revision replaces a pending older one and
    /// restarts the window, and an older or equal one is ignored.</para>
    /// <para>The queue lives in this process. The reference PDS persists it, so that a restart loses
    /// nothing; here a restart drops what is pending, and the authority catches up with the repo's next
    /// write. Call it again from your own durable record of writes to close that gap.</para>
    /// </remarks>
    public void NotifyInBackground(SpaceUri space, Did repo, Tid repoRev, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(repoRev);
        ArgumentNullException.ThrowIfNull(data);

        var update = new PendingUpdate(repoRev, data, _timeProvider.GetUtcNow() + RetryWindow);

        lock (_pending)
        {
            // A worker is already delivering this repo: hand it the newer state.
            if (_pending.TryGetValue((space, repo), out var current))
            {
                if (repoRev.CompareTo(current.RepoRev) > 0)
                    _pending[(space, repo)] = update;
                return;
            }

            _pending[(space, repo)] = update;
        }

        _ = Task.Run(() => DeliverWithRetryAsync(space, repo));
    }

    // Delivers the latest pending update of one repo and space until it succeeds, is refused, or the
    // window closes, picking up a newer revision whenever one arrives meanwhile.
    private async Task DeliverWithRetryAsync(SpaceUri space, Did repo)
    {
        for (var attempt = 0; ; attempt++)
        {
            PendingUpdate update;
            lock (_pending)
                update = _pending[(space, repo)];

            var outcome = await SendAsync(space, repo, update.RepoRev, update.Data, CancellationToken.None).ConfigureAwait(false);

            lock (_pending)
            {
                if (!ReferenceEquals(_pending[(space, repo)], update))
                {
                    attempt = -1;
                    continue;
                }

                var expired = _timeProvider.GetUtcNow() >= update.Deadline;
                if (outcome != SpaceDeliveryOutcome.Retry || expired)
                {
                    _pending.Remove((space, repo));
                    if (outcome != SpaceDeliveryOutcome.Delivered)
                        _logger.LogWarning("Gave up telling the authority of {Space} about {Repo} at {RepoRev}.", space, repo, update.RepoRev);
                    return;
                }
            }

            await Task.Delay(SpaceDelivery.Backoff(attempt, RetryBaseDelay, TimeSpan.FromHours(1)), _timeProvider).ConfigureAwait(false);
        }
    }

    private async Task<SpaceDeliveryOutcome> SendAsync(
        SpaceUri space, Did repo, Tid repoRev, byte[] data, CancellationToken cancellationToken)
    {
        var body = new NotifyRepoUpdateRequest { Space = space, Repo = repo, RepoRev = repoRev, Data = data };
        try
        {
            if (_local?.IsAuthorityOf(space) == true)
            {
                await _local.ProcessAsync(body, cancellationToken).ConfigureAwait(false);
                return SpaceDeliveryOutcome.Delivered;
            }

            var signer = _accountSigner is null ? null : await _accountSigner.GetSignerAsync(repo, cancellationToken).ConfigureAwait(false);
            if (signer?.ServiceDid != repo)
            {
                _logger.LogWarning(
                    "Cannot tell the authority of {Space} about a write by {Repo}: no {Signer} signs as that account.",
                    space, repo, nameof(ISpaceAccountSigner));
                return SpaceDeliveryOutcome.Refused;
            }

            if (await SpaceServiceCall.ResolveAsync(_resolver, space.HostAudience, NotifyRepoUpdate, cancellationToken).ConfigureAwait(false) is { } url)
                return await SpaceDelivery.PostAsync(
                    _httpClient, url, body, request => SpaceServiceCall.Sign(request, signer, space.HostAudience, NotifyRepoUpdate),
                    _logger, cancellationToken).ConfigureAwait(false);

            _logger.LogWarning("The authority of {Space} publishes no usable PDS endpoint.", space);
            return SpaceDeliveryOutcome.Retry;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Telling the authority of {Space} about a write by {Repo} failed.", space, repo);

            // The local authority refuses like a remote one. An authority that does not resolve also surfaces
            // as an XRPC refusal, but may well resolve later.
            return ex is XrpcException { StatusCode: < HttpStatusCode.InternalServerError } and not SpaceVerificationException
                ? SpaceDeliveryOutcome.Refused
                : SpaceDeliveryOutcome.Retry;
        }
    }

    private sealed record PendingUpdate(Tid RepoRev, byte[] Data, DateTimeOffset Deadline);
}

// The authority's half of a repo update, whether it arrived through notifyRepoUpdate or from a repo hosted
// beside the authority: check it against the space's policy, sequence it, and tell the syncers.
internal sealed class SpaceRepoUpdateProcessor(
    ISpaceAuthorityStore store,
    ISpaceAccessPolicy policy,
    SpaceSyncerNotifier notifier,
    SpaceServerOptions options,
    ILogger<SpaceRepoUpdateProcessor> logger,
    TimeProvider? timeProvider = null)
{
    // How far ahead of the clock a repo revision may be, as in the reference authority.
    private static readonly TimeSpan MaxRevisionSkew = TimeSpan.FromMinutes(5);

    public bool IsAuthorityOf(SpaceUri space) => space.Authority == options.ServiceDid;

    // Throws XrpcException: The space does not exist, the revision is in the future, or the policy refuses
    // the writer. Refusing does not stop anyone writing to their own repo, only this authority listing it.
    public async Task ProcessAsync(NotifyRepoUpdateRequest update, CancellationToken cancellationToken)
    {
        var space = update.Space;

        // A revision from the future would outrank every honest one the repo reports after it.
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        if (update.RepoRev.ToInt64() >> 10 > (now + MaxRevisionSkew - DateTimeOffset.UnixEpoch).Ticks / 10)
            throw new XrpcException(SpaceErrors.FutureRev, $"The repo revision {update.RepoRev} is in the future.");

        await store.RequireLiveSpaceAsync(space, cancellationToken).ConfigureAwait(false);

        // No attested client: the caller is the writer's repo host, not an application.
        var decision = await policy.EvaluateAsync(
            new SpaceAccessRequest(space, update.Repo, AttestedClientId: null, SpaceAccessKind.Write), cancellationToken).ConfigureAwait(false);

        if (!decision.IsGranted)
        {
            if (decision.Outcome is SpaceAccessOutcome.SpaceNotFound or SpaceAccessOutcome.SpaceDeleted)
                throw SpaceRequestValidation.SpaceStateError(space, SpaceAccessOutcome.SpaceNotFound);

            logger.LogInformation(
                "Refused a repo update for {Space} from {Repo}: {Outcome} {Reason}", space, update.Repo, decision.Outcome, decision.Reason);
            throw new XrpcException(
                SpaceErrors.NotAuthorized, "The account is not authorized to write to this space.", HttpStatusCode.Forbidden);
        }

        // The policy may have waited on a managing app, and the space gone meanwhile.
        await store.RequireLiveSpaceAsync(space, cancellationToken).ConfigureAwait(false);

        // Null for a revision the repo has already reached: ignored, neither sequenced nor forwarded.
        if (await store.RecordWriteAsync(space, update.Repo, update.RepoRev, update.Data, cancellationToken).ConfigureAwait(false) is not { } sequence)
            return;

        // Not awaited: neither the writer's repo host nor this request waits on downstream syncers.
        _ = notifier.NotifyUpdateAsync(space, new SpaceRepoWrite
        {
            Repo = update.Repo,
            RepoRev = update.RepoRev,
            Data = update.Data,
            SpaceRev = sequence.SpaceRev,
            PrevSpaceRev = sequence.PrevSpaceRev,
        });
    }
}
