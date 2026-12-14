using System.Text.Json;
using ATProtoNet.Identity;
using ATProtoNet.Serialization;
using ATProtoNet.Spaces;

namespace ATProtoNet.Tests.Spaces;

/// <summary>
/// A repo's running set hash and the commit over it. What authenticates a commit is tested in
/// <see cref="SpaceMacTests"/> and <see cref="SpaceReaderTests"/>.
/// </summary>
public class SpaceCommitTests
{
    private static readonly SpaceUri Space = SpaceUri.Parse("at:space/did:plc:ewvi7nxzyoun6zhxrhs64oiz/com.atmoboards.forum/default");
    private static readonly Did Author = Did.Parse("did:plc:z72i7hdynmk6r22z27h6tvur");
    private static readonly Tid Rev = Tid.Parse("3l6oveex3ii2l");

    private static readonly Nsid Note = Nsid.Parse("com.example.note");
    private static readonly RecordKey A = RecordKey.Parse("a");
    private static readonly RecordKey B = RecordKey.Parse("b");
    private static readonly Cid TestCid = Cid.Parse("bafyreicnt42y6vo6pfpvyro234ac4o6ijug6adwwrh7awflgrqlt4zibxq");
    private static readonly Cid OtherCid = Cid.Parse("bafyreihrjacrc7vmmyiuxka7uio7ximst76ippf6xuqa6c256olh3mxojq");

    [Fact]
    public void Add_HashesTheRecordAsItsPathAndCid() =>
        Assert.Equal(new LtHash().Add($"com.example.note/a/{TestCid}").Digest(), new SpaceRepoCommit().Add(Note, A, TestCid).Digest());

    [Fact]
    public void Add_AnotherPathOrCid_IsAnotherRepo()
    {
        var digests = new[]
        {
            new SpaceRepoCommit().Add(Note, A, TestCid),
            new SpaceRepoCommit().Add(Note, B, TestCid),
            new SpaceRepoCommit().Add(Note, A, OtherCid),
        }.Select(repo => Convert.ToHexString(repo.Digest()));

        Assert.Equal(3, digests.Distinct().Count());
    }

    [Fact]
    public void ApplyOp_CreateUpdateAndDelete_FollowTheRecord()
    {
        var repo = new SpaceRepoCommit();

        repo.ApplyOp(new SpaceRepoOp(Note, A, TestCid, Prev: null));
        Assert.Equal(new SpaceRepoCommit().Add(Note, A, TestCid).Digest(), repo.Digest());

        repo.ApplyOp(new SpaceRepoOp(Note, A, OtherCid, Prev: TestCid));
        Assert.Equal(new SpaceRepoCommit().Add(Note, A, OtherCid).Digest(), repo.Digest());

        repo.ApplyOp(new SpaceRepoOp(Note, A, Cid: null, Prev: OtherCid));
        Assert.True(repo.SetHash.IsEmpty);
    }

    [Fact]
    public void ApplyOps_InAnyOrder_ConvergesOnTheSameState()
    {
        // The digest is of a set, so it says nothing about the order operations arrived in: a syncer has to
        // check that itself.
        var ops = new[]
        {
            new SpaceRepoOp(Note, A, TestCid, null),
            new SpaceRepoOp(Note, B, OtherCid, null),
            new SpaceRepoOp(Note, A, OtherCid, TestCid),
        };

        Assert.Equal(new SpaceRepoCommit().ApplyOps(ops).Digest(), new SpaceRepoCommit().ApplyOps(ops.Reverse()).Digest());
    }

    [Fact]
    public void FromState_RestoresAPersistedRepo()
    {
        var original = SpaceRepoCommit.FromRecords([(Note, A, TestCid), (Note, B, OtherCid)]);

        Assert.Equal(original.Digest(), SpaceRepoCommit.FromState(original.SetHash.GetState()).Digest());
        Assert.True(SpaceRepoCommit.FromState([]).SetHash.IsEmpty);
    }

    [Fact]
    public void ToCommit_DescribesTheCurrentContents()
    {
        var repo = new SpaceRepoCommit().Add(Note, A, TestCid);

        var commit = repo.ToCommit(Space, Author, Rev);

        Assert.Equal((1, Space, Author, Rev), (commit.Ver, commit.Space, commit.Repo, commit.Rev));
        Assert.Equal(repo.Digest(), commit.Data);
        Assert.True(repo.Matches(commit));
        Assert.False(repo.Add(Note, B, OtherCid).Matches(commit));
    }

    [Fact]
    public void Matches_ADigestOfAnotherLength_IsFalse()
    {
        var truncated = new SpaceCommit { Ver = 1, Space = Space, Repo = Author, Rev = Rev, Data = new SpaceRepoCommit().Digest()[..16] };

        Assert.False(new SpaceRepoCommit().Matches(truncated));
    }

    [Fact]
    public void Json_IsTheLexiconsShape()
    {
        const string json = """
            {"ver":1,"repo":"did:plc:z72i7hdynmk6r22z27h6tvur",
             "space":"at:space/did:plc:ewvi7nxzyoun6zhxrhs64oiz/com.atmoboards.forum/default","rev":"3l6oveex3ii2l","data":{"$bytes":"AQID"}}
            """;

        var commit = JsonSerializer.Deserialize<SpaceCommit>(json, AtProtoJsonDefaults.Options)!;

        Assert.Equal([1, 2, 3], commit.Data);
        Assert.True(JsonElement.DeepEquals(
            JsonDocument.Parse(json).RootElement, JsonSerializer.SerializeToElement(commit, AtProtoJsonDefaults.Options)));
    }
}
