using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;

namespace ATProtoNet.Server.Spaces;

/// <summary>What an authority is being asked to allow.</summary>
public enum SpaceAccessKind
{
    /// <summary>Reading the space: whether to mint a credential. Asked by <c>authorizeSpaceSync</c>, on behalf of an application that may have attested.</summary>
    Read,

    /// <summary>Writing to the space: whether to track the writer in the writer set and tell syncers of its writes. Asked by <c>notifyRepoUpdate</c>, on behalf of the writer's repo host — which is not an application and never attests.</summary>
    Write,
}

/// <summary>A request for access to a space, as it reaches the authority's policy.</summary>
/// <param name="Space">The space being asked for.</param>
/// <param name="Account">
/// The account the requesting application is acting for, or the writer. <see langword="null"/> for a read
/// whose request named none, which only a space anyone may read admits.
/// </param>
/// <param name="AttestedClientId">
/// The client ID of the requesting application, when it presented a verified client attestation.
/// <see langword="null"/> means the app did not attest, not that it is unknown — an app access
/// policy that gates on identity must refuse rather than trust anything else the request says
/// about itself. Always <see langword="null"/> for <see cref="SpaceAccessKind.Write"/>.
/// </param>
/// <param name="Access">Whether this is a credential request or a write notification.</param>
public sealed record SpaceAccessRequest(
    SpaceUri Space,
    Did? Account,
    string? AttestedClientId,
    SpaceAccessKind Access = SpaceAccessKind.Read);

/// <summary>Why an authority answered an access request the way it did.</summary>
public enum SpaceAccessOutcome
{
    /// <summary>Every perimeter passed; mint the credential, or track the writer.</summary>
    Granted,

    /// <summary>The space does not exist, or the caller may not learn that it does.</summary>
    SpaceNotFound,

    /// <summary>The space was deleted; a syncer holding a copy should drop it.</summary>
    SpaceDeleted,

    /// <summary>Refused on the basis of the requesting account. Answer a read with <see cref="SpaceNotFound"/> instead to not reveal that the space exists.</summary>
    AccountNotAuthorized,

    /// <summary>Refused on the basis of the requesting app.</summary>
    AppNotAuthorized,

    /// <summary>Refused without attributing the refusal to either perimeter.</summary>
    NotAuthorized,
}

/// <summary>The authority's answer to an access request.</summary>
/// <param name="Outcome">Whether to grant, and why not when not.</param>
/// <param name="Reason">An operator-facing description. Never returned to the caller.</param>
public sealed record SpaceAccessDecision(SpaceAccessOutcome Outcome, string? Reason = null)
{
    /// <summary>A decision to grant: mint the credential, or track the writer.</summary>
    public static SpaceAccessDecision Granted { get; } = new(SpaceAccessOutcome.Granted);

    /// <summary>Whether the request was granted.</summary>
    public bool IsGranted => Outcome == SpaceAccessOutcome.Granted;

    /// <summary>Refuses a request.</summary>
    /// <param name="outcome">Which perimeter refused.</param>
    /// <param name="reason">An operator-facing description.</param>
    public static SpaceAccessDecision Refuse(SpaceAccessOutcome outcome, string? reason = null) =>
        new(outcome, reason);

    /// <summary>The XRPC error name this decision is reported to the caller as.</summary>
    public string ErrorName => Outcome switch
    {
        SpaceAccessOutcome.SpaceNotFound => SpaceErrors.SpaceNotFound,
        SpaceAccessOutcome.SpaceDeleted => SpaceErrors.SpaceDeleted,
        SpaceAccessOutcome.AccountNotAuthorized => SpaceErrors.AccountNotAuthorized,
        SpaceAccessOutcome.AppNotAuthorized => SpaceErrors.AppNotAuthorized,
        _ => SpaceErrors.NotAuthorized,
    };
}

/// <summary>Decides whether a space authority mints a credential for a given user and app, and whether it tracks a given writer.</summary>
/// <remarks>
/// <para>The protocol deliberately leaves this to a space's <em>policy</em>, identified by its
/// own Lexicon. <see cref="BaselineSpaceAccessPolicy"/> implements the three every PDS must offer; a
/// service with a policy of its own implements this instead.</para>
/// <para>For a <see cref="SpaceAccessKind.Read"/>, two independent perimeters are evaluated: the
/// account must be authorized <b>and</b> its app must be. An implementation that gates on app
/// identity refuses with <see cref="SpaceAccessOutcome.AppNotAuthorized"/> when no attestation
/// was presented: whether a space requires one is not advertised anywhere else.</para>
/// <para>A <see cref="SpaceAccessKind.Write"/> is asked when a repo host reports a write. It
/// decides whether the writer enters the writer set and syncers are told; it
/// cannot stop anyone writing to their own repo. It carries no attestation, because the caller is
/// the writer's repo host rather than an application, so an app perimeter must not be applied to
/// it — every write would be refused. A refused write is answered with 403, and an authority may
/// refuse writers for any reason, spam and abuse included.</para>
/// <para>A refusal withdraws the syncer's registration for notifications, and stops a repo host
/// reporting the write again. An implementation that cannot decide — because a service it asks does not
/// answer — throws an <see cref="ATProtoNet.Http.XrpcException"/> with a 5xx status instead.</para>
/// </remarks>
public interface ISpaceAccessPolicy
{
    /// <summary>Evaluates a credential request or a write notification, as <see cref="SpaceAccessRequest.Access"/> says.</summary>
    Task<SpaceAccessDecision> EvaluateAsync(
        SpaceAccessRequest request, CancellationToken cancellationToken = default);
}
