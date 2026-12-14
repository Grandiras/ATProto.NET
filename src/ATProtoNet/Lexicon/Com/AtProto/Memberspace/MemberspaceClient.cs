using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;

namespace ATProtoNet.Lexicon.Com.AtProto.Memberspace;

/// <summary>Client for <c>com.atproto.memberspace.*</c> — the member list of a space under a <see cref="MemberspacePolicy"/>.</summary>
/// <remarks>
/// Every method is served by the PDS of the space's authority, to that account only: the procedures need a
/// <c>space:</c> scope with <c>manage=update</c>, and the listing one with read access. On a space under
/// another policy they answer <see cref="SpaceErrors.PolicyMismatch"/>.
/// </remarks>
public sealed class MemberspaceClient
{
    /// <summary>The most members <see cref="PutMembersAsync"/> and <see cref="RemoveMembersAsync"/> take in one call.</summary>
    public const int MaxMembersPerCall = 100;

    private readonly XrpcClient _xrpc;

    internal MemberspaceClient(XrpcClient xrpc) => _xrpc = xrpc;

    /// <summary>Adds members, or replaces their access.</summary>
    /// <param name="members">At most <see cref="MaxMembersPerCall"/> members. Each one's read and write access are replaced together.</param>
    /// <remarks>Taking a member's write access away also removes their repo from the writer set.</remarks>
    public Task PutMembersAsync(
        SpaceUri space, IEnumerable<SpaceMember> members, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(members);

        return _xrpc.ProcedureAsync(
            "com.atproto.memberspace.putMembers",
            new PutSpaceMembersRequest { Space = space, Members = [.. members] },
            cancellationToken: cancellationToken);
    }

    /// <summary>Removes members, and their repos from the writer set.</summary>
    /// <param name="dids">At most <see cref="MaxMembersPerCall"/> DIDs. One that is not a member is ignored.</param>
    /// <remarks>
    /// A credential already issued for a removed member stays valid until it expires, and the records they
    /// wrote remain in their own repo.
    /// </remarks>
    public Task RemoveMembersAsync(
        SpaceUri space, IEnumerable<Did> dids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(dids);

        return _xrpc.ProcedureAsync(
            "com.atproto.memberspace.removeMembers",
            new RemoveSpaceMembersRequest { Space = space, Dids = [.. dids] },
            cancellationToken: cancellationToken);
    }

    /// <summary>Lists one page of a space's members and their access.</summary>
    /// <param name="limit">Maximum number of results per page (1–1000, default 100).</param>
    /// <param name="cursor">Pagination cursor.</param>
    public Task<ListSpaceMembersResponse> ListMembersAsync(
        SpaceUri space, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        return _xrpc.QueryAsync<ListSpaceMembersResponse>(
            "com.atproto.memberspace.listMembers",
            new XrpcParams()
                .Add("space", space)
                .Add("limit", limit)
                .Add("cursor", cursor),
            cancellationToken: cancellationToken);
    }

    /// <summary>Enumerates a space's whole member list, fetching pages as needed.</summary>
    /// <param name="pageSize">Members per request (1–1000); <see langword="null"/> for the server default.</param>
    public IAsyncEnumerable<SpaceMember> EnumerateMembersAsync(
        SpaceUri space, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        return Pagination.EnumerateAsync<ListSpaceMembersResponse, SpaceMember>(
            (cursor, ct) => ListMembersAsync(space, pageSize, cursor, ct), cancellationToken);
    }
}
