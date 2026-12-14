using System.Net;
using System.Text.Json;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Memberspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;
using static ATProtoNet.Tests.Server.Spaces.SpaceTestServer;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>
/// The methods a space's authority manages it with, which are authenticated with the account's own
/// session rather than with a space credential.
/// </summary>
public class SpaceManagementEndpointTests : IAsyncLifetime
{
    private const string MemberspaceType = "com.atproto.memberspace.policy";

    private SpaceTestServer _server = null!;

    public async ValueTask InitializeAsync() => _server = await StartAsync();

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private Task<HttpResponseMessage> CreateAsync(string policy, string? skey = "default") =>
        PostJsonAsync(SpaceNsids.CreateSpace, $$"""{"spaceType":"com.atmoboards.forum","policy":{{policy}}{{(skey is null ? "" : $",\"skey\":\"{skey}\"")}}}""");

    private Task<HttpResponseMessage> PostJsonAsync(string nsid, string json)
    {
        _server.Caller.Did = Authority.Value;
        return _server.PostRawAsync(nsid, json);
    }

    private Task<HttpResponseMessage> GetAsync(string nsid, SpaceUri space, Did? caller = null)
    {
        _server.Caller.Did = (caller ?? Authority).Value;
        return _server.Client.GetAsync(Url(nsid, ("space", space.Value)));
    }

    private Task<HttpResponseMessage> PutMembersAsync(SpaceUri space, params SpaceMember[] members) =>
        _server.PostAsync(SpaceNsids.PutMembers, new PutSpaceMembersRequest { Space = space, Members = members });

    private Task<HttpResponseMessage> RemoveMembersAsync(SpaceUri space, params Did[] dids) =>
        _server.PostAsync(SpaceNsids.RemoveMembers, new RemoveSpaceMembersRequest { Space = space, Dids = dids });

    private async Task<string> PolicyAsync(SpaceUri space)
    {
        using var response = await SucceedsAsync(GetAsync(SpaceNsids.GetSpace, space));
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(space.Value, body.GetProperty("space").GetString());
        return body.GetProperty("policy").GetRawText();
    }

    private async Task<IEnumerable<(Did, bool, bool)>> MembersAsync(SpaceUri space)
    {
        using var response = await SucceedsAsync(GetAsync(SpaceNsids.ListMembers, space));
        return (await ReadAsync<ListSpaceMembersResponse>(response)).Members.Select(m => (m.Did, m.Read, m.Write));
    }

    private static void AssertJson(string expected, string actual) =>
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(expected).RootElement, JsonDocument.Parse(actual).RootElement), $"expected {expected}\nactual   {actual}");

    // ── createSpace, updateSpace, getSpace ────────────────────

    [Fact]
    public async Task CreateSpace_AnchorsTheSpaceOnTheCallersDid_KeyedByATidByDefault()
    {
        using var named = await SucceedsAsync(CreateAsync("""{"$type":"com.atproto.personalspace.policy"}"""));
        using var generated = await SucceedsAsync(CreateAsync("""{"$type":"com.atproto.personalspace.policy"}""", skey: null));

        Assert.Equal($"at:space/{Authority}/com.atmoboards.forum/default", (await ReadAsync<SpaceReference>(named)).Space.Value);
        Assert.True(Tid.TryParse((await ReadAsync<SpaceReference>(generated)).Space.Skey.Value, out _));
    }

    [Fact]
    public async Task CreateSpace_Twice_AnswersSpaceAlreadyExists()
    {
        await SucceedsAsync(CreateAsync("""{"$type":"com.atproto.personalspace.policy"}"""));

        await RefusedAsync(SpaceErrors.SpaceAlreadyExists, CreateAsync($$"""{"$type":"{{MemberspaceType}}"}"""));

        AssertJson("""{"$type":"com.atproto.personalspace.policy"}""", await PolicyAsync(SpaceNamed("default")));
    }

    [Fact]
    public async Task CreateSpace_ByAnAccountThisServiceIsNotTheAuthorityFor_IsRefused()
    {
        // The service answers for the spaces of one DID. One created under another's would be accepted
        // here and then answer SpaceNotFound to every request for a credential.
        await RefusedAsync(SpaceErrors.NotAuthorized, _server.PostAsync(
            SpaceNsids.CreateSpace, new { spaceType = "com.atmoboards.forum", policy = new Dictionary<string, string> { ["$type"] = MemberspaceType } }, caller: Member));
    }

    [Theory]
    [InlineData("""{"policy":{"$type":"com.atproto.personalspace.policy"}}""")]
    [InlineData("""{"spaceType":"com.atmoboards.forum"}""")]
    [InlineData("""{"spaceType":"com.atmoboards.forum","policy":null}""")]
    [InlineData("""{"spaceType":"com.atmoboards.forum","policy":{}}""")]
    [InlineData("""{"spaceType":"not an nsid","policy":{"$type":"com.atproto.personalspace.policy"}}""")]
    [InlineData("""{"spaceType":"com.atmoboards.forum","skey":"a/b","policy":{"$type":"com.atproto.personalspace.policy"}}""")]
    public async Task CreateSpace_WithAFieldMissingOrMalformed_IsARequestError(string body)
    {
        await RefusedAsync(XrpcErrors.InvalidRequest, PostJsonAsync(SpaceNsids.CreateSpace, body), HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("""{"$type":"com.example.whatever"}""", SpaceErrors.UnsupportedPolicy)]
    [InlineData("""{"$type":"com.atproto.memberspace.policy","publishPolicy":true}""", SpaceErrors.UnsupportedPolicy)]
    [InlineData("""{"$type":"com.atproto.memberspace.policy","publishMembers":true}""", SpaceErrors.UnsupportedPolicy)]
    [InlineData("""{"$type":"com.atproto.managedspace.policy","managingApp":"did:web:example.com#forum","publishPolicy":true}""", SpaceErrors.UnsupportedPolicy)]
    [InlineData("""{"$type":"com.atproto.managedspace.policy","managingApp":"did:web:example.com"}""", XrpcErrors.InvalidRequest)]
    [InlineData("""{"$type":"com.atproto.managedspace.policy","managingApp":"did:web:example.com#"}""", XrpcErrors.InvalidRequest)]
    [InlineData("""{"$type":"com.atproto.managedspace.policy","managingApp":"#forum"}""", XrpcErrors.InvalidRequest)]
    [InlineData("""{"$type":"com.atproto.managedspace.policy","managingApp":"https://example.com#forum"}""", XrpcErrors.InvalidRequest)]
    [InlineData("""{"$type":"com.atproto.managedspace.policy"}""", XrpcErrors.InvalidRequest)]
    public async Task PolicyTheHostCannotEnforce_IsRefusedRatherThanStored(string policy, string error)
    {
        var space = await _server.CreateSpaceAsync();

        await RefusedAsync(error, CreateAsync(policy, skey: "new"));
        await RefusedAsync(error, PostJsonAsync(SpaceNsids.UpdateSpace, $$"""{"space":"{{space}}","policy":{{policy}}}"""));

        Assert.Null(await _server.Spaces.GetSpaceAsync(SpaceNamed("new")));
        Assert.IsType<MemberspacePolicy>((await _server.Spaces.GetSpaceAsync(space))!.Policy);
    }

    [Fact]
    public async Task UpdateSpace_ReplacesThePolicyWholesale_AndGetSpaceFillsInTheDefaults()
    {
        await SucceedsAsync(CreateAsync($$"""{"$type":"{{MemberspaceType}}","publicRead":true,"allowedApps":["{{ClientId}}"]}"""));
        var space = SpaceNamed("default");
        AssertJson(
            $$"""{"$type":"{{MemberspaceType}}","publicRead":true,"publicWrite":false,"allowedApps":["{{ClientId}}"],"publishPolicy":false,"publishMembers":false}""",
            await PolicyAsync(space));

        await SucceedsAsync(PostJsonAsync(SpaceNsids.UpdateSpace, $$"""{"space":"{{space}}","policy":{"$type":"{{MemberspaceType}}","publicWrite":true} }"""));
        AssertJson(
            $$"""{"$type":"{{MemberspaceType}}","publicRead":false,"publicWrite":true,"publishPolicy":false,"publishMembers":false}""",
            await PolicyAsync(space));

        await SucceedsAsync(PostJsonAsync(
            SpaceNsids.UpdateSpace, $$"""{"space":"{{space}}","policy":{"$type":"com.atproto.managedspace.policy","managingApp":"{{ManagingApp}}"} }"""));
        AssertJson($$"""{"$type":"com.atproto.managedspace.policy","managingApp":"{{ManagingApp}}","publishPolicy":false}""", await PolicyAsync(space));
    }

    [Fact]
    public async Task UpdateSpace_KeepsTheMembersAcrossAConfigurationChange_AndDiscardsThemOnMigration()
    {
        var space = await _server.CreateSpaceAsync();
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member));
        Task UpdateAsync(string policy) => SucceedsAsync(PostJsonAsync(SpaceNsids.UpdateSpace, $$"""{"space":"{{space}}","policy":{{policy}}}"""));

        await UpdateAsync($$"""{"$type":"{{MemberspaceType}}","publicRead":true}""");
        Assert.Equal([(Member, true, true)], await MembersAsync(space));

        await UpdateAsync("""{"$type":"com.atproto.personalspace.policy"}""");
        await RefusedAsync(SpaceErrors.SpaceNotFound, _server.AuthorizeAsync(space, Member));
        await UpdateAsync($$"""{"$type":"{{MemberspaceType}}"}""");
        Assert.Empty(await MembersAsync(space));
        await RefusedAsync(SpaceErrors.SpaceNotFound, _server.AuthorizeAsync(space, Member));

        // Writers stay until they are removed.
        Assert.Equal([Member], await _server.WritersAsync(space));
    }

    // ── Who may call, and on what ─────────────────────────────

    public static TheoryData<string> ManagementMethods =>
    [
        SpaceNsids.GetSpace, SpaceNsids.UpdateSpace, SpaceNsids.DeleteSpace, SpaceNsids.RemoveWriter,
        SpaceNsids.ListMembers, SpaceNsids.PutMembers, SpaceNsids.RemoveMembers,
    ];

    private Task<HttpResponseMessage> CallAsync(string method, SpaceUri space, Did? caller)
    {
        _server.Caller.Did = caller?.Value;
        return method switch
        {
            SpaceNsids.GetSpace or SpaceNsids.ListMembers => _server.Client.GetAsync(Url(method, ("space", space.Value))),
            _ => _server.PostRawAsync(method, $$"""
                {
                    "space":"{{space}}","repo":"{{Member}}","dids":["{{Member}}"],
                    "members":[{"did":"{{Stranger}}","read":true,"write":true}],"policy":{"$type":"{{MemberspaceType}}","publicRead":true}
                }
                """),
        };
    }

    [Theory]
    [MemberData(nameof(ManagementMethods))]
    public async Task AnyManagementMethod_FromAnyoneButTheAuthority_IsRefusedAndChangesNothing(string method)
    {
        var space = await _server.CreateSpaceAsync();
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member));

        await RefusedAsync(SpaceErrors.NotAuthorized, CallAsync(method, space, Member));
        await RefusedAsync(SpaceErrors.NotAuthorized, CallAsync(method, SpaceNamed("unknown"), Member)); // not even whether it exists
        await RefusedAsync(SpaceErrors.NotAuthorized, CallAsync(method, space, caller: null), HttpStatusCode.Unauthorized);

        Assert.Equal([Member], await _server.WritersAsync(space));
        Assert.Equal([(Member, true, true)], await MembersAsync(space));
        Assert.False(Assert.IsType<MemberspacePolicy>((await _server.Spaces.GetSpaceAsync(space))!.Policy).PublicRead);
    }

    [Theory]
    [MemberData(nameof(ManagementMethods))]
    public async Task AnyManagementMethod_OnASpaceThatIsNotThere_AnswersSpaceNotFound(string method)
    {
        await RefusedAsync(SpaceErrors.SpaceNotFound, CallAsync(method, SpaceNamed("unknown"), Authority));

        var deleted = await _server.CreateSpaceAsync();
        await _server.DeleteSpaceAsync(deleted);
        if (method == SpaceNsids.DeleteSpace)
            await SucceedsAsync(CallAsync(method, deleted, Authority));
        else
            await RefusedAsync(SpaceErrors.SpaceNotFound, CallAsync(method, deleted, Authority));
    }

    [Theory]
    [InlineData(SpaceNsids.ListMembers)]
    [InlineData(SpaceNsids.PutMembers)]
    [InlineData(SpaceNsids.RemoveMembers)]
    public async Task MemberMethods_UnderAnotherPolicy_AnswerPolicyMismatch(string method)
    {
        var personal = await _server.CreateSpaceAsync(new PersonalspacePolicy(), skey: "personal");
        var managed = await _server.CreateSpaceAsync(new ManagedspacePolicy { ManagingApp = ManagingApp }, skey: "managed");

        await RefusedAsync(SpaceErrors.PolicyMismatch, CallAsync(method, personal, Authority));
        await RefusedAsync(SpaceErrors.PolicyMismatch, CallAsync(method, managed, Authority));
    }

    [Fact]
    public async Task PolicyAndMemberList_AreNotForASpaceCredential()
    {
        var space = await _server.CreateSpaceAsync();
        var credential = await _server.CredentialAsync(space, Member);
        _server.Caller.Did = null;

        foreach (var method in new[] { SpaceNsids.GetSpace, SpaceNsids.ListMembers })
            await RefusedAsync(SpaceErrors.NotAuthorized, _server.GetAsync(credential, Url(method, ("space", space.Value))));
    }

    // ── Members ───────────────────────────────────────────────

    [Fact]
    public async Task PutMembers_ReplacesBothFlags_AndTakesTheLastEntryForADidListedTwice()
    {
        var space = await _server.CreateSpaceAsync();

        await SucceedsAsync(PutMembersAsync(space, Access(Stranger), Access(Member, read: false, write: false), Access(Member, read: false)));

        Assert.Equal([(Member, false, true), (Stranger, true, true)], await MembersAsync(space));
        await RefusedAsync(SpaceErrors.SpaceNotFound, _server.AuthorizeAsync(space, Member));
        await SucceedsAsync(_server.AuthorizeAsync(space, Stranger));
    }

    [Fact]
    public async Task PutMembers_TakesWriteAccessFromTheWriterSetToo_AndTellsSyncers()
    {
        var space = await _server.CreateSpaceAsync(new MemberspacePolicy(), members: [Access(Member), Access(Stranger)]);
        await _server.Writers.RecordWriteAsync(space, Member, Rev1, [1]);
        await _server.Writers.RecordWriteAsync(space, Stranger, Rev1, [1]);
        await _server.Writers.PutRegistrationAsync(space, Syncer, DateTimeOffset.UtcNow.AddMinutes(10));

        // Listed twice, and write-capable in the end: it stays.
        await SucceedsAsync(PutMembersAsync(space, Access(Member, read: false), Access(Stranger, write: false), Access(Stranger)));
        Assert.Equal([Member, Stranger], await _server.WritersAsync(space));

        await SucceedsAsync(PutMembersAsync(space, Access(Member), Access(Stranger, write: false)));
        Assert.Equal([Member], await _server.WritersAsync(space));
        Assert.Equal(Stranger, Assert.IsType<SpaceRepoRemoved>(Assert.Single(await _server.UpdatesAsync(1))).Repo);

        await RefusedAsync(SpaceErrors.NotAuthorized, _server.NotifyRepoUpdateAsync(space, Stranger, Rev2));
    }

    [Fact]
    public async Task RemoveMembers_RemovesTheirReposToo_ButOnlyThoseOfMembers()
    {
        var space = await _server.CreateSpaceAsync(new MemberspacePolicy { PublicWrite = true }, members: Access(Member));
        await _server.Writers.RecordWriteAsync(space, Member, Rev1, [1]);
        await _server.Writers.RecordWriteAsync(space, Stranger, Rev1, [1]);
        await _server.Writers.PutRegistrationAsync(space, Syncer, DateTimeOffset.UtcNow.AddMinutes(10));

        // The stranger writes by publicWrite, which a member list has no say in.
        await SucceedsAsync(RemoveMembersAsync(space, Member, Stranger, Member));

        Assert.Empty(await MembersAsync(space));
        Assert.Equal([Stranger], await _server.WritersAsync(space));
        Assert.Equal(Member, Assert.IsType<SpaceRepoRemoved>(Assert.Single(await _server.UpdatesAsync(1))).Repo);

        // And while anyone may write, so may a former member.
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member, Rev2));
        Assert.Equal([Stranger, Member], await _server.WritersAsync(space));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public async Task MemberBatches_HoldUpToAHundredEntries(int count, bool accepted)
    {
        var space = await _server.CreateSpaceAsync(new MemberspacePolicy());
        var dids = Enumerable.Range(0, count).Select(i => Did.Parse($"did:plc:member{i}")).ToArray();

        foreach (var call in new[] { () => PutMembersAsync(space, [.. dids.Select(did => Access(did))]), () => RemoveMembersAsync(space, dids) })
        {
            if (accepted)
                await SucceedsAsync(call());
            else
                await RefusedAsync(XrpcErrors.InvalidRequest, call(), HttpStatusCode.BadRequest);
        }
    }

    [Theory]
    [InlineData(SpaceNsids.PutMembers, "members", """[{"did":"did:plc:aaaaaaaaaaaaaaaaaaaaaaaa"}]""")] // the access is not to be guessed
    [InlineData(SpaceNsids.PutMembers, "members", """[{"did":"did:plc:aaaaaaaaaaaaaaaaaaaaaaaa","read":true}]""")]
    [InlineData(SpaceNsids.PutMembers, "members", """[{"did":"alice.example.com","read":true,"write":true}]""")]
    [InlineData(SpaceNsids.PutMembers, "members", "[null]")]
    [InlineData(SpaceNsids.PutMembers, "members", "null")]
    [InlineData(SpaceNsids.RemoveMembers, "dids", "[null]")]
    [InlineData(SpaceNsids.RemoveMembers, "dids", """["alice.example.com"]""")]
    public async Task MemberMethods_WithAMalformedEntry_AreARequestError(string method, string field, string value)
    {
        var space = await _server.CreateSpaceAsync();

        await RefusedAsync(XrpcErrors.InvalidRequest, PostJsonAsync(method, $$"""{"space":"{{space}}","{{field}}":{{value}}}"""), HttpStatusCode.BadRequest);
        Assert.Equal([(Member, true, true)], await MembersAsync(space));
    }

    [Fact]
    public async Task RemoveWriter_WorksUnderEveryPolicy_AndIgnoresARepoOutsideTheWriterSet()
    {
        var space = await _server.CreateSpaceAsync(new ManagedspacePolicy { ManagingApp = ManagingApp });
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member));

        await SucceedsAsync(CallAsync(SpaceNsids.RemoveWriter, space, Authority));
        Assert.Empty(await _server.WritersAsync(space));
        var rev = await _server.Writers.GetSpaceRevAsync(space);

        await SucceedsAsync(CallAsync(SpaceNsids.RemoveWriter, space, Authority));
        Assert.Equal(rev, await _server.Writers.GetSpaceRevAsync(space));
    }

    // ── deleteSpace ───────────────────────────────────────────

    [Fact]
    public async Task DeleteSpace_TellsEverySyncerOnce_LapsedOnesIncluded()
    {
        var space = await _server.CreateSpaceAsync();
        var lapsed = Syncer with { Token = "lapsed" };
        await _server.CredentialAsync(space, Member, Syncer);
        await _server.Writers.PutRegistrationAsync(space, lapsed, DateTimeOffset.UtcNow.AddMinutes(-1));
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member));
        await _server.UpdatesAsync(2);

        await _server.DeleteSpaceAsync(space);
        await _server.DeleteSpaceAsync(space);

        Assert.IsType<SpaceDeletedUpdate>((await _server.UpdatesAsync(2, Syncer))[1]);
        Assert.Equal([typeof(SpaceRegistrationExpired), typeof(SpaceDeletedUpdate)], (await _server.UpdatesAsync(2, lapsed)).Select(u => u.GetType()));
        Assert.Equal(4, _server.Notifications().Count);
        Assert.Empty(await _server.Writers.ListRegistrationsAsync(space));
        AssertJson("""{"$type":"com.atproto.space.notifySpaceUpdate#spaceDeleted"}""", _server.Outbound.Last.JsonBody.GetProperty("update").GetRawText());
    }

    [Fact]
    public async Task DeleteSpace_ThenCreatedAgain_StartsFromScratch()
    {
        var space = await _server.CreateSpaceAsync(new MemberspacePolicy { PublicRead = true, PublicWrite = true }, members: Access(Member));
        await _server.CredentialAsync(space, Member, Syncer);
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member, Rev2));
        await _server.DeleteSpaceAsync(space);
        await RefusedAsync(SpaceErrors.SpaceDeleted, _server.AuthorizeAsync(space, Authority));

        await SucceedsAsync(CreateAsync($$"""{"$type":"{{MemberspaceType}}"}"""));

        AssertJson(
            $$"""{"$type":"{{MemberspaceType}}","publicRead":false,"publicWrite":false,"publishPolicy":false,"publishMembers":false}""", await PolicyAsync(space));
        Assert.Empty(await MembersAsync(space));
        Assert.Empty(await _server.WritersAsync(space));
        Assert.Empty(await _server.Writers.ListRegistrationsAsync(space));
        await RefusedAsync(SpaceErrors.SpaceNotFound, _server.AuthorizeAsync(space, Member));

        // A member's records may still be there, at the revision they were left at.
        await SucceedsAsync(PutMembersAsync(space, Access(Member)));
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member, Rev2));
        Assert.Equal([Member], await _server.WritersAsync(space));
    }

    [Fact]
    public async Task DeleteSpace_RetriedAfterFailingHalfWay_StillTellsTheSyncers()
    {
        // The authority owes every registered syncer the notice. The store fails once, after the space
        // is marked deleted and before anyone was told, and the authority calls again.
        var space = await _server.CreateSpaceAsync();
        await _server.CredentialAsync(space, Member, Syncer);
        _server.Writers.OnListedRegistrations = () => throw new InvalidOperationException("The database went away.");
        Assert.Equal(HttpStatusCode.InternalServerError, (await _server.PostAsync(SpaceNsids.DeleteSpace, new SpaceReference(space))).StatusCode);

        _server.Writers.OnListedRegistrations = null;
        await _server.DeleteSpaceAsync(space);

        Assert.IsType<SpaceDeletedUpdate>(Assert.Single(await _server.UpdatesAsync(1)));
    }
}
