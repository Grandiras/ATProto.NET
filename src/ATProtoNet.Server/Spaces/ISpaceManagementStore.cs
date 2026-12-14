using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Memberspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;

namespace ATProtoNet.Server.Spaces;

/// <summary>A space this service hosts, as it was configured.</summary>
/// <param name="Space">The space. Its authority is the one account that may administer it.</param>
/// <param name="Policy">Who may read the space, and whose writes are part of it.</param>
/// <param name="Deleted">
/// Whether the space has been deleted. Deletion is a flag rather than a removal, because a
/// deleted space must keep answering <see cref="SpaceErrors.SpaceDeleted"/> to a request for a
/// credential — that is how a syncer that missed the deletion notice learns to drop its copy, and a
/// space that simply vanished would answer <see cref="SpaceErrors.SpaceNotFound"/>, which says
/// nothing and leaves the copy in place.
/// </param>
public sealed record SpaceConfiguration(SpaceUri Space, SpacePolicy Policy, bool Deleted = false);

/// <summary>The state behind the space management methods: the spaces an authority hosts, and the member list of each memberspace.</summary>
/// <remarks>
/// The member list is host-internal state, consulted when a credential is asked for and when a write is
/// reported. It is never enumerated to the network — <c>listWriters</c> returns the writers the policy
/// admitted, and the protocol has no way to enumerate readers at all.
/// </remarks>
public interface ISpaceManagementStore
{
    /// <summary>Reads a space's configuration.</summary>
    /// <returns>The space, or <see langword="null"/> when it has never existed.</returns>
    Task<SpaceConfiguration?> GetSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default);

    /// <summary>Creates a space, or creates a deleted one again with no members.</summary>
    /// <param name="space">The space to create.</param>
    /// <param name="policy">Its policy.</param>
    /// <returns><see langword="false"/> when the space already exists.</returns>
    Task<bool> CreateSpaceAsync(SpaceUri space, SpacePolicy policy, CancellationToken cancellationToken = default);

    /// <summary>Replaces a space's policy. When the new one is of another kind, the member list is discarded with the old one.</summary>
    /// <param name="space">The space. One that does not exist, or is deleted, is left alone.</param>
    /// <param name="policy">The new policy.</param>
    Task UpdateSpaceAsync(SpaceUri space, SpacePolicy policy, CancellationToken cancellationToken = default);

    /// <summary>Marks a space deleted and discards its member list. Idempotent.</summary>
    Task DeleteSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default);

    /// <summary>Adds members, or replaces existing members' access. Both flags are replaced.</summary>
    /// <param name="space">The space. One that does not exist, or is deleted, is left alone.</param>
    /// <param name="members">The members. Of a DID listed twice, the last entry counts.</param>
    Task PutMembersAsync(
        SpaceUri space, IReadOnlyCollection<SpaceMember> members, CancellationToken cancellationToken = default);

    /// <summary>Removes members.</summary>
    /// <param name="dids">The DIDs to remove. One that is not a member is ignored.</param>
    /// <returns>The ones that were members.</returns>
    Task<IReadOnlyList<Did>> RemoveMembersAsync(
        SpaceUri space, IReadOnlyCollection<Did> dids, CancellationToken cancellationToken = default);

    /// <summary>Reads one account's entry on a space's member list.</summary>
    /// <param name="did">The account's DID.</param>
    /// <returns>The member and their access, or <see langword="null"/> when they are not on the list.</returns>
    Task<SpaceMember?> GetMemberAsync(SpaceUri space, Did did, CancellationToken cancellationToken = default);

    /// <summary>Lists a space's members and their access, for the authority's own administration.</summary>
    /// <param name="limit">Maximum number of results.</param>
    /// <param name="cursor">Pagination cursor.</param>
    Task<ListSpaceMembersResponse> ListMembersAsync(
        SpaceUri space, int limit, string? cursor, CancellationToken cancellationToken = default);
}
