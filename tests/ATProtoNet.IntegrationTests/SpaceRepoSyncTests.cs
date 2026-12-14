using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Repo;
using ATProtoNet.Spaces;

namespace ATProtoNet.IntegrationTests;

/// <summary>
/// Reading another member's repo from a live host, whole and incrementally.
/// </summary>
/// <remarks>
/// Every read here goes through a <see cref="SpaceReader"/>, so the host's MACs, its set hash, its record
/// encoding and its archive layout all have to agree with what the SDK computes independently.
/// </remarks>
[Collection("Spaces")]
public class SpaceRepoSyncTests(SpaceNetworkFixture fixture)
{
    // The digest of an empty repo, which the proposal gives.
    private const string EmptyDigest = "e5a00aa9991ac8a5ee3109844d84a55583bd20572ad3ffcd42792f3c36b183ad";

    // ── Whole repos ──────────────────────────────────────────

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task GetRepoAsync_ReadsEveryRecordUnderAnAuthenticatedCommit()
    {
        var space = await fixture.CreateSpaceAsync("repo-read", members: [fixture.Member]);
        var written = new Dictionary<string, Cid>();
        foreach (var collection in new[] { SpaceNetworkFixture.Collection, SpaceNetworkFixture.CollectionAlt })
        {
            for (var i = 0; i < 2; i++)
            {
                var record = await fixture.WriteAsync(fixture.Member, space, $"record {i} ünïcode", $"rec-{i}", collection);
                written[record.Uri.Path] = record.Cid;
            }
        }

        await using var provider = fixture.CreateProvider(fixture.Authority);
        using var reader = await provider.CreateReaderForRepoAsync(space, fixture.Member.Did);
        await using var download = await reader.Space.GetRepoAsync(space, fixture.Member.Did);
        var repo = await download.ReadAsync();

        Assert.Equal(written.OrderBy(entry => entry.Key, StringComparer.Ordinal), repo.Records.Select(r => KeyValuePair.Create(r.Path, r.Cid)));
        Assert.Equal("record 1 ünïcode", DagCborDecoder.Decode(repo.Records[1].Bytes).GetProperty("text").GetString());

        Assert.NotNull(download.Commit);
        Assert.Equal(fixture.Member.Did, download.Commit.Repo);
        Assert.Equal(space, download.Commit.Space);
        var latest = (await reader.Space.GetLatestCommitAsync(space, fixture.Member.Did)).Commit;
        Assert.Equal(latest.Rev, repo.Commit.Rev);
        Assert.Equal(latest.Data, repo.Commit.Data);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task GetRepoAsync_AsTheAccountItself_ReadsWithoutAMac()
    {
        var space = await fixture.CreateSpaceAsync("repo-own", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, space, "mine");

        await using var download = await fixture.Member.Client.Space.GetRepoAsync(space, fixture.Member.Did);

        Assert.Null(download.Commit);
        Assert.Single((await download.ReadAsync()).Records);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ListRecordsAndGetRecord_HealACopyWithoutAWholeDownload()
    {
        var space = await fixture.CreateSpaceAsync("repo-heal", members: [fixture.Member]);
        for (var i = 0; i < 3; i++)
            await fixture.WriteAsync(fixture.Member, space, $"heal {i}", $"heal-{i}");

        await using var provider = fixture.CreateProvider(fixture.Authority);
        using var reader = await provider.CreateReaderForRepoAsync(space, fixture.Member.Did);

        var listed = new List<SpaceRecordView>();
        await foreach (var record in reader.Space.EnumerateRecordsAsync(space, fixture.Member.Did, excludeValues: true, pageSize: 2))
            listed.Add(record);

        Assert.All(listed, record => Assert.Null(record.Value));
        var commit = (await reader.Space.GetLatestCommitAsync(space, fixture.Member.Did)).Commit;
        Assert.True(SpaceRepoCommit.FromRecords(listed.Select(r => (r.Collection, r.Rkey, r.Cid))).Matches(commit));

        var missing = listed[1];
        var fetched = await reader.Space.GetRecordAsync(space, fixture.Member.Did, missing.Collection, missing.Rkey);
        Assert.Equal(missing.Cid, fetched.Cid);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task Blobs_AreListedAndServedToASyncer()
    {
        var space = await fixture.CreateSpaceAsync("repo-blobs", members: [fixture.Member]);
        byte[] bytes = [.. Guid.NewGuid().ToByteArray(), 1, 2, 3];
        var blob = await fixture.Member.Client.Repo.UploadBlobAsync(new MemoryStream(bytes), "application/octet-stream");
        await fixture.Member.Client.Space.CreateRecordAsync(space, fixture.Member.Did, SpaceNetworkFixture.Collection, new Dictionary<string, object>
        {
            ["$type"] = SpaceNetworkFixture.Collection.Value,
            ["attachment"] = blob,
        });

        await using var provider = fixture.CreateProvider(fixture.Authority);
        using var reader = await provider.CreateReaderForRepoAsync(space, fixture.Member.Did);

        var cid = Assert.Single((await reader.Space.ListBlobsAsync(space, fixture.Member.Did)).Cids);
        await using var download = await reader.Space.GetBlobAsync(space, fixture.Member.Did, cid);
        using var copy = new MemoryStream();
        await download.Content.CopyToAsync(copy);
        Assert.Equal(bytes, copy.ToArray());
    }

    // ── Incremental sync ─────────────────────────────────────

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task SyncRepoAsync_ReplaysTheOplogPageByPageToTheCommit()
    {
        var space = await fixture.CreateSpaceAsync("sync-replay", members: [fixture.Member]);
        for (var i = 0; i < 3; i++)
            await fixture.WriteAsync(fixture.Member, space, $"op {i}", $"op-{i}");

        // One batch is one revision, which pages of one operation cut in the middle.
        await fixture.Member.Client.Space.ApplyWritesAsync(space, fixture.Member.Did,
        [
            new SpaceCreateOp { Collection = SpaceNetworkFixture.Collection, Rkey = RecordKey.Parse("op-3"), Value = Record("batched") },
            new SpaceUpdateOp { Collection = SpaceNetworkFixture.Collection, Rkey = RecordKey.Parse("op-0"), Value = Record("updated") },
            new SpaceDeleteOp { Collection = SpaceNetworkFixture.Collection, Rkey = RecordKey.Parse("op-1") },
        ]);

        var sync = await StartAsync(space);
        var result = await sync.Syncer.SyncRepoAsync(sync.Reader.Space, sync.Cursor, pageSize: 1);

        Assert.Equal(SpaceSyncOutcome.UpToDate, result.Outcome);
        Assert.Equal(6, result.Ops.Count);
        Assert.Single(result.Ops.TakeLast(3).Select(op => op.Rev).Distinct());
        Assert.Equal(result.Commit!.Rev, sync.Cursor.Rev);
        await sync.AssertMatchesHostAsync();
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task SyncRepoAsync_ResumesFromAPersistedCursor()
    {
        var space = await fixture.CreateSpaceAsync("sync-resume", members: [fixture.Member]);
        var first = await fixture.WriteAsync(fixture.Member, space, "first", "first");

        var sync = await StartAsync(space);
        await sync.Syncer.SyncRepoAsync(sync.Reader.Space, sync.Cursor);

        await fixture.WriteAsync(fixture.Member, space, "second", "second");
        await fixture.Member.Client.Space.DeleteRecordAsync(first.Uri);

        var restored = new SpaceRepoCursor(fixture.Member.Did, sync.Cursor.Rev, sync.Cursor.GetState());
        var caught = await sync.Syncer.SyncRepoAsync(sync.Reader.Space, restored);

        Assert.Equal(SpaceSyncOutcome.UpToDate, caught.Outcome);
        Assert.Equal(2, caught.Ops.Count);
        Assert.Equal(first.Cid, Assert.Single(caught.Ops, op => op.Cid is null).Prev);
        await sync.AssertMatchesHostAsync();

        var idle = await sync.Syncer.SyncRepoAsync(sync.Reader.Space, restored);
        Assert.Equal(SpaceSyncOutcome.UpToDate, idle.Outcome);
        Assert.Empty(idle.Ops);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task SyncRepoAsync_WhenTheLocalCopyDiverged_RecoversInFull()
    {
        var space = await fixture.CreateSpaceAsync("sync-diverge", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, space, "missed", "missed");

        var sync = await StartAsync(space);
        await sync.Syncer.SyncRepoAsync(sync.Reader.Space, sync.Cursor);
        await fixture.WriteAsync(fixture.Member, space, "later", "later");

        // A copy at the same revision that holds nothing: what a lost operation leaves behind.
        var diverged = new SpaceRepoCursor(fixture.Member.Did, sync.Cursor.Rev, state: default);
        var result = await sync.Syncer.SyncRepoAsync(sync.Reader.Space, diverged);

        Assert.Equal(SpaceSyncOutcome.Recovered, result.Outcome);
        Assert.Equal(2, result.RecoveredRepo!.Records.Count);
        Assert.True(diverged.Commit.Matches(result.Commit!));
        await sync.AssertMatchesHostAsync();
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task SyncRepoAsync_WithACopyNewerThanTheHosts_IsRefused()
    {
        var space = await fixture.CreateSpaceAsync("sync-since", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, space, "one", "one");
        await fixture.WriteAsync(fixture.Member, space, "two", "two");

        // A revision only ever increases: a host behind the copy has lost writes, or replays old ones.
        var sync = await StartAsync(space);
        var stale = new SpaceRepoCursor(fixture.Member.Did, Tid.Parse("7777777777777"), state: default);

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => sync.Syncer.SyncRepoAsync(sync.Reader.Space, stale));

        // Starting over from a new cursor accepts it.
        Assert.Equal(SpaceSyncOutcome.UpToDate, (await sync.Syncer.SyncRepoAsync(sync.Reader.Space, sync.Cursor)).Outcome);
        await sync.AssertMatchesHostAsync();
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task SyncRepoAsync_ForAnAccountThatHasWrittenNothing_ReportsNoRepo()
    {
        var space = await fixture.CreateSpaceAsync("sync-norepo", members: [fixture.Member]);
        var sync = await StartAsync(space);

        Assert.Equal(SpaceSyncOutcome.NoRepo, (await sync.Syncer.SyncRepoAsync(sync.Reader.Space, sync.Cursor)).Outcome);
        Assert.Equal(SpaceSyncOutcome.NoRepo, (await sync.Syncer.RecoverAsync(sync.Reader.Space, sync.Cursor)).Outcome);
        Assert.Null(sync.Cursor.Rev);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ClearRecordsAsync_LeavesAnEmptyRepoThatASyncerFollows()
    {
        var space = await fixture.CreateSpaceAsync("sync-clear", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, space, "one", "one");
        await fixture.WriteAsync(fixture.Member, space, "two", "two");
        var sync = await StartAsync(space);
        await sync.Syncer.SyncRepoAsync(sync.Reader.Space, sync.Cursor);
        var before = sync.Cursor.Rev!;

        await fixture.Member.Client.Space.ClearRecordsAsync(space, fixture.Member.Did);

        // The operation log is emptied too, so the syncer gets there by comparing digests.
        var result = await sync.Syncer.SyncRepoAsync(sync.Reader.Space, sync.Cursor);
        Assert.Equal(SpaceSyncOutcome.Recovered, result.Outcome);
        Assert.Equal(EmptyDigest, Convert.ToHexStringLower(result.Commit!.Data));
        Assert.True(sync.Cursor.Rev!.CompareTo(before) > 0);
        Assert.Equal(0, sync.Store.Count(fixture.Member.Did));

        // A cleared repo stays in the writer set, at its new revision.
        var writer = Assert.IsType<SpaceRepoWrite>(Assert.Single(await fixture.ReadWritersAsync(
            space, writers => writers.SingleOrDefault() is SpaceRepoWrite write && write.RepoRev == result.Commit.Rev)));
        Assert.Equal(EmptyDigest, Convert.ToHexStringLower(writer.Data));

        await fixture.WriteAsync(fixture.Member, space, "three", "three");
        Assert.Equal(SpaceSyncOutcome.UpToDate, (await sync.Syncer.SyncRepoAsync(sync.Reader.Space, sync.Cursor)).Outcome);
        await sync.AssertMatchesHostAsync();
    }

    // ── The writer set ───────────────────────────────────────

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ListChangedReposAsync_ListsOnlyWhatAdvancedPastTheCheckpoint()
    {
        var space = await fixture.CreateSpaceAsync("writer-set", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, space, "first writer");
        await fixture.ReadWritersAsync(space, writers => writers.Count == 1);
        await fixture.WriteAsync(fixture.Authority, space, "second writer");
        var both = await fixture.ReadWritersAsync(space, writers => writers.Count == 2);

        Assert.Equal([fixture.Member.Did, fixture.Authority.Did], both.Select(writer => writer.Repo));
        Assert.True(both[0].SpaceRev.CompareTo(both[1].SpaceRev) < 0);

        var sync = await StartAsync(space);
        var commit = (await sync.Reader.Space.GetLatestCommitAsync(space, fixture.Member.Did)).Commit;
        var member = Assert.IsType<SpaceRepoWrite>(both[0]);
        Assert.Equal(commit.Rev, member.RepoRev);
        Assert.Equal(commit.Data, member.Data);

        Assert.Equal([fixture.Authority.Did], await ChangedAsync(both[0].SpaceRev));
        Assert.Empty(await ChangedAsync(both[1].SpaceRev));

        // A repo that advances again moves to the end.
        await fixture.WriteAsync(fixture.Member, space, "again");
        await fixture.ReadWritersAsync(space, writers => writers[^1].Repo == fixture.Member.Did);
        Assert.Equal([fixture.Member.Did], await ChangedAsync(both[1].SpaceRev));

        async Task<IReadOnlyList<Did>> ChangedAsync(Tid checkpoint)
        {
            var repos = new List<Did>();
            await foreach (var writer in sync.Syncer.ListChangedReposAsync(sync.Reader.Space, checkpoint, pageSize: 1))
                repos.Add(writer.Repo);
            return repos;
        }
    }

    private static Dictionary<string, object> Record(string text) => new()
    {
        ["$type"] = SpaceNetworkFixture.Collection.Value,
        ["text"] = text,
    };

    // A syncer holding nothing yet of the member's repo in a space.
    private async Task<MemberSync> StartAsync(SpaceUri space)
    {
        var store = new InMemorySpaceRepoStore();
        var provider = fixture.CreateProvider(fixture.Authority);
        var reader = await provider.CreateReaderForRepoAsync(space, fixture.Member.Did);
        return new MemberSync(new SpaceSyncer(space, store), store, reader, new SpaceRepoCursor(fixture.Member.Did), space);
    }

    private sealed record MemberSync(
        SpaceSyncer Syncer, InMemorySpaceRepoStore Store, SpaceReader Reader, SpaceRepoCursor Cursor, SpaceUri Space)
    {
        // Compares the copy with what the host lists, which nothing in a sync pass reads.
        public async Task AssertMatchesHostAsync()
        {
            var listed = new Dictionary<string, Cid>();
            await foreach (var record in Reader.Space.EnumerateRecordsAsync(Space, Cursor.Repo, excludeValues: true))
                listed[record.Path] = record.Cid;
            Assert.Equal(listed.OrderBy(e => e.Key), Store.Records(Cursor.Repo).OrderBy(e => e.Key));
        }
    }
}

/// <summary>
/// The caller's copy of a space, held in memory — the smallest thing a
/// <see cref="SpaceSyncer"/> can drive.
/// </summary>
internal sealed class InMemorySpaceRepoStore : ISpaceRepoStore
{
    private readonly Dictionary<Did, Dictionary<string, Cid>> _repos = [];

    public int Count(Did repo) => _repos.TryGetValue(repo, out var records) ? records.Count : 0;

    public IReadOnlyDictionary<string, Cid> Records(Did repo) =>
        _repos.TryGetValue(repo, out var records) ? records : new Dictionary<string, Cid>();

    public Task ApplyAsync(SpaceUri space, Did repo, SpaceRepoOpEntry op, CancellationToken cancellationToken)
    {
        if (!_repos.TryGetValue(repo, out var records))
            _repos[repo] = records = new Dictionary<string, Cid>(StringComparer.Ordinal);

        var path = $"{op.Collection}/{op.Rkey}";
        if (op.Cid is null)
            records.Remove(path);
        else
            records[path] = op.Cid;

        return Task.CompletedTask;
    }

    public Task ReplaceAsync(
        SpaceUri space, Did repo, VerifiedSpaceRepo contents, CancellationToken cancellationToken)
    {
        _repos[repo] = contents.Records.ToDictionary(record => record.Path, record => record.Cid, StringComparer.Ordinal);
        return Task.CompletedTask;
    }

    public Task DropAsync(SpaceUri space, Did repo, CancellationToken cancellationToken)
    {
        _repos.Remove(repo);
        return Task.CompletedTask;
    }
}
