using System.Net;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Memberspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Serialization;
using ATProtoNet.Server.Xrpc;
using ATProtoNet.Spaces;
using Microsoft.AspNetCore.Http;

namespace ATProtoNet.Server.Spaces;

// What the space management endpoints share. They are called by a space's authority over its own session
// rather than with a space credential, and the authority is named by the space's URI, so whether the caller
// is it needs no lookup and refusing anyone else discloses nothing.
internal sealed class SpaceAdministration(ISpaceCallerResolver callerResolver, ISpaceManagementStore store, SpaceServerOptions options)
{
    public ISpaceManagementStore Store { get; } = store;

    // Requires the caller to be the account this service is the authority for. A space under any other would
    // be one this service issues no credential for.
    public Did RequireHostedAuthority(HttpContext context)
    {
        var caller = callerResolver.RequireCallerDid(context);
        return caller == options.ServiceDid
            ? caller
            : throw new XrpcException(SpaceErrors.NotAuthorized, $"This service hosts no spaces for '{caller}'.", HttpStatusCode.Forbidden);
    }

    // Requires the space parameter to name a space of the caller's.
    public SpaceUri RequireAuthority(SpaceUri? value, HttpContext context)
    {
        var space = SpaceRequestValidation.RequireSpace(value);
        return callerResolver.RequireCallerDid(context) == space.Authority
            ? space
            : throw new XrpcException(SpaceErrors.NotAuthorized, $"Only the authority of {space} may do this.", HttpStatusCode.Forbidden);
    }

    // Loads a space of the caller's that exists and is not deleted.
    public async Task<SpaceConfiguration> RequireSpaceAsync(SpaceUri? value, HttpContext context, CancellationToken cancellationToken)
    {
        var space = RequireAuthority(value, context);
        return await Store.GetSpaceAsync(space, cancellationToken).ConfigureAwait(false) is { Deleted: false } configuration
            ? configuration
            : throw SpaceRequestValidation.SpaceStateError(space, SpaceAccessOutcome.SpaceNotFound);
    }

    // Loads a space of the caller's that has a member list.
    public async Task<SpaceUri> RequireMemberspaceAsync(SpaceUri? value, HttpContext context, CancellationToken cancellationToken)
    {
        var configuration = await RequireSpaceAsync(value, context, cancellationToken).ConfigureAwait(false);
        return configuration.Policy is MemberspacePolicy
            ? configuration.Space
            : throw new XrpcException(SpaceErrors.PolicyMismatch, $"{configuration.Space} is not under the memberspace policy.");
    }

    // Refuses a policy this host does not implement, rather than storing one it could not enforce.
    //
    // Publishing a policy or member list means writing records into the authority's own repo, which this
    // service has no way to do, and dropping the flag would leave readers waiting for records that never come.
    public static SpacePolicy RequireSupported(SpacePolicy? policy) => SpaceRequestValidation.Require(policy, "policy") switch
    {
        MemberspacePolicy { PublishPolicy: true } or MemberspacePolicy { PublishMembers: true } or ManagedspacePolicy { PublishPolicy: true } =>
            throw Unsupported("This host does not publish a space's policy or member list."),
        ManagedspacePolicy managed when !IsServiceReference(managed.ManagingApp) =>
            throw new XrpcException(XrpcErrors.InvalidRequest, "The \"managingApp\" field must be a DID with a service fragment."),
        PersonalspacePolicy or MemberspacePolicy or ManagedspacePolicy => policy!,
        IUnknownUnionVariant unknown => throw Unsupported($"This host does not implement the '{unknown.Type}' policy."),
        _ => throw Unsupported("This host does not implement the policy."),
    };

    private static bool IsServiceReference(string? value) =>
        value?.IndexOf('#') is > 0 and var hash && hash < value.Length - 1 && Did.TryParse(value[..hash], out _);

    private static XrpcException Unsupported(string message) => new(SpaceErrors.UnsupportedPolicy, message);

    // Requires a list within the Lexicon's bound, with no null in it.
    public static IReadOnlyList<T> RequireBatch<T>(IReadOnlyList<T>? values, string name)
        where T : class
    {
        if (SpaceRequestValidation.Require(values, name).Count > MemberspaceClient.MaxMembersPerCall || values!.Contains(null))
            throw new XrpcException(
                XrpcErrors.InvalidRequest, $"The \"{name}\" field must hold at most {MemberspaceClient.MaxMembersPerCall} entries, none of them null.");
        return values!;
    }
}

// Removes accounts from a space's writer set and tells its syncers.
internal sealed class SpaceWriterRemover(ISpaceAuthorityStore store, SpaceSyncerNotifier notifier)
{
    public async Task RemoveAsync(SpaceUri space, IEnumerable<Did> repos, CancellationToken cancellationToken)
    {
        foreach (var repo in repos)
            if (await store.RemoveWriterAsync(space, repo, cancellationToken).ConfigureAwait(false) is { } sequence)
                _ = notifier.NotifyUpdateAsync(
                    space, new SpaceRepoRemoved { Repo = repo, SpaceRev = sequence.SpaceRev, PrevSpaceRev = sequence.PrevSpaceRev });
    }
}

// Serves com.atproto.space.createSpace. The caller becomes the space's authority.
internal sealed class CreateSpaceEndpoint(SpaceAdministration administration)
    : IXrpcProcedure<CreateSpaceRequest, SpaceReference>
{
    public static Nsid Nsid { get; } = Nsid.Parse(SpaceNsids.CreateSpace);

    public async Task<SpaceReference> HandleAsync(
        CreateSpaceRequest input, HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        // A TID when the caller names no key, so repeated creates do not collide.
        var space = SpaceUri.Create(
            administration.RequireHostedAuthority(context),
            SpaceRequestValidation.Require(input.SpaceType, "spaceType"),
            input.Skey ?? RecordKey.NewTid());

        return await administration.Store.CreateSpaceAsync(
                space, SpaceAdministration.RequireSupported(input.Policy), cancellationToken).ConfigureAwait(false)
            ? new SpaceReference(space)
            : throw new XrpcException(SpaceErrors.SpaceAlreadyExists, $"{space} already exists.", HttpStatusCode.Conflict);
    }
}

// Serves com.atproto.space.getSpace.
internal sealed class GetSpaceEndpoint(SpaceAdministration administration) : IXrpcQuery<GetSpaceParameters, GetSpaceResponse>
{
    public static Nsid Nsid { get; } = Nsid.Parse(SpaceNsids.GetSpace);

    public async Task<GetSpaceResponse> HandleAsync(
        GetSpaceParameters parameters, HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var space = await administration.RequireSpaceAsync(parameters.Space, context, cancellationToken).ConfigureAwait(false);
        return new GetSpaceResponse { Space = space.Space, Policy = space.Policy };
    }
}

// Serves com.atproto.space.updateSpace.
internal sealed class UpdateSpaceEndpoint(SpaceAdministration administration) : IXrpcProcedureVoid<UpdateSpaceRequest>
{
    public static Nsid Nsid { get; } = Nsid.Parse(SpaceNsids.UpdateSpace);

    public async Task HandleAsync(
        UpdateSpaceRequest input, HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var space = await administration.RequireSpaceAsync(input.Space, context, cancellationToken).ConfigureAwait(false);
        await administration.Store.UpdateSpaceAsync(
            space.Space, SpaceAdministration.RequireSupported(input.Policy), cancellationToken).ConfigureAwait(false);
    }
}

// Serves com.atproto.space.deleteSpace.
//
// The members' repos are not touched and their hosts not told: a member's records are the member's own data,
// which simply becomes unreadable to everyone else. Registered syncers are told to drop their copies; one that
// is never reached learns when it next asks for a credential.
internal sealed class DeleteSpaceEndpoint(
    SpaceAdministration administration, ISpaceAuthorityStore authorityStore, SpaceSyncerNotifier notifier)
    : IXrpcProcedureVoid<SpaceReference>
{
    public static Nsid Nsid { get; } = Nsid.Parse(SpaceNsids.DeleteSpace);

    public async Task HandleAsync(
        SpaceReference input, HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var space = administration.RequireAuthority(input.Space, context);
        if (await administration.Store.GetSpaceAsync(space, cancellationToken).ConfigureAwait(false) is null)
            throw SpaceRequestValidation.SpaceStateError(space, SpaceAccessOutcome.SpaceNotFound);

        // Deleted first, so nothing can register or write in between; the syncers are read before they are
        // dropped. All of it is done again for a deleted space, in case an earlier call failed half-way.
        await administration.Store.DeleteSpaceAsync(space, cancellationToken).ConfigureAwait(false);
        var registrations = await authorityStore.ListRegistrationsAsync(space, cancellationToken).ConfigureAwait(false);
        await authorityStore.ClearSpaceAsync(space, cancellationToken).ConfigureAwait(false);
        _ = notifier.NotifyDeletedAsync(space, registrations);
    }
}

// Serves com.atproto.space.removeWriter, under any policy.
internal sealed class RemoveSpaceWriterEndpoint(SpaceAdministration administration, SpaceWriterRemover writers)
    : IXrpcProcedureVoid<SpaceRepoRequest>
{
    public static Nsid Nsid { get; } = Nsid.Parse(SpaceNsids.RemoveWriter);

    public async Task HandleAsync(
        SpaceRepoRequest input, HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var repo = SpaceRequestValidation.Require(input.Repo, "repo");
        var space = await administration.RequireSpaceAsync(input.Space, context, cancellationToken).ConfigureAwait(false);
        await writers.RemoveAsync(space.Space, [repo], cancellationToken).ConfigureAwait(false);
    }
}

// Serves com.atproto.memberspace.putMembers. A member left without write access leaves the writer set too.
internal sealed class PutSpaceMembersEndpoint(SpaceAdministration administration, SpaceWriterRemover writers)
    : IXrpcProcedureVoid<PutSpaceMembersRequest>
{
    public static Nsid Nsid { get; } = Nsid.Parse(SpaceNsids.PutMembers);

    public async Task HandleAsync(
        PutSpaceMembersRequest input, HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        // Of a DID listed twice, the last entry counts.
        var members = SpaceAdministration.RequireBatch(input.Members, "members")
            .GroupBy(member => SpaceRequestValidation.Require(member.Did, "did"))
            .Select(group => group.Last())
            .ToList();
        var space = await administration.RequireMemberspaceAsync(input.Space, context, cancellationToken).ConfigureAwait(false);

        await administration.Store.PutMembersAsync(space, members, cancellationToken).ConfigureAwait(false);
        await writers.RemoveAsync(
            space, members.Where(member => !member.Write && member.Did != space.Authority).Select(member => member.Did), cancellationToken).ConfigureAwait(false);
    }
}

// Serves com.atproto.memberspace.removeMembers. A credential already issued to a removed member stays valid
// until it expires; SpaceCredentialRevoker cuts one off sooner.
internal sealed class RemoveSpaceMembersEndpoint(SpaceAdministration administration, SpaceWriterRemover writers)
    : IXrpcProcedureVoid<RemoveSpaceMembersRequest>
{
    public static Nsid Nsid { get; } = Nsid.Parse(SpaceNsids.RemoveMembers);

    public async Task HandleAsync(
        RemoveSpaceMembersRequest input, HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var dids = SpaceAdministration.RequireBatch(input.Dids, "dids");
        var space = await administration.RequireMemberspaceAsync(input.Space, context, cancellationToken).ConfigureAwait(false);

        // An account that was not a member keeps its place in the writer set, where publicWrite may have put it.
        var removed = await administration.Store.RemoveMembersAsync(space, dids, cancellationToken).ConfigureAwait(false);
        await writers.RemoveAsync(space, removed.Where(did => did != space.Authority), cancellationToken).ConfigureAwait(false);
    }
}

// Serves com.atproto.memberspace.listMembers.
internal sealed class ListSpaceMembersEndpoint(SpaceAdministration administration)
    : IXrpcQuery<SpaceListingParameters, ListSpaceMembersResponse>
{
    public static Nsid Nsid { get; } = Nsid.Parse(SpaceNsids.ListMembers);

    public async Task<ListSpaceMembersResponse> HandleAsync(
        SpaceListingParameters parameters, HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var space = await administration.RequireMemberspaceAsync(parameters.Space, context, cancellationToken).ConfigureAwait(false);
        return await administration.Store.ListMembersAsync(
            space, SpaceRequestValidation.Limit(parameters.Limit, defaultLimit: 100), parameters.Cursor, cancellationToken).ConfigureAwait(false);
    }
}
