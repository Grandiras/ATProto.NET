using System.Text.Json;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Memberspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Serialization;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;

namespace ATProtoNet.Tests.Spaces;

public sealed class SpaceClientTests : IDisposable
{
    private static readonly SpaceUri Space = SpaceUri.Parse("at:space/did:plc:ewvi7nxzyoun6zhxrhs64oiz/com.atmoboards.forum/default");
    private static readonly Did Repo = Did.Parse("did:plc:z72i7hdynmk6r22z27h6tvur");

    // Distinct, well-formed CIDs for the payloads below.
    private const string Cid1 = "bafyreicuerrgxezkf745depqtasepklz7xoyws7ckhusinymwzuqbxybry";
    private const string Cid2 = "bafyreif5xp2wdd3kcu54tgzu4zjp2iazrs2zabrfkpz6gklpco7cfhfopa";

    private readonly XrpcTestClient _fixture = new();

    private SpaceClient Space_ => _fixture.Client.Space;

    // A commit as the Lexicon writes it: bytes are { "$bytes": "<base64>" }, unpadded.
    private static readonly string CommitJson =
        $$"""{"ver":1,"repo":"{{Repo}}","space":"{{Space}}","rev":"3l6oveex3ii2l","data":{"$bytes":"AQIDBA"} }""";

    public void Dispose() => _fixture.Dispose();

    // ── Request shape ────────────────────────────────────────────

    [Fact]
    public async Task ListRepoOpsAsync_SendsEveryParameterItWasGiven()
    {
        _fixture.On("com.atproto.space.listRepoOps", $$"""{"ops":[],"commit":{{CommitJson}}}""");

        await Space_.ListRepoOpsAsync(
            Space, Repo, since: Tid.Parse("3l6oveex3ii2l"), excludeValues: true, limit: 25, cursor: "c");

        var query = _fixture.To("com.atproto.space.listRepoOps").Single().Uri.Query;
        Assert.Contains($"space={Uri.EscapeDataString(Space.Value)}", query, StringComparison.Ordinal);
        Assert.Contains($"repo={Uri.EscapeDataString(Repo.Value)}", query, StringComparison.Ordinal);
        Assert.Contains("since=3l6oveex3ii2l", query, StringComparison.Ordinal);
        Assert.Contains("limit=25", query, StringComparison.Ordinal);
        Assert.Contains("cursor=c", query, StringComparison.Ordinal);
        Assert.Contains("excludeValues=true", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListRepoOpsAsync_OmitsParametersLeftUnset()
    {
        _fixture.On("com.atproto.space.listRepoOps", $$"""{"ops":[],"commit":{{CommitJson}}}""");

        await Space_.ListRepoOpsAsync(Space, Repo);

        var query = _fixture.To("com.atproto.space.listRepoOps").Single().Uri.Query;
        Assert.DoesNotContain("since=", query, StringComparison.Ordinal);
        Assert.DoesNotContain("excludeValues=", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetDelegationTokenAsync_HitsThePdsEndpoint()
    {
        _fixture.On("com.atproto.space.getDelegationToken", """{"token":"jwt"}""");

        var response = await Space_.GetDelegationTokenAsync(Space);

        Assert.Equal(
            "/xrpc/com.atproto.space.getDelegationToken",
            _fixture.To("com.atproto.space.getDelegationToken").Single().Path);
        Assert.Equal("jwt", response.Token);
    }

    // ── Response binding ─────────────────────────────────────────

    [Fact]
    public async Task GetLatestCommitAsync_WithASession_ReadsTheCommitAndAsksForNoMac()
    {
        _fixture.On("com.atproto.space.getLatestCommit", $$"""{"commit":{{CommitJson}}}""");

        var commit = (await Space_.GetLatestCommitAsync(Space, Repo)).Commit;

        Assert.Equal((1, Repo, Space, Tid.Parse("3l6oveex3ii2l")), (commit.Ver, commit.Repo, commit.Space, commit.Rev));
        Assert.Equal([1, 2, 3, 4], commit.Data);
        Assert.Null(_fixture.To("com.atproto.space.getLatestCommit").Single().HeaderOrDefault("Accept-Signature"));
    }

    private static readonly string WritersJson = $$"""
        {"repos":[
          {"$type":"com.atproto.space.defs#repoWrite","repo":"{{Repo}}","repoRev":"3l6oveex3ii2l","data":{"$bytes":"AQID"},"spaceRev":"3l6oveex3ii2m"},
          {"$type":"com.atproto.space.defs#repoRemoved","repo":"{{Space.Authority}}","spaceRev":"3l6oveex3ii2n"},
          {"$type":"com.example.later#kind","spaceRev":"3l6oveex3ii2o"}],
         "cursor":"3l6oveex3ii2o"}
        """;

    [Fact]
    public async Task ListWritersAsync_DecodesEveryKindOfEntry()
    {
        _fixture.On("com.atproto.space.listWriters", WritersJson);

        var page = await Space_.ListWritersAsync(Space);

        Assert.Equal("3l6oveex3ii2o", page.Cursor);
        var write = Assert.IsType<SpaceRepoWrite>(page.Repos[0]);
        Assert.Equal((Repo, Tid.Parse("3l6oveex3ii2l"), Tid.Parse("3l6oveex3ii2m")), (write.Repo, write.RepoRev, write.SpaceRev));
        Assert.Equal([1, 2, 3], write.Data);
        Assert.Equal(Space.Authority, Assert.IsType<SpaceRepoRemoved>(page.Repos[1]).Repo);
        Assert.Equal("com.example.later#kind", Assert.IsType<UnknownSpaceUpdate>(page.Repos[2]).Type);
    }

    [Fact]
    public async Task EnumerateWritersAsync_StartsAfterTheCheckpointAndSkipsUnknownKinds()
    {
        _fixture.On("com.atproto.space.listWriters", WritersJson);

        var updates = await Space_.EnumerateWritersAsync(Space, after: Tid.Parse("3l6oveex3ii2a")).Take(2).ToListAsync();

        Assert.Equal([Repo, Space.Authority], updates.Select(update => update.Repo));
        Assert.Contains("cursor=3l6oveex3ii2a", _fixture.To("com.atproto.space.listWriters").First().Uri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListSpacesAsync_FiltersByAuthorityAndReadsTheRevisions()
    {
        _fixture.On("com.atproto.space.listSpaces", $$"""
            {"spaces":[{"space":"{{Space}}","spaceRev":"3l6oveex3ii2m"},{"space":"{{Space}}","repoRev":"3l6oveex3ii2l","data":{"$bytes":"AQID"} }]}
            """);

        var spaces = (await Space_.ListSpacesAsync(Space.SpaceType, Space.Authority)).Spaces;

        var query = _fixture.To("com.atproto.space.listSpaces").Single().Uri.Query;
        Assert.Contains($"spaceDid={Uri.EscapeDataString(Space.Authority.Value)}", query, StringComparison.Ordinal);
        Assert.Contains("spaceType=com.atmoboards.forum", query, StringComparison.Ordinal);
        Assert.Equal((null, "3l6oveex3ii2m"), (spaces[0].RepoRev?.Value, spaces[0].SpaceRev?.Value));
        Assert.Equal((Space, "3l6oveex3ii2l"), (spaces[1].Space, spaces[1].RepoRev?.Value));
        Assert.Equal([1, 2, 3], spaces[1].Data!);
    }

    [Fact]
    public async Task ListRepoOpsAsync_DistinguishesCreatesUpdatesAndDeletes()
    {
        _fixture.On("com.atproto.space.listRepoOps", $$"""
        {"ops":[
          {"rev":"3l6oveex3ii2a","collection":"com.example.n","rkey":"a","cid":"{{Cid1}}","prev":null,"value":{"text":"hi"} },
          {"rev":"3l6oveex3ii2b","collection":"com.example.n","rkey":"a","cid":"{{Cid2}}","prev":"{{Cid1}}"},
          {"rev":"3l6oveex3ii2c","collection":"com.example.n","rkey":"a","cid":null,"prev":"{{Cid2}}"}],
         "commit":{{CommitJson}}}
        """);

        var response = await Space_.ListRepoOpsAsync(Space, Repo);

        var create = response.Ops[0].ToRepoOp();
        Assert.Null(create.Prev);
        Assert.Equal(Cid1, create.Cid);
        Assert.Equal("hi", response.Ops[0].Value!.Value.GetProperty("text").GetString());

        var update = response.Ops[1].ToRepoOp();
        Assert.Equal(Cid1, update.Prev);
        Assert.Equal(Cid2, update.Cid);

        var delete = response.Ops[2].ToRepoOp();
        Assert.Equal(Cid2, delete.Prev);
        Assert.Null(delete.Cid);
    }

    // Every Enumerate* helper's cursor, items and repeated-cursor stop: PaginationTests' enumerator theory.

    [Fact]
    public void SpaceRecordView_Path_IsCollectionSlashRecordKey() =>
        Assert.Equal("com.example.n/a", JsonSerializer.Deserialize<SpaceRecordView>(
            $$"""{"collection":"com.example.n","rkey":"a","cid":"{{Cid1}}"}""", AtProtoJsonDefaults.Options)!.Path);

    // ── Writes ───────────────────────────────────────────────────

    [Fact]
    public async Task CreateRecordAsync_PostsTheRecordAndOmitsUnsetOptions()
    {
        _fixture.On("com.atproto.space.createRecord", $$"""{"uri":"at:space/did:plc:ewvi7nxzyoun6zhxrhs64oiz/com.atmoboards.forum/default/did:plc:z72i7hdynmk6r22z27h6tvur/com.example.n/a","cid":"{{Cid1}}"}""");

        var result = await Space_.CreateRecordAsync(
            Space, Repo, Nsid.Parse("com.example.n"), new { text = "hi" });

        var body = _fixture.To("com.atproto.space.createRecord").Single().JsonBody;
        Assert.Equal(Space.Value, body.GetProperty("space").GetString());
        Assert.Equal("hi", body.GetProperty("record").GetProperty("text").GetString());
        Assert.False(body.TryGetProperty("rkey", out _));
        Assert.False(body.TryGetProperty("validate", out _));

        Assert.Equal("com.example.n", result.Uri.Collection.Value);
    }

    [Fact]
    public async Task ApplyWritesAsync_TagsEachOperationWithItsUnionDiscriminator()
    {
        _fixture.On("com.atproto.space.applyWrites", """{"results":[]}""");

        await Space_.ApplyWritesAsync(Space, Repo,
        [
            new SpaceCreateOp { Collection = Nsid.Parse("com.example.n"), Value = new { text = "a" } },
            new SpaceUpdateOp { Collection = Nsid.Parse("com.example.n"), Rkey = RecordKey.Parse("b"), Value = new { text = "b" } },
            new SpaceDeleteOp { Collection = Nsid.Parse("com.example.n"), Rkey = RecordKey.Parse("c") },
        ]);

        var writes = _fixture.To("com.atproto.space.applyWrites").Single().JsonBody.GetProperty("writes");

        Assert.Equal("com.atproto.space.applyWrites#create", writes[0].GetProperty("$type").GetString());
        Assert.Equal("com.atproto.space.applyWrites#update", writes[1].GetProperty("$type").GetString());
        Assert.Equal("com.atproto.space.applyWrites#delete", writes[2].GetProperty("$type").GetString());
    }

    // ── Managing spaces ──────────────────────────────────────────

    [Fact]
    public async Task CreateSpaceAsync_SendsThePolicyAndReturnsTheSpace()
    {
        _fixture.On("com.atproto.space.createSpace", $$"""{"space":"{{Space}}"}""");

        var space = await Space_.CreateSpaceAsync(
            Space.SpaceType, new MemberspacePolicy { PublicRead = true, AllowedApps = ["https://app.example.com/cm.json"] });

        Assert.Equal(Space, space);
        AssertBody("com.atproto.space.createSpace", """
            {"spaceType":"com.atmoboards.forum",
             "policy":{"$type":"com.atproto.memberspace.policy","publicRead":true,"publicWrite":false,
                       "allowedApps":["https://app.example.com/cm.json"],"publishPolicy":false,"publishMembers":false}}
            """);
    }

    public static TheoryData<string, Func<AtProtoClient, Task>, string> Management => new()
    {
        {
            "com.atproto.space.updateSpace",
            c => c.Space.UpdateSpaceAsync(Space, new ManagedspacePolicy { ManagingApp = "did:web:example.com#forum" }),
            $$"""{"space":"{{Space}}","policy":{"$type":"com.atproto.managedspace.policy","managingApp":"did:web:example.com#forum","publishPolicy":false} }"""
        },
        { "com.atproto.space.deleteSpace", c => c.Space.DeleteSpaceAsync(Space), $$"""{"space":"{{Space}}"}""" },
        { "com.atproto.space.removeWriter", c => c.Space.RemoveWriterAsync(Space, Repo), $$"""{"space":"{{Space}}","repo":"{{Repo}}"}""" },
        { "com.atproto.space.clearRecords", c => c.Space.ClearRecordsAsync(Space, Repo), $$"""{"space":"{{Space}}","repo":"{{Repo}}"}""" },
        {
            "com.atproto.memberspace.putMembers",
            c => c.Memberspace.PutMembersAsync(Space, [new SpaceMember { Did = Repo, Read = true, Write = false }]),
            $$"""{"space":"{{Space}}","members":[{"did":"{{Repo}}","read":true,"write":false}]}"""
        },
        {
            "com.atproto.memberspace.removeMembers", c => c.Memberspace.RemoveMembersAsync(Space, [Repo]),
            $$"""{"space":"{{Space}}","dids":["{{Repo}}"]}"""
        },
    };

    [Theory]
    [MemberData(nameof(Management), DisableDiscoveryEnumeration = true)]
    public async Task ManagementMethod_SendsTheLexiconsBody(string nsid, Func<AtProtoClient, Task> call, string body)
    {
        _fixture.On(nsid, "{}");

        await call(_fixture.Client);

        AssertBody(nsid, body);
    }

    [Fact]
    public async Task GetSpaceAsync_ReadsThePolicy()
    {
        _fixture.On("com.atproto.space.getSpace", $$"""{"space":"{{Space}}","policy":{"$type":"com.atproto.personalspace.policy"} }""");

        Assert.IsType<PersonalspacePolicy>((await Space_.GetSpaceAsync(Space)).Policy);
    }

    [Fact]
    public async Task ListMembersAsync_ReadsEachMembersAccess()
    {
        _fixture.On("com.atproto.memberspace.listMembers", $$"""{"members":[{"did":"{{Repo}}","read":false,"write":true}]}""");

        var member = Assert.Single((await _fixture.Client.Memberspace.ListMembersAsync(Space)).Members);

        Assert.Equal((Repo, false, true), (member.Did, member.Read, member.Write));
    }

    [Fact]
    public async Task CheckAccessAsync_LeavesOutWhatItIsNotGiven()
    {
        _fixture.On("com.atproto.managedspace.checkAccess", """{"read":true,"write":false}""");

        var access = await _fixture.Client.Managedspace.CheckAccessAsync(Space, Repo);

        var query = _fixture.To("com.atproto.managedspace.checkAccess").Single().Uri.Query;
        Assert.Contains($"repo={Uri.EscapeDataString(Repo.Value)}", query, StringComparison.Ordinal);
        Assert.DoesNotContain("clientId", query, StringComparison.Ordinal);
        Assert.Equal((true, false), (access.Read, access.Write));
    }

    private void AssertBody(string nsid, string expected) =>
        Assert.True(
            JsonElement.DeepEquals(JsonDocument.Parse(expected).RootElement, _fixture.To(nsid).Single().JsonBody),
            _fixture.To(nsid).Single().JsonBody.GetRawText());
}
