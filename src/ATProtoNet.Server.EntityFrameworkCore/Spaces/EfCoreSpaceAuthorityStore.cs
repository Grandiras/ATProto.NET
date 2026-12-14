using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using Microsoft.EntityFrameworkCore;

namespace ATProtoNet.Server.EntityFrameworkCore;

/// <summary>
/// EF Core-backed <see cref="ISpaceAuthorityStore"/>: the writer set and the notification
/// registrations, in a relational database.
/// </summary>
/// <remarks>
/// <para>Suitable for a multi-instance authority, where every instance shares one database.
/// Losing the writer set is not catastrophic — it is only what the authority <em>claims</em>,
/// and the next <c>notifyRepoUpdate</c> from any repo host rebuilds an entry — but until then syncers
/// see a space that has no repos in it, which is a worse answer than a stale one.</para>
/// <para>The writes on the notification path are updates first. A renewed registration costs one
/// <c>UPDATE</c> and no read. A change of the writer set takes the next space revision in one transaction: the
/// space row holds the last one assigned and is updated conditioned on the value just read, so
/// concurrent writers of a space serialize and commit in revision order. Repo revisions are compared
/// here rather than in SQL, because a SQL comparison follows the column's collation and a TID's order
/// is its bytes' only under some collations.</para>
/// <para><c>listWriters</c> pages by space revision, a checkpoint rather than an offset. The ordering and
/// the cursor comparison are both evaluated by the database, so the <c>SpaceRev</c> column needs an
/// ordinal (binary) collation for them to follow revision order: under a collation like Danish, which
/// sorts "aa" after "z", a syncer's checkpoint could skip a repo.</para>
/// <para>Register with
/// <see cref="SpaceStoreExtensions.AddAtProtoEfCoreSpaceAuthority{TContext}"/>.</para>
/// </remarks>
/// <typeparam name="TContext">
/// A <see cref="DbContext"/> carrying the authority entities. Use <see cref="SpaceDbContext"/>,
/// or your own context configured with
/// <see cref="SpaceDbContext.ConfigureSpaceAuthorityModel"/>.
/// </typeparam>
public sealed class EfCoreSpaceAuthorityStore<TContext> : ISpaceAuthorityStore
    where TContext : DbContext
{
    private readonly IDbContextFactory<TContext> _contextFactory;

    /// <summary>Creates the store.</summary>
    /// <param name="contextFactory">Supplies a context per operation.</param>
    public EfCoreSpaceAuthorityStore(IDbContextFactory<TContext> contextFactory)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);

        _contextFactory = contextFactory;
    }

    /// <summary>
    /// Declares a space this authority gates, so reads and registrations for it are answered.
    /// Idempotent.
    /// </summary>
    /// <remarks>
    /// The durable counterpart of <see cref="InMemorySpaceAuthorityStore.DeclareSpace"/>, and
    /// for the same case: a service with a space policy of its own. Spaces managed through
    /// <c>com.atproto.space.createSpace</c> need no declaration.
    /// </remarks>
    public async Task DeclareSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        await MutateAsync(async (context, ct) =>
        {
            if (await context.Set<SpaceEntity>().FindAsync([space.Value], ct).ConfigureAwait(false) is { } existing)
                existing.Deleted = false;
            else
                context.Add(new SpaceEntity { Space = space.Value });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks a space deleted, so it answers <see cref="SpaceErrors.SpaceDeleted"/>. Idempotent.</summary>
    public async Task MarkDeletedAsync(SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        var spaceValue = space.Value;
        var updated = await _contextFactory.UseAsync((context, ct) => context.Set<SpaceEntity>()
            .Where(e => e.Space == spaceValue)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.Deleted, true), ct), cancellationToken).ConfigureAwait(false);

        if (updated > 0)
            return;

        await MutateAsync(async (context, ct) =>
        {
            var entity = await context.Set<SpaceEntity>().FindAsync([space.Value], ct).ConfigureAwait(false);

            if (entity is null)
                context.Add(new SpaceEntity { Space = space.Value, Deleted = true });
            else
                entity.Deleted = true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<SpaceAccessOutcome> GetSpaceStateAsync(
        SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        var entity = await _contextFactory.UseAsync((context, ct) => context.Set<SpaceEntity>()
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Space == space.Value, ct), cancellationToken).ConfigureAwait(false);

        if (entity is null)
            return SpaceAccessOutcome.SpaceNotFound;

        return entity.Deleted ? SpaceAccessOutcome.SpaceDeleted : SpaceAccessOutcome.Granted;
    }

    /// <inheritdoc/>
    public async Task<Tid?> GetSpaceRevAsync(SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        var rev = await _contextFactory.UseAsync((context, ct) => context.Set<SpaceEntity>()
            .Where(e => e.Space == space.Value)
            .Select(e => e.LastSpaceRev)
            .FirstOrDefaultAsync(ct), cancellationToken).ConfigureAwait(false);
        return rev is null ? null : Tid.Parse(rev);
    }

    /// <inheritdoc/>
    public async Task<ListSpaceWritersResponse> ListWritersAsync(
        SpaceUri space, int limit, string? cursor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        var page = await _contextFactory.UseAsync((context, ct) =>
        {
            // Filtered only with a cursor, so the first page's SQL has no "@cursor IS NULL OR" to defeat the index.
            var query = context.Set<SpaceWriterEntity>().AsNoTracking().Where(e => e.Space == space.Value);
            if (cursor is not null)
                query = query.Where(e => string.Compare(e.SpaceRev, cursor) > 0);
            return query.OrderBy(e => e.SpaceRev).Take(limit).ToListAsync(ct);
        }, cancellationToken).ConfigureAwait(false);

        var (repos, next) = SpacePaging.CheckpointPage(page, limit, ToUpdate, update => update.SpaceRev.Value);

        return new ListSpaceWritersResponse { Repos = repos, Cursor = next };
    }

    private static SpaceWriterUpdate ToUpdate(SpaceWriterEntity entity) => entity.Removed
        ? new SpaceRepoRemoved { Repo = Did.Parse(entity.Did), SpaceRev = Tid.Parse(entity.SpaceRev) }
        : new SpaceRepoWrite
        {
            Repo = Did.Parse(entity.Did), RepoRev = Tid.Parse(entity.RepoRev), Data = entity.Data, SpaceRev = Tid.Parse(entity.SpaceRev),
        };

    /// <inheritdoc/>
    public Task<SpaceWriteSequence?> RecordWriteAsync(
        SpaceUri space, Did repo, Tid repoRev, byte[] data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(repoRev);
        ArgumentNullException.ThrowIfNull(data);

        return SequenceAsync(space, repo, (repoRev.Value, data), cancellationToken);
    }

    /// <inheritdoc/>
    public Task<SpaceWriteSequence?> RemoveWriterAsync(
        SpaceUri space, Did repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);

        return SequenceAsync(space, repo, write: null, cancellationToken);
    }

    // Records a change of the writer set at the next space revision, or returns null when it changes nothing.
    //
    // write: The repo's new state, or null to remove it.
    private async Task<SpaceWriteSequence?> SequenceAsync(
        SpaceUri space, Did repo, (string RepoRev, byte[] Data)? write, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using var contextScope = context.ConfigureAwait(false);
            var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var transactionScope = transaction.ConfigureAwait(false);

            try
            {
                var (sequence, moot) = await TrySequenceAsync(context, space.Value, repo.Value, write, cancellationToken).ConfigureAwait(false);
                if (moot)
                    return null;

                if (sequence is not null)
                {
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return sequence;
                }
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException && attempt < MaxWriteAttempts)
            {
                // Two first notifications can both find no row and both insert (DbUpdateException), or the
                // database refused a concurrent claim: a serialization failure, deadlock or busy database,
                // which ExecuteUpdate surfaces as the provider's own DbException. The loser's next attempt,
                // after a short jittered pause, reads what the winner wrote.
                await Task.Delay(Random.Shared.Next(1, 10 * attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (attempt >= MaxWriteAttempts)
                throw new DbUpdateConcurrencyException(
                    $"The sequence of '{space.Value}' kept changing while recording an update to '{repo}'.");
        }
    }

    // One attempt at recording a change: Moot when the repo already stands at that revision or past it, or is
    // not there to remove, and a null sequence when another writer got there first and the attempt must start
    // over.
    private static async Task<(SpaceWriteSequence? Sequence, bool Moot)> TrySequenceAsync(
        TContext context, string space, string did, (string RepoRev, byte[] Data)? write, CancellationToken cancellationToken)
    {
        var current = await context.Set<SpaceWriterEntity>().AsNoTracking()
            .FirstOrDefaultAsync(e => e.Space == space && e.Did == did, cancellationToken).ConfigureAwait(false);

        // A notification that arrives out of order must not walk a repo's revision backwards, and one that
        // repeats the recorded revision changes nothing. TIDs order by their bytes, which is compared here:
        // in SQL the column's collation decides, and one that is not ordinal (Danish, say, which sorts "aa"
        // after "z") would order two TIDs the other way.
        if (write is null ? current is null or { Removed: true } : current is not null && string.CompareOrdinal(write.Value.RepoRev, current.RepoRev) <= 0)
            return (null, true);

        var sequencer = await context.Set<SpaceEntity>()
            .Where(e => e.Space == space)
            .Select(e => new { e.LastSpaceRev })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        var previousValue = sequencer?.LastSpaceRev;
        var previous = previousValue is null ? null : Tid.Parse(previousValue);
        var spaceRev = SpacePaging.NextSpaceRev(previous);
        var spaceRevValue = spaceRev.Value;

        // Claiming the revision is an update conditioned on the one just read, so a concurrent writer of
        // the space either waits for this transaction or finds the condition false: writers of a space
        // are serialized and revisions commit in the order they were taken. Without that, a writer could
        // commit a lower revision after a syncer had checkpointed a higher one, and listWriters would
        // never show it.
        if (sequencer is null)
            context.Add(new SpaceEntity { Space = space, LastSpaceRev = spaceRevValue });
        else if (await context.Set<SpaceEntity>()
            .Where(e => e.Space == space && e.LastSpaceRev == previousValue)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.LastSpaceRev, spaceRevValue), cancellationToken).ConfigureAwait(false) == 0)
            return (null, false);

        var (repoRev, data) = write ?? (current!.RepoRev, current.Data);
        var removed = write is null;
        if (current is null)
            context.Add(new SpaceWriterEntity { Space = space, Did = did, RepoRev = repoRev, SpaceRev = spaceRevValue, Data = data });
        else if (await context.Set<SpaceWriterEntity>()
            .Where(e => e.Space == space && e.Did == did && e.SpaceRev == current.SpaceRev)
            .ExecuteUpdateAsync(
                set => set.SetProperty(e => e.RepoRev, repoRev)
                    .SetProperty(e => e.SpaceRev, spaceRevValue)
                    .SetProperty(e => e.Data, data)
                    .SetProperty(e => e.Removed, removed),
                cancellationToken).ConfigureAwait(false) == 0)
            return (null, false);

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return (new SpaceWriteSequence(spaceRev, previous), false);
    }

    // How often SequenceAsync starts over when another writer got there first. Each retry means a
    // notification for the same space landed in between, so it is rarely more than one or two.
    private const int MaxWriteAttempts = 8;

    /// <inheritdoc/>
    public async Task ClearSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        var spaceValue = space.Value;
        await _contextFactory.UseAsync((context, ct) => context.Set<SpaceWriterEntity>()
            .Where(e => e.Space == spaceValue).ExecuteDeleteAsync(ct), cancellationToken).ConfigureAwait(false);
        await _contextFactory.UseAsync((context, ct) => context.Set<SpaceNotifyRegistrationEntity>()
            .Where(e => e.Space == spaceValue).ExecuteDeleteAsync(ct), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task PutRegistrationAsync(
        SpaceUri space, SpaceNotifyEndpoint endpoint, DateTimeOffset expiresAt, string? credentialId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(endpoint);

        var spaceValue = space.Value;
        var id = RegistrationId(endpoint);

        // A renewal, the common case, is one statement.
        if (await _contextFactory.UseAsync((context, ct) => context.Set<SpaceNotifyRegistrationEntity>()
            .Where(e => e.Space == spaceValue && e.Id == id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(e => e.ExpiresAt, expiresAt)
                .SetProperty(e => e.CredentialId, credentialId)
                .SetProperty(e => e.ExpiryNotified, false), ct), cancellationToken).ConfigureAwait(false) > 0)
            return;

        await MutateAsync(async (context, ct) =>
        {
            var registrations = context.Set<SpaceNotifyRegistrationEntity>();
            if (await registrations.FindAsync([spaceValue, id], ct).ConfigureAwait(false) is { } existing)
                (existing.ExpiresAt, existing.CredentialId, existing.ExpiryNotified) = (expiresAt, credentialId, false);
            else
                registrations.Add(new SpaceNotifyRegistrationEntity
                {
                    Space = spaceValue, Id = id, Endpoint = endpoint.Endpoint, Token = endpoint.Token, ExpiresAt = expiresAt, CredentialId = credentialId,
                });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task MarkExpiryNotifiedAsync(
        SpaceUri space, SpaceNotifyRegistration registration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(registration);

        var spaceValue = space.Value;
        var id = RegistrationId(registration.Endpoint);
        var expiresAt = registration.ExpiresAt;
        await _contextFactory.UseAsync((context, ct) => context.Set<SpaceNotifyRegistrationEntity>()
            .Where(e => e.Space == spaceValue && e.Id == id && e.ExpiresAt == expiresAt)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.ExpiryNotified, true), ct), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task RemoveRegistrationAsync(
        SpaceUri space, SpaceNotifyEndpoint endpoint, DateTimeOffset? expiresAt = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(endpoint);

        var spaceValue = space.Value;
        var id = RegistrationId(endpoint);
        await _contextFactory.UseAsync((context, ct) =>
        {
            var query = context.Set<SpaceNotifyRegistrationEntity>().Where(e => e.Space == spaceValue && e.Id == id);
            if (expiresAt is { } value)
                query = query.Where(e => e.ExpiresAt == value);
            return query.ExecuteDeleteAsync(ct);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<SpaceNotifyRegistration>> ListRegistrationsAsync(
        SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        var registrations = await _contextFactory.UseAsync((context, ct) => context.Set<SpaceNotifyRegistrationEntity>()
            .AsNoTracking()
            .Where(e => e.Space == space.Value)
            .ToListAsync(ct), cancellationToken).ConfigureAwait(false);

        return [.. registrations.Select(e => new SpaceNotifyRegistration(new SpaceNotifyEndpoint(e.Endpoint, e.Token), e.ExpiresAt, e.ExpiryNotified, e.CredentialId))];
    }

    // Neither an endpoint nor a token may hold a line break, so the pair is unambiguous.
    private static string RegistrationId(SpaceNotifyEndpoint endpoint) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{endpoint.Endpoint}\n{endpoint.Token}")));

    // Applies a mutation and saves it, retrying once on a failed save.
    //
    // Every write here is an upsert done as read-then-insert-or-update, so two instances acting on the
    // same row at once can both find nothing and both insert. The retry runs the whole mutation again on a
    // fresh context, which now sees the winner's row and takes the update path. A second failure is not a
    // race — a value too long for its column fails identically both times — so it propagates rather than
    // being swallowed.
    private async Task MutateAsync(
        Func<TContext, CancellationToken, Task> mutate, CancellationToken cancellationToken)
    {
        try
        {
            var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using var contextScope = context.ConfigureAwait(false);
            await mutate(context, cancellationToken).ConfigureAwait(false);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (DbUpdateException)
        {
            // Fall through to the retry, on a context that never saw the failed change.
        }

        var retry = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var retryScope = retry.ConfigureAwait(false);
        await mutate(retry, cancellationToken).ConfigureAwait(false);
        await retry.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
