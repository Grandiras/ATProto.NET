using System.Net;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ATProtoNet.Spaces;

/// <summary>Why a sync pass ended where it did.</summary>
public enum SpaceSyncOutcome
{
    /// <summary>The local copy is exactly current: the operations since it was last synced, if any, were applied, and its digest matches the repo's commit.</summary>
    UpToDate,

    /// <summary>The oplog could not carry the copy forward and it was rebuilt from a full repo download.</summary>
    Recovered,

    /// <summary>The host holds no repo for the account in this space, which is the same as an empty one: what was held of it was dropped.</summary>
    NoRepo,

    /// <summary>The account is taken down, suspended or deactivated. The copy was kept as it was; do not show its records while this lasts.</summary>
    Unavailable,
}

/// <summary>The result of one sync pass over one repo.</summary>
/// <param name="Outcome">Why the pass ended.</param>
/// <param name="Rev">
/// The revision the local copy now stands at, or <see langword="null"/> when the repo advanced
/// no further.
/// </param>
/// <param name="Commit">
/// The commit the copy matches, when it is current.
/// </param>
/// <param name="Ops">
/// The operations applied, in order. Empty after a full recovery, which replaces the copy rather
/// than advancing it.
/// </param>
/// <param name="RecoveredRepo">The rebuilt repo, when <see cref="Outcome"/> is <see cref="SpaceSyncOutcome.Recovered"/>.</param>
public sealed record SpaceSyncResult(
    SpaceSyncOutcome Outcome,
    Tid? Rev,
    SpaceCommit? Commit,
    IReadOnlyList<SpaceRepoOpEntry> Ops,
    VerifiedSpaceRepo? RecoveredRepo);

/// <summary>The local state a syncer keeps for one repo: where it has read up to, and a running set hash over what it holds.</summary>
/// <remarks>
/// The set hash is the whole point. It is the same digest the repo host maintains, so comparing
/// the two says whether the local copy is exactly current — without transferring the repo, and
/// without depending on having received every individual operation. That is what makes
/// permissioned sync self-healing: a missed write shows up as a mismatch on the next pass and is
/// repaired by falling back to a full download.
/// </remarks>
public sealed class SpaceRepoCursor
{
    /// <summary>Creates a cursor for a repo the syncer has never read.</summary>
    /// <param name="repo">The DID of the account whose repo this tracks.</param>
    public SpaceRepoCursor(Did repo) : this(repo, rev: null, state: default)
    {
    }

    /// <summary>Restores a cursor from persisted state.</summary>
    /// <param name="repo">The DID of the account whose repo this tracks.</param>
    /// <param name="rev">The revision last applied, or <see langword="null"/> if none.</param>
    /// <param name="state">
    /// The persisted <see cref="LtHash"/> state of the local copy, or an empty span for a repo
    /// the syncer holds nothing of.
    /// </param>
    public SpaceRepoCursor(Did repo, Tid? rev, ReadOnlySpan<byte> state)
    {
        ArgumentNullException.ThrowIfNull(repo);

        Repo = repo;
        Rev = rev;
        Commit = SpaceRepoCommit.FromState(state);
    }

    /// <summary>The DID of the account whose repo this tracks.</summary>
    public Did Repo { get; }

    /// <summary>The revision the local copy stands at, or <see langword="null"/> if it holds nothing.</summary>
    public Tid? Rev { get; internal set; }

    /// <summary>The running set hash over the local copy.</summary>
    public SpaceRepoCommit Commit { get; private set; }

    /// <summary>Serializes the running set hash for persistence alongside <see cref="Rev"/>.</summary>
    public byte[] GetState() => Commit.SetHash.GetState();

    internal void Reset(SpaceRepoCommit commit, Tid? rev)
    {
        Commit = commit;
        Rev = rev;
    }
}

/// <summary>Keeps a local copy of a space in sync by pulling directly from each member's repo host.</summary>
/// <remarks>
/// <para>There is no relay for permissioned data: an application pulls each repo from its own host
/// and is responsible for keeping its copy current. That places the load on PDSes, which is why sync
/// load scales with the number of <em>applications</em> syncing a space rather than the number of end
/// users: an application pulls each repo once and fans it out from its own copy.</para>
/// <para>A pass over one repo advances through
/// <see cref="SpaceClient.ListRepoOpsAsync">the operation log</see>, applying each entry to the
/// caller's copy through <see cref="ISpaceRepoStore"/> and to a running set hash, and compares the
/// result with the repo's commit. Matching digests mean the copy is exactly current. A mismatch, or a
/// <c>since</c> the host can no longer serve, falls back to a full download.</para>
/// <para>Give it the client of a <see cref="SpaceReader"/>, which authenticates every commit and repo it
/// reads. A signed-in <see cref="AtProtoClient"/>'s own <c>Space</c> client reads only its own account's
/// repo, and takes its PDS's word for it.</para>
/// <para>To sync a space in full, start from
/// <see cref="SpaceClient.ListWritersAsync">the writer set</see>. It is ordered by <c>spaceRev</c>, the
/// space host's sequence over every repo's updates, so a syncer persists the last <c>spaceRev</c> it
/// processed and resumes from it with <see cref="ListChangedReposAsync"/>: only what advanced since,
/// rather than polling every repo. That is also the backstop for a dropped notification, which
/// is detected with <see cref="NeedsCatchUp"/>.</para>
/// </remarks>
public sealed class SpaceSyncer
{
    private readonly SpaceUri _space;
    private readonly ISpaceRepoStore _store;
    private readonly ILogger _logger;

    /// <summary>Creates a syncer for one space.</summary>
    /// <param name="space">The space being synced.</param>
    /// <param name="store">The caller's copy of the space, which this drives.</param>
    /// <param name="logger">Optional logger.</param>
    public SpaceSyncer(
        SpaceUri space,
        ISpaceRepoStore store,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(store);

        _space = space;
        _store = store;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>The largest full repo download <see cref="RecoverAsync"/> accepts, in bytes. Defaults to 256 MiB.</summary>
    /// <remarks>
    /// A download is read into memory whole, because all of it is verified before any of it replaces the
    /// local copy. A longer one throws <see cref="SpaceRepoVerificationException"/> and the local copy is
    /// left as it was.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public long MaxRepoSize
    {
        get => _maxRepoSize;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxRepoSize = value;
        }
    }

    private long _maxRepoSize = SpaceRepoStar.DefaultMaxBytes;

    /// <summary>Reports whether a notification shows that others were missed, so the syncer must catch up through <see cref="ListChangedReposAsync"/>.</summary>
    /// <param name="checkpoint">The last <c>spaceRev</c> this syncer has safely processed for the space, or <see langword="null"/> if none.</param>
    /// <param name="update">An update from a <c>notifySpaceUpdate</c> call.</param>
    /// <returns>
    /// <see langword="true"/> when the update does not follow the checkpoint directly, and for a
    /// <see cref="SpaceRegistrationExpired"/> past it, which stands in for an update. One the checkpoint
    /// already covers (a duplicate, or one that arrived behind a later one) returns
    /// <see langword="false"/>: apply nothing and never move the checkpoint backwards. One that directly
    /// follows it returns <see langword="false"/> too; sync the repo, then advance the checkpoint to its
    /// <c>spaceRev</c>.
    /// </returns>
    /// <remarks>Compare <see cref="SpaceCredential.SpaceRev"/> with the checkpoint as well whenever a credential is renewed: it finds a gap that no notification follows.</remarks>
    public static bool NeedsCatchUp(Tid? checkpoint, SpaceUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);

        return update switch
        {
            SpaceWriterUpdate writer => IsPast(writer.SpaceRev) && writer.PrevSpaceRev != checkpoint,
            SpaceRegistrationExpired expired => IsPast(expired.SpaceRev),
            _ => false,
        };

        bool IsPast(Tid spaceRev) => checkpoint is null || checkpoint.CompareTo(spaceRev) < 0;
    }

    /// <summary>Lists the repos that advanced after a checkpoint, in ascending <c>spaceRev</c> order: the catch-up after downtime or a gap in <c>prevSpaceRev</c>.</summary>
    /// <param name="client">A client for the space host, authenticated for this space.</param>
    /// <param name="checkpoint">The last <c>spaceRev</c> safely processed, or <see langword="null"/> to list the whole writer set. A host may forget a removal after 72 hours, so pass <see langword="null"/> for an older one and drop the repos that are missing.</param>
    /// <param name="pageSize">Repos per request (1–1000); <see langword="null"/> for the server default.</param>
    /// <remarks>
    /// For a <see cref="SpaceRepoWrite"/>, sync the repo (<see cref="SyncRepoAsync"/>); for a
    /// <see cref="SpaceRepoRemoved"/>, drop it. Persist the entry's <see cref="SpaceWriterUpdate.SpaceRev"/>
    /// as the new checkpoint only after that is safely stored; never past work a crash would lose.
    /// A repo that is updated while the walk is in flight appears again later in it.
    /// </remarks>
    public IAsyncEnumerable<SpaceWriterUpdate> ListChangedReposAsync(
        SpaceClient client,
        Tid? checkpoint,
        int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        return client.EnumerateWritersAsync(_space, checkpoint, pageSize, cancellationToken);
    }

    /// <summary>Advances one repo as far as it can, recovering in full if the operation log cannot carry the copy forward.</summary>
    /// <param name="client">A client for the repo's host, authenticated for this space.</param>
    /// <param name="cursor">The local state for this repo. Updated in place.</param>
    /// <param name="pageSize">Operations to request per page.</param>
    /// <exception cref="SpaceRepoVerificationException">What the host served does not check out, or is of an earlier revision than the copy.</exception>
    public async Task<SpaceSyncResult> SyncRepoAsync(
        SpaceClient client,
        SpaceRepoCursor cursor,
        int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(cursor);

        var applied = new List<SpaceRepoOpEntry>();
        var since = cursor.Rev;
        ListSpaceRepoOpsResponse page;
        string? pageCursor = null;
        var pages = new HashSet<string>(StringComparer.Ordinal);
        var current = new Dictionary<(Nsid, RecordKey), Cid?>();
        do
        {
            try
            {
                page = await client.ListRepoOpsAsync(
                    _space, cursor.Repo, since, excludeValues: false, pageSize, pageCursor, cancellationToken).ConfigureAwait(false);
            }
            catch (XrpcException ex) when (ex.Is(SpaceErrors.RepoNotFound))
            {
                return await DropAsync(cursor, cancellationToken).ConfigureAwait(false);
            }
            catch (XrpcException ex) when (IsUnavailable(ex))
            {
                return new SpaceSyncResult(SpaceSyncOutcome.Unavailable, cursor.Rev, null, applied, null);
            }
            catch (XrpcException ex) when (IsUnusableOplog(ex))
            {
                // A `since` the host can no longer serve is not an error condition — the oplog is a
                // transport optimization with no history guarantee, and it is reset by migration.
                // A throttled or broken host is a different matter and propagates: silently
                // downloading the whole repo because a PDS returned 429 would make things worse.
                _logger.LogDebug(ex, "Oplog unusable for {Repo} in {Space}; recovering in full.", cursor.Repo, _space);
                return await RecoverAsync(client, cursor, cancellationToken).ConfigureAwait(false);
            }

            RequireNotOlder(page.Commit, cursor);
            foreach (var op in page.Ops)
            {
                // The set hash vouches for the CIDs, not for the values listed beside them.
                if (op.Value is { } value && (op.Cid is null || !SpaceRecordCbor.HasCid(value, op.Cid)))
                {
                    _logger.LogWarning(
                        "The host of {Repo} listed a value for {Collection}/{Rkey} in {Space} that does not match its CID; recovering in full.",
                        cursor.Repo, op.Collection, op.Rkey, _space);
                    return await RecoverAsync(client, cursor, cancellationToken).ConfigureAwait(false);
                }

                // Nor for the order they are listed in: each operation must start from what the one before it
                // on the same record left, and none may be ahead of the commit, which alone is authenticated.
                var path = (op.Collection, op.Rkey);
                if (op is { Cid: null, Prev: null } ||
                    (current.TryGetValue(path, out var left) && left != op.Prev) ||
                    op.Rev.CompareTo(page.Commit.Rev) > 0)
                {
                    _logger.LogWarning(
                        "The oplog of {Repo} in {Space} is inconsistent at {Collection}/{Rkey}; recovering in full.",
                        cursor.Repo, _space, op.Collection, op.Rkey);
                    return await RecoverAsync(client, cursor, cancellationToken).ConfigureAwait(false);
                }

                current[path] = op.Cid;
                await _store.ApplyAsync(_space, cursor.Repo, op, cancellationToken).ConfigureAwait(false);
                cursor.Commit.ApplyOp(op.ToRepoOp());
                cursor.Rev = op.Rev;
                applied.Add(op);
            }

            // A host repeating a cursor would have this page through the same operations forever.
            if (page.Cursor is not null && !pages.Add(page.Cursor))
                break;
            pageCursor = page.Cursor;
        }
        while (pageCursor is not null);

        // A value is left out only of an operation that a later one on the same record superseded.
        var isComplete = applied
            .GroupBy(op => (op.Collection, op.Rkey))
            .All(ops => ops.Last() is { Cid: null } or { Value: not null });

        // Every page carries the current commit; only after the last one is there something to compare.
        if (isComplete && cursor.Commit.Matches(page.Commit))
        {
            cursor.Rev = page.Commit.Rev;
            return new SpaceSyncResult(SpaceSyncOutcome.UpToDate, cursor.Rev, page.Commit, applied, null);
        }

        // The copy diverged, whether from a dropped operation or value, a compacted oplog, or local
        // corruption. Which of those it was does not matter — the repair is the same, and detecting it
        // at all is what the set hash is for.
        _logger.LogInformation(
            "Local copy of {Repo} in {Space} diverged from its commit; recovering in full.", cursor.Repo, _space);

        return await RecoverAsync(client, cursor, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Rebuilds a local copy from a full repo download, verifying the whole thing before replacing what is held.</summary>
    /// <param name="client">A client for the repo's host, authenticated for this space.</param>
    /// <param name="cursor">The local state for this repo. Reset in place.</param>
    /// <exception cref="SpaceRepoVerificationException">The download does not check out, or is of an earlier revision than the copy. The copy is left as it was.</exception>
    public async Task<SpaceSyncResult> RecoverAsync(
        SpaceClient client,
        SpaceRepoCursor cursor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(cursor);

        VerifiedSpaceRepo repo;
        try
        {
            #pragma warning disable CA2007 // The resource keeps the default context for disposal: ConfigureAwait on it would change its declared type.
            await using var response = await client.GetRepoAsync(_space, cursor.Repo, cancellationToken).ConfigureAwait(false);
            #pragma warning restore CA2007
            repo = await response.ReadAsync(_maxRepoSize, cancellationToken).ConfigureAwait(false);
        }
        catch (XrpcException ex) when (ex.Is(SpaceErrors.RepoNotFound))
        {
            return await DropAsync(cursor, cancellationToken).ConfigureAwait(false);
        }
        catch (XrpcException ex) when (IsUnavailable(ex))
        {
            return new SpaceSyncResult(SpaceSyncOutcome.Unavailable, cursor.Rev, null, [], null);
        }

        RequireNotOlder(repo.Commit, cursor);
        await _store.ReplaceAsync(_space, cursor.Repo, repo, cancellationToken).ConfigureAwait(false);
        cursor.Reset(repo.Contents!, repo.Commit.Rev);

        return new SpaceSyncResult(SpaceSyncOutcome.Recovered, repo.Commit.Rev, repo.Commit, [], repo);
    }

    // A repo's revision only ever increases, so an earlier one is a host that lost writes or replays old ones.
    private static void RequireNotOlder(SpaceCommit commit, SpaceRepoCursor cursor)
    {
        if (cursor.Rev is { } held && commit.Rev.CompareTo(held) < 0)
            throw new SpaceRepoVerificationException($"The host of {cursor.Repo} served revision {commit.Rev}, older than {held}.");
    }

    // The host has no such repo: never written, or cleared and since collected. Either way nothing is left.
    private async Task<SpaceSyncResult> DropAsync(SpaceRepoCursor cursor, CancellationToken cancellationToken)
    {
        await _store.DropAsync(_space, cursor.Repo, cancellationToken).ConfigureAwait(false);
        cursor.Reset(new SpaceRepoCommit(), rev: null);
        return new SpaceSyncResult(SpaceSyncOutcome.NoRepo, null, null, [], null);
    }

    // Whether the host rejected the request itself — a since it cannot serve, a filter it will not
    // honour — as opposed to failing to serve it. Only the former is repaired by a full download; a 429
    // or a 5xx is transient and belongs to the caller's retry policy.
    private static bool IsUnusableOplog(XrpcException exception) =>
        (int)exception.StatusCode is >= 400 and < 500 &&
        exception.StatusCode is not HttpStatusCode.TooManyRequests
            and not HttpStatusCode.Unauthorized
            and not HttpStatusCode.Forbidden;

    private static bool IsUnavailable(XrpcException exception) =>
        exception.Error is SpaceErrors.RepoDeactivated
            or SpaceErrors.RepoSuspended
            or SpaceErrors.RepoTakendown;
}

/// <summary>The caller's copy of a space, which a <see cref="SpaceSyncer"/> drives.</summary>
/// <remarks>
/// A syncer owns the protocol — the oplog, the digest comparison, the
/// fallback to full recovery — and nothing about where the data lands. Implement this over
/// whatever store the application already has.
/// </remarks>
public interface ISpaceRepoStore
{
    /// <summary>Applies one operation-log entry: a create, an update, or a delete.</summary>
    /// <param name="repo">The DID of the account whose repo advanced.</param>
    /// <param name="op">
    /// The operation. <see cref="SpaceRepoOpEntry.Cid"/> is <see langword="null"/> for a delete;
    /// <see cref="SpaceRepoOpEntry.Value"/> is absent for a delete and when a later operation in
    /// the same response superseded it.
    /// </param>
    Task ApplyAsync(SpaceUri space, Did repo, SpaceRepoOpEntry op, CancellationToken cancellationToken);

    /// <summary>Replaces everything held for one repo with a verified full download.</summary>
    /// <param name="repo">The DID of the account whose repo was recovered.</param>
    /// <param name="contents">The verified repo.</param>
    /// <remarks>
    /// An implementation replacing an existing copy may diff <paramref name="contents"/> against
    /// what it holds and keep only what it is missing, rather than rewriting everything.
    /// </remarks>
    Task ReplaceAsync(SpaceUri space, Did repo, VerifiedSpaceRepo contents, CancellationToken cancellationToken);

    /// <summary>Drops everything held for one repo, because the account no longer holds one in this space.</summary>
    /// <param name="repo">The DID of the account.</param>
    Task DropAsync(SpaceUri space, Did repo, CancellationToken cancellationToken);
}
