using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Authentication;
using ATProtoNet.Spaces;
using Microsoft.AspNetCore.Http;

namespace ATProtoNet.Server.Spaces;

/// <summary>What a verified request for a space credential establishes: which account, and which app.</summary>
/// <param name="Delegation">
/// The verified delegation token, or <see langword="null"/> when the request carried none. Only a space
/// anyone may read does without one.
/// </param>
/// <param name="Attestation">
/// The verified client attestation, or <see langword="null"/> when the request carried none.
/// Only a space that gates on app identity needs one.
/// </param>
public sealed record SpaceSyncRequestAuth(VerifiedDelegationToken? Delegation, VerifiedClientAttestation? Attestation)
{
    /// <summary>The account the requesting application is acting for, or <see langword="null"/> when it named none.</summary>
    public Did? Account => Delegation?.UserDid;

    /// <summary>The attested client ID, or <see langword="null"/> when the app did not attest.</summary>
    /// <remarks>
    /// An app access policy must be evaluated against <em>this</em> rather than against anything
    /// the request otherwise claims about itself. An unattested client ID is a self-report and
    /// carries no weight.
    /// </remarks>
    public string? AttestedClientId => Attestation?.ClientId;
}

/// <summary>Verifies what a request to a space server authenticates itself with.</summary>
/// <remarks>
/// <list type="bullet">
/// <item><description><b>A request for a credential</b> (<c>authorizeSpaceSync</c>) carries a
/// delegation token and a client attestation in its body, either, both or neither.</description></item>
/// <item><description><b>Every read</b> carries the credential as
/// <c>Authorization: Atproto-Space-Credential</c> and the DID it is addressed to, with an
/// <see cref="SpaceHttpSignature">HTTP message signature</see> over both by the key the credential is
/// bound to. The caller says which DID that must be: the repo owner for a repo operation, the space
/// authority for a space-host operation. A request whose <c>Authorization</c> header appears more than
/// once is refused.</description></item>
/// </list>
/// </remarks>
public sealed class SpaceRequestAuthenticator
{
    private readonly SpaceDelegationTokenVerifier _delegationVerifier;
    private readonly SpaceCredentialVerifier _credentialVerifier;
    private readonly SpaceClientAttestationVerifier _attestationVerifier;

    /// <summary>Creates an authenticator.</summary>
    /// <param name="delegationVerifier">Verifies delegation tokens.</param>
    /// <param name="credentialVerifier">Verifies space credentials.</param>
    /// <param name="attestationVerifier">Verifies client attestations.</param>
    public SpaceRequestAuthenticator(
        SpaceDelegationTokenVerifier delegationVerifier,
        SpaceCredentialVerifier credentialVerifier,
        SpaceClientAttestationVerifier attestationVerifier)
    {
        ArgumentNullException.ThrowIfNull(delegationVerifier);
        ArgumentNullException.ThrowIfNull(credentialVerifier);
        ArgumentNullException.ThrowIfNull(attestationVerifier);

        _delegationVerifier = delegationVerifier;
        _credentialVerifier = credentialVerifier;
        _attestationVerifier = attestationVerifier;
    }

    /// <summary>Verifies what an <c>authorizeSpaceSync</c> request presented.</summary>
    /// <param name="space">The space named in the request, which the delegation token must name too.</param>
    /// <param name="delegationToken">The <c>delegationToken</c> field, if any.</param>
    /// <param name="clientAttestation">The <c>clientAttestation</c> field, if any.</param>
    /// <exception cref="SpaceVerificationException">Thrown when either is present and does not verify.</exception>
    public async Task<SpaceSyncRequestAuth> AuthenticateSyncRequestAsync(
        SpaceUri space,
        string? delegationToken,
        string? clientAttestation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        var delegation = string.IsNullOrEmpty(delegationToken)
            ? null
            : await _delegationVerifier.VerifyAsync(delegationToken, space, cancellationToken).ConfigureAwait(false);
        var attestation = string.IsNullOrEmpty(clientAttestation)
            ? null
            : await _attestationVerifier.VerifyAsync(clientAttestation, space.HostAudience, cancellationToken).ConfigureAwait(false);

        return new SpaceSyncRequestAuth(delegation, attestation);
    }

    /// <summary>Verifies a request authenticated with a space credential.</summary>
    /// <param name="context">The HTTP context.</param>
    /// <param name="requestedSpace">
    /// The space named in the request, which the credential must grant. Pass
    /// <see langword="null"/> to take the space from the credential.
    /// </param>
    /// <param name="audience">
    /// The DID the request must be addressed to: the owner of the repo it names for a repo operation,
    /// the space's authority for a space-host operation. Never the host name or a service identifier.
    /// </param>
    /// <exception cref="SpaceVerificationException">
    /// Thrown when any check fails: <c>BadSpaceSignature</c> for a signature or header problem,
    /// <c>BadSpaceAudience</c> when the signed audience is not <paramref name="audience"/>.
    /// </exception>
    public async Task<VerifiedSpaceCredential> AuthenticateCredentialAsync(
        HttpContext context,
        SpaceUri? requestedSpace,
        Did audience,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(audience);

        var authorization = SingleAuthorization(context);
        var (scheme, token) = ReadAuthorization(authorization);
        if (!string.Equals(scheme, SpaceHttpSignature.CredentialScheme, StringComparison.OrdinalIgnoreCase))
        {
            throw new SpaceVerificationException(
                SpaceErrors.NotAuthorized,
                $"A space credential is presented under the {SpaceHttpSignature.CredentialScheme} scheme, not as a bearer token.")
            {
                Headers = { ["WWW-Authenticate"] = SpaceHttpSignature.CredentialScheme },
            };
        }

        var credential = await _credentialVerifier.VerifyAsync(token, requestedSpace, cancellationToken).ConfigureAwait(false);

        var signedAudience = Did.TryParse(SingleHeader(context, SpaceHttpSignature.AudienceHeader), out var parsed)
            ? parsed
            : throw new SpaceVerificationException(SpaceErrors.BadSpaceSignature, "The space audience is not a DID.");

        try
        {
            SpaceHttpSignature.VerifyRequest(
                authorization, signedAudience, Header(context, "Signature-Input"), Header(context, "Signature"),
                credential.Token.ConfirmationKeyId!);
        }
        catch (SpaceSignatureException ex)
        {
            throw new SpaceVerificationException(SpaceErrors.BadSpaceSignature, ex.Message, ex);
        }

        if (signedAudience != audience)
            throw new SpaceVerificationException(
                SpaceErrors.BadSpaceAudience, "The space audience does not match the request.");

        return credential;
    }

    // The Authorization header: absent is a challenge, repeated is malformed.
    private static string SingleAuthorization(HttpContext context) =>
        context.Request.Headers.Authorization.Count == 0
            ? throw new SpaceVerificationException(
                SpaceErrors.NotAuthorized, "The request carries no Authorization header.")
            {
                Headers = { ["WWW-Authenticate"] = SpaceHttpSignature.CredentialScheme },
            }
            : SingleHeader(context, "Authorization");

    // The value of a header that must appear exactly once: a second one is malformed rather than ambiguous,
    // and picking either would let a client smuggle a second value past a middlebox.
    private static string SingleHeader(HttpContext context, string name)
    {
        var values = context.Request.Headers[name];
        return values.Count == 1 && !string.IsNullOrEmpty(values[0])
            ? values[0]!
            : throw new SpaceVerificationException(
                SpaceErrors.BadSpaceSignature, $"The request requires exactly one \"{name.ToLowerInvariant()}\" field.");
    }

    // A header that may be missing, which verification then refuses.
    private static string Header(HttpContext context, string name) => context.Request.Headers[name].ToString();

    // Splits an Authorization header at its first space.
    private static (string Scheme, string Token) ReadAuthorization(string authorization)
    {
        var space = authorization.IndexOf(' ', StringComparison.Ordinal);
        return space < 0 ? (authorization, string.Empty) : (authorization[..space], authorization[(space + 1)..].Trim());
    }
}
