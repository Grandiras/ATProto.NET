using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ATProtoNet.Identity;
using ATProtoNet.Repo;
using ATProtoNet.Spaces;

namespace ATProtoNet.Tests.Spaces;

/// <summary>
/// The <c>atproto-space-repo</c> STAR profile: what a reader must refuse before it trusts an archive. Cases
/// from the reference implementation's <c>sync/consumer.test.ts</c>, and proposal 0016's reader rules.
/// </summary>
public class SpaceRepoStarTests
{
    private static readonly SpaceUri Space = StubRepoHost.Space;
    private static readonly Did Repo = StubRepoHost.Repo;
    private static readonly Tid Rev = Tid.Parse("3l6oveex3ii2l");

    // In path order: likes sort before posts.
    private static readonly SpaceRepoRecord[] Records =
    [
        StubRepoHost.Record("app.bsky.feed.like/3kbcq3p7ad22d", "a like"),
        StubRepoHost.Record("app.bsky.feed.post/3kbcq3p7ad22b", "hello"),
        StubRepoHost.Record("app.bsky.feed.post/3kbcq3p7ad22c", "world"),
    ];

    private static readonly (byte[] Key, byte[] Value)[] Pairs = [.. Records.Select(Pair)];

    private static (byte[] Key, byte[] Value) Pair(SpaceRepoRecord record) => (Encoding.ASCII.GetBytes(record.Path), record.Bytes);

    private static SpaceCommit CommitTo(params IEnumerable<SpaceRepoRecord> records) =>
        SpaceRepoCommit.FromRecords(records.Select(r => (r.Collection, r.Rkey, r.Cid))).ToCommit(Space, Repo, Rev);

    /// <summary>An archive written as given, for what <see cref="SpaceRepoStar.Serialize"/> never writes.</summary>
    private static byte[] Star(IEnumerable<(byte[] Key, byte[] Value)> pairs, Action<JsonObject>? editMetadata = null, SpaceCommit? commit = null)
    {
        commit ??= CommitTo(Records);
        var metadata = new JsonObject
        {
            ["$type"] = "atproto-space-repo",
            ["ver"] = commit.Ver,
            ["repo"] = commit.Repo.Value,
            ["space"] = commit.Space.Value,
            ["rev"] = commit.Rev.Value,
            ["data"] = new JsonObject { ["$bytes"] = Convert.ToBase64String(commit.Data) },
        };
        editMetadata?.Invoke(metadata);

        using var output = new MemoryStream();
        StarArchive.Write(output, DagCborEncoder.Encode(JsonSerializer.SerializeToElement(metadata)), pairs);
        return output.ToArray();
    }

    private static Task<VerifiedSpaceRepo> ReadAsync(byte[] star, SpaceUri? space = null, Did? repo = null, long maxBytes = SpaceRepoStar.DefaultMaxBytes) =>
        SpaceRepoStar.ReadAsync(new MemoryStream(star), space ?? Space, repo ?? Repo, maxBytes);

    private static async Task<string> AssertRefusedAsync(byte[] star) =>
        (await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(star))).Message;

    [Fact]
    public async Task SerializeThenRead_RoundTripsTheRepoInPathOrder()
    {
        var star = SpaceRepoStar.Serialize(CommitTo(Records), Records.Reverse());

        foreach (var stream in new Stream[] { new MemoryStream(star), new StarArchiveTests.TrickleStream(star) })
        {
            var repo = await SpaceRepoStar.ReadAsync(stream, Space, Repo);

            Assert.True(CommitTo(Records).Describes(repo.Commit));
            Assert.Equal(Records.Select(r => (r.Path, r.Cid)), repo.Records.Select(r => (r.Path, r.Cid)));
            Assert.All(Records.Zip(repo.Records), pair => Assert.Equal(pair.First.Bytes, pair.Second.Bytes));
        }
    }

    [Fact]
    public async Task SerializeThenRead_AnEmptyRepo_RoundTrips()
    {
        var repo = await ReadAsync(SpaceRepoStar.Serialize(CommitTo(), []));

        Assert.Empty(repo.Records);
        Assert.Equal("e5a00aa9991ac8a5ee3109844d84a55583bd20572ad3ffcd42792f3c36b183ad", Convert.ToHexStringLower(repo.Commit.Data));
    }

    [Fact]
    public void Serialize_APathTwice_IsRefused()
    {
        // "Records MUST appear in strict lexicographic order of the key bytes, with no duplicate keys": no
        // reader would take the archive. The reference's writeRepoStar throws too.
        var stale = StubRepoHost.Record(Records[0].Path, "stale");

        Assert.NotNull(Record.Exception(() => SpaceRepoStar.Serialize(CommitTo(Records), [stale, .. Records])));
    }

    [Fact]
    public async Task ReadAsync_LeavesTheStreamOpen()
    {
        using var stream = new MemoryStream(Star(Pairs));

        await SpaceRepoStar.ReadAsync(stream, Space, Repo);

        Assert.True(stream.CanRead);
    }

    // ── Metadata ─────────────────────────────────────────────────

    [Fact]
    public async Task ReadAsync_AnArchiveOfAnotherSpaceOrRepo_IsRefused()
    {
        var star = Star(Pairs);

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(star, space: SpaceUri.Parse($"{Space}2")));
        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(star, repo: Space.Authority));
    }

    [Fact]
    public async Task ReadAsync_ACommitOtherThanTheOneItsMacCovers_IsRefused()
    {
        // The same records at another revision: the archive is consistent, but not what the host vouched for.
        var authenticated = SpaceRepoCommit.FromRecords(Records.Select(r => (r.Collection, r.Rkey, r.Cid))).ToCommit(Space, Repo, Tid.Parse("3l6oveex3ii2m"));

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => SpaceRepoStar.ReadAsync(
            new MemoryStream(Star(Pairs)), Space, Repo, authenticated, SpaceRepoStar.DefaultMaxBytes, default));
    }

    [Theory]
    [InlineData("$type", "\"atproto-space-meta\"")]
    [InlineData("$type", "1")]
    [InlineData("$type", null)]
    [InlineData("ver", "2")]
    [InlineData("ver", "0")]
    [InlineData("ver", "\"1\"")]
    [InlineData("ver", null)]
    [InlineData("rev", "\"not-a-tid\"")]
    [InlineData("rev", null)]
    [InlineData("repo", "\"alice.example.com\"")]
    [InlineData("repo", null)]
    [InlineData("space", "\"at://did:plc:ewvi7nxzyoun6zhxrhs64oiz/com.atmoboards.forum/default\"")]
    [InlineData("space", null)]
    [InlineData("data", "\"AQID\"")]
    [InlineData("data", "{\"$bytes\":\"AQID\"}")]
    [InlineData("data", null)]
    public async Task ReadAsync_MetadataThatIsNotTheCommit_IsRefused(string field, string? json) =>
        await AssertRefusedAsync(Star(Pairs, metadata =>
        {
            if (json is null)
                metadata.Remove(field);
            else
                metadata[field] = JsonNode.Parse(json);
        }));

    [Fact]
    public async Task ReadAsync_MetadataWithAFieldItDoesNotKnow_IsRead()
    {
        // The reference's schema is open, so a later version can add to the commit.
        var repo = await ReadAsync(Star(Pairs, metadata => metadata["extra"] = "x"));

        Assert.Equal(3, repo.Records.Count);
    }

    // ── Records ──────────────────────────────────────────────────

    [Fact]
    public async Task ReadAsync_RecordsTheCommitDoesNotDescribe_AreRefused()
    {
        var changed = StubRepoHost.Record(Records[0].Path, "changed");
        var extra = StubRepoHost.Record("app.bsky.feed.post/3kbcq3p7ad22d", "extra");

        Assert.Contains("do not match", await AssertRefusedAsync(Star(Pairs[..^1])), StringComparison.Ordinal);
        Assert.Contains("do not match", await AssertRefusedAsync(Star([])), StringComparison.Ordinal);
        Assert.Contains("do not match", await AssertRefusedAsync(Star([.. Pairs, Pair(extra)])), StringComparison.Ordinal);
        Assert.Contains("do not match", await AssertRefusedAsync(Star([Pair(changed), .. Pairs[1..]])), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_PathsOutOfOrderOrRepeated_AreRefused()
    {
        // The set hash is the same in any order, so only the order check can refuse the first.
        Assert.Contains("out of order", await AssertRefusedAsync(Star([Pairs[1], Pairs[0], Pairs[2]])), StringComparison.Ordinal);
        Assert.Contains("repeated", await AssertRefusedAsync(Star([Pairs[0], .. Pairs])), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not-a-path")]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("app.bsky.feed.post/")]
    [InlineData("/3kbcq3p7ad22b")]
    [InlineData("app.bsky.feed.post/a/b")]
    [InlineData("post/3kbcq3p7ad22b")]
    [InlineData("app.bsky.feed.post/..")]
    [InlineData("app.bsky.feed.post/a b")]
    [InlineData("app.bsky.feed.post/é")]
    public async Task ReadAsync_AKeyThatIsNotARecordPath_IsRefused(string path) =>
        Assert.Contains("not a record path", await AssertRefusedAsync(Star([(Encoding.UTF8.GetBytes(path), Records[0].Bytes)])), StringComparison.Ordinal);

    [Fact]
    public async Task ReadAsync_AKeyThatIsNotUtf8_IsRefused() =>
        await AssertRefusedAsync(Star([([.. "app.bsky.feed.post/"u8, 0xFF], Records[0].Bytes)]));

    [Theory]
    [InlineData("")]
    [InlineData("6568656C6C6F")]             // "hello"
    [InlineData("820102")]                   // [1, 2]
    [InlineData("A16161")]                   // a map missing its value
    [InlineData("A000")]                     // bytes after the map
    [InlineData("BFFF")]                     // an indefinite-length map
    [InlineData("A161619FFF")]               // {"a": an indefinite-length array}
    [InlineData("A161617FFF")]               // {"a": an indefinite-length string}
    [InlineData("A16161C100")]               // {"a": tag 1, a timestamp}
    [InlineData("A16161D82A43017112")]       // tag 42 without the 0x00 prefix
    [InlineData("A16161D82A6178")]           // tag 42 over a text string
    [InlineData("A16161D82A43000171")]       // tag 42 over a truncated CID
    [InlineData("A161611801")]               // {"a": 1} with 1 in a longer form than it needs
    [InlineData("B8016161 01")]              // a map length in a longer form than it needs
    [InlineData("A2626161016162 02")]        // keys out of length-first order
    [InlineData("A2616101616102")]           // a repeated key
    [InlineData("A10101")]                   // a non-text key
    [InlineData("A16161FB3FF0000000000000")] // {"a": 1.0}
    [InlineData("A16161F7")]                 // {"a": undefined}
    [InlineData("A161611BFFFFFFFFFFFFFFFF")] // past int64
    [InlineData("A1616161FF")]               // invalid UTF-8
    public async Task ReadAsync_ARecordThatIsNotACanonicalMap_IsRefused(string hex)
    {
        // The commit vouches for the bytes, so only decoding them tells that they are no record.
        var bytes = Convert.FromHexString(hex.Replace(" ", "", StringComparison.Ordinal));
        var record = new SpaceRepoRecord(Records[0].Collection, Records[0].Rkey, CidComputation.ComputeForDagCbor(bytes), bytes);

        var message = await AssertRefusedAsync(Star([Pair(record)], commit: CommitTo(record)));

        Assert.Contains("not a DAG-CBOR map", message, StringComparison.Ordinal);
    }

    // ── The archive as a whole ───────────────────────────────────

    [Fact]
    public async Task ReadAsync_EveryPrefixOfAnArchive_IsRefusedAsUnverified()
    {
        var star = Star(Pairs);

        for (var length = 0; length < star.Length; length++)
            await AssertRefusedAsync(star[..length]);
        await AssertRefusedAsync([.. star, 0]);
    }

    [Fact]
    public async Task ReadAsync_AnyFlippedByte_IsRefused()
    {
        // The MAC covers the metadata's commit and the commit the rest, so no altered byte may get through.
        var star = Star(Pairs);
        var authenticated = CommitTo(Records);

        for (var i = 0; i < star.Length; i++)
        {
            byte[] altered = [.. star];
            altered[i] ^= 0x01;
            await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => SpaceRepoStar.ReadAsync(
                new MemoryStream(altered), Space, Repo, authenticated, SpaceRepoStar.DefaultMaxBytes, default));
        }
    }

    [Fact]
    public async Task ReadAsync_ArchiveOverMaxBytes_IsRefused()
    {
        var star = Star(Pairs);

        Assert.Equal(3, (await ReadAsync(star, maxBytes: star.Length)).Records.Count);
        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(star, maxBytes: star.Length - 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ReadAsync(star, maxBytes: 0));
    }

    [Fact]
    public async Task ReadAsync_WhenCancelled_Throws()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => SpaceRepoStar.ReadAsync(new MemoryStream(Star(Pairs)), Space, Repo, cancellationToken: cancelled.Token));
    }
}
