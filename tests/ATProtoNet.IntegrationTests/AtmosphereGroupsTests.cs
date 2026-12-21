using ATProtoNet.Auth.OAuth;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Org.Atgrp;
using ATProtoNet.Spaces;

namespace ATProtoNet.IntegrationTests;

/// <summary>
/// Atmosphere Groups against the reference group host, beside the test PDS: an app starts a group for
/// a founder and gets a session as the group, the group makes a space under its roles, a person on the
/// PDS asks to join through their PDS, is admitted, and writes in the space. run.sh starts the host
/// (see docs/testing-spaces.md); its accounts and the group's DID live on the test network's PLC.
/// </summary>
[Collection("Spaces")]
public sealed class AtmosphereGroupsTests(SpaceNetworkFixture fixture)
{
    // A loopback client: the host reads its metadata from the client_id, the scope included, and makes
    // groups for any client (PROVISIONING_CLIENTS=*).
    private static readonly string Scope = string.Join(' ',
        "atproto",
        $"space:{SpaceNetworkFixture.SpaceType}?collection=*&manage=create&manage=update&manage=delete",
        "space:org.atgrp.members?collection=org.atgrp.membership");

    private static readonly string ClientId =
        "http://localhost?redirect_uri=" + Uri.EscapeDataString("http://127.0.0.1/callback") + "&scope=" + Uri.EscapeDataString(Scope);

    private static OAuthClient OAuth() => new(new OAuthOptions
    {
        ClientMetadata = new OAuthClientMetadata
        {
            ClientId = ClientId,
            RedirectUris = ["http://127.0.0.1/callback"],
            Scope = Scope,
        },
        Scope = Scope,
        AllowPrivateNetworks = true,
        IdentityResolver = IdentityResolver.CreateDefault(new IdentityResolverOptions
        {
            PlcDirectoryUrl = new Uri(TestConfig.PlcUrl),
            AllowPrivateNetworks = true,
        }),
    });

    [RequiresFact(IntegrationRequirement.Groups)]
    public async Task AGroupAnAppStarts_OwnsASpaceItsMembersWriteIn()
    {
        var hostUrl = new Uri(TestConfig.GroupHostUrl);
        var host = await AtmosphereGroupHost.DescribeAsync(hostUrl);
        var founder = await fixture.CreateActorAsync("founder");
        var bob = await fixture.CreateActorAsync("joiner");
        using var oauth = OAuth();

        // The founder's PDS vouches for them to the host; the app gets a session as the new group.
        var serviceAuth = await founder.Client.Server.GetServiceAuthAsync(
            host.ServiceDid.Value, Nsid.Parse("org.atgrp.internal.provisionGroup"));
        var name = $"g{Guid.NewGuid():N}"[..12];
        var group = await oauth.ProvisionGroupAsync(hostUrl, serviceAuth.Token, new ProvisionGroupRequest
        {
            Handle = Handle.Parse($"{name}{TestConfig.GroupHandleDomain}"),
            DisplayName = "Integration group",
            JoinPolicy = GroupJoinPolicy.Approval,
        });

        Assert.Equal(hostUrl.GetLeftPart(UriPartial.Authority), group.Session.ServiceEndpoint.GetLeftPart(UriPartial.Authority));
        Assert.Equal(AtmosphereGroupSpaces.Members(group.Did), group.Members);
        Assert.Contains("atproto", group.Session.Scope!.Split(' '));

        // The host resolves to itself from the group's DID, as an app finds a group's host later. It is
        // on http://localhost here, which only a client of the caller's may reach.
        await Assert.ThrowsAsync<InvalidOperationException>(() => AtmosphereGroupHost.ResolveAsync(group.Did, fixture.DidResolver));
        using (var local = new HttpClient())
            Assert.Equal(host, await AtmosphereGroupHost.ResolveAsync(group.Did, fixture.DidResolver, local));

        // The session refreshes at the host, which is the group's authorization server.
        var refreshed = await oauth.RefreshAsync(group.Session);
        Assert.NotEqual(group.Session.AccessToken, refreshed.AccessToken);

        await using var asGroup = new AtProtoClient(new AtProtoClientOptions { InstanceUrl = hostUrl.AbsoluteUri, AutoRefreshSession = false });
        await asGroup.ApplySessionAsync(refreshed, oauth);

        // A space whose access comes from the group's roles.
        var space = await asGroup.Space.CreateSpaceAsync(
            SpaceNetworkFixture.SpaceType,
            new GroupSpacePolicy { Grants = [new GroupPolicyGrant { Role = GroupRoles.Member, Read = true, Write = true }] });
        try
        {
            // Bob asks through his own PDS; the group approves its members, so the request waits.
            var asked = await bob.Client.Groups.RequestJoinAsync(host, group.Did, "let me in");
            Assert.Equal(GroupJoinStatus.Pending, asked.Status);

            // The founder, an admin, sees it, also through their PDS.
            var waiting = await founder.Client.Groups.ListJoinRequestsAsync(host, group.Did);
            var request = Assert.Single(waiting.Requests);
            Assert.Equal(bob.Did, request.Member);
            Assert.Equal("let me in", request.Message);

            // The app admits him by writing his membership as the group; he confirms in his own repo.
            await asGroup.Space.PutRecordAsync(
                group.Members, group.Did, GroupMembershipRecord.Collection, RecordKey.Parse(bob.Did.Value),
                new GroupMembershipRecord { Roles = [GroupRoles.Member], CreatedAt = AtDatetime.Now() });
            await bob.Client.Space.PutRecordAsync(
                group.Members, bob.Did, GroupConfirmationRecord.Collection, GroupConfirmationRecord.Key,
                new GroupConfirmationRecord { CreatedAt = AtDatetime.Now() });

            var seen = await bob.Client.Groups.GetGroupAsync(host, group.Did);
            Assert.True(seen.Group.Viewer!.Member);
            Assert.Contains(seen.Group.Viewer.Roles, r => r.Role == GroupRoles.Member);
            var listed = Assert.Single(seen.Spaces!, s => s.Uri == space);
            Assert.True(Assert.Single(listed.Policy!.Grants).Write);

            // As a member he writes in the group's space, and the host takes his repo into its writers.
            await fixture.WriteAsync(bob, space, "hello from a member");
            var writers = await fixture.ReadWritersAsync(space, w => w.Any(x => x.Repo == bob.Did), reader: bob);
            Assert.Contains(writers, w => w.Repo == bob.Did);

            var members = new List<GroupMemberView>();
            await foreach (var member in founder.Client.Groups.EnumerateMembersAsync(host, group.Did))
                members.Add(member);
            Assert.Equal(
                new[] { founder.Did, bob.Did }.Order(),
                members.Select(m => m.Actor.Did).Order());

            await bob.Client.Groups.LeaveGroupAsync(host, group.Did);
            Assert.False((await bob.Client.Groups.GetGroupAsync(host, group.Did)).Group.Viewer!.Member);
        }
        finally
        {
            await asGroup.Space.DeleteSpaceAsync(space);
        }
    }
}
