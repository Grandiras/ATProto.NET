using System.Net;
using System.Text.Json;
using ATProtoNet.Crypto;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using static ATProtoNet.Tests.Server.Spaces.SpaceTestServer;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>
/// <c>authorizeSpaceSync</c> over HTTP: who gets a credential, and the registration for
/// notifications that rides along. Which account each policy admits is
/// <see cref="BaselineSpaceAccessPolicyTests"/>'; here is how the endpoint proves who is asking and
/// what it answers.
/// </summary>
public class AuthorizeSpaceSyncTests : IAsyncLifetime
{
    private SpaceTestServer _server = null!;

    public async ValueTask InitializeAsync() => _server = await StartAsync();

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private async Task<SpaceNotifyRegistration?> RegistrationAsync(SpaceUri space, SpaceNotifyEndpoint? syncer = null) =>
        (await _server.Writers.ListRegistrationsAsync(space)).SingleOrDefault(r => r.Endpoint == (syncer ?? Syncer));

    private int Confirmations => _server.Outbound.To(SpaceNsids.ConfirmRegistration).Count();

    // ── The credential ────────────────────────────────────────

    [Fact]
    public async Task Authorize_Member_ReceivesACredentialForTheSpaceBoundToItsKey()
    {
        var space = await _server.CreateSpaceAsync();
        using var holder = AtProtoCrypto.GenerateP256Key();

        using var response = await SucceedsAsync(_server.AuthorizeAsync(space, Member, credentialKey: holder.ToDidKey()));

        var credential = SpaceTokens.Parse(SpaceTokenType.Credential, (await ReadAsync<AuthorizeSpaceSyncResponse>(response)).Credential);
        Assert.Equal((Authority.Value, space.Value, holder.ToDidKey()), (credential.Issuer, credential.Subject, credential.ConfirmationKeyId));
        Assert.Equal("#atproto", credential.KeyId);
        Assert.Null(credential.Audience);
        Assert.Equal(TimeSpan.FromMinutes(10), credential.ExpiresAt - credential.IssuedAt);
        SpaceTokens.Verify(credential, _server.KeyOf(Authority).ToDidKey(), expectedSubject: space);
    }

    // account: "member", "stranger", "authority", or null for a request with no delegation token.
    [Theory]
    [InlineData("personal", "authority", true)]
    [InlineData("personal", "stranger", false)]
    [InlineData("personal", null, false)]
    [InlineData("members", "authority", true)]
    [InlineData("members", "member", true)]
    [InlineData("members", "stranger", false)]
    [InlineData("members", null, false)]
    [InlineData("public", "stranger", true)]
    [InlineData("public", null, true)]
    [InlineData("managed", "authority", true)]
    [InlineData("managed", "stranger", true)]
    [InlineData("managed", null, true)]
    public async Task Authorize_PerPolicy_GrantsOrHidesTheSpace(string policy, string? account, bool granted)
    {
        var space = await _server.CreateSpaceAsync(
            policy switch
            {
                "personal" => new PersonalspacePolicy(),
                "members" => new MemberspacePolicy(),
                "public" => new MemberspacePolicy { PublicRead = true },
                _ => new ManagedspacePolicy { ManagingApp = ManagingApp },
            },
            members: Access(Member));
        Did? caller = account switch { "authority" => Authority, "member" => Member, "stranger" => Stranger, _ => null };

        // With an attestation as without: one the space does not ask for is no reason to refuse.
        foreach (var attestation in new[] { null, _server.Attestation(space) })
        {
            var call = _server.AuthorizeAsync(space, caller, attestation: attestation);
            if (granted)
                await SucceedsAsync(call);
            else
                await RefusedAsync(SpaceErrors.SpaceNotFound, call);
        }
    }

    [Fact]
    public async Task Authorize_Refused_SaysNothingAUnknownSpaceWouldNot()
    {
        var space = await _server.CreateSpaceAsync();

        using var refused = await _server.AuthorizeAsync(space, Stranger);
        using var unknown = await _server.AuthorizeAsync(SpaceNamed("unknown"), Stranger);

        Assert.Equal(unknown.StatusCode, refused.StatusCode);
        Assert.Equal(
            (await unknown.Content.ReadAsStringAsync()).Replace("unknown", "default"), await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Authorize_AppGatedSpace_RequiresAnAttestationByAListedApp()
    {
        var space = await _server.CreateSpaceAsync(new MemberspacePolicy { AllowedApps = [ClientId] }, members: Access(Member));
        using var impostorKey = new TestEcKey();
        const string otherApp = "https://other.example.com/client-metadata.json";
        _server.Clients.Publish(otherApp, _server.ClientKey.ToJsonWebKey("key-1"));

        // What tells a client holding an attestation to retry with one; nothing else advertises the gate.
        await RefusedAsync(SpaceErrors.AppNotAuthorized, _server.AuthorizeAsync(space, Member));
        await RefusedAsync(SpaceErrors.AppNotAuthorized, _server.AuthorizeAsync(space, Member, attestation: _server.Attestation(space, clientId: otherApp)));
        await RefusedAsync(SpaceErrors.InvalidClientAttestation, _server.AuthorizeAsync(space, Member, attestation: _server.Attestation(space, impostorKey)));
        await RefusedAsync(
            SpaceErrors.InvalidClientAttestation,
            _server.AuthorizeAsync(space, Member, attestation: _server.Attestation(SpaceNamed("default", Member)))); // for another space host
        await RefusedAsync(SpaceErrors.SpaceNotFound, _server.AuthorizeAsync(space, Stranger, attestation: _server.Attestation(space)));

        await SucceedsAsync(_server.AuthorizeAsync(space, Member, attestation: _server.Attestation(space)));
    }

    [Fact]
    public async Task Authorize_Managedspace_TellsTheAppWhoAsksAndThroughWhichClient()
    {
        var space = await _server.CreateSpaceAsync(new ManagedspacePolicy { ManagingApp = ManagingApp });

        await SucceedsAsync(_server.AuthorizeAsync(space, Stranger, attestation: _server.Attestation(space)));

        _server.Outbound.AssertGet(SpaceNsids.CheckAccess, $"space={space}&repo={Stranger}&clientId={ClientId}");
    }

    [Fact]
    public async Task Authorize_DelegationTokenItCannotTrust_IsInvalidDelegationToken()
    {
        var space = await _server.CreateSpaceAsync(new MemberspacePolicy { PublicRead = true });
        var used = _server.DelegationToken(Member, space);
        await SucceedsAsync(_server.AuthorizeAsync(space, null, delegation: used));

        // Refused even where no token is needed: it claims something that is not so.
        foreach (var token in new[]
        {
            used,
            "not-a-token",
            _server.DelegationToken(Member, SpaceNamed("other")),
            _server.DelegationToken(Member, space, audience: Authority.Value),
            _server.DelegationToken(Member, space, audience: SpaceAuthority.HostAudience(Member)),
            _server.DelegationToken(Member, space, key: _server.KeyOf(Stranger)),
        })
            await RefusedAsync(SpaceErrors.InvalidDelegationToken, _server.AuthorizeAsync(space, null, delegation: token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("did:key:nope")]
    [InlineData("did:plc:aaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("k256")]
    public async Task Authorize_CredentialKeyThatIsNotAP256DidKey_IsARequestError(string key)
    {
        var space = await _server.CreateSpaceAsync();
        using var k256 = AtProtoCrypto.GenerateK256Key();

        await RefusedAsync(XrpcErrors.InvalidRequest, _server.AuthorizeAsync(space, Member, credentialKey: key == "k256" ? k256.ToDidKey() : key));
    }

    [Fact]
    public async Task Authorize_SpaceUnderAnotherAuthority_AnswersSpaceNotFound()
    {
        await RefusedAsync(SpaceErrors.SpaceNotFound, _server.AuthorizeAsync(SpaceNamed("default", Member), Member));
    }

    [Fact]
    public async Task Authorize_DeletedSpace_AnswersSpaceDeletedBeforeLookingAtTheRequestsAuthorization()
    {
        // The durable signal that a space is gone. A syncer that missed the notice may have no
        // account left to ask with.
        var space = await _server.CreateSpaceAsync();
        await _server.DeleteSpaceAsync(space);

        await RefusedAsync(SpaceErrors.SpaceDeleted, _server.AuthorizeAsync(space, null));
        await RefusedAsync(SpaceErrors.SpaceDeleted, _server.AuthorizeAsync(space, Stranger));
        await RefusedAsync(SpaceErrors.SpaceDeleted, _server.AuthorizeAsync(space, null, delegation: "not-a-token", attestation: "nor-this"));
        await RefusedAsync(SpaceErrors.SpaceDeleted, _server.AuthorizeAsync(space, Member, notify: Syncer));
        Assert.Equal(0, Confirmations);
    }

    [Fact]
    public async Task Authorize_Answer_CarriesTheSpacesCurrentRevision()
    {
        var space = await _server.CreateSpaceAsync();

        // Omitted before the space's first update.
        using (var before = await SucceedsAsync(_server.AuthorizeAsync(space, Member)))
            Assert.False(JsonDocument.Parse(await before.Content.ReadAsStringAsync()).RootElement.TryGetProperty("spaceRev", out _));

        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member));
        var written = (await _server.Writers.ListWritersAsync(space, 10, null)).Cursor;
        Assert.Equal(written, (await _server.CredentialAsync(space)).SpaceRev?.Value);

        await SucceedsAsync(_server.PostAsync(SpaceNsids.RemoveWriter, new { space = space.Value, repo = Member.Value }));
        var removed = (await _server.Writers.ListWritersAsync(space, 10, null)).Cursor;
        Assert.NotEqual(written, removed);
        Assert.Equal(removed, (await _server.CredentialAsync(space)).SpaceRev?.Value);
    }

    // ── Registering for notifications ─────────────────────────

    [Fact]
    public async Task Authorize_WithNotify_ConfirmsTheEndpointOnceAndRegistersItForTheCredentialsLife()
    {
        var space = await _server.CreateSpaceAsync();

        var first = await _server.CredentialAsync(space, Member, Syncer);

        var confirmation = _server.Outbound.AssertCall(SpaceNsids.ConfirmRegistration, HttpMethod.Post);
        Assert.Equal($"{Syncer.Endpoint}/xrpc/com.atproto.space.confirmRegistration", confirmation.Uri.ToString());
        Assert.Null(confirmation.Authorization);
        Assert.Equal((space.Value, Syncer.Token), (confirmation.JsonBody.GetProperty("space").GetString(), confirmation.JsonBody.GetProperty("token").GetString()));
        Assert.Equal(SpaceTokens.Parse(SpaceTokenType.Credential, first.Jwt).ExpiresAt, (await RegistrationAsync(space))!.ExpiresAt);

        // A renewal is the same registration: not asked again, even if it had lapsed and been told so.
        await _server.Writers.PutRegistrationAsync(space, Syncer, DateTimeOffset.UtcNow.AddMinutes(-1));
        await _server.Writers.MarkExpiryNotifiedAsync(space, (await RegistrationAsync(space))!);
        var renewed = await _server.CredentialAsync(space, Member, Syncer);

        Assert.Equal(1, Confirmations);
        Assert.Equal(
            new SpaceNotifyRegistration(Syncer, SpaceTokens.Parse(SpaceTokenType.Credential, renewed.Jwt).ExpiresAt, CredentialId: renewed.Jti),
            await RegistrationAsync(space));
    }

    [Fact]
    public async Task Authorize_WithAnotherTokenOrSpace_IsARegistrationOfItsOwn()
    {
        var space = await _server.CreateSpaceAsync();
        var other = await _server.CreateSpaceAsync(skey: "other");
        var second = Syncer with { Token = "second-token" };

        await _server.CredentialAsync(space, Member, Syncer);
        await _server.CredentialAsync(space, Member, second);
        await _server.CredentialAsync(other, Member, Syncer);

        Assert.Equal(3, Confirmations);
        Assert.Equal(3, _server.Outbound.To(SpaceNsids.ConfirmRegistration).Select(r => r.JsonBody.GetProperty("challenge").GetString()).Distinct().Count());
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member));
        Assert.All(await _server.UpdatesAsync(1, Syncer), update => Assert.IsType<SpaceRepoWrite>(update));
        Assert.All(await _server.UpdatesAsync(1, second), update => Assert.IsType<SpaceRepoWrite>(update));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"challenge":"not-the-one"}""")]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.OK, "")]
    [InlineData(HttpStatusCode.Forbidden, "echo")]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.ServiceUnavailable, null)] // does not answer at all
    public async Task Authorize_EndpointThatDoesNotConfirm_IsRefusedAndNotRegistered(HttpStatusCode status, string? body)
    {
        var space = await _server.CreateSpaceAsync();
        _server.OnConfirm = request => body is null
            ? throw new HttpRequestException("connection refused")
            : Task.FromResult(HttpStub.JsonResponse(body == "echo" ? request.BodyText : body, status));

        await RefusedAsync(SpaceErrors.RegistrationNotConfirmed, _server.AuthorizeAsync(space, Member, Syncer));

        Assert.Empty(await _server.Writers.ListRegistrationsAsync(space));
    }

    [Fact]
    public async Task Authorize_Refused_NeitherCallsTheEndpointNorRegistersIt()
    {
        var space = await _server.CreateSpaceAsync();

        await RefusedAsync(SpaceErrors.SpaceNotFound, _server.AuthorizeAsync(space, Stranger, Syncer));

        Assert.Empty(_server.Outbound.Requests);
        Assert.Empty(await _server.Writers.ListRegistrationsAsync(space));
    }

    [Theory]
    [InlineData("http://syncer.example.com", "token")]
    [InlineData("https://syncer.example.com/?q=1", "token")]
    [InlineData("syncer.example.com", "token")]
    [InlineData("", "token")]
    [InlineData("https://syncer.example.com", "")]
    [InlineData("https://syncer.example.com", "513 a")]
    [InlineData("https://syncer.example.com", "300 é")] // a Lexicon's maxLength counts UTF-8 bytes
    public async Task Authorize_NotifyOutsideTheLexicon_IsARequestError(string endpoint, string token)
    {
        var space = await _server.CreateSpaceAsync();
        if (token.Split(' ') is [var count, var character])
            token = string.Concat(Enumerable.Repeat(character, int.Parse(count)));

        await RefusedAsync(XrpcErrors.InvalidRequest, _server.AuthorizeAsync(space, Member, new SpaceNotifyEndpoint(endpoint, token)));
        Assert.Empty(_server.Outbound.Requests);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("app")]
    public async Task Authorize_RefusedOnRenewal_WithdrawsThatRegistrationAndNoOther(string perimeter)
    {
        var space = await _server.CreateSpaceAsync();
        var other = Syncer with { Token = "other-token" };
        await _server.CredentialAsync(space, Member, Syncer);
        await _server.CredentialAsync(space, Member, other);
        if (perimeter == "account")
            await _server.Spaces.RemoveMembersAsync(space, [Member]);
        else
            await _server.Spaces.UpdateSpaceAsync(space, new MemberspacePolicy { AllowedApps = [ClientId] });
        var error = perimeter == "account" ? SpaceErrors.SpaceNotFound : SpaceErrors.AppNotAuthorized;

        // Matched by token, so that guessing at one withdraws nothing.
        await RefusedAsync(error, _server.AuthorizeAsync(space, Member, Syncer with { Token = "guessed" }));
        Assert.NotNull(await RegistrationAsync(space));

        await RefusedAsync(error, _server.AuthorizeAsync(space, Member, Syncer));
        Assert.Null(await RegistrationAsync(space));
        Assert.NotNull(await RegistrationAsync(space, other));
    }

    [Fact]
    public async Task Authorize_FailureThatIsNotARefusal_LeavesTheRegistrationInPlace()
    {
        var space = await _server.CreateSpaceAsync(new ManagedspacePolicy { ManagingApp = ManagingApp });
        await _server.CredentialAsync(space, Stranger, Syncer);

        _server.OnCheckAccess = _ => Task.FromResult(HttpStub.Status(HttpStatusCode.InternalServerError));
        await RefusedAsync(XrpcErrors.UpstreamFailure, _server.AuthorizeAsync(space, Stranger, Syncer), HttpStatusCode.BadGateway);
        await RefusedAsync(SpaceErrors.InvalidDelegationToken, _server.AuthorizeAsync(space, null, Syncer, delegation: "not-a-token"));
        Assert.NotNull(await RegistrationAsync(space));

        // The app answering that the account has no access is one.
        _server.OnCheckAccess = _ => Task.FromResult(HttpStub.JsonResponse("""{"read":false,"write":true}"""));
        await RefusedAsync(SpaceErrors.SpaceNotFound, _server.AuthorizeAsync(space, Stranger, Syncer));
        Assert.Null(await RegistrationAsync(space));
    }

    [Fact]
    public async Task Authorize_SpaceDeletedMeanwhile_IsRefusedAndLeavesNoRegistrationBehind()
    {
        // The authorization has passed its checks when the space goes; confirming a registration gives
        // that up to ten seconds. The reference authority writes the registration in a transaction that
        // checks the space again ("refuses a registration made as the space is deleted").
        var space = await _server.CreateSpaceAsync();
        var echo = _server.OnConfirm;
        _server.OnConfirm = async request =>
        {
            await _server.DeleteSpaceAsync(space);
            return await echo(request);
        };

        await RefusedAsync(SpaceErrors.SpaceDeleted, _server.AuthorizeAsync(space, Member, Syncer));

        // One that outlived the deletion would carry over to the re-created space.
        await _server.CreateSpaceAsync();
        Assert.Empty(await _server.Writers.ListRegistrationsAsync(space));
    }

    [Fact]
    public async Task Authorize_UndeclaredSpace_IsNotFoundWhateverThePolicyGrants()
    {
        await using var server = await StartAsync(services: services => services.AddSingleton<ISpaceAccessPolicy, OpenPolicy>());

        await RefusedAsync(SpaceErrors.SpaceNotFound, server.AuthorizeAsync(SpaceNamed("undeclared"), Member));
        await SucceedsAsync(server.AuthorizeAsync(await server.CreateSpaceAsync(), Stranger));
    }

    private sealed class OpenPolicy : ISpaceAccessPolicy
    {
        public Task<SpaceAccessDecision> EvaluateAsync(SpaceAccessRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(SpaceAccessDecision.Granted);
    }
}
