using System.Collections.Concurrent;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Memberspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;

namespace ATProtoNet.Server.Spaces;

/// <summary>An in-process <see cref="ISpaceAuthorityStore"/>: the writer set and the notification registrations, held in memory.</summary>
/// <remarks>
/// Intended for tests, samples, and single-instance development. Losing the writer set on a
/// restart is not catastrophic — it is only what the authority <em>claims</em>, and a
/// notification from any repo host rebuilds an entry — but losing it means syncers see an empty
/// space until then, so back a real authority with durable storage
/// (<c>EfCoreSpaceAuthorityStore&lt;TContext&gt;</c>, in the <c>ATProtoNet.Server.EntityFrameworkCore</c> package).
/// </remarks>
public sealed class InMemorySpaceAuthorityStore : ISpaceAuthorityStore
{
    private readonly ConcurrentDictionary<string, SpaceState> _spaces = new(StringComparer.Ordinal);

    /// <summary>Declares a space this authority gates, so reads and registrations for it are answered.</summary>
    /// <remarks>
    /// A service whose spaces are managed through <c>com.atproto.space.createSpace</c> does not call
    /// this: <see cref="SpaceManagementAuthorityStore"/> reads their existence from the
    /// <see cref="ISpaceManagementStore"/>. This is for a service with a space policy of its own, whose
    /// spaces nothing else here knows about.
    /// </remarks>
    public void DeclareSpace(SpaceUri space)
    {
        ArgumentNullException.ThrowIfNull(space);
        _spaces.GetOrAdd(space.Value, _ => new SpaceState()).Deleted = false;
    }

    /// <summary>Marks a space deleted, so it answers <see cref="SpaceErrors.SpaceDeleted"/>.</summary>
    /// <remarks>
    /// The counterpart of <see cref="DeclareSpace"/>. A space deleted through
    /// <c>com.atproto.space.deleteSpace</c> needs no call here.
    /// </remarks>
    public void MarkDeleted(SpaceUri space)
    {
        ArgumentNullException.ThrowIfNull(space);
        _spaces.GetOrAdd(space.Value, _ => new SpaceState()).Deleted = true;
    }

    /// <inheritdoc/>
    public Task<SpaceAccessOutcome> GetSpaceStateAsync(
        SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        if (!_spaces.TryGetValue(space.Value, out var state))
            return Task.FromResult(SpaceAccessOutcome.SpaceNotFound);

        return Task.FromResult(state.Deleted ? SpaceAccessOutcome.SpaceDeleted : SpaceAccessOutcome.Granted);
    }

    /// <inheritdoc/>
    public Task<Tid?> GetSpaceRevAsync(SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        if (!_spaces.TryGetValue(space.Value, out var state))
            return Task.FromResult<Tid?>(null);

        lock (state.Sequence)
            return Task.FromResult(state.LastSpaceRev);
    }

    /// <inheritdoc/>
    public Task<ListSpaceWritersResponse> ListWritersAsync(
        SpaceUri space, int limit, string? cursor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        if (!_spaces.TryGetValue(space.Value, out var state))
            return Task.FromResult(new ListSpaceWritersResponse { Repos = [] });

        // Selected under the sequencing lock: enumerating the dictionary while a write lands could show a
        // later revision without an earlier one, and the cursor would then skip the earlier.
        List<SpaceWriterUpdate> rows;
        lock (state.Sequence)
            rows = SpacePaging.After(state.Writers.Values, writer => writer.SpaceRev.Value, cursor, limit);

        var (repos, next) = SpacePaging.CheckpointPage(rows, limit, writer => writer, writer => writer.SpaceRev.Value);
        return Task.FromResult(new ListSpaceWritersResponse { Repos = repos, Cursor = next });
    }

    /// <inheritdoc/>
    public Task<SpaceWriteSequence?> RecordWriteAsync(
        SpaceUri space, Did repo, Tid repoRev, byte[] data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(repoRev);
        ArgumentNullException.ThrowIfNull(data);

        var state = _spaces.GetOrAdd(space.Value, _ => new SpaceState());

        // One lock per space: the revision is allocated and the writer updated as a single step, so
        // revisions increase in the order writes are accepted.
        lock (state.Sequence)
        {
            // A repo's revision never moves backwards, and a duplicate changes nothing.
            if (state.RepoRevs.TryGetValue(repo, out var existing) && repoRev.CompareTo(existing) <= 0)
                return Task.FromResult<SpaceWriteSequence?>(null);

            var sequence = state.Advance();
            state.RepoRevs[repo] = repoRev;
            state.Writers[repo] = new SpaceRepoWrite { Repo = repo, RepoRev = repoRev, Data = data, SpaceRev = sequence.SpaceRev };
            return Task.FromResult<SpaceWriteSequence?>(sequence);
        }
    }

    /// <inheritdoc/>
    public Task<SpaceWriteSequence?> RemoveWriterAsync(
        SpaceUri space, Did repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);

        if (!_spaces.TryGetValue(space.Value, out var state))
            return Task.FromResult<SpaceWriteSequence?>(null);

        lock (state.Sequence)
        {
            if (state.Writers.GetValueOrDefault(repo) is not SpaceRepoWrite)
                return Task.FromResult<SpaceWriteSequence?>(null);

            var sequence = state.Advance();
            state.Writers[repo] = new SpaceRepoRemoved { Repo = repo, SpaceRev = sequence.SpaceRev };
            return Task.FromResult<SpaceWriteSequence?>(sequence);
        }
    }

    /// <inheritdoc/>
    public Task ClearSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        if (_spaces.TryGetValue(space.Value, out var state))
        {
            lock (state.Sequence)
            {
                state.Writers.Clear();
                state.RepoRevs.Clear();
            }

            state.Registrations.Clear();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task PutRegistrationAsync(
        SpaceUri space, SpaceNotifyEndpoint endpoint, DateTimeOffset expiresAt, string? credentialId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(endpoint);

        _spaces.GetOrAdd(space.Value, _ => new SpaceState()).Registrations[endpoint] = new SpaceNotifyRegistration(endpoint, expiresAt, CredentialId: credentialId);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task MarkExpiryNotifiedAsync(
        SpaceUri space, SpaceNotifyRegistration registration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(registration);

        if (_spaces.TryGetValue(space.Value, out var state))
            state.Registrations.TryUpdate(registration.Endpoint, registration with { ExpiryNotified = true }, registration);

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task RemoveRegistrationAsync(
        SpaceUri space, SpaceNotifyEndpoint endpoint, DateTimeOffset? expiresAt = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(endpoint);

        if (_spaces.TryGetValue(space.Value, out var state) &&
            state.Registrations.TryGetValue(endpoint, out var registration) &&
            (expiresAt is null || registration.ExpiresAt == expiresAt))
            state.Registrations.TryRemove(new(endpoint, registration));

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<SpaceNotifyRegistration>> ListRegistrationsAsync(
        SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        return Task.FromResult<IReadOnlyList<SpaceNotifyRegistration>>(
            _spaces.TryGetValue(space.Value, out var state) ? [.. state.Registrations.Values] : []);
    }

    private sealed class SpaceState
    {
        public bool Deleted { get; set; }
        public Lock Sequence { get; } = new();
        public Tid? LastSpaceRev { get; private set; }

        // The latest update to each repo, and the revision each last reached, which a removal leaves in place.
        // Both are only touched under Sequence.
        public Dictionary<Did, SpaceWriterUpdate> Writers { get; } = [];
        public Dictionary<Did, Tid> RepoRevs { get; } = [];
        public ConcurrentDictionary<SpaceNotifyEndpoint, SpaceNotifyRegistration> Registrations { get; } = new();

        // Assigns the next space revision. Call under Sequence.
        public SpaceWriteSequence Advance()
        {
            var sequence = new SpaceWriteSequence(SpacePaging.NextSpaceRev(LastSpaceRev), LastSpaceRev);
            LastSpaceRev = sequence.SpaceRev;
            return sequence;
        }
    }
}

/// <summary>An in-process <see cref="ISpaceManagementStore"/>.</summary>
/// <remarks>
/// Intended for tests, samples, and single-instance development. Unlike the writer set, a member
/// list cannot be rebuilt from anything on the network, so a real
/// authority must persist it
/// (<c>EfCoreSpaceManagementStore&lt;TContext&gt;</c>, in the <c>ATProtoNet.Server.EntityFrameworkCore</c> package).
/// </remarks>
public sealed class InMemorySpaceManagementStore : ISpaceManagementStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<SpaceUri, Entry> _spaces = [];

    /// <inheritdoc/>
    public Task<SpaceConfiguration?> GetSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        lock (_lock)
            return Task.FromResult(_spaces.GetValueOrDefault(space)?.Configuration);
    }

    /// <inheritdoc/>
    public Task<bool> CreateSpaceAsync(SpaceUri space, SpacePolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(policy);

        lock (_lock)
        {
            if (_spaces.GetValueOrDefault(space) is { Configuration.Deleted: false })
                return Task.FromResult(false);

            _spaces[space] = new Entry(new SpaceConfiguration(space, policy));
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task UpdateSpaceAsync(SpaceUri space, SpacePolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);

        lock (_lock)
        {
            if (Live(space) is { } entry)
            {
                if (entry.Configuration.Policy.GetType() != policy.GetType())
                    entry.Members.Clear();
                entry.Configuration = entry.Configuration with { Policy = policy };
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task DeleteSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (Live(space) is { } entry)
            {
                entry.Members.Clear();
                entry.Configuration = entry.Configuration with { Deleted = true };
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task PutMembersAsync(
        SpaceUri space, IReadOnlyCollection<SpaceMember> members, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(members);

        lock (_lock)
        {
            if (Live(space) is { } entry)
                foreach (var member in members)
                    entry.Members[member.Did] = member;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<Did>> RemoveMembersAsync(
        SpaceUri space, IReadOnlyCollection<Did> dids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dids);

        lock (_lock)
            return Task.FromResult<IReadOnlyList<Did>>(Live(space) is { } entry ? [.. dids.Where(did => entry.Members.Remove(did))] : []);
    }

    /// <inheritdoc/>
    public Task<SpaceMember?> GetMemberAsync(SpaceUri space, Did did, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(did);

        lock (_lock)
            return Task.FromResult(Live(space)?.Members.GetValueOrDefault(did));
    }

    /// <inheritdoc/>
    public Task<ListSpaceMembersResponse> ListMembersAsync(
        SpaceUri space, int limit, string? cursor, CancellationToken cancellationToken = default)
    {
        List<SpaceMember> rows;
        lock (_lock)
            rows = SpacePaging.After(Live(space)?.Members.Values ?? Enumerable.Empty<SpaceMember>(), member => member.Did.Value, cursor, limit);

        var (members, next) = SpacePaging.Page(rows, limit, member => member, member => member.Did.Value);
        return Task.FromResult(new ListSpaceMembersResponse { Members = members, Cursor = next });
    }

    // The entry of a space that exists and is not deleted. Call under the lock.
    private Entry? Live(SpaceUri space)
    {
        ArgumentNullException.ThrowIfNull(space);
        return _spaces.GetValueOrDefault(space) is { Configuration.Deleted: false } entry ? entry : null;
    }

    private sealed class Entry(SpaceConfiguration configuration)
    {
        public SpaceConfiguration Configuration { get; set; } = configuration;

        public Dictionary<Did, SpaceMember> Members { get; } = [];
    }
}
