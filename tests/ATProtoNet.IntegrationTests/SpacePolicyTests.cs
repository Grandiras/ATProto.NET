using System.Text.Json;
using System.Text.Json.Serialization;
using ATProtoNet.Crypto;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Managedspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server;
using ATProtoNet.Server.Authentication;
using ATProtoNet.Server.Xrpc;
using ATProtoNet.Spaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ATProtoNet.IntegrationTests;

/// <summary>
/// Who a real authority admits under each of the three baseline policies, whose writes it tracks, and how
/// the SDK reports a refusal.
/// </summary>
[Collection("Spaces")]
public class SpacePolicyTests(SpaceNetworkFixture fixture)
{
    private const string AllowedApp = "https://app.example.com/client-metadata.json";

    // ── Managing a space ─────────────────────────────────────

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task CreateSpaceAsync_KeysTheSpaceByATidAndRefusesADuplicate()
    {
        var client = fixture.Authority.Client.Space;
        var space = await client.CreateSpaceAsync(SpaceNetworkFixture.SpaceType, new PersonalspacePolicy());

        Assert.Equal(fixture.Authority.Did, space.Authority);
        Assert.Equal(SpaceNetworkFixture.SpaceType, space.SpaceType);
        Assert.True(Tid.TryParse(space.Skey.Value, out _));

        var refusal = await Assert.ThrowsAnyAsync<XrpcException>(
            () => client.CreateSpaceAsync(SpaceNetworkFixture.SpaceType, new MemberspacePolicy(), space.Skey));
        Assert.Equal(SpaceErrors.SpaceAlreadyExists, refusal.Error);

        await client.DeleteSpaceAsync(space);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task UpdateSpaceAsync_ReplacesThePolicyWholesaleAndKeepsTheMembers()
    {
        var space = await fixture.CreateSpaceAsync(
            "policy-update", new MemberspacePolicy { PublicWrite = true, AllowedApps = [AllowedApp] }, [fixture.Member]);

        await fixture.Authority.Client.Space.UpdateSpaceAsync(space, new MemberspacePolicy { PublicRead = true });

        var policy = Assert.IsType<MemberspacePolicy>((await fixture.Authority.Client.Space.GetSpaceAsync(space)).Policy);
        Assert.True(policy.PublicRead);
        Assert.False(policy.PublicWrite);
        Assert.Null(policy.AllowedApps);
        Assert.Equal(fixture.Member.Did, Assert.Single(await MembersAsync(space)).Did);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task UpdateSpaceAsync_ToAnotherKindOfPolicy_DiscardsTheMemberList()
    {
        var space = await fixture.CreateSpaceAsync("policy-migrate", members: [fixture.Member]);

        await fixture.Authority.Client.Space.UpdateSpaceAsync(space, new PersonalspacePolicy());
        var mismatch = await Assert.ThrowsAnyAsync<XrpcException>(() => fixture.Authority.Client.Memberspace.ListMembersAsync(space));
        Assert.Equal(SpaceErrors.PolicyMismatch, mismatch.Error);

        await fixture.Authority.Client.Space.UpdateSpaceAsync(space, new MemberspacePolicy());
        Assert.Empty(await MembersAsync(space));
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task UpdateSpaceAsync_ToAPolicyTheHostDoesNotImplement_IsRefused()
    {
        var space = await fixture.CreateSpaceAsync("policy-unsupported");
        using var raw = JsonDocument.Parse("""{"$type":"com.atprotonet.test.policy"}""");

        var refusal = await Assert.ThrowsAnyAsync<XrpcException>(() => fixture.Authority.Client.Space.UpdateSpaceAsync(
            space, new UnknownSpacePolicy("com.atprotonet.test.policy", raw.RootElement)));

        Assert.Equal(SpaceErrors.UnsupportedPolicy, refusal.Error);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ManagementMethods_AreRefusedToAnyoneButTheAuthority()
    {
        var space = await fixture.CreateSpaceAsync("policy-not-yours", members: [fixture.Member]);
        var member = fixture.Member.Client;

        await Assert.ThrowsAnyAsync<XrpcException>(() => member.Space.GetSpaceAsync(space));
        await Assert.ThrowsAnyAsync<XrpcException>(() => member.Space.UpdateSpaceAsync(space, new PersonalspacePolicy()));
        await Assert.ThrowsAnyAsync<XrpcException>(() => member.Space.DeleteSpaceAsync(space));
        await Assert.ThrowsAnyAsync<XrpcException>(() => member.Memberspace.ListMembersAsync(space));

        Assert.IsType<MemberspacePolicy>((await fixture.Authority.Client.Space.GetSpaceAsync(space)).Policy);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ListSpacesAsync_ListsSpacesOwnedOrWrittenTo_NotMembershipAlone()
    {
        var written = await fixture.CreateSpaceAsync("list-written", members: [fixture.Member]);
        var memberOnly = await fixture.CreateSpaceAsync("list-member-only", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, written, "now I hold a repo here");

        var listed = new List<SpaceView>();
        string? cursor = null;
        do
        {
            var page = await fixture.Member.Client.Space.ListSpacesAsync(
                SpaceNetworkFixture.SpaceType, fixture.Authority.Did, limit: 2, cursor);
            listed.AddRange(page.Spaces);
            cursor = page.Cursor;
        }
        while (cursor is not null);

        var view = Assert.Single(listed, view => view.Space == written);
        var commit = (await fixture.Member.Client.Space.GetLatestCommitAsync(written, fixture.Member.Did)).Commit;
        Assert.Equal(commit.Rev, view.RepoRev);
        Assert.Equal(commit.Data, view.Data);
        Assert.Null(view.SpaceRev);
        Assert.DoesNotContain(listed, view => view.Space == memberOnly);
    }

    // ── memberspace ──────────────────────────────────────────

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task PutMembersAsync_ReplacesBothFlags()
    {
        var space = await fixture.CreateSpaceAsync("policy-put");

        await fixture.PutMembersAsync(space, (fixture.Member, true, false), (fixture.Outsider, true, true));
        await fixture.PutMembersAsync(space, (fixture.Member, false, true));

        var members = await MembersAsync(space, pageSize: 1);
        Assert.Equal(2, members.Count);
        var member = Assert.Single(members, m => m.Did == fixture.Member.Did);
        Assert.False(member.Read);
        Assert.True(member.Write);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task Memberspace_HidesItselfFromANonMemberAndFromARequestForNoAccount()
    {
        var space = await fixture.CreateSpaceAsync("policy-members", members: [fixture.Member]);

        Assert.Equal(SpaceErrors.SpaceNotFound, await RefusalAsync(fixture.Outsider, space));
        Assert.Equal(SpaceErrors.SpaceNotFound, await RefusalAsync(null, space));
        Assert.Null(await RefusalAsync(fixture.Member, space));

        // The authority is admitted without being on the list.
        Assert.Null(await RefusalAsync(fixture.Authority, space));
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task PublicRead_AdmitsARequestForNoAccount()
    {
        var space = await fixture.CreateSpaceAsync("policy-public", new MemberspacePolicy { PublicRead = true });
        await fixture.WriteAsync(fixture.Authority, space, "for anyone");

        Assert.Null(await RefusalAsync(fixture.Outsider, space));

        await using var provider = fixture.CreateProvider(actor: null);
        using var reader = await provider.CreateReaderForRepoAsync(space, fixture.Authority.Did);
        Assert.Single((await reader.Space.ListRecordsAsync(space, fixture.Authority.Did)).Records);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task RemovingAMember_StopsTheNextCredential()
    {
        var space = await fixture.CreateSpaceAsync("policy-revoke", members: [fixture.Member]);
        await using var provider = fixture.CreateProvider(fixture.Member);
        await provider.GetCredentialAsync(space);

        await fixture.Authority.Client.Memberspace.RemoveMembersAsync(space, [fixture.Member.Did]);

        var refusal = await Assert.ThrowsAsync<SpaceCredentialException>(() => provider.GetCredentialAsync(space, forceRenew: true));
        Assert.Equal(SpaceErrors.SpaceNotFound, refusal.Error);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task AllowedApps_RefusesAnAppThatDoesNotAttest_EvenWhereAnyoneMayRead()
    {
        var space = await fixture.CreateSpaceAsync(
            "policy-app", new MemberspacePolicy { PublicRead = true, AllowedApps = [AllowedApp] });

        Assert.Equal(SpaceErrors.AppNotAuthorized, await RefusalAsync(fixture.Member, space));
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ClientAttestation_IsAddressedToTheSpaceHostAndVerified()
    {
        var space = await fixture.CreateSpaceAsync(
            "policy-attest", new MemberspacePolicy { PublicRead = true, AllowedApps = [AllowedApp] });
        string? audience = null;

        // Signed by a key the client never published, so a host that verifies it must refuse it.
        using var key = AtProtoCrypto.GenerateP256Key();
        await using var provider = fixture.CreateProvider(fixture.Member, new SpaceCredentialOptions
        {
            ClientAttestationFactory = (aud, _) =>
            {
                audience = aud;
                return Task.FromResult(SpaceTokens.Create(
                    SpaceTokenType.ClientAttestation, AllowedApp, AllowedApp, key, audience: aud, keyId: "key-1"));
            },
        });

        var refusal = await Assert.ThrowsAsync<SpaceCredentialException>(() => provider.GetCredentialAsync(space));

        Assert.Equal(SpaceErrors.InvalidClientAttestation, refusal.Error);
        Assert.Equal($"{fixture.Authority.Did}#atproto_pds", audience);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task AReaderWithoutWriteAccess_StaysOutOfTheWriterSet()
    {
        var space = await fixture.CreateSpaceAsync("policy-read-only");
        await fixture.PutMembersAsync(space, (fixture.Member, true, false));
        Assert.Null(await RefusalAsync(fixture.Member, space));

        // Nothing stops the member writing to their own repo. The authority's own write, reported after it,
        // is what says the member's report has had its chance.
        await fixture.WriteAsync(fixture.Member, space, "read-only member");
        await fixture.WriteAsync(fixture.Authority, space, "authority");

        var writers = await fixture.ReadWritersAsync(space, writers => writers.Any(w => w.Repo == fixture.Authority.Did));
        Assert.Equal(fixture.Authority.Did, Assert.Single(writers).Repo);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task AWriterWithoutReadAccess_IsTrackedButRefusedACredential()
    {
        var space = await fixture.CreateSpaceAsync("policy-write-only");
        await fixture.PutMembersAsync(space, (fixture.Member, false, true));

        Assert.Equal(SpaceErrors.SpaceNotFound, await RefusalAsync(fixture.Member, space));

        await fixture.WriteAsync(fixture.Member, space, "write-only member");
        Assert.Equal(fixture.Member.Did, Assert.Single(await fixture.ReadWritersAsync(space, writers => writers.Count == 1)).Repo);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task PublicWrite_TracksANonMemberButNotAMemberWithoutWriteAccess()
    {
        var space = await fixture.CreateSpaceAsync("policy-public-write", new MemberspacePolicy { PublicWrite = true });
        await fixture.PutMembersAsync(space, (fixture.Member, true, false));

        await fixture.WriteAsync(fixture.Member, space, "muted");
        await fixture.WriteAsync(fixture.Outsider, space, "never a member");

        var writers = await fixture.ReadWritersAsync(space, writers => writers.Any(w => w.Repo == fixture.Outsider.Did));
        Assert.Equal(fixture.Outsider.Did, Assert.Single(writers).Repo);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task PublishPolicyAndMembers_LetAReaderSeeBothInTheAuthoritysRepo()
    {
        var space = await fixture.CreateSpaceAsync(
            "policy-publish", new MemberspacePolicy { PublishPolicy = true, PublishMembers = true }, [fixture.Member]);

        await using var provider = fixture.CreateProvider(fixture.Member);
        using var reader = await provider.CreateReaderForRepoAsync(space, space.Authority);

        var policy = await reader.Space.GetRecordAsync(
            space, space.Authority, Nsid.Parse("com.atproto.space.policy"), RecordKey.Self);
        Assert.Equal(
            "com.atproto.memberspace.policy", policy.Value.GetProperty("policy").GetProperty("$type").GetString());

        var member = await reader.Space.GetRecordAsync(
            space, space.Authority, Nsid.Parse("com.atproto.memberspace.member"), RecordKey.Parse(fixture.Member.Did.Value));
        Assert.True(member.Value.GetProperty("read").GetBoolean());
        Assert.True(member.Value.GetProperty("write").GetBoolean());
    }

    // ── The writer set ───────────────────────────────────────

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task RevokingWriteAccess_ListsTheRepoAsRemoved()
    {
        var space = await fixture.CreateSpaceAsync("writer-revoke", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, space, "a writer for now");
        var before = Assert.Single(await fixture.ReadWritersAsync(space, writers => writers.Count == 1));
        Assert.IsType<SpaceRepoWrite>(before);

        await fixture.PutMembersAsync(space, (fixture.Member, true, false));

        var after = Assert.Single(await fixture.ReadWritersAsync(space, writers => writers.SingleOrDefault() is SpaceRepoRemoved));
        Assert.IsType<SpaceRepoRemoved>(after);
        Assert.Equal(fixture.Member.Did, after.Repo);
        Assert.True(after.SpaceRev.CompareTo(before.SpaceRev) > 0);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task RemoveWriterAsync_HoldsUntilTheAccountWritesAgain()
    {
        var space = await fixture.CreateSpaceAsync("writer-remove", new MemberspacePolicy { PublicWrite = true });
        await fixture.WriteAsync(fixture.Outsider, space, "one");
        await fixture.ReadWritersAsync(space, writers => writers.Count == 1);

        await fixture.Authority.Client.Space.RemoveWriterAsync(space, fixture.Outsider.Did);
        Assert.IsType<SpaceRepoRemoved>(
            Assert.Single(await fixture.ReadWritersAsync(space, writers => writers.SingleOrDefault() is SpaceRepoRemoved)));

        await fixture.WriteAsync(fixture.Outsider, space, "two");
        Assert.IsType<SpaceRepoWrite>(
            Assert.Single(await fixture.ReadWritersAsync(space, writers => writers.SingleOrDefault() is SpaceRepoWrite)));
    }

    // ── personalspace and managedspace ───────────────────────

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task Personalspace_IsItsAuthoritysAlone()
    {
        var space = await fixture.CreateSpaceAsync("policy-personal", new PersonalspacePolicy());

        Assert.Null(await RefusalAsync(fixture.Authority, space));
        Assert.Equal(SpaceErrors.SpaceNotFound, await RefusalAsync(fixture.Member, space));

        await fixture.WriteAsync(fixture.Member, space, "not part of it");
        await fixture.WriteAsync(fixture.Authority, space, "part of it");
        var writers = await fixture.ReadWritersAsync(space, writers => writers.Any(w => w.Repo == fixture.Authority.Did));
        Assert.Equal(fixture.Authority.Did, Assert.Single(writers).Repo);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task Managedspace_AsksTheManagingApp()
    {
        var url = SpaceNetworkFixture.NextLocalUrl();
        using var key = AtProtoCrypto.GenerateP256Key();
        var did = await fixture.RegisterDidAsync(key, url, services: ("test_forum", "TestForum", url));
        var managingApp = $"{did}#test_forum";

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrelCore().UseUrls(url);
        builder.Services.AddSingleton(new AccessList(fixture.Member.Did));
        builder.Services.AddAtProtoIdentity(options =>
        {
            options.PlcDirectoryUrl = new Uri(TestConfig.PlcUrl);
            options.AllowPrivateNetworks = true;
        });
        builder.Services.AddAuthentication().AddAtProtoServiceAuth(options => options.Audiences.Add(managingApp));
        builder.Services.AddAuthorization();
        builder.Services.AddXrpcEndpoint<CheckAccessEndpoint>();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapXrpcEndpoints().RequireServiceAuth();
        await app.StartAsync();

        var space = await fixture.CreateSpaceAsync("policy-managed", new ManagedspacePolicy { ManagingApp = managingApp });

        Assert.Null(await RefusalAsync(fixture.Member, space));
        Assert.Equal(SpaceErrors.SpaceNotFound, await RefusalAsync(fixture.Outsider, space));

        var asked = app.Services.GetRequiredService<AccessList>().Asked;
        Assert.Contains((fixture.Authority.Did, space, fixture.Member.Did), asked);
        Assert.Contains((fixture.Authority.Did, space, fixture.Outsider.Did), asked);
    }

    // What a managing app decides by: the one account it lets in, and who asked it about whom.
    private sealed record AccessList(Did Reader)
    {
        public System.Collections.Concurrent.ConcurrentBag<(Did Caller, SpaceUri Space, Did? Repo)> Asked { get; } = [];
    }

    private sealed class CheckAccessParameters
    {
        [JsonPropertyName("space")] public required SpaceUri Space { get; init; }

        [JsonPropertyName("repo")] public Did? Repo { get; init; }

        [JsonPropertyName("clientId")] public string? ClientId { get; init; }
    }

    private sealed class CheckAccessEndpoint(AccessList list) : IXrpcQuery<CheckAccessParameters, CheckSpaceAccessResponse>
    {
        public static Nsid Nsid { get; } = Nsid.Parse("com.atproto.managedspace.checkAccess");

        public Task<CheckSpaceAccessResponse> HandleAsync(
            CheckAccessParameters parameters, HttpContext context, CancellationToken cancellationToken = default)
        {
            list.Asked.Add((Did.Parse(context.User.Identity!.Name!), parameters.Space, parameters.Repo));
            return Task.FromResult(new CheckSpaceAccessResponse { Read = parameters.Repo == list.Reader, Write = false });
        }
    }

    private async Task<IReadOnlyList<Lexicon.Com.AtProto.Memberspace.SpaceMember>> MembersAsync(SpaceUri space, int? pageSize = null)
    {
        var members = new List<Lexicon.Com.AtProto.Memberspace.SpaceMember>();
        await foreach (var member in fixture.Authority.Client.Memberspace.EnumerateMembersAsync(space, pageSize))
            members.Add(member);
        return members;
    }

    // The error the authority refuses the actor a credential with, or null when it does not.
    private async Task<string?> RefusalAsync(SpaceActor? actor, SpaceUri space)
    {
        await using var provider = fixture.CreateProvider(actor);
        try
        {
            await provider.GetCredentialAsync(space);
            return null;
        }
        catch (SpaceCredentialException ex)
        {
            return ex.Error ?? ex.Message;
        }
    }
}
