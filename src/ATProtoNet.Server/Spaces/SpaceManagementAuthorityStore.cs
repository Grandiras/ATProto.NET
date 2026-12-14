using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;

namespace ATProtoNet.Server.Spaces;

/// <summary>An <see cref="ISpaceAuthorityStore"/> that takes a space's <em>existence</em> from an <see cref="ISpaceManagementStore"/> and keeps only the writer set and the notification registrations of its own.</summary>
/// <remarks>
/// <para>The two stores answer different questions. Which spaces this service hosts, and which
/// have been deleted, is what <c>createSpace</c> and <c>deleteSpace</c> write to the management store.
/// The writer set and the registrations are protocol state the authority maintains from the calls it
/// receives. Reading existence rather than copying it means the two can never disagree about which
/// spaces exist.</para>
/// <para>A space the management store has never heard of falls through to the inner
/// store, so a service running a space policy of its own alongside the baseline ones keeps declaring those
/// spaces to the authority store directly.</para>
/// <para><see cref="SpaceServerExtensions.AddSpaceAuthority{TStore}"/> applies this
/// automatically when an <see cref="ISpaceManagementStore"/> is registered, in either order. Wrap it
/// by hand only when registering an <see cref="ISpaceAuthorityStore"/> yourself.</para>
/// </remarks>
public sealed class SpaceManagementAuthorityStore : ISpaceAuthorityStore
{
    private readonly ISpaceAuthorityStore _inner;
    private readonly ISpaceManagementStore _spaces;

    /// <summary>Creates the bridge.</summary>
    /// <param name="inner">The store holding the writer set and the notification registrations.</param>
    /// <param name="spaces">The space-management store that knows which spaces exist.</param>
    public SpaceManagementAuthorityStore(ISpaceAuthorityStore inner, ISpaceManagementStore spaces)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(spaces);

        _inner = inner;
        _spaces = spaces;
    }

    internal ISpaceAuthorityStore Inner => _inner;

    /// <inheritdoc/>
    public async Task<SpaceAccessOutcome> GetSpaceStateAsync(
        SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        var record = await _spaces.GetSpaceAsync(space, cancellationToken).ConfigureAwait(false);
        if (record is not null)
            return record.Deleted ? SpaceAccessOutcome.SpaceDeleted : SpaceAccessOutcome.Granted;

        // It may still be a space declared to the authority store directly, so this is a
        // fall-through rather than a refusal.
        return await _inner.GetSpaceStateAsync(space, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<Tid?> GetSpaceRevAsync(SpaceUri space, CancellationToken cancellationToken = default) =>
        _inner.GetSpaceRevAsync(space, cancellationToken);

    /// <inheritdoc/>
    public Task<ListSpaceWritersResponse> ListWritersAsync(
        SpaceUri space, int limit, string? cursor, CancellationToken cancellationToken = default) =>
        _inner.ListWritersAsync(space, limit, cursor, cancellationToken);

    /// <inheritdoc/>
    public Task<SpaceWriteSequence?> RecordWriteAsync(
        SpaceUri space, Did repo, Tid repoRev, byte[] data, CancellationToken cancellationToken = default) =>
        _inner.RecordWriteAsync(space, repo, repoRev, data, cancellationToken);

    /// <inheritdoc/>
    public Task<SpaceWriteSequence?> RemoveWriterAsync(
        SpaceUri space, Did repo, CancellationToken cancellationToken = default) =>
        _inner.RemoveWriterAsync(space, repo, cancellationToken);

    /// <inheritdoc/>
    public Task ClearSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default) =>
        _inner.ClearSpaceAsync(space, cancellationToken);

    /// <inheritdoc/>
    public Task PutRegistrationAsync(
        SpaceUri space, SpaceNotifyEndpoint endpoint, DateTimeOffset expiresAt, string? credentialId = null, CancellationToken cancellationToken = default) =>
        _inner.PutRegistrationAsync(space, endpoint, expiresAt, credentialId, cancellationToken);

    /// <inheritdoc/>
    public Task MarkExpiryNotifiedAsync(
        SpaceUri space, SpaceNotifyRegistration registration, CancellationToken cancellationToken = default) =>
        _inner.MarkExpiryNotifiedAsync(space, registration, cancellationToken);

    /// <inheritdoc/>
    public Task RemoveRegistrationAsync(
        SpaceUri space, SpaceNotifyEndpoint endpoint, DateTimeOffset? expiresAt = null, CancellationToken cancellationToken = default) =>
        _inner.RemoveRegistrationAsync(space, endpoint, expiresAt, cancellationToken);

    /// <inheritdoc/>
    public Task<IReadOnlyList<SpaceNotifyRegistration>> ListRegistrationsAsync(
        SpaceUri space, CancellationToken cancellationToken = default) =>
        _inner.ListRegistrationsAsync(space, cancellationToken);
}
