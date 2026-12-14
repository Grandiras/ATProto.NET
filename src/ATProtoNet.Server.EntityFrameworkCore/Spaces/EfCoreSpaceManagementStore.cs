using System.Text.Json;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Memberspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Serialization;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using Microsoft.EntityFrameworkCore;

namespace ATProtoNet.Server.EntityFrameworkCore;

/// <summary>
/// EF Core-backed <see cref="ISpaceManagementStore"/>: the spaces an authority hosts, and the member list
/// of each memberspace, in a relational database.
/// </summary>
/// <remarks>
/// <para>A member list cannot be rebuilt from anything on the network, so a durable store is not optional
/// for an authority that means to survive a restart — losing one loses the space's access control, and the
/// space keeps existing without it.</para>
/// <para>The policy is stored as the JSON of its Lexicon union variant, discriminator
/// and all, so a variant added later needs no schema change.</para>
/// <para>Register with
/// <see cref="SpaceStoreExtensions.AddAtProtoEfCoreSpaceManagement{TContext}"/>.</para>
/// </remarks>
/// <typeparam name="TContext">
/// A <see cref="DbContext"/> carrying the space management entities. Use
/// <see cref="SpaceDbContext"/>, or your own context configured with
/// <see cref="SpaceDbContext.ConfigureSpaceManagementModel"/>.
/// </typeparam>
public sealed class EfCoreSpaceManagementStore<TContext> : ISpaceManagementStore
    where TContext : DbContext
{
    private readonly IDbContextFactory<TContext> _contextFactory;
    private readonly JsonSerializerOptions _jsonOptions;

    /// <summary>Creates the store.</summary>
    /// <param name="contextFactory">Supplies a context per operation.</param>
    public EfCoreSpaceManagementStore(IDbContextFactory<TContext> contextFactory)
        : this(contextFactory, AtProtoJsonDefaults.Options)
    {
    }

    /// <summary>Creates the store, serializing the stored policies with the given options.</summary>
    /// <param name="contextFactory">Supplies a context per operation.</param>
    /// <param name="jsonOptions">
    /// The options the policy unions are read and written with. Supply the same ones the rest of
    /// the application uses if it has registered union variants of its own.
    /// </param>
    public EfCoreSpaceManagementStore(IDbContextFactory<TContext> contextFactory, JsonSerializerOptions jsonOptions)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(jsonOptions);

        _contextFactory = contextFactory;
        _jsonOptions = jsonOptions;
    }

    /// <inheritdoc/>
    public async Task<SpaceConfiguration?> GetSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        var entity = await _contextFactory.UseAsync((context, ct) => context.Set<SpaceConfigurationEntity>()
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Space == space.Value, ct), cancellationToken).ConfigureAwait(false);

        return entity is null ? null : new SpaceConfiguration(space, ReadPolicy(entity), entity.Deleted);
    }

    /// <inheritdoc/>
    public async Task<bool> CreateSpaceAsync(SpaceUri space, SpacePolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(policy);

        var spaceValue = space.Value;
        var json = JsonSerializer.Serialize(policy, _jsonOptions);

        // A deleted space is created again in its own row, by whichever of two racing creates gets there first.
        // Deleting it discarded its members.
        if (await _contextFactory.UseAsync((context, ct) => context.Set<SpaceConfigurationEntity>()
            .Where(e => e.Space == spaceValue && e.Deleted)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.Policy, json).SetProperty(e => e.Deleted, false), ct), cancellationToken).ConfigureAwait(false) > 0)
            return true;

        if (await GetSpaceAsync(space, cancellationToken).ConfigureAwait(false) is not null)
            return false;

        try
        {
            return await _contextFactory.UseAsync((context, ct) =>
            {
                context.Add(new SpaceConfigurationEntity { Space = spaceValue, Policy = json });
                return context.SaveChangesAsync(ct);
            }, cancellationToken).ConfigureAwait(false) > 0;
        }
        catch (DbUpdateException)
        {
            // Two creates of the same URI raced. The key violation is the answer the caller
            // wants: exactly one of them created the space, and this was not it.
            return false;
        }
    }

    /// <inheritdoc/>
    public Task UpdateSpaceAsync(SpaceUri space, SpacePolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);

        return ChangeAsync(space, async (context, configuration, ct) =>
        {
            if (ReadPolicy(configuration).GetType() != policy.GetType())
                await ClearMembersAsync(context, configuration.Space, ct).ConfigureAwait(false);
            configuration.Policy = JsonSerializer.Serialize(policy, _jsonOptions);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public Task DeleteSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default) =>
        ChangeAsync(space, async (context, configuration, ct) =>
        {
            // Flagged rather than removed: a deleted space keeps answering SpaceDeleted, which is how
            // a syncer that missed the notice learns to drop its copy.
            await ClearMembersAsync(context, configuration.Space, ct).ConfigureAwait(false);
            configuration.Deleted = true;
            return true;
        }, cancellationToken);

    /// <inheritdoc/>
    public async Task PutMembersAsync(
        SpaceUri space, IReadOnlyCollection<SpaceMember> members, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(members);

        try
        {
            await PutAsync().ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // A racing put inserted one of the members first. Both flags are replaced wholesale, so
            // the answer is to overwrite that row: whichever put saves last wins, as with no race.
            await PutAsync().ConfigureAwait(false);
        }

        Task PutAsync() => ChangeAsync(space, async (context, configuration, ct) =>
        {
            var dids = members.Select(member => member.Did.Value).ToList();
            var existing = await context.Set<SpaceMemberEntity>()
                .Where(e => e.Space == configuration.Space && dids.Contains(e.Did))
                .ToDictionaryAsync(e => e.Did, ct).ConfigureAwait(false);

            foreach (var member in members)
            {
                if (!existing.TryGetValue(member.Did.Value, out var entity))
                    context.Add(existing[member.Did.Value] = entity = new SpaceMemberEntity { Space = configuration.Space, Did = member.Did.Value });
                (entity.Read, entity.Write) = (member.Read, member.Write);
            }

            return true;
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<Did>> RemoveMembersAsync(
        SpaceUri space, IReadOnlyCollection<Did> dids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dids);

        return await ChangeAsync(space, async (context, configuration, ct) =>
        {
            List<Did> removed = [];
            foreach (var did in dids)
                if (await context.Set<SpaceMemberEntity>()
                    .Where(e => e.Space == configuration.Space && e.Did == did.Value)
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false) > 0)
                    removed.Add(did);
            return removed;
        }, cancellationToken).ConfigureAwait(false) ?? [];
    }

    /// <inheritdoc/>
    public async Task<SpaceMember?> GetMemberAsync(SpaceUri space, Did did, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(did);

        var entity = await _contextFactory.UseAsync((context, ct) => context.Set<SpaceMemberEntity>()
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Space == space.Value && e.Did == did.Value, ct), cancellationToken).ConfigureAwait(false);

        return entity is null ? null : ToMember(entity);
    }

    /// <inheritdoc/>
    public async Task<ListSpaceMembersResponse> ListMembersAsync(
        SpaceUri space, int limit, string? cursor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        // One row past the page, so the presence of a next page is known without a count.
        var page = await _contextFactory.UseAsync((context, ct) =>
        {
            // Filtered only with a cursor, so the first page's SQL has no "@cursor IS NULL OR" to defeat the index.
            var query = context.Set<SpaceMemberEntity>().AsNoTracking().Where(e => e.Space == space.Value);
            if (cursor is not null)
                query = query.Where(e => string.Compare(e.Did, cursor) > 0);
            return query.OrderBy(e => e.Did).Take(limit + 1).ToListAsync(ct);
        }, cancellationToken).ConfigureAwait(false);

        var (members, next) = SpacePaging.Page(page, limit, ToMember, member => member.Did.Value);

        return new ListSpaceMembersResponse { Members = members, Cursor = next };
    }

    // Changes a space that exists and is not deleted in one transaction, and returns what change did, or the
    // default when there is no such space.
    private async Task<T?> ChangeAsync<T>(
        SpaceUri space, Func<TContext, SpaceConfigurationEntity, CancellationToken, Task<T>> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(space);

        var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var contextScope = context.ConfigureAwait(false);
        var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);

        if (await context.Set<SpaceConfigurationEntity>().FindAsync([space.Value], cancellationToken).ConfigureAwait(false) is not { Deleted: false } configuration)
            return default;

        var result = await change(context, configuration, cancellationToken).ConfigureAwait(false);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static Task ClearMembersAsync(TContext context, string space, CancellationToken cancellationToken) =>
        context.Set<SpaceMemberEntity>().Where(e => e.Space == space).ExecuteDeleteAsync(cancellationToken);

    private SpacePolicy ReadPolicy(SpaceConfigurationEntity entity) =>
        JsonSerializer.Deserialize<SpacePolicy>(entity.Policy, _jsonOptions)
            ?? throw new InvalidOperationException($"The stored policy for '{entity.Space}' could not be read.");

    private static SpaceMember ToMember(SpaceMemberEntity entity) =>
        new() { Did = Did.Parse(entity.Did), Read = entity.Read, Write = entity.Write };
}
