using ATProtoNet.Http;
using ATProtoNet.Identity;

namespace ATProtoNet.Lexicon.Org.Atgrp;

/// <summary>A group host (Atmosphere Groups): where it answers, and the service DID calls to it are addressed to.</summary>
/// <param name="Endpoint">The host's URL: the PDS its groups' DID documents name.</param>
/// <param name="ServiceDid">The host's own DID, as its <c>describeServer</c> names it (by default <c>did:web:</c> of its domain).</param>
/// <remarks>
/// A person calls the host's <c>org.atgrp.*</c> methods through their own PDS, which proxies the call
/// with service auth for <see cref="Proxy"/>; with OAuth, their session needs the matching <c>rpc:</c>
/// scopes, which the <c>org.atgrp.authParticipate</c> permission set holds for joining and leaving.
/// Resolve the host of a group with <see cref="ResolveAsync"/>, and keep it: it changes only when the
/// group moves to another host.
/// </remarks>
public sealed record AtmosphereGroupHost(Uri Endpoint, Did ServiceDid)
{
    /// <summary>The fragment of the host's service entry in its DID document (<c>#atgrp</c>).</summary>
    public const string ServiceFragment = "#atgrp";

    /// <summary>The <c>atproto-proxy</c> value that sends a call through the caller's PDS to this host.</summary>
    public string Proxy => ServiceDid + ServiceFragment;

    /// <summary>Asks a group host for its service DID (<c>com.atproto.server.describeServer</c>).</summary>
    /// <param name="endpoint">The host's URL, trusted as given, as <see cref="AtProtoClientOptions.InstanceUrl"/> is.</param>
    /// <param name="httpClient">The client to ask with. One is created for the call when omitted.</param>
    /// <exception cref="XrpcException">The host did not answer as a server.</exception>
    public static async Task<AtmosphereGroupHost> DescribeAsync(
        Uri endpoint, HttpClient? httpClient = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        using var client = new AtProtoClient(
            new AtProtoClientOptions { InstanceUrl = endpoint.AbsoluteUri, AutoRefreshSession = false }, httpClient);
        var server = await client.Server.DescribeServerAsync(cancellationToken).ConfigureAwait(false);
        return new AtmosphereGroupHost(endpoint, server.Did);
    }

    /// <summary>Finds the host of a group: the PDS its DID document names, and that host's service DID.</summary>
    /// <param name="group">The group's DID.</param>
    /// <param name="didResolver">Resolves the group's DID document.</param>
    /// <param name="httpClient">
    /// The client to ask the host with. Default: one that asks only over https, refuses private and
    /// loopback addresses and follows no redirect, as the SDK's identity fetches do, since the host's URL
    /// comes from a DID document anyone can write. Pass your own to reach a host on a private network or
    /// plain http.
    /// </param>
    /// <exception cref="DidResolutionException">The DID does not resolve.</exception>
    /// <exception cref="InvalidOperationException">The DID document names no PDS, or, with the default client, one that is not https.</exception>
    /// <exception cref="HttpRequestException">The host could not be reached; with the default client, also a host at a private address.</exception>
    /// <exception cref="XrpcException">The host did not answer as a server.</exception>
    public static async Task<AtmosphereGroupHost> ResolveAsync(
        Did group, IDidResolver didResolver, HttpClient? httpClient = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(didResolver);

        var document = await didResolver.ResolveAsync(group, cancellationToken).ConfigureAwait(false);
        var endpoint = document.GetPdsEndpoint()
            ?? throw new InvalidOperationException($"The DID document of {group} names no PDS, so no group host.");
        if (httpClient is not null)
            return await DescribeAsync(endpoint, httpClient, cancellationToken).ConfigureAwait(false);

        if (endpoint.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException(
                $"The DID document of {group} names a host that is not https ({endpoint}); pass an HttpClient to reach it.");
        using var hardened = IdentityNetworkPolicy.CreateClient(allowPrivateNetworks: false);
        return await DescribeAsync(endpoint, hardened, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Client for the methods of a group host (Atmosphere Groups, <c>org.atgrp.*</c>) that a person or a group calls.</summary>
/// <remarks>
/// <para>Each method takes the <see cref="AtmosphereGroupHost"/> to ask. On a person's client the call
/// goes through their PDS, proxied with service auth for the host
/// (<see cref="AtmosphereGroupHost.Proxy"/>), so an OAuth session needs <c>rpc:</c> scopes for the methods
/// it calls: <c>include:org.atgrp.authParticipate</c> covers <see cref="RequestJoinAsync(AtmosphereGroupHost, RequestJoinGroupRequest, CancellationToken)"/>,
/// <see cref="CancelJoinRequestAsync"/> and <see cref="LeaveGroupAsync"/>,
/// <c>include:org.atgrp.authManageMembers</c> covers <see cref="ListJoinRequestsAsync"/> and
/// <see cref="DenyJoinRequestAsync"/>, and no permission set covers <see cref="GetGroupAsync"/>,
/// <see cref="ListMembersAsync"/> or <see cref="AddFounderAsync"/>, which need <c>rpc:</c> scopes of
/// their own.</para>
/// <para>A client whose session is on the host itself, such as a group's (from
/// <see cref="Auth.OAuth.OAuthClient.ProvisionGroupAsync"/>), calls it directly. The reference host
/// (0.15.0) takes such a session for <see cref="ListJoinRequestsAsync"/> and
/// <see cref="DenyJoinRequestAsync"/>, and only service auth for <see cref="GetGroupAsync"/> and
/// <see cref="ListMembersAsync"/>, so read those through a member's session.</para>
/// <para>Roles, memberships and space policies are records the group writes as itself, through
/// <see cref="Com.AtProto.Space.SpaceClient"/> with a group session: see <see cref="GroupRoleRecord"/>,
/// <see cref="GroupMembershipRecord"/> and <see cref="GroupSpacePolicy"/>.</para>
/// </remarks>
public sealed class AtmosphereGroupsClient
{
    private readonly XrpcClient _xrpc;

    internal AtmosphereGroupsClient(XrpcClient xrpc) => _xrpc = xrpc;

    // ── Joining and leaving ──────────────────────────────────

    /// <summary>Asks to join a group, or redeems an invite (<c>org.atgrp.requestJoin</c>).</summary>
    /// <returns>
    /// <see cref="GroupJoinStatus.Admitted"/> with the membership, when the group's join policy is open
    /// or an invite let the caller in; otherwise <see cref="GroupJoinStatus.Pending"/> with the waiting
    /// request, until a member who may admit writes the caller's <see cref="GroupMembershipRecord"/>.
    /// A caller who already asked gets their waiting request back, and a member their membership.
    /// </returns>
    /// <exception cref="XrpcException">
    /// <see cref="AtmosphereGroupErrors.GroupNotFound"/>, <see cref="AtmosphereGroupErrors.JoinClosed"/> or
    /// <see cref="AtmosphereGroupErrors.InvalidInvite"/>.
    /// </exception>
    public Task<RequestJoinGroupResponse> RequestJoinAsync(
        AtmosphereGroupHost host, RequestJoinGroupRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(request);

        return _xrpc.ProcedureAsync<RequestJoinGroupResponse>(
            "org.atgrp.requestJoin", request, options: Through(host), cancellationToken: cancellationToken);
    }

    /// <summary>Asks to join a group (<c>org.atgrp.requestJoin</c>).</summary>
    /// <param name="message">Shown to the group with the request, at most 2,000 graphemes.</param>
    public Task<RequestJoinGroupResponse> RequestJoinAsync(
        AtmosphereGroupHost host, Did group, string? message = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        return RequestJoinAsync(host, new RequestJoinGroupRequest { Group = group, Message = message }, cancellationToken);
    }

    /// <summary>Withdraws the caller's waiting join request (<c>org.atgrp.cancelJoinRequest</c>).</summary>
    /// <exception cref="XrpcException"><see cref="AtmosphereGroupErrors.JoinRequestNotFound"/> when none waits.</exception>
    public Task CancelJoinRequestAsync(AtmosphereGroupHost host, Did group, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(group);

        return _xrpc.ProcedureAsync(
            "org.atgrp.cancelJoinRequest", new GroupRequest(group), options: Through(host), cancellationToken: cancellationToken);
    }

    /// <summary>Leaves a group (<c>org.atgrp.leaveGroup</c>).</summary>
    /// <remarks>
    /// The host revokes the space credentials it issued the caller, ends the grants they approved for
    /// the group (so an app session they signed in stops working), and takes their repo off the writers
    /// of every space of the group. What they wrote stays in their own repo; delete their
    /// <see cref="GroupConfirmationRecord"/> too.
    /// </remarks>
    /// <exception cref="XrpcException">
    /// <see cref="AtmosphereGroupErrors.NotAMember"/>, or <see cref="AtmosphereGroupErrors.LastConfigurer"/> for the
    /// group's only admin.
    /// </exception>
    public Task LeaveGroupAsync(AtmosphereGroupHost host, Did group, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(group);

        return _xrpc.ProcedureAsync(
            "org.atgrp.leaveGroup", new GroupRequest(group), options: Through(host), cancellationToken: cancellationToken);
    }

    /// <summary>Lists one page of a group's waiting join requests (<c>org.atgrp.listJoinRequests</c>), for a member who may admit, or the group itself.</summary>
    /// <param name="limit">Requests per page (1–100, default 50).</param>
    /// <param name="cursor">Pagination cursor.</param>
    /// <remarks>Admit someone by writing their <see cref="GroupMembershipRecord"/>; refuse with <see cref="DenyJoinRequestAsync"/>.</remarks>
    public Task<ListGroupJoinRequestsResponse> ListJoinRequestsAsync(
        AtmosphereGroupHost host, Did group, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(group);

        return _xrpc.QueryAsync<ListGroupJoinRequestsResponse>(
            "org.atgrp.listJoinRequests",
            new XrpcParams().Add("group", group).Add("limit", limit).Add("cursor", cursor),
            options: Through(host),
            cancellationToken: cancellationToken);
    }

    /// <summary>Refuses a waiting join request (<c>org.atgrp.denyJoinRequest</c>). The person may ask again.</summary>
    /// <exception cref="XrpcException"><see cref="AtmosphereGroupErrors.JoinRequestNotFound"/> when none waits.</exception>
    public Task DenyJoinRequestAsync(
        AtmosphereGroupHost host, Did group, Did member, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(member);

        return _xrpc.ProcedureAsync(
            "org.atgrp.denyJoinRequest", new DenyJoinRequestRequest(group, member), options: Through(host),
            cancellationToken: cancellationToken);
    }

    // ── Reading a group ──────────────────────────────────────

    /// <summary>Gets a group as the caller may see it (<c>org.atgrp.internal.getGroup</c>).</summary>
    /// <remarks>
    /// Its profile for a caller who may read its meta space; its member count, roles and spaces for one
    /// who may read its members space; and its join requests for one who may admit. A space left out of
    /// the index (<see cref="GroupSpacePolicy.Unlisted"/>) is listed only to those who may read it.
    /// </remarks>
    /// <exception cref="XrpcException"><see cref="AtmosphereGroupErrors.GroupNotFound"/>.</exception>
    public Task<GetGroupResponse> GetGroupAsync(AtmosphereGroupHost host, Did group, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(group);

        return _xrpc.QueryAsync<GetGroupResponse>(
            "org.atgrp.internal.getGroup", new XrpcParams().Add("group", group), options: Through(host),
            cancellationToken: cancellationToken);
    }

    /// <summary>Lists one page of a group's members and their roles, in DID order (<c>org.atgrp.internal.listMembers</c>), for a caller who may read its members space.</summary>
    /// <param name="query">Only members whose handle or DID holds this, in any case.</param>
    /// <param name="limit">Members per page (1–100, default 50).</param>
    /// <param name="cursor">Pagination cursor.</param>
    public Task<ListGroupMembersResponse> ListMembersAsync(
        AtmosphereGroupHost host, Did group, string? query = null, int? limit = null, string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(group);

        return _xrpc.QueryAsync<ListGroupMembersResponse>(
            "org.atgrp.internal.listMembers",
            new XrpcParams().Add("group", group).Add("q", query).Add("limit", limit).Add("cursor", cursor),
            options: Through(host),
            cancellationToken: cancellationToken);
    }

    /// <summary>Enumerates a group's whole member list, fetching pages as needed.</summary>
    /// <param name="pageSize">Members per request (1–100); <see langword="null"/> for the host's default.</param>
    public IAsyncEnumerable<GroupMemberView> EnumerateMembersAsync(
        AtmosphereGroupHost host, Did group, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(group);

        return Pagination.EnumerateAsync<ListGroupMembersResponse, GroupMemberView>(
            (cursor, ct) => ListMembersAsync(host, group, limit: pageSize, cursor: cursor, cancellationToken: ct),
            cancellationToken);
    }

    // ── Operating a host ─────────────────────────────────────

    /// <summary>Makes someone a founder on the host, one it starts groups for (<c>org.atgrp.internal.addFounder</c>).</summary>
    /// <remarks>Only the host's operators (its <c>HOST_ADMINS</c>) may. An app that starts groups for its users with <see cref="Auth.OAuth.OAuthClient.ProvisionGroupAsync"/> on a host that asks an invite can have an operator account vouch for them this way first.</remarks>
    public Task AddFounderAsync(AtmosphereGroupHost host, Did did, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(did);

        return _xrpc.ProcedureAsync(
            "org.atgrp.internal.addFounder", new AddFounderRequest(did), options: Through(host),
            cancellationToken: cancellationToken);
    }

    // A call to the host: direct for a session the host itself holds, proxied through the caller's PDS
    // otherwise.
    private XrpcCallOptions Through(AtmosphereGroupHost host) =>
        SameOrigin(_xrpc.ServiceUrl, host.Endpoint) ? Direct : new XrpcCallOptions { Proxy = host.Proxy };

    // Addressed to the service itself, so a client-wide atproto-proxy default does not send it elsewhere.
    private static readonly XrpcCallOptions Direct = new() { IsDirect = true };

    private static bool SameOrigin(Uri a, Uri b) =>
        Uri.Compare(a, b, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
}
