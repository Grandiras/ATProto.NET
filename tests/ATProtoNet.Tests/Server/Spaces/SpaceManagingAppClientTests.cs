using System.Net;
using ATProtoNet.Auth;
using ATProtoNet.Crypto;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Server.Authentication;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>
/// Pins the wire shape of the <c>checkAccess</c> call an authority makes to a space's managing
/// app — the one outbound call the policy tests stub away.
/// </summary>
public sealed class SpaceManagingAppClientTests : IDisposable
{
    private static readonly Did AuthorityDid = Did.Parse("did:plc:bbbbbbbbbbbbbbbbbbbbbbbb");
    private static readonly Did UserDid = Did.Parse("did:plc:aaaaaaaaaaaaaaaaaaaaaaaa");
    private static readonly Did AppDid = Did.Parse("did:web:app.example.com");
    private static readonly string ManagingApp = AppDid + "#forum";
    private const string ClientId = "https://app.example.com/client-metadata.json";

    private static readonly SpaceUri Space = SpaceUri.Parse($"at:space/{AuthorityDid}/com.atmoboards.forum/default");

    private readonly AtProtoKey _authorityKey = AtProtoCrypto.GenerateP256Key();
    private readonly HttpStub _handler = new HttpStub().Fallback("""{"read":true,"write":false}""");

    public void Dispose() => _authorityKey.Dispose();

    private SpaceManagingAppClient CreateClient(
        string endpoint = "https://app.example.com", ISpaceAccountSigner? accountSigner = null, Did? serviceDid = null) =>
        new(
            new StubDidResolver().Publish(AppDid, new DidDocument
            {
                Id = AppDid,
                Service = [new DidDocumentService { Id = "#forum", Type = "BulletinManagingApp", Endpoint = endpoint }],
            }),
            new ServiceAuthGenerator(serviceDid ?? AuthorityDid, serviceDid is null ? _authorityKey : AtProtoCrypto.GenerateP256Key()),
            new HttpClient(_handler),
            accountSigner);

    private Task<VerifiedServiceAuth> VerifyCallerAsync(string audience) =>
        new ServiceAuthVerifier(new StubDidResolver().PublishAccount(AuthorityDid, _authorityKey), new InMemoryJtiReplayStore())
            .VerifyAsync(_handler.Last.Headers.Authorization!.Parameter!, [audience], Nsid.Parse(SpaceNsids.CheckAccess));

    [Fact]
    public async Task CheckAccessAsync_SendsTheSpaceTheAccountAndTheAttestedClient()
    {
        var access = await CreateClient().CheckAccessAsync(ManagingApp, Space, UserDid, ClientId);

        Assert.Equal((true, false), (access.Read, access.Write));
        _handler.AssertGet("com.atproto.managedspace.checkAccess", $"space={Space}&repo={UserDid}&clientId={ClientId}");
        Assert.Equal("app.example.com", _handler.Last.Uri.Host);
    }

    [Fact]
    public async Task CheckAccessAsync_WithoutAnAccountOrAttestation_OmitsBoth()
    {
        await CreateClient().CheckAccessAsync(ManagingApp, Space, null, null);

        _handler.AssertGet(SpaceNsids.CheckAccess, $"space={Space}");
    }

    [Fact]
    public async Task CheckAccessAsync_IsSignedByTheAuthority_ForTheServiceReferenceAsThePolicyNamesIt()
    {
        // A managing app verifies `aud` against its own service identifier, fragment and all.
        await CreateClient().CheckAccessAsync(ManagingApp, Space, UserDid, null);

        Assert.Equal(AuthorityDid, (await VerifyCallerAsync(ManagingApp)).Issuer);
    }

    [Fact]
    public async Task CheckAccessAsync_OnAHostServingTheAuthoritysAccount_SignsWithTheAccountsKey()
    {
        var signer = new TestAccountSigner().Add(AuthorityDid, _authorityKey);
        var client = CreateClient(accountSigner: signer, serviceDid: Did.Parse("did:web:pds.example.com"));

        await client.CheckAccessAsync(ManagingApp, Space, UserDid, null);

        Assert.Equal(AuthorityDid, (await VerifyCallerAsync(ManagingApp)).Issuer);
        Assert.Equal([AuthorityDid], signer.Requests);
    }

    [Theory]
    [InlineData("""{"error":"InternalError"}""", HttpStatusCode.InternalServerError)]
    [InlineData("""{"error":"InvalidRequest"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"read":true}""", HttpStatusCode.OK)] // both are required: a guess would grant or refuse
    [InlineData("""{"read":"yes","write":true}""", HttpStatusCode.OK)]
    [InlineData("null", HttpStatusCode.OK)]
    [InlineData("<html>", HttpStatusCode.OK)]
    public async Task CheckAccessAsync_AnswerThatDecidesNothing_IsAnUpstreamFailure(string body, HttpStatusCode status)
    {
        _handler.Fallback(_ => HttpStub.JsonResponse(body, status));

        await AssertNoAnswerAsync(CreateClient());
    }

    [Theory]
    [InlineData("https://app.example.com/?tenant=1")]
    [InlineData("https://app.example.com/#frag")]
    [InlineData("app.example.com")]
    public async Task CheckAccessAsync_UnusableEndpoint_IsAnUpstreamFailure(string endpoint)
    {
        await AssertNoAnswerAsync(CreateClient(endpoint));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task CheckAccessAsync_UnresolvableOrUnreachableApp_IsAnUpstreamFailure()
    {
        await AssertNoAnswerAsync(CreateClient(), "did:web:nowhere.example.com#forum");
        await AssertNoAnswerAsync(CreateClient(), AppDid + "#other");

        _handler.Fallback(_ => throw new HttpRequestException("connection refused"));
        await AssertNoAnswerAsync(CreateClient());
    }

    private static async Task AssertNoAnswerAsync(SpaceManagingAppClient client, string? managingApp = null)
    {
        var ex = await Assert.ThrowsAsync<XrpcException>(() => client.CheckAccessAsync(managingApp ?? ManagingApp, Space, UserDid, null));

        Assert.Equal((XrpcErrors.UpstreamFailure, HttpStatusCode.BadGateway), (ex.Error, ex.StatusCode));
    }
}
