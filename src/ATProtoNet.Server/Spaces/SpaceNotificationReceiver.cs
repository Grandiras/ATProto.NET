using System.Net;
using System.Security.Cryptography;
using System.Text;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Xrpc;
using ATProtoNet.Spaces;
using Microsoft.AspNetCore.Http;

namespace ATProtoNet.Server.Spaces;

/// <summary>Receives the notifications a syncer registered for with a space's host.</summary>
/// <remarks>
/// <para>Register an implementation with
/// <see cref="SpaceServerExtensions.AddSpaceNotificationReceiver{THandler}"/>, which serves the two methods
/// a space host calls, and name this service's public base URL and the space's token in
/// <see cref="SpaceCredentialOptions.NotifyEndpointFactory"/>. A space host calls only public HTTPS
/// addresses.</para>
/// <para>The calls carry no authentication but the token. Treat a notification as a prompt to look, and
/// confirm everything with the repo host or the space host.</para>
/// </remarks>
public interface ISpaceNotificationHandler
{
    /// <summary>Returns the token this service registers with for a space, or <see langword="null"/> when it does not want to be notified about it.</summary>
    /// <remarks>
    /// The same value <see cref="SpaceCredentialOptions.NotifyEndpointFactory"/> gives for the space: a
    /// secret, different for each space and stable across credentials. A call with any other token is
    /// refused, and so is every call for a space that has none, which is also how a syncer unregisters.
    /// </remarks>
    ValueTask<string?> GetTokenAsync(SpaceUri space, CancellationToken cancellationToken);

    /// <summary>Handles an update to a space.</summary>
    /// <param name="update">
    /// A <see cref="SpaceRepoWrite"/>, <see cref="SpaceRepoRemoved"/>, <see cref="SpaceDeletedUpdate"/> or
    /// <see cref="SpaceRegistrationExpired"/>, or an <see cref="UnknownSpaceUpdate"/> to ignore.
    /// </param>
    /// <remarks>
    /// The space host gives up on a call after about ten seconds, so queue the work rather than sync here.
    /// <see cref="SpaceSyncer.NeedsCatchUp"/> tells whether earlier notifications were missed.
    /// </remarks>
    Task HandleAsync(SpaceUri space, SpaceUpdate update, CancellationToken cancellationToken);
}

internal static class SpaceNotificationTokens
{
    // Refuses a call that does not carry the token this service registered with for the space.
    public static async Task RequireTokenAsync(
        this ISpaceNotificationHandler handler, SpaceUri space, string? token, CancellationToken cancellationToken)
    {
        var expected = await handler.GetTokenAsync(space, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(token) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(token)))
            throw new SpaceVerificationException(
                SpaceErrors.NotAuthorized, $"This service issued no such token for {space}.", HttpStatusCode.Forbidden);
    }
}

// Serves com.atproto.space.confirmRegistration: a space host asking whether this service really asked to be
// registered.
[AuthenticatesItself]
internal sealed class ConfirmSpaceRegistrationEndpoint(ISpaceNotificationHandler handler)
    : IXrpcProcedure<ConfirmSpaceRegistrationRequest, ConfirmSpaceRegistrationResponse>
{
    public static Nsid Nsid { get; } = Nsid.Parse(SpaceNsids.ConfirmRegistration);

    public async Task<ConfirmSpaceRegistrationResponse> HandleAsync(
        ConfirmSpaceRegistrationRequest input, HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var space = SpaceRequestValidation.RequireSpace(input.Space);
        var challenge = SpaceRequestValidation.RequireString(input.Challenge, "challenge");
        await handler.RequireTokenAsync(space, input.Token, cancellationToken).ConfigureAwait(false);
        return new ConfirmSpaceRegistrationResponse(challenge);
    }
}

// Serves com.atproto.space.notifySpaceUpdate.
[AuthenticatesItself]
internal sealed class NotifySpaceUpdateEndpoint(ISpaceNotificationHandler handler) : IXrpcProcedureVoid<NotifySpaceUpdateRequest>
{
    public static Nsid Nsid { get; } = Nsid.Parse(SpaceNsids.NotifySpaceUpdate);

    public async Task HandleAsync(
        NotifySpaceUpdateRequest input, HttpContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var space = SpaceRequestValidation.RequireSpace(input.Space);
        var update = SpaceRequestValidation.Require(input.Update, "update");
        await handler.RequireTokenAsync(space, input.Token, cancellationToken).ConfigureAwait(false);
        await handler.HandleAsync(space, update, cancellationToken).ConfigureAwait(false);
    }
}
