using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Repo;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;

namespace ATProtoNet.Tests.Spaces;

/// <summary>
/// A syncer against a repo host that keeps a real repo and oplog (<see cref="StubRepoHost"/>). Whatever the
/// host does, a pass that reports the copy current must leave the store holding exactly what the repo holds
/// (<see cref="AssertCurrent"/>).
/// </summary>
public sealed class SpaceSyncerTests : IDisposable
{
    private const string A = "com.example.n/a";
    private const string B = "com.example.n/b";
    private const string C = "com.example.n/c";

    private static readonly SpaceUri Space = StubRepoHost.Space;
    private static readonly Did Repo = StubRepoHost.Repo;

    private readonly StubRepoHost _host = new();
    private readonly CopyStore _store = new();
    private readonly SpaceRepoCursor _cursor = new(Repo);
    private readonly SpaceSyncer _syncer;

    public SpaceSyncerTests() => _syncer = new SpaceSyncer(Space, _store);

    public void Dispose() => _host.Dispose();

    private Task<SpaceSyncResult> SyncAsync(int? pageSize = null) => _syncer.SyncRepoAsync(_host.Client, _cursor, pageSize);

    private int Requests(string nsid) => _host.Stub.To(nsid).Count();

    private void AssertCurrent(SpaceSyncResult result, SpaceSyncOutcome outcome, SpaceRepoCursor? cursor = null)
    {
        cursor ??= _cursor;
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(_host.Records.ToDictionary(r => r.Path, r => r.Cid), _store.Cids);
        Assert.All(_host.Records, r =>
            Assert.True(_store.Values[r.Path] is { } value && JsonElement.DeepEquals(DagCborDecoder.Decode(r.Bytes), value), $"The store has no value for {r.Path}."));
        Assert.Equal(_host.Rev, cursor.Rev);
        Assert.Equal(_host.Rev, result.Rev);
        Assert.True(cursor.Commit.Matches(_host.Commit()));
        Assert.True(_host.Commit().Describes(result.Commit!));
    }

    // ── Incremental sync ─────────────────────────────────────────

    [Fact]
    public async Task SyncRepoAsync_CreatesUpdatesAndDeletes_AreAppliedInOnePass()
    {
        _host.Write((A, "1"), (B, "1"));
        _host.Write((A, "2"));
        _host.Write((B, null), (C, "1"));

        var result = await SyncAsync();

        AssertCurrent(result, SpaceSyncOutcome.UpToDate);
        Assert.Equal(5, result.Ops.Count);
        Assert.Null(result.RecoveredRepo);
        Assert.Single(_host.Stub.Requests);
    }

    [Fact]
    public async Task SyncRepoAsync_Again_AsksOnlyForWhatCameSince()
    {
        _host.Write((A, "1"));
        await SyncAsync();
        var since = _cursor.Rev;
        _host.Write((A, "2"));

        var result = await SyncAsync();

        AssertCurrent(result, SpaceSyncOutcome.UpToDate);
        Assert.Equal(since!.Value, _host.Stub.Last.Parameters["since"]);
        Assert.Single(result.Ops);

        // And with nothing new, the empty page still says so.
        AssertCurrent(await SyncAsync(), SpaceSyncOutcome.UpToDate);
        Assert.Equal(3, _host.Stub.Requests.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task SyncRepoAsync_AcrossPages_FollowsTheCursorToTheEnd(int pageSize)
    {
        // Batches straddle the pages, and a value omitted on one page comes with a later operation.
        _host.Write((A, "1"), (B, "1"), (C, "1"));
        _host.Write((A, "2"), (B, null));
        _host.Write((A, "3"));

        var result = await SyncAsync(pageSize);

        AssertCurrent(result, SpaceSyncOutcome.UpToDate);
        Assert.Equal(6, result.Ops.Count);
        Assert.Equal((6 + pageSize - 1) / pageSize, Requests(StubRepoHost.ListRepoOps));
        Assert.All(_host.Stub.Requests, r => Assert.Equal($"{pageSize}", r.Parameters["limit"]));
    }

    [Fact]
    public async Task SyncRepoAsync_FromAPersistedCursor_ResumesWithoutRefetching()
    {
        _host.Write((A, "1"), (B, "1"));
        await SyncAsync();
        var restored = new SpaceRepoCursor(Repo, _cursor.Rev, _cursor.GetState());
        _host.Write((B, "2"));

        var result = await _syncer.SyncRepoAsync(_host.Client, restored);

        AssertCurrent(result, SpaceSyncOutcome.UpToDate, restored);
        Assert.Single(result.Ops);
        Assert.Equal(0, Requests(StubRepoHost.GetRepo));
    }

    [Fact]
    public async Task SyncRepoAsync_AClearedRepo_LosesItsRecords()
    {
        // clearRecords empties the repo and its oplog under a new rev, so no operation says the records went.
        _host.Write((A, "1"), (B, "1"));
        await SyncAsync();
        _host.CompactLog(_host.Write((A, null), (B, null)));

        AssertCurrent(await SyncAsync(), SpaceSyncOutcome.Recovered);
        Assert.Empty(_store.Cids);
        Assert.True(_cursor.Commit.SetHash.IsEmpty);
    }

    // ── Divergence and recovery ──────────────────────────────────

    [Fact]
    public async Task SyncRepoAsync_ACompactedLog_IsRecoveredFromInFull()
    {
        _host.Write((A, "1"));
        await SyncAsync();
        _host.CompactLog(_host.Write((A, "2"), (B, "1")));
        _host.Write((C, "1"));

        var result = await SyncAsync();

        AssertCurrent(result, SpaceSyncOutcome.Recovered);
        Assert.Empty(result.Ops);
        Assert.Equal(3, result.RecoveredRepo!.Records.Count);

        // The next pass is incremental again.
        _host.Write((A, null));
        AssertCurrent(await SyncAsync(), SpaceSyncOutcome.UpToDate);
    }

    /// <summary>
    /// What a host may answer instead of its oplog. Each leaves the set hash unable to reach the commit, or
    /// reaches it with a copy that is not the repo, so none may end as an up-to-date copy.
    /// </summary>
    public static TheoryData<string> Lies() => new(
        "an operation left out",
        "an operation repeated",
        "a record nobody wrote",
        "another CID",
        "another value",
        "a value on a delete",
        "a create without a CID",
        "an update without its prev");

    [Theory]
    [MemberData(nameof(Lies))]
    public async Task SyncRepoAsync_AHostThatLiesAboutItsOperations_IsRecoveredFrom(string lie)
    {
        _host.Write((A, "1"), (B, "1"));
        await SyncAsync();
        _host.Write((A, "2"), (B, null), (C, "1"));
        _host.TamperOps = ops =>
        {
            var (update, delete, create) = (ops[0]!, ops[1]!, ops[2]!);
            switch (lie)
            {
                case "an operation left out": return ops.Skip(1);
                case "an operation repeated": return ops.Append(create);
                case "a record nobody wrote": return ops.Append(Operation(create, "com.example.n", "d"));
                case "another CID": create["cid"] = StubRepoHost.Record(C, "another").Cid.Value; break;
                case "another value": create["value"]!["text"] = "another"; break;
                case "a value on a delete": delete["value"] = create["value"]!.DeepClone(); break;
                case "a create without a CID": create["cid"] = null; break;
                case "an update without its prev": update["prev"] = null; break;
            }

            return ops;
        };

        AssertCurrent(await SyncAsync(), SpaceSyncOutcome.Recovered);
    }

    private static JsonNode Operation(JsonNode like, string collection, string rkey)
    {
        var op = like.DeepClone();
        (op["collection"], op["rkey"]) = (collection, rkey);
        return op;
    }

    [Fact]
    public async Task SyncRepoAsync_OperationsOutOfOrder_AreNotMistakenForTheRepo()
    {
        // The set hash does not depend on order, so it matches whichever of a record's versions is applied
        // last. The reference refuses operations whose rev goes backwards (RepoGapError, "out of order").
        _host.Write((A, "1"));
        _host.Write((A, "2"));
        _host.TamperOps = ops => ops.Reverse();

        AssertCurrent(await SyncAsync(), SpaceSyncOutcome.Recovered);
    }

    [Fact]
    public async Task SyncRepoAsync_OperationsThatDoNotFollowFromEachOther_AreNotMistakenForTheRepo()
    {
        // The create already brings the record's final version, and a delete that names no prev follows: it
        // changes nothing in the set hash, which matches, but takes the record out of the copy. The reference
        // checks each operation's prev against the record's current CID (RepoGapError, "diverged at").
        _host.Write((A, "1"));
        _host.Write((A, "2"));
        _host.TamperOps = ops =>
        {
            var (create, update) = (ops[0]!, ops[1]!);
            (create["cid"], create["value"]) = (update["cid"]!.DeepClone(), update["value"]!.DeepClone());
            (update["prev"], update["cid"]) = (null, null);
            update.AsObject().Remove("value");
            return ops;
        };

        AssertCurrent(await SyncAsync(), SpaceSyncOutcome.Recovered);
    }

    [Fact]
    public async Task SyncRepoAsync_ACurrentRecordListedWithoutItsValue_IsNotReportedCurrentWithoutIt()
    {
        // Hosts may leave out the value of a record that "has since changed". One that leaves out a value no
        // later operation brings leaves a hole in the copy; the reference fetches it with getRecord.
        _host.Write((A, "1"), (B, "1"));
        _host.TamperOps = ops =>
        {
            ops[1]!.AsObject().Remove("value");
            return ops;
        };

        var result = await SyncAsync();

        AssertCurrent(result, result.Outcome);
    }

    [Fact]
    public async Task SyncRepoAsync_AHostWhosePagesNeverEnd_IsGivenUpOn()
    {
        // Two cursors naming each other, with the same operation on both pages.
        _host.Write((A, "1"));
        var pages = 0;
        _host.Stub.On(StubRepoHost.ListRepoOps, async (request, ct) =>
        {
            if (++pages > 20)
                throw new InvalidOperationException("The syncer is still paging.");
            var page = JsonNode.Parse(await _host.Serve(request).Content.ReadAsStringAsync(ct))!;
            page["cursor"] = request.Parameters["cursor"] == "0" ? "00" : "0";
            return _host.Authenticated(request, StubRepoHost.Json(page));
        });

        AssertCurrent(await SyncAsync(), SpaceSyncOutcome.Recovered);
    }

    [Fact]
    public async Task SyncRepoAsync_AHostRepeatingItsCursor_IsNotPagedForever()
    {
        _host.Write((A, "1"));
        var pages = 0;
        _host.Stub.On(StubRepoHost.ListRepoOps, request =>
        {
            Assert.True(++pages <= 5, "The syncer is still paging.");
            return _host.Authenticated(request, StubRepoHost.Json(new JsonObject { ["ops"] = new JsonArray(), ["commit"] = _host.CommitJson(), ["cursor"] = "same" }));
        });

        AssertCurrent(await SyncAsync(), SpaceSyncOutcome.Recovered);
    }

    [Fact]
    public async Task SyncRepoAsync_WhenTheHostRefusesSince_RecoversInFull()
    {
        _host.Write((A, "1"));
        _host.Stub.On(StubRepoHost.ListRepoOps, HttpStatusCode.BadRequest, """{"error":"InvalidRequest","message":"since is no longer available"}""");

        AssertCurrent(await SyncAsync(), SpaceSyncOutcome.Recovered);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task SyncRepoAsync_WhenTheHostIsThrottledOrBroken_PropagatesRatherThanRedownloading(HttpStatusCode status)
    {
        // A full download in response to a 429 would make the throttling worse, and one in response to a
        // 401 would just fail again. These belong to the caller's retry policy.
        _host.Write((A, "1"));
        _host.Stub.On(StubRepoHost.ListRepoOps, _ =>
        {
            var response = HttpStub.JsonResponse("""{"error":"UpstreamFailure","message":"try again"}""", status);
            response.Headers.TryAddWithoutValidation("Retry-After", "3600");
            return response;
        });

        await Assert.ThrowsAnyAsync<XrpcException>(() => SyncAsync());

        Assert.Equal(0, Requests(StubRepoHost.GetRepo));
    }

    [Fact]
    public async Task SyncRepoAsync_AfterFailingBetweenPages_CatchesUpOnTheNextPass()
    {
        // The second page breaks off inside a batch: what was applied stands, and the next pass heals it.
        _host.Write((A, "1"), (B, "1"), (C, "1"));
        _host.Stub.On(StubRepoHost.ListRepoOps, _host.Serve);
        _host.Stub.On(StubRepoHost.ListRepoOps, HttpStatusCode.InternalServerError, """{"error":"InternalServerError"}""");
        _host.Stub.On(StubRepoHost.ListRepoOps, _host.Serve);
        await Assert.ThrowsAnyAsync<XrpcException>(() => SyncAsync(pageSize: 2));
        _host.Write((A, "2"));

        var result = await SyncAsync();

        AssertCurrent(result, result.Outcome);
    }

    // ── A repo that is not there ─────────────────────────────────

    [Theory]
    [InlineData(StubRepoHost.ListRepoOps)]
    [InlineData(StubRepoHost.GetRepo)]
    public async Task SyncOrRecover_WhenTheHostHoldsNoSuchRepo_DropsTheCopy(string nsid)
    {
        // The same as an empty repo: it was never written, or cleared and since collected.
        _host.Write((A, "1"));
        await SyncAsync();
        _host.Stub.On(nsid, HttpStatusCode.BadRequest, """{"error":"RepoNotFound"}""");

        var result = nsid == StubRepoHost.GetRepo ? await _syncer.RecoverAsync(_host.Client, _cursor) : await SyncAsync();

        Assert.Equal((SpaceSyncOutcome.NoRepo, null, null), (result.Outcome, result.Rev, result.Commit));
        Assert.Empty(_store.Cids);
        Assert.Equal([Repo], _store.Dropped);
        Assert.Null(_cursor.Rev);
        Assert.True(_cursor.Commit.SetHash.IsEmpty);
    }

    [Theory]
    [InlineData(StubRepoHost.ListRepoOps, "RepoTakendown")]
    [InlineData(StubRepoHost.ListRepoOps, "RepoSuspended")]
    [InlineData(StubRepoHost.ListRepoOps, "RepoDeactivated")]
    [InlineData(StubRepoHost.GetRepo, "RepoDeactivated")]
    public async Task SyncOrRecover_WhenTheAccountIsInactive_KeepsTheCopy(string nsid, string error)
    {
        // "If an account is deactivated, downstream services are expected to stop serving all data", not to
        // delete it: the account may come back.
        _host.Write((A, "1"));
        await SyncAsync();
        var rev = _cursor.Rev;
        _host.Stub.On(nsid, HttpStatusCode.BadRequest, $$"""{"error":"{{error}}"}""");

        var result = nsid == StubRepoHost.GetRepo ? await _syncer.RecoverAsync(_host.Client, _cursor) : await SyncAsync();

        Assert.Equal((SpaceSyncOutcome.Unavailable, rev), (result.Outcome, result.Rev));
        Assert.Single(_store.Cids);
        Assert.Empty(_store.Dropped);
        Assert.Equal(rev, _cursor.Rev);
    }

    // ── Verification ─────────────────────────────────────────────

    [Fact]
    public async Task SyncRepoAsync_ACommitWhoseMacFails_ThrowsAndLeavesTheCopyAsItWas()
    {
        _host.Write((A, "1"));
        _host.TamperHeaders = headers => headers["Signature"] = $"mac=:{Convert.ToBase64String(new byte[32])}:";

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => SyncAsync());
        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => _syncer.RecoverAsync(_host.Client, _cursor));

        Assert.Empty(_store.Cids);
        Assert.Null(_cursor.Rev);
    }

    [Fact]
    public async Task RecoverAsync_AnArchiveThatDoesNotVerify_LeavesTheCopyAsItWas()
    {
        _host.Write((A, "1"));
        await SyncAsync();
        var rev = _cursor.Rev;
        _host.Write((A, "2"), (B, "1"));
        var truncated = _host.Star()[..^1];
        _host.Stub.On(StubRepoHost.GetRepo, request => _host.Authenticated(request, new HttpResponseMessage { Content = new ByteArrayContent(truncated) }));

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => _syncer.RecoverAsync(_host.Client, _cursor));

        Assert.Equal([StubRepoHost.Record(A, "1").Cid], _store.Cids.Values);
        Assert.Equal(rev, _cursor.Rev);
    }

    [Fact]
    public async Task SyncRepoAsync_AnOlderCommitOverTheSameRecords_IsRefused()
    {
        _host.Write((A, "1"));
        var old = _host.Rev;
        _host.Write((A, "2"));
        _host.Write((A, "1"));
        await SyncAsync();
        var current = _cursor.Rev;
        _host.Rev = old;

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => SyncAsync());

        Assert.Equal(current, _cursor.Rev);
    }

    [Fact]
    public async Task RecoverAsync_ARepoOlderThanTheCopy_IsRefused()
    {
        // A repo's rev only ever increases. The reference refuses a snapshot behind the known state
        // (RepoGapError, "is older than its known state") rather than roll the copy back.
        _host.Write((A, "1"));
        var old = _host.Rev;
        _host.Write((A, "2"));
        await SyncAsync();
        var current = _cursor.Rev;
        _host.Write((A, "1"));
        _host.Rev = old;

        await Assert.ThrowsAnyAsync<AtProtoException>(() => _syncer.RecoverAsync(_host.Client, _cursor));

        Assert.Equal(current, _cursor.Rev);
        Assert.Equal([StubRepoHost.Record(A, "2").Cid], _store.Cids.Values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoverAsync_ARepoOverMaxRepoSize_IsRefusedAndTheCopyKept(bool declared)
    {
        // Declared or not, a download past the limit stops being read: the whole repo is held in memory to
        // be verified, so the host must not choose how much that is.
        _host.Write((A, "1"));
        _host.Stub.On(StubRepoHost.GetRepo, request => _host.Authenticated(request, new HttpResponseMessage
        {
            Content = declared ? new ByteArrayContent(_host.Star()) : new UnsizedContent(_host.Star()),
        }));

        _syncer.MaxRepoSize = _host.Star().Length - 1;
        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => _syncer.RecoverAsync(_host.Client, _cursor));
        Assert.Empty(_store.Cids);

        _syncer.MaxRepoSize = _host.Star().Length;
        AssertCurrent(await _syncer.RecoverAsync(_host.Client, _cursor), SpaceSyncOutcome.Recovered);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void MaxRepoSize_OutOfRange_Throws(long value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => _syncer.MaxRepoSize = value);

    // ── Catch-up from a spaceRev checkpoint ──────────────────────

    private static string Write(string did, string spaceRev) =>
        $$"""{"$type":"com.atproto.space.defs#repoWrite","repo":"{{did}}","repoRev":"3l6oveex3ii2x","data":{"$bytes":"AQID"},"spaceRev":"{{spaceRev}}"}""";

    private static string Removed(string did, string spaceRev) =>
        $$"""{"$type":"com.atproto.space.defs#repoRemoved","repo":"{{did}}","spaceRev":"{{spaceRev}}"}""";

    [Fact]
    public async Task ListChangedReposAsync_FromACheckpoint_WalksWritesAndRemovalsInOrder()
    {
        _host.Stub.On("com.atproto.space.listWriters", request => HttpStub.JsonResponse(request.Parameters["cursor"] switch
        {
            "3l6oveex3ii2c" => $$"""{"repos":[{{Write("did:plc:a", "3l6oveex3ii2d")}},{{Removed("did:plc:b", "3l6oveex3ii2e")}}],"cursor":"3l6oveex3ii2e"}""",
            // A kind of update a later protocol version added is skipped; a repo updated meanwhile comes again.
            "3l6oveex3ii2e" => $$"""{"repos":[{"$type":"com.example.future#repoFrozen","repo":"did:plc:c"},{{Write("did:plc:a", "3l6oveex3ii2f")}}],"cursor":"3l6oveex3ii2f"}""",
            _ => """{"repos":[]}""",
        }));

        var changed = await _syncer.ListChangedReposAsync(_host.Client, Tid.Parse("3l6oveex3ii2c"), pageSize: 2).ToListAsync();

        Assert.Equal(["3l6oveex3ii2c", "3l6oveex3ii2e", "3l6oveex3ii2f"], _host.Stub.Requests.Select(r => r.Parameters["cursor"]!));
        Assert.Equal(
            [(typeof(SpaceRepoWrite), "did:plc:a"), (typeof(SpaceRepoRemoved), "did:plc:b"), (typeof(SpaceRepoWrite), "did:plc:a")],
            changed.Select(update => (update.GetType(), update.Repo.Value)));
        Assert.Equal("3l6oveex3ii2f", changed[^1].SpaceRev.Value);
    }

    [Fact]
    public async Task ListChangedReposAsync_WithoutACheckpoint_ListsTheWholeWriterSet()
    {
        _host.Stub.On("com.atproto.space.listWriters", $$"""{"repos":[{{Write("did:plc:a", "3l6oveex3ii2d")}}]}""");

        Assert.Single(await _syncer.ListChangedReposAsync(_host.Client, checkpoint: null).ToListAsync());
        Assert.Null(_host.Stub.Last.Parameters["cursor"]);
    }

    [Theory]
    [InlineData("3l6oveex3ii2c", "3l6oveex3ii2d", "3l6oveex3ii2c", false)] // directly follows the checkpoint
    [InlineData(null, "3l6oveex3ii2d", null, false)]                       // the space's first update, from nothing
    [InlineData("3l6oveex3ii2c", "3l6oveex3ii2f", "3l6oveex3ii2e", true)]  // notifications between were missed
    [InlineData(null, "3l6oveex3ii2f", "3l6oveex3ii2e", true)]             // nothing held, but the space has history
    [InlineData("3l6oveex3ii2e", "3l6oveex3ii2d", "3l6oveex3ii2c", false)] // out of order behind the checkpoint: covered
    [InlineData("3l6oveex3ii2d", "3l6oveex3ii2d", "3l6oveex3ii2c", false)] // duplicate: covered
    [InlineData("3l6oveex3ii2c", "3l6oveex3ii2d", null, true)]             // the space was reset behind the checkpoint
    public void NeedsCatchUp_AWriteOrRemoval_IsComparedWithTheCheckpoint(string? checkpoint, string spaceRev, string? prev, bool expected)
    {
        var held = checkpoint is null ? null : Tid.Parse(checkpoint);
        var before = prev is null ? null : Tid.Parse(prev);

        Assert.Equal(expected, SpaceSyncer.NeedsCatchUp(
            held, new SpaceRepoWrite { Repo = Repo, RepoRev = Tid.Parse("3l6oveex3ii2l"), Data = [1], SpaceRev = Tid.Parse(spaceRev), PrevSpaceRev = before }));
        Assert.Equal(expected, SpaceSyncer.NeedsCatchUp(
            held, new SpaceRepoRemoved { Repo = Repo, SpaceRev = Tid.Parse(spaceRev), PrevSpaceRev = before }));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("3l6oveex3ii2c", true)]  // it stands in for an update the checkpoint does not cover
    [InlineData("3l6oveex3ii2d", false)]
    [InlineData("3l6oveex3ii2e", false)]
    public void NeedsCatchUp_AnExpiredRegistration_IsAnUpdateMissed(string? checkpoint, bool expected) =>
        Assert.Equal(expected, SpaceSyncer.NeedsCatchUp(
            checkpoint is null ? null : Tid.Parse(checkpoint), new SpaceRegistrationExpired { SpaceRev = Tid.Parse("3l6oveex3ii2d") }));

    [Fact]
    public void NeedsCatchUp_ADeletionOrAnUnknownUpdate_SaysNothingOfTheSequence()
    {
        using var unknown = JsonDocument.Parse("{}");

        Assert.False(SpaceSyncer.NeedsCatchUp(null, new SpaceDeletedUpdate()));
        Assert.False(SpaceSyncer.NeedsCatchUp(null, new UnknownSpaceUpdate("com.example.future#update", unknown.RootElement)));
    }

    /// <summary>A copy of the space as an application would keep it, built only from what the syncer hands over.</summary>
    private sealed class CopyStore : ISpaceRepoStore
    {
        public Dictionary<string, Cid> Cids { get; } = [];

        public Dictionary<string, JsonElement?> Values { get; } = [];

        public List<Did> Dropped { get; } = [];

        public Task ApplyAsync(SpaceUri space, Did repo, SpaceRepoOpEntry op, CancellationToken cancellationToken)
        {
            Assert.Equal((Space, Repo), (space, repo));
            var path = $"{op.Collection}/{op.Rkey}";
            if (op.Cid is null)
            {
                Cids.Remove(path);
                Values.Remove(path);
            }
            else
                (Cids[path], Values[path]) = (op.Cid, op.Value);

            return Task.CompletedTask;
        }

        public Task ReplaceAsync(SpaceUri space, Did repo, VerifiedSpaceRepo contents, CancellationToken cancellationToken)
        {
            Assert.Equal((Space, Repo), (space, repo));
            Clear();
            foreach (var record in contents.Records)
                (Cids[record.Path], Values[record.Path]) = (record.Cid, DagCborDecoder.Decode(record.Bytes));
            return Task.CompletedTask;
        }

        public Task DropAsync(SpaceUri space, Did repo, CancellationToken cancellationToken)
        {
            Clear();
            Dropped.Add(repo);
            return Task.CompletedTask;
        }

        private void Clear()
        {
            Cids.Clear();
            Values.Clear();
        }
    }

    /// <summary>A body whose length is not known up front.</summary>
    private sealed class UnsizedContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
