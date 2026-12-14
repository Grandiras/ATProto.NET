using System.Net;
using System.Net.Http.Json;
using ATProtoNet.Auth;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Managedspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ATProtoNet.Server.Spaces;

/// <summary>The access rules of the three baseline policies every PDS must support: personalspace, memberspace and managedspace.</summary>
/// <remarks>
/// <para>For a <b>read</b> — a request for a credential — two perimeters are evaluated. The account goes
/// first: under a <see cref="PersonalspacePolicy"/> only the authority's own passes, under a
/// <see cref="MemberspacePolicy"/> a member with read access (or anyone, when the space is open to all),
/// and under a <see cref="ManagedspacePolicy"/> whoever the managing app says. One that does not is
/// answered as though the space did not exist, so a refusal discloses nothing about it. Then the app,
/// against a memberspace's <see cref="MemberspacePolicy.AllowedApps"/>: the list is evaluated against the
/// <em>attested</em> client ID and nothing else, which is what makes it enforceable rather than
/// advisory.</para>
/// <para>For a <b>write</b> only the account is evaluated, by its write access. A member without it stays
/// excluded even where anyone else may write. There is no app perimeter: the notification comes from a
/// repo host, not an application, and carries no attestation to judge.</para>
/// <para>The space's authority is always admitted, whatever its policy says: it is the only party that can
/// change the policy, so it must not be able to lock itself out.</para>
/// </remarks>
public sealed class BaselineSpaceAccessPolicy : ISpaceAccessPolicy
{
    private readonly ISpaceManagementStore _store;
    private readonly ISpaceManagingAppClient _managingApp;

    /// <summary>Creates a policy.</summary>
    /// <param name="store">The spaces and member lists this authority holds.</param>
    /// <param name="managingApp">Asks the managing app of a managedspace.</param>
    public BaselineSpaceAccessPolicy(ISpaceManagementStore store, ISpaceManagingAppClient managingApp)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(managingApp);

        _store = store;
        _managingApp = managingApp;
    }

    /// <inheritdoc/>
    public async Task<SpaceAccessDecision> EvaluateAsync(
        SpaceAccessRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var space = await _store.GetSpaceAsync(request.Space, cancellationToken).ConfigureAwait(false);
        if (space is null)
            return SpaceAccessDecision.Refuse(SpaceAccessOutcome.SpaceNotFound, "No such space.");
        if (space.Deleted)
            return SpaceAccessDecision.Refuse(SpaceAccessOutcome.SpaceDeleted, "The space was deleted.");

        var write = request.Access == SpaceAccessKind.Write;
        if (await RefuseAccountAsync(space, request, write, cancellationToken).ConfigureAwait(false) is { } reason)
            return SpaceAccessDecision.Refuse(write ? SpaceAccessOutcome.AccountNotAuthorized : SpaceAccessOutcome.SpaceNotFound, reason);

        return !write && space.Policy is MemberspacePolicy { AllowedApps: { } allowed } &&
            (request.AttestedClientId is null || !allowed.Contains(request.AttestedClientId, StringComparer.Ordinal))
                ? SpaceAccessDecision.Refuse(
                    SpaceAccessOutcome.AppNotAuthorized, $"'{request.AttestedClientId ?? "(unattested)"}' is not one of the space's allowed apps.")
                : SpaceAccessDecision.Granted;
    }

    // Why the policy refuses the request's account, or null when it does not.
    private async Task<string?> RefuseAccountAsync(
        SpaceConfiguration space, SpaceAccessRequest request, bool write, CancellationToken cancellationToken)
    {
        if (request.Account == space.Space.Authority)
            return null;

        switch (space.Policy)
        {
            case PersonalspacePolicy:
                return "A personal space is its authority's alone.";

            case MemberspacePolicy { PublicRead: true } when !write:
                return null;

            case MemberspacePolicy policy:
                if (request.Account is null)
                    return "The request presented no delegation token.";

                var member = await _store.GetMemberAsync(space.Space, request.Account, cancellationToken).ConfigureAwait(false);
                if (member is null)
                    return write && policy.PublicWrite ? null : "Not a member.";
                return (write ? member.Write : member.Read) ? null : $"A member without {(write ? "write" : "read")} access.";

            case ManagedspacePolicy policy:
                var access = await _managingApp.CheckAccessAsync(
                    policy.ManagingApp, space.Space, request.Account, write ? null : request.AttestedClientId, cancellationToken).ConfigureAwait(false);
                return (write ? access.Write : access.Read) ? null : "The managing app declined.";

            // A host refuses a policy it does not implement rather than storing it, so this is something
            // the store made up.
            default:
                return $"Unsupported policy '{space.Policy.GetType().Name}'.";
        }
    }
}

/// <summary>Calls <c>com.atproto.managedspace.checkAccess</c> on a space's managing app.</summary>
public interface ISpaceManagingAppClient
{
    /// <summary>Asks a managing app what access an account has.</summary>
    /// <param name="managingApp">The managing app: a DID with a service fragment.</param>
    /// <param name="space">The space being asked about.</param>
    /// <param name="account">The account asking to read, or the writer. <see langword="null"/> for a credential request that named none.</param>
    /// <param name="clientId">The attested client ID, when a credential request attested. Always <see langword="null"/> for a write.</param>
    /// <exception cref="XrpcException">
    /// The app gave no answer (<c>UpstreamFailure</c>, 502). That is neither a grant, which would open every
    /// managed space during an outage, nor a refusal, which a syncer or repo host would take as final.
    /// </exception>
    Task<CheckSpaceAccessResponse> CheckAccessAsync(
        string managingApp, SpaceUri space, Did? account, string? clientId, CancellationToken cancellationToken = default);
}

/// <summary>The default <see cref="ISpaceManagingAppClient"/>: resolves the managing app's endpoint from its DID document and calls it with service auth.</summary>
/// <remarks>
/// The service auth token is addressed to the managing app's service identifier exactly as
/// the policy names it, fragment and all. It is signed as the space's authority, which
/// is who a managing app accepts the question from: through an <see cref="ISpaceAccountSigner"/>
/// when this service hosts the authority's account, and otherwise as this service, which is the
/// authority itself when <see cref="SpaceServerOptions.ServiceDid"/> is the authority DID.
/// </remarks>
public sealed class SpaceManagingAppClient : ISpaceManagingAppClient
{
    private static readonly Nsid CheckAccess = Nsid.Parse(SpaceNsids.CheckAccess);

    private readonly IDidResolver _resolver;
    private readonly ServiceAuthGenerator _serviceAuth;
    private readonly HttpClient _httpClient;
    private readonly ISpaceAccountSigner? _accountSigner;
    private readonly ILogger _logger;

    /// <summary>Creates a client.</summary>
    /// <param name="resolver">Resolves the managing app's endpoint.</param>
    /// <param name="serviceAuth">
    /// Signs the outbound service auth token as this service, when
    /// <paramref name="accountSigner"/> cannot sign as the space's authority.
    /// </param>
    /// <param name="httpClient">The client used for the call.</param>
    /// <param name="accountSigner">Signs as the space's authority when this service hosts it. Optional.</param>
    /// <param name="logger">Optional logger.</param>
    public SpaceManagingAppClient(
        IDidResolver resolver,
        ServiceAuthGenerator serviceAuth,
        HttpClient httpClient,
        ISpaceAccountSigner? accountSigner = null,
        ILogger<SpaceManagingAppClient>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(serviceAuth);
        ArgumentNullException.ThrowIfNull(httpClient);

        _resolver = resolver;
        _serviceAuth = serviceAuth;
        _httpClient = httpClient;
        _accountSigner = accountSigner;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    /// <inheritdoc/>
    public async Task<CheckSpaceAccessResponse> CheckAccessAsync(
        string managingApp, SpaceUri space, Did? account, string? clientId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managingApp);
        ArgumentNullException.ThrowIfNull(space);

        try
        {
            var url = await SpaceServiceCall.ResolveAsync(_resolver, managingApp, CheckAccess, cancellationToken).ConfigureAwait(false)
                ?? throw new HttpRequestException("It publishes no usable endpoint.");
            var query = new XrpcParams().Add("space", space).Add("repo", account).Add("clientId", clientId).ToQueryString();
            var signer = await SpaceAccountSigning.ChooseAsync(
                _accountSigner, _serviceAuth, space.Authority, _logger, cancellationToken).ConfigureAwait(false);

            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url + query));
            using var response = await SpaceServiceCall.SendAsync(
                _httpClient, request, signer, managingApp, CheckAccess, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            return await response.Content.ReadFromJsonAsync<CheckSpaceAccessResponse>(cancellationToken).ConfigureAwait(false)
                ?? throw new HttpRequestException("It answered with nothing.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The managing app {App} for {Space} gave no answer.", managingApp, space);
            throw new XrpcException(XrpcErrors.UpstreamFailure, "The space's managing app did not answer.", ex, HttpStatusCode.BadGateway);
        }
    }
}
