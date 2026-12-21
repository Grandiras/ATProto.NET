using System.Text.Json;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Lexicon.Org.Atgrp;
using ATProtoNet.Serialization;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;

namespace ATProtoNet.Tests.Lexicon.Org;

/// <summary>
/// The Atmosphere Groups models and <see cref="AtmosphereGroupsClient"/>: the group policy in the
/// space policy union, role IDs, and how a call reaches the group host, proxied through the caller's
/// PDS or sent to the host directly. The fixtures follow the group host 0.15.0 Lexicons and what that
/// host answered in a local run.
/// </summary>
public sealed class AtmosphereGroupsTests : IDisposable
{
    private static readonly JsonSerializerOptions Options = AtProtoJsonDefaults.Options;

    private static readonly Did Group = Did.Parse("did:plc:hikersgroupaaaaaaaaaaaaa");
    private static readonly Did Bob = Did.Parse("did:plc:bobbbbbbbbbbbbbbbbbbbbbb");
    private static readonly AtmosphereGroupHost Host =
        new(new Uri("https://groups.example.com"), Did.Parse("did:web:groups.example.com"));

    private const string HostProxy = "did:web:groups.example.com#atgrp";

    private readonly XrpcTestClient _fixture = new();

    public void Dispose() => _fixture.Dispose();

    // ── Models ───────────────────────────────────────────────

    [Fact]
    public void GroupPolicy_ReadsAsItsOwnTypeInTheSpacePolicyUnion_AndRoundTrips()
    {
        const string json = """
            {"$type":"org.atgrp.policy","grants":[
              {"role":"board-holiday","read":true,"write":true},
              {"role":"board-holiday-admin","read":true,"write":true,
               "permissions":["space:app.example.board?collection=app.example.board.column"]}],
             "publicRead":false,"unlisted":true}
            """;

        var policy = Assert.IsType<GroupSpacePolicy>(JsonSerializer.Deserialize<SpacePolicy>(json, Options));

        Assert.True(policy.Unlisted);
        Assert.False(policy.PublicRead);
        Assert.Equal(["board-holiday", "board-holiday-admin"], policy.Grants.Select(g => g.Role));
        Assert.Null(policy.Grants[0].Permissions);
        Assert.Equal("space:app.example.board?collection=app.example.board.column", Assert.Single(policy.Grants[1].Permissions!));

        var written = JsonSerializer.SerializeToElement<SpacePolicy>(policy, Options);
        Assert.Equal("org.atgrp.policy", written.GetProperty("$type").GetString());
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(json).RootElement, written), written.ToString());
    }

    [Fact]
    public void GroupPolicy_WithOnlyItsGrants_TakesTheLexiconsDefaults()
    {
        var policy = Assert.IsType<GroupSpacePolicy>(
            JsonSerializer.Deserialize<SpacePolicy>("""{"$type":"org.atgrp.policy","grants":[{"role":"member"}]}""", Options));

        var grant = Assert.Single(policy.Grants);
        Assert.False(policy.PublicRead || policy.Unlisted || grant.Read || grant.Write);
    }

    [Theory]
    [InlineData("member", true)]
    [InlineData("board-holiday", true)]
    [InlineData("board-holiday-admin", true)]
    [InlineData("abc", true)]
    [InlineData("ab", false)]
    [InlineData("board-3n5abc", false)] // a board's TID has digits; the host refuses them in a role ID
    [InlineData("Board", false)]
    [InlineData("board_holiday", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void RoleIds_AreThreeToSixtyFourLowercaseLettersAndDashes(string? id, bool valid) =>
        Assert.Equal(valid, GroupRoles.IsValidId(id));

    [Fact]
    public void RoleIds_LongerThanSixtyFour_AreRefused()
    {
        Assert.True(GroupRoles.IsValidId(new string('a', GroupRoles.MaxIdLength)));
        Assert.False(GroupRoles.IsValidId(new string('a', GroupRoles.MaxIdLength + 1)));
    }

    [Fact]
    public void Records_WriteTheirType()
    {
        var role = JsonSerializer.SerializeToElement(
            new GroupRoleRecord { DisplayName = "Holiday board", Permissions = ["space:app.example.board"] }, Options);
        var membership = JsonSerializer.SerializeToElement(
            new GroupMembershipRecord { Roles = [GroupRoles.Member, "board-holiday"], CreatedAt = AtDatetime.Parse("2026-12-20T12:00:00.000Z") },
            Options);
        var confirmation = JsonSerializer.SerializeToElement(
            new GroupConfirmationRecord { CreatedAt = AtDatetime.Parse("2026-12-20T12:00:00.000Z") }, Options);

        Assert.Equal("org.atgrp.role", role.GetProperty("$type").GetString());
        Assert.False(role.TryGetProperty("bot", out _));
        Assert.False(role.TryGetProperty("canAssign", out _));
        Assert.Equal("org.atgrp.membership", membership.GetProperty("$type").GetString());
        Assert.Equal(["member", "board-holiday"], membership.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("org.atgrp.confirmation", confirmation.GetProperty("$type").GetString());
        Assert.Equal("self", GroupConfirmationRecord.Key.Value);
    }

    [Fact]
    public void GroupSpaces_AreTheSelfSpacesOfTheirTypes()
    {
        Assert.Equal($"at:space/{Group}/org.atgrp.meta/self", AtmosphereGroupSpaces.Meta(Group).Value);
        Assert.Equal($"at:space/{Group}/org.atgrp.members/self", AtmosphereGroupSpaces.Members(Group).Value);
        Assert.Equal($"at:space/{Bob}/org.atgrp.inbox/self", AtmosphereGroupSpaces.Inbox(Bob).Value);
    }

    [Fact]
    public void Host_ProxiesToItsAtgrpService() =>
        Assert.Equal(HostProxy, Host.Proxy);

    // ── The client ───────────────────────────────────────────

    [Fact]
    public async Task RequestJoin_GoesThroughTheCallersPds_ToTheHost()
    {
        _fixture.On("org.atgrp.requestJoin", $$"""
            {"status":"pending","request":{"member":"{{Bob}}","createdAt":"2026-12-20T12:00:00.000Z","message":"hi"} }
            """);

        var outcome = await _fixture.Client.Groups.RequestJoinAsync(Host, Group, "hi");

        _fixture.AssertPost("org.atgrp.requestJoin", $$"""{"group":"{{Group}}","message":"hi"}""", HostProxy);
        Assert.False(outcome.IsAdmitted);
        Assert.Equal(Bob, outcome.Request!.Member);
        Assert.Null(outcome.Membership);
    }

    [Fact]
    public async Task RequestJoin_WhenAdmitted_NamesTheMembership()
    {
        var membership = $"at:space/{Group}/org.atgrp.members/self/{Group}/org.atgrp.membership/{Bob}";
        _fixture.On("org.atgrp.requestJoin", $$"""
            {"status":"admitted","membership":{"uri":"{{membership}}","cid":"bafyreie5737gdxlw5i64vzichcalba3z2v5n6icifvx5xytvske7mr3hpm"} }
            """);

        var outcome = await _fixture.Client.Groups.RequestJoinAsync(Host, new RequestJoinGroupRequest { Group = Group });

        _fixture.AssertPost("org.atgrp.requestJoin", $$"""{"group":"{{Group}}"}""", HostProxy);
        Assert.True(outcome.IsAdmitted);
        Assert.Equal(membership, outcome.Membership!.Uri.Value);
    }

    [Fact]
    public async Task Calls_ToTheHostItself_AreDirect_EvenWithAClientWideProxy()
    {
        // A session the host holds (the group's own, or a host admin's) talks to it without a proxy.
        using var onHost = new XrpcTestClient("https://groups.example.com");
        onHost.Client.SetProxy("did:web:elsewhere.example.com#somewhere");
        onHost.On("org.atgrp.leaveGroup", "{}");

        await onHost.Client.Groups.LeaveGroupAsync(Host, Group);

        Assert.Null(onHost.AssertPost("org.atgrp.leaveGroup", $$"""{"group":"{{Group}}"}""").Proxy);
    }

    [Fact]
    public async Task GetGroup_ReadsRolesBindingsAndSpacesWithTheirTypedPolicy()
    {
        var board = $"at:space/{Group}/app.example.board/3n5abc";
        _fixture.On("org.atgrp.internal.getGroup", $$"""
            {"group":{"did":"{{Group}}","handle":"hikers.groups.example.com","address":"hikers",
                      "meta":"at:space/{{Group}}/org.atgrp.meta/self","members":"at:space/{{Group}}/org.atgrp.members/self",
                      "displayName":"Hikers","joinPolicy":"approval","memberCount":3,
                      "viewer":{"member":true,"roles":[{"role":"member"},{"role":"admin"}],"actions":["admit","space.create"],"accepted":true} },
             "roles":[{"key":"admin","name":"Admin"},{"key":"member","default":true},{"key":"board-holiday"}],
             "bindings":[{"role":"admin","actions":["admit"],"canAssign":[{"role":"member"}],"permissions":[{"scope":"include:org.atgrp.authManageAdmin"}]}],
             "spaces":[{"uri":"{{board}}","spaceType":"app.example.board",
                        "policy":{"$type":"org.atgrp.policy","grants":[{"role":"board-holiday","read":true,"write":true}],"unlisted":true} }]}
            """);

        var group = await _fixture.Client.Groups.GetGroupAsync(Host, Group);

        _fixture.AssertGet("org.atgrp.internal.getGroup", $"group={Group}", HostProxy);
        Assert.Equal("hikers.groups.example.com", group.Group.Handle.Value);
        Assert.Equal(GroupJoinPolicy.Approval, group.Group.JoinPolicy);
        Assert.Equal(3, group.Group.MemberCount);
        Assert.Contains(GroupActions.SpaceCreate, group.Group.Viewer!.Actions);
        Assert.Equal(["admin", "member", "board-holiday"], group.Roles!.Select(r => r.Key));
        Assert.True(group.Roles![1].Default);
        Assert.Equal("member", Assert.Single(group.Bindings!).CanAssign.Single().Role);

        var space = Assert.Single(group.Spaces!);
        Assert.Equal(board, space.Uri.Value);
        Assert.True(space.Policy!.Unlisted);
        Assert.Equal("board-holiday", Assert.Single(space.Policy.Grants).Role);
    }

    [Fact]
    public async Task EnumerateMembers_FollowsTheCursor()
    {
        _fixture.On("org.atgrp.internal.listMembers", request => HttpStub.JsonResponse(
            request.Parameters["cursor"] is null
                ? $$"""{"members":[{"actor":{"did":"{{Group}}"},"roles":[{"role":"member"}]}],"cursor":"next"}"""
                : $$"""{"members":[{"actor":{"did":"{{Bob}}","handle":"bob.test"},"roles":[{"role":"member"},{"role":"board-holiday"}]}]}"""));

        var members = new List<GroupMemberView>();
        await foreach (var member in _fixture.Client.Groups.EnumerateMembersAsync(Host, Group, pageSize: 1))
            members.Add(member);

        Assert.Equal([Group, Bob], members.Select(m => m.Actor.Did));
        Assert.Equal(["member", "board-holiday"], members[1].Roles.Select(r => r.Role));
        var pages = _fixture.To("org.atgrp.internal.listMembers").ToList();
        Assert.Equal(2, pages.Count);
        Assert.All(pages, page => Assert.Equal(HostProxy, page.Proxy));
        Assert.Equal($"group={Group}&limit=1&cursor=next", Uri.UnescapeDataString(pages[1].Query));
    }

    [Fact]
    public async Task ListMembers_SendsTheSearchAsQ()
    {
        _fixture.On("org.atgrp.internal.listMembers", """{"members":[]}""");

        await _fixture.Client.Groups.ListMembersAsync(Host, Group, query: "bo", limit: 5);

        _fixture.AssertGet("org.atgrp.internal.listMembers", $"group={Group}&q=bo&limit=5", HostProxy);
    }

    [Fact]
    public async Task JoinRequests_AreListedAndDenied()
    {
        _fixture.On("org.atgrp.listJoinRequests", $$"""
            {"requests":[{"member":"{{Bob}}","createdAt":"2026-12-20T12:00:00.000Z","actor":{"did":"{{Bob}}","handle":"bob.test"} }],"cursor":"c2"}
            """);
        _fixture.On("org.atgrp.denyJoinRequest", "{}");

        var page = await _fixture.Client.Groups.ListJoinRequestsAsync(Host, Group, limit: 10);
        await _fixture.Client.Groups.DenyJoinRequestAsync(Host, Group, Bob);

        _fixture.AssertGet("org.atgrp.listJoinRequests", $"group={Group}&limit=10", HostProxy);
        _fixture.AssertPost("org.atgrp.denyJoinRequest", $$"""{"group":"{{Group}}","member":"{{Bob}}"}""", HostProxy);
        Assert.Equal("bob.test", Assert.Single(page.Items).Actor!.Handle!.Value);
        Assert.Equal("c2", page.Cursor);
    }

    [Fact]
    public async Task CancelJoinRequest_AndAddFounder_PostTheirInputs()
    {
        _fixture.On("org.atgrp.cancelJoinRequest", "{}");
        _fixture.On("org.atgrp.internal.addFounder", "{}");

        await _fixture.Client.Groups.CancelJoinRequestAsync(Host, Group);
        await _fixture.Client.Groups.AddFounderAsync(Host, Bob);

        _fixture.AssertPost("org.atgrp.cancelJoinRequest", $$"""{"group":"{{Group}}"}""", HostProxy);
        _fixture.AssertPost("org.atgrp.internal.addFounder", $$"""{"did":"{{Bob}}"}""", HostProxy);
    }

    [Fact]
    public async Task HostErrors_SurfaceByName()
    {
        _fixture.On("org.atgrp.leaveGroup", System.Net.HttpStatusCode.BadRequest,
            """{"error":"LastConfigurer","message":"someone else must be able to configure the group first"}""");

        var error = await Assert.ThrowsAsync<XrpcException>(() => _fixture.Client.Groups.LeaveGroupAsync(Host, Group));

        Assert.Equal(AtmosphereGroupErrors.LastConfigurer, error.Error);
    }

    [Fact]
    public async Task Describe_ReadsTheHostsServiceDid()
    {
        using var stub = new HttpStub();
        stub.On("com.atproto.server.describeServer", """{"did":"did:web:groups.example.com","availableUserDomains":[".groups.example.com"]}""");
        using var http = new HttpClient(stub, disposeHandler: false);

        var host = await AtmosphereGroupHost.DescribeAsync(new Uri("https://groups.example.com"), http);

        Assert.Equal(Host, host);
        Assert.Equal("https://groups.example.com/xrpc/com.atproto.server.describeServer", stub.Last.Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Resolve_AsksThePdsTheGroupsDidDocumentNames()
    {
        using var stub = new HttpStub();
        stub.On("com.atproto.server.describeServer", """{"did":"did:web:groups.example.com","availableUserDomains":[]}""");
        using var http = new HttpClient(stub, disposeHandler: false);

        var host = await AtmosphereGroupHost.ResolveAsync(Group, GroupAt("https://groups.example.com"), http);

        Assert.Equal(Host, host);
    }

    // The host's URL comes from a DID document anyone can write, so without a client of the caller's
    // it is reached as identity hosts are: https only, and never at a private or loopback address.
    [Fact]
    public async Task Resolve_WithTheDefaultClient_RefusesAHostThatIsNotHttps()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AtmosphereGroupHost.ResolveAsync(Group, GroupAt("http://groups.example.com")));

        Assert.Contains("not https", error.Message);
    }

    [Theory]
    [InlineData("https://127.0.0.1:9/")]
    [InlineData("https://10.0.0.1:9/")]
    [InlineData("https://169.254.169.254/")]
    public async Task Resolve_WithTheDefaultClient_RefusesAPrivateAddress(string pds)
    {
        var error = await Record.ExceptionAsync(() => AtmosphereGroupHost.ResolveAsync(Group, GroupAt(pds)));

        Assert.NotNull(error);
        Assert.IsAssignableFrom<HttpRequestException>(error);
    }

    private static StubDidResolver GroupAt(string pds)
    {
        var document = JsonSerializer.Deserialize<DidDocument>($$"""
            {"id":"{{Group}}","service":[{"id":"#atproto_pds","type":"AtprotoPersonalDataServer","serviceEndpoint":"{{pds}}"}]}
            """, Options)!;
        return new StubDidResolver((_, _) => Task.FromResult(document));
    }
}
