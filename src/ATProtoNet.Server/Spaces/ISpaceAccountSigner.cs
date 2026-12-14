using ATProtoNet.Auth;
using ATProtoNet.Identity;
using Microsoft.Extensions.Logging;

namespace ATProtoNet.Server.Spaces;

/// <summary>Signs the space server's outbound service auth as an account this service hosts, rather than as the service itself.</summary>
/// <remarks>
/// <para>Service auth between space services is accepted only from a particular account. A space
/// authority accepts <c>com.atproto.space.notifyRepoUpdate</c> only from the writer whose repo advanced,
/// a repo host accepts <c>com.atproto.space.notifyCredentialsRevoked</c> only from the space's authority,
/// and a managing app accepts <c>com.atproto.managedspace.checkAccess</c> only from that authority too.
/// A PDS signs those as the account, with the account's <c>#atproto</c> key, which is
/// what this seam lets a service built on this SDK do.</para>
/// <para>A repo host needs one to report its accounts' writes (<see cref="SpaceRepoUpdateNotifier"/>). For
/// the other two, which speak for the authority, the call is signed with the service's own key as
/// <see cref="SpaceServerOptions.ServiceDid"/> when no signer is registered, or it returns
/// <see langword="null"/> for the account — which is enough whenever that DID <em>is</em> the
/// authority.</para>
/// <para>Register an implementation as a singleton before <c>AddSpaceAuthority</c> or
/// <c>AddSpaceRepoHost</c>.</para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class ActorStoreSigner(IActorStore actors) : ISpaceAccountSigner
/// {
///     private readonly ConcurrentDictionary&lt;Did, ServiceAuthGenerator&gt; _signers = new();
///
///     public async ValueTask&lt;ServiceAuthGenerator?&gt; GetSignerAsync(Did account, CancellationToken ct)
///     {
///         if (_signers.TryGetValue(account, out var signer))
///             return signer;
///
///         var key = await actors.GetSigningKeyAsync(account, ct);
///         return key is null ? null : _signers.GetOrAdd(account, did => new ServiceAuthGenerator(did, key));
///     }
/// }
/// </code>
/// </example>
public interface ISpaceAccountSigner
{
    /// <summary>Returns a generator that signs as <paramref name="account"/>, or <see langword="null"/> when this service holds no key for it.</summary>
    /// <param name="account">The account the call must come from.</param>
    /// <returns>
    /// A generator whose <see cref="ServiceAuthGenerator.ServiceDid"/> is
    /// <paramref name="account"/>, signing with the key its DID document publishes at
    /// <c>#atproto</c> (or the one its <see cref="ServiceAuthGenerator.KeyId"/> names). The
    /// signer keeps ownership: callers never dispose it.
    /// </returns>
    ValueTask<ServiceAuthGenerator?> GetSignerAsync(Did account, CancellationToken cancellationToken = default);
}

// Picks the generator an outbound call is signed with: the account's own, when an ISpaceAccountSigner
// holds one, and the service's otherwise.
internal static class SpaceAccountSigning
{
    // Returns the account's generator, or serviceAuth when there is no account signer, it holds no key
    // for the account, or it fails.
    //
    // A signer that fails is not a reason to drop the call: the service key is what the call would have
    // carried without one, and a receiver that insists on the account refuses it, which a best-effort
    // notification or a refused access check already handles.
    public static async ValueTask<ServiceAuthGenerator> ChooseAsync(
        ISpaceAccountSigner? accountSigner,
        ServiceAuthGenerator serviceAuth,
        Did account,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (accountSigner is null)
            return serviceAuth;

        ServiceAuthGenerator? signer;
        try
        {
            signer = await accountSigner.GetSignerAsync(account, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Signing as {Account} failed; signing as the service instead.", account);
            return serviceAuth;
        }

        if (signer is null)
            return serviceAuth;

        if (signer.ServiceDid != account)
        {
            logger.LogWarning(
                "The account signer returned a generator for {Signer} when asked for {Account}; signing as the service instead.",
                signer.ServiceDid, account);
            return serviceAuth;
        }

        return signer;
    }
}
