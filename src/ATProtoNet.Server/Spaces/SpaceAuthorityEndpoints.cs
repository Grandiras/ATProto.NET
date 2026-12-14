using System.Net;
using ATProtoNet.Crypto;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Authentication;
using ATProtoNet.Server.Xrpc;
using ATProtoNet.Spaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ATProtoNet.Server.Spaces;

// Serves com.atproto.space.authorizeSpaceSync: the one point at which a space authority decides who may read
// a space, and where a syncer registers for notifications.
//
// The request carries whatever proves who is asking in its body, and the P-256 key to bind the credential to.
// Everything downstream of it — every repo host in the space — trusts this decision and does not revisit it,
// which is why all of the policy lives here.
//
// A deleted space is answered as SpaceDeleted before anything else is looked at: that is the durable signal a
// syncer that missed the deletion notice relies on, and it may have no account left to ask with.
[AuthenticatesItself]
internal sealed class AuthorizeSpaceSyncEndpoint(
    SpaceRequestAuthenticator authenticator,
    ISpaceAuthorityStore store,
    ISpaceAccessPolicy policy,
    SpaceCredentialIssuer issuer,
    SpaceSyncerNotifier notifier,
    SpaceServerOptions options,
    IdentityResolverOptions identityOptions,
    ILogger<AuthorizeSpaceSyncEndpoint> logger)
    : IXrpcProcedure<AuthorizeSpaceSyncRequest, AuthorizeSpaceSyncResponse>
{
    public static Nsid Nsid { get; } = Nsid.Parse(SpaceNsids.AuthorizeSpaceSync);

    public async Task<AuthorizeSpaceSyncResponse> HandleAsync(
        AuthorizeSpaceSyncRequest input, HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var space = SpaceRequestValidation.RequireSpace(input.Space);
        if (!AtProtoCrypto.IsP256DidKey(SpaceRequestValidation.RequireString(input.CredentialKey, "credentialKey")))
            throw new XrpcException(XrpcErrors.InvalidRequest, "The \"credentialKey\" field must be a P-256 did:key.");
        var notify = input.Notify is { } endpoint
            ? SpaceRequestValidation.RequireNotifyEndpoint(endpoint, allowInsecure: identityOptions.AllowPrivateNetworks)
            : null;

        // Another authority's space is one this service knows nothing about.
        if (space.Authority != options.ServiceDid)
            throw SpaceRequestValidation.SpaceStateError(space, SpaceAccessOutcome.SpaceNotFound);

        // Which spaces exist is the store's to say, whatever the policy would grant.
        var state = await store.GetSpaceStateAsync(space, cancellationToken).ConfigureAwait(false);
        if (state != SpaceAccessOutcome.Granted)
            throw SpaceRequestValidation.SpaceStateError(space, state);

        var auth = await authenticator.AuthenticateSyncRequestAsync(
            space, input.DelegationToken, input.ClientAttestation, cancellationToken).ConfigureAwait(false);

        // A policy that cannot decide throws, which leaves the syncer's registration in place.
        var decision = await policy.EvaluateAsync(
            new SpaceAccessRequest(space, auth.Account, auth.AttestedClientId, SpaceAccessKind.Read), cancellationToken).ConfigureAwait(false);

        if (!decision.IsGranted)
        {
            logger.LogInformation(
                "Refused a credential for {Space} to {Account} (app {App}): {Outcome} {Reason}",
                space, auth.Account?.Value ?? "(none)", auth.AttestedClientId ?? "(unattested)", decision.Outcome, decision.Reason);

            // A syncer that has lost access stops being notified.
            if (notify is not null)
                await store.RemoveRegistrationAsync(space, notify, cancellationToken: cancellationToken).ConfigureAwait(false);

            // The reason is for the operator's logs. The caller gets the error name and nothing
            // that would let it probe the space's membership.
            throw decision.Outcome is SpaceAccessOutcome.SpaceNotFound or SpaceAccessOutcome.SpaceDeleted
                ? SpaceRequestValidation.SpaceStateError(space, decision.Outcome)
                : new XrpcException(decision.ErrorName, "The authority refused a credential for this space.", HttpStatusCode.Forbidden);
        }

        // Only the first time: a renewal names an endpoint that has already confirmed it wants to be called.
        if (notify is not null &&
            !(await store.ListRegistrationsAsync(space, cancellationToken).ConfigureAwait(false)).Any(r => r.Endpoint == notify) &&
            !await notifier.ConfirmAsync(space, notify, cancellationToken).ConfigureAwait(false))
            throw new XrpcException(SpaceErrors.RegistrationNotConfirmed, "The notification endpoint did not confirm the registration.");

        var credential = await issuer.IssueAsync(space, input.CredentialKey, cancellationToken).ConfigureAwait(false);
        if (notify is not null)
        {
            var token = SpaceTokens.Parse(SpaceTokenType.Credential, credential);
            await store.PutRegistrationAsync(space, notify, token.ExpiresAt, token.TokenId, cancellationToken).ConfigureAwait(false);
        }

        // Checked again after registering: a deletion before this leaves the registration to be dropped here,
        // and one after it finds the registration and tells the syncer.
        state = await store.GetSpaceStateAsync(space, cancellationToken).ConfigureAwait(false);
        if (state != SpaceAccessOutcome.Granted)
        {
            if (notify is not null)
                await store.RemoveRegistrationAsync(space, notify, cancellationToken: cancellationToken).ConfigureAwait(false);
            throw SpaceRequestValidation.SpaceStateError(space, state);
        }

        logger.LogDebug(
            "Issued a credential for {Space} to {Account} (app {App})",
            space, auth.Account?.Value ?? "(none)", auth.AttestedClientId ?? "(unattested)");

        // Read after registering, so that any update past this revision is one the syncer is told of.
        return new AuthorizeSpaceSyncResponse
        {
            Credential = credential,
            SpaceRev = await store.GetSpaceRevAsync(space, cancellationToken).ConfigureAwait(false),
        };
    }
}

// Serves com.atproto.space.listWriters: a space's writer set.
//
// The writer set is the sync boundary, not an access-control list. It enumerates the accounts that have
// written at least one record and that the space's policy admitted — never the broader set allowed
// to write, and never readers; the protocol does not enumerate readers at all. It is also only what this
// authority claims, kept current by the updates it has accepted; a listed account's repo
// host is the source of truth, which is what the per-entry repoRev and the spaceRev ordering are for.
[AuthenticatesItself]
internal sealed class ListSpaceWritersEndpoint(SpaceRequestAuthenticator authenticator, ISpaceAuthorityStore store)
    : IXrpcQuery<SpaceListingParameters, ListSpaceWritersResponse>
{
    public static Nsid Nsid { get; } = Nsid.Parse(SpaceNsids.ListWriters);

    public async Task<ListSpaceWritersResponse> HandleAsync(
        SpaceListingParameters parameters, HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var space = SpaceRequestValidation.RequireSpace(parameters.Space);
        await authenticator.AuthenticateCredentialAsync(context, space, space.Authority, cancellationToken).ConfigureAwait(false);
        await store.RequireLiveSpaceAsync(space, cancellationToken).ConfigureAwait(false);

        // A checkpoint is a space revision. Anything else would compare past every revision and read as
        // "nothing changed", so it is refused instead.
        if (parameters.Cursor is { } cursor && !Tid.TryParse(cursor, out _))
            throw new XrpcException(XrpcErrors.InvalidRequest, "The \"cursor\" parameter must be a space revision (a TID).");

        return await store.ListWritersAsync(
            space, SpaceRequestValidation.Limit(parameters.Limit, defaultLimit: 100), parameters.Cursor, cancellationToken).ConfigureAwait(false);
    }
}

// Serves com.atproto.space.notifyRepoUpdate: a repo host telling this authority that one of its repos
// advanced, which is this authority's only evidence that an account wrote anything.
//
// It is authenticated with service auth rather than with a space credential: the caller is the writer's
// PDS, not an application acting for a user. The token is checked by ServiceAuthVerifier under
// SpaceServerOptions.ClockSkew and SpaceServerOptions.MaxSingleUseTokenLifetime, and a refusal is
// answered as SpaceErrors.NotAuthorized. The token's iss must be the writer itself, so no service can
// advance another account's revision in the writer set. It may address this authority as
// {authority}#atproto_pds or by its bare DID. SpaceRepoUpdateProcessor does the rest.
[AuthenticatesItself]
internal sealed class NotifyRepoUpdateEndpoint(
    [FromKeyedServices(SpaceServerExtensions.DidResolverKey)] IDidResolver resolver,
    IJtiReplayStore replayStore,
    SpaceRepoUpdateProcessor processor,
    SpaceServerOptions options,
    TimeProvider? timeProvider = null)
    : IXrpcProcedureVoid<NotifyRepoUpdateRequest>
{
    private readonly ServiceAuthVerifier _serviceAuth = new(
        resolver,
        replayStore,
        new ServiceAuthVerifierOptions { ClockSkew = options.ClockSkew, MaxTokenLifetime = options.MaxSingleUseTokenLifetime },
        timeProvider);

    public static Nsid Nsid { get; } = Nsid.Parse(SpaceNsids.NotifyRepoUpdate);

    public async Task HandleAsync(
        NotifyRepoUpdateRequest input, HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        // Malformed input is refused before any auth check, as the Lexicon's own types would be.
        var space = SpaceRequestValidation.RequireSpace(input.Space);
        var repo = SpaceRequestValidation.Require(input.Repo, "repo");
        SpaceRequestValidation.Require(input.RepoRev, "repoRev");
        SpaceRequestValidation.Require(input.Data, "data");

        var token = AuthorizationHeader.Bearer(context.Request)
            ?? throw new SpaceVerificationException(
                SpaceErrors.NotAuthorized, "A repo update is authenticated with a Bearer service auth token.");

        VerifiedServiceAuth caller;
        try
        {
            caller = await _serviceAuth.VerifyAsync(
                token, [space.HostAudience, space.Authority.Value], Nsid, cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceAuthException ex)
        {
            throw new SpaceVerificationException(SpaceErrors.NotAuthorized, ex.ErrorMessage ?? ex.Error, ex);
        }

        // The signer is the writer and nobody else. A service listing an endpoint at the writer's
        // PDS origin proves nothing: any DID document can name any URL.
        if (caller.Issuer != repo)
            throw new SpaceVerificationException(
                SpaceErrors.NotAuthorized,
                $"A repo update for '{repo}' must be signed by '{repo}', not by '{caller.Issuer}'.",
                HttpStatusCode.Forbidden);

        await processor.ProcessAsync(input, cancellationToken).ConfigureAwait(false);
    }
}
