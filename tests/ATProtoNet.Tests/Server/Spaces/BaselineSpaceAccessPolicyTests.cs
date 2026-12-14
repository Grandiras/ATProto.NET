using System.Net;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Managedspace;
using ATProtoNet.Lexicon.Com.AtProto.Memberspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using NSubstitute;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>Who the three baseline policies admit. The managing app's own call is <see cref="SpaceManagingAppClientTests"/>'.</summary>
public class BaselineSpaceAccessPolicyTests
{
    private const string ManagingApp = "did:web:forum.example#forum";
    private const string ClientId = "https://app.example.com/client-metadata.json";

    private static readonly SpaceUri Space = SpaceUri.Parse("at:space/did:plc:authority/com.example.forum/main");
    private static readonly Did Account = Did.Parse("did:plc:alice");

    private readonly InMemorySpaceManagementStore _store = new();
    private readonly ISpaceManagingAppClient _app = Substitute.For<ISpaceManagingAppClient>();

    private static SpacePolicy Policy(string name) => name switch
    {
        "personal" => new PersonalspacePolicy(),
        "members" => new MemberspacePolicy(),
        "publicRead" => new MemberspacePolicy { PublicRead = true },
        "publicWrite" => new MemberspacePolicy { PublicWrite = true },
        "apps" => new MemberspacePolicy { PublicRead = true, PublicWrite = true, AllowedApps = [ClientId] },
        "noApps" => new MemberspacePolicy { PublicRead = true, AllowedApps = [] },
        _ => new ManagedspacePolicy { ManagingApp = ManagingApp },
    };

    private Task<SpaceAccessDecision> EvaluateAsync(Did? account, SpaceAccessKind access, string? clientId = null) =>
        new BaselineSpaceAccessPolicy(_store, _app).EvaluateAsync(new SpaceAccessRequest(Space, account, clientId, access));

    [Theory]
    [InlineData(false, SpaceAccessOutcome.SpaceNotFound)]
    [InlineData(true, SpaceAccessOutcome.SpaceDeleted)]
    public async Task EvaluateAsync_NoSuchSpace_SaysWhetherItWasDeleted(bool deleted, SpaceAccessOutcome expected)
    {
        if (deleted)
        {
            await _store.CreateSpaceAsync(Space, new PersonalspacePolicy());
            await _store.DeleteSpaceAsync(Space);
        }

        Assert.Equal(expected, (await EvaluateAsync(Space.Authority, SpaceAccessKind.Read)).Outcome);
        Assert.Equal(expected, (await EvaluateAsync(Space.Authority, SpaceAccessKind.Write)).Outcome);
    }

    [Theory]
    [InlineData("personal")]
    [InlineData("members")]
    [InlineData("managed")]
    public async Task EvaluateAsync_TheAuthority_IsAdmittedWhateverThePolicySays(string policy)
    {
        await _store.CreateSpaceAsync(Space, Policy(policy));

        // Not even a member entry of its own can lock it out.
        await _store.PutMembersAsync(Space, [new SpaceMember { Did = Space.Authority, Read = false, Write = false }]);

        Assert.True((await EvaluateAsync(Space.Authority, SpaceAccessKind.Read)).IsGranted);
        Assert.True((await EvaluateAsync(Space.Authority, SpaceAccessKind.Write)).IsGranted);
        Assert.Empty(_app.ReceivedCalls());
    }

    // member: The account's "read write" entry, "" for one with neither, or null for no entry.
    [Theory]
    [InlineData("personal", null, false, false)]
    [InlineData("members", null, false, false)]
    [InlineData("members", "", false, false)]
    [InlineData("members", "read", true, false)]
    [InlineData("members", "write", false, true)]
    [InlineData("members", "read write", true, true)]
    [InlineData("publicRead", null, true, false)]
    [InlineData("publicRead", "", true, false)]
    [InlineData("publicWrite", null, false, true)]
    [InlineData("publicWrite", "read", true, false)] // excluded even though anyone else may write
    public async Task EvaluateAsync_AnotherAccount_HasTheAccessThePolicyGivesIt(string policy, string? member, bool read, bool write)
    {
        await _store.CreateSpaceAsync(Space, Policy(policy));
        if (member is not null)
            await _store.PutMembersAsync(Space, [new SpaceMember { Did = Account, Read = member.Contains("read"), Write = member.Contains("write") }]);

        // A refused read discloses nothing, not even that the space exists.
        Assert.Equal(read ? SpaceAccessOutcome.Granted : SpaceAccessOutcome.SpaceNotFound, (await EvaluateAsync(Account, SpaceAccessKind.Read)).Outcome);
        Assert.Equal(write ? SpaceAccessOutcome.Granted : SpaceAccessOutcome.AccountNotAuthorized, (await EvaluateAsync(Account, SpaceAccessKind.Write)).Outcome);
    }

    [Theory]
    [InlineData("personal", false)]
    [InlineData("members", false)]
    [InlineData("publicWrite", false)]
    [InlineData("publicRead", true)]
    public async Task EvaluateAsync_ReadNamingNoAccount_IsGrantedOnlyWhereAnyoneMayRead(string policy, bool granted)
    {
        await _store.CreateSpaceAsync(Space, Policy(policy));

        Assert.Equal(granted ? SpaceAccessOutcome.Granted : SpaceAccessOutcome.SpaceNotFound, (await EvaluateAsync(null, SpaceAccessKind.Read)).Outcome);
    }

    [Theory]
    [InlineData("apps", ClientId, true)]
    [InlineData("apps", ClientId + "/", false)]
    [InlineData("apps", null, false)]
    [InlineData("noApps", ClientId, false)]
    [InlineData("publicRead", ClientId, true)] // an attestation nothing asked for is no reason to refuse
    public async Task EvaluateAsync_AllowedApps_IsHeldAgainstTheAttestedClient(string policy, string? clientId, bool granted)
    {
        await _store.CreateSpaceAsync(Space, Policy(policy));

        var expected = granted ? SpaceAccessOutcome.Granted : SpaceAccessOutcome.AppNotAuthorized;
        Assert.Equal(expected, (await EvaluateAsync(Account, SpaceAccessKind.Read, clientId)).Outcome);
        Assert.Equal(expected, (await EvaluateAsync(Space.Authority, SpaceAccessKind.Read, clientId)).Outcome);
    }

    [Fact]
    public async Task EvaluateAsync_AllowedApps_DoesNotApplyToWrites_AndIsCheckedAfterTheAccount()
    {
        await _store.CreateSpaceAsync(Space, Policy("apps"));
        Assert.True((await EvaluateAsync(Account, SpaceAccessKind.Write)).IsGranted);

        // AppNotAuthorized would tell someone without access that the space exists.
        await _store.UpdateSpaceAsync(Space, new MemberspacePolicy { AllowedApps = [ClientId] });
        Assert.Equal(SpaceAccessOutcome.SpaceNotFound, (await EvaluateAsync(Account, SpaceAccessKind.Read)).Outcome);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task EvaluateAsync_Managedspace_TakesReadAndWriteFromTheManagingApp(bool read, bool write)
    {
        await _store.CreateSpaceAsync(Space, Policy("managed"));
        _app.CheckAccessAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(new CheckSpaceAccessResponse { Read = read, Write = write });

        Assert.Equal(read, (await EvaluateAsync(Account, SpaceAccessKind.Read, ClientId)).IsGranted);
        Assert.Equal(read, (await EvaluateAsync(null, SpaceAccessKind.Read)).IsGranted);
        Assert.Equal(write, (await EvaluateAsync(Account, SpaceAccessKind.Write)).IsGranted);

        Received.InOrder(() =>
        {
            _app.CheckAccessAsync(ManagingApp, Space, Account, ClientId, Arg.Any<CancellationToken>());
            _app.CheckAccessAsync(ManagingApp, Space, null, null, Arg.Any<CancellationToken>());
            _app.CheckAccessAsync(ManagingApp, Space, Account, null, Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task EvaluateAsync_ManagingAppThatDoesNotAnswer_IsNeitherAGrantNorARefusal()
    {
        await _store.CreateSpaceAsync(Space, Policy("managed"));
        _app.CheckAccessAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(Task.FromException<CheckSpaceAccessResponse>(
                new XrpcException(XrpcErrors.UpstreamFailure, "no answer", HttpStatusCode.BadGateway)));

        await Assert.ThrowsAsync<XrpcException>(() => EvaluateAsync(Account, SpaceAccessKind.Read));
        await Assert.ThrowsAsync<XrpcException>(() => EvaluateAsync(Account, SpaceAccessKind.Write));
    }
}
