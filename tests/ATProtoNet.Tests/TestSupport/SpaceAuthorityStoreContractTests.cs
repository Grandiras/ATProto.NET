using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;

namespace ATProtoNet.Tests.TestSupport;

/// <summary>
/// Behaviour every <see cref="ISpaceAuthorityStore"/> implementation must have. A derived class
/// supplies <see cref="CreateStore"/> and the two ways a bespoke space gets declared and deleted
/// (a sync call on <c>InMemorySpaceAuthorityStore</c>, an async one on the EF Core store); keep
/// anything implementation-specific (schema, collation, cross-restart persistence) in that
/// derived class instead.
/// </summary>
public abstract class SpaceAuthorityStoreContractTests
{
    protected static readonly SpaceUri Space = SpaceUri.Parse("at:space/did:plc:authority/com.example.forum/main");
    private static readonly SpaceUri OtherSpace = SpaceUri.Parse("at:space/did:plc:authority/com.example.forum/other");

    private static readonly Did Alice = Did.Parse("did:plc:alice");
    private static readonly Did Bob = Did.Parse("did:plc:bob");

    // Successive repo revisions.
    private static readonly Tid Rev1 = Tid.Parse("3kaaaaaaaaaaa");
    private static readonly Tid Rev2 = Tid.Parse("3kbbbbbbbbbbb");
    private static readonly Tid Rev3 = Tid.Parse("3kccccccccccc");

    private static readonly SpaceNotifyEndpoint Syncer = new("https://syncer.example.com", "token");
    private static readonly DateTimeOffset Expiry = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Creates a store over the test's one set of data: two of them see each other's writes, unless they are in memory.</summary>
    protected abstract ISpaceAuthorityStore CreateStore();

    /// <summary>Declares a bespoke space directly to the authority store, bypassing the management store.</summary>
    protected abstract Task DeclareSpaceAsync(ISpaceAuthorityStore store, SpaceUri space);

    /// <summary>Marks a bespoke space deleted directly on the authority store.</summary>
    protected abstract Task MarkDeletedAsync(ISpaceAuthorityStore store, SpaceUri space);

    private static async Task<IReadOnlyList<SpaceUpdate>> WritersAsync(ISpaceAuthorityStore store, SpaceUri? space = null) =>
        (await store.ListWritersAsync(space ?? Space, 100, null)).Repos;

    // ── Declared spaces ───────────────────────────────────────

    [Fact]
    public async Task GetSpaceStateAsync_UndeclaredSpace_IsNotFound()
    {
        Assert.Equal(SpaceAccessOutcome.SpaceNotFound, await CreateStore().GetSpaceStateAsync(Space));
    }

    [Fact]
    public async Task DeclareSpaceAsync_IsIdempotent_AndGrants()
    {
        var store = CreateStore();

        await DeclareSpaceAsync(store, Space);
        await DeclareSpaceAsync(store, Space);

        Assert.Equal(SpaceAccessOutcome.Granted, await store.GetSpaceStateAsync(Space));
    }

    [Fact]
    public async Task MarkDeletedAsync_KeepsTheSpaceAnsweringSpaceDeleted_UntilItIsDeclaredAgain()
    {
        // A deleted space must not read as "never existed": SpaceDeleted is how a syncer that
        // missed the notification learns to drop its copy.
        var store = CreateStore();
        await DeclareSpaceAsync(store, Space);

        await MarkDeletedAsync(store, Space);
        Assert.Equal(SpaceAccessOutcome.SpaceDeleted, await store.GetSpaceStateAsync(Space));

        await DeclareSpaceAsync(store, Space);
        Assert.Equal(SpaceAccessOutcome.Granted, await store.GetSpaceStateAsync(Space));
    }

    // ── The writer set ────────────────────────────────────────

    [Fact]
    public async Task RecordWriteAsync_FirstNotification_AddsTheRepoToTheWriterSet()
    {
        var store = CreateStore();

        var sequence = await store.RecordWriteAsync(Space, Alice, Rev1, [1, 2, 3]);

        var write = Assert.IsType<SpaceRepoWrite>(Assert.Single(await WritersAsync(store)));
        Assert.Equal(Alice, write.Repo);
        Assert.Equal(Rev1, write.RepoRev);
        Assert.Equal([1, 2, 3], write.Data);
        Assert.Equal(sequence!.SpaceRev, write.SpaceRev);
        Assert.Null(write.PrevSpaceRev);
    }

    [Theory]
    [InlineData("3kaaaaaaaaaaa")] // older
    [InlineData("3kbbbbbbbbbbb")] // the same again
    public async Task RecordWriteAsync_RevisionThatIsNotNewer_IsNeitherRecordedNorSequenced(string stale)
    {
        var store = CreateStore();
        var first = await store.RecordWriteAsync(Space, Alice, Rev2, [2]);

        Assert.Null(await store.RecordWriteAsync(Space, Alice, Tid.Parse(stale), [9]));

        var write = Assert.IsType<SpaceRepoWrite>(Assert.Single(await WritersAsync(store)));
        Assert.Equal((Rev2, first!.SpaceRev), (write.RepoRev, write.SpaceRev));
        Assert.Equal([2], write.Data);

        // It consumed no space revision either: the next one chains onto the first.
        Assert.Equal(first.SpaceRev, (await store.RecordWriteAsync(Space, Bob, Rev1, [3]))!.PrevSpaceRev);
    }

    [Fact]
    public async Task RecordWriteAsync_AcrossWriters_AssignsStrictlyIncreasingChainedSpaceRevisions()
    {
        var store = CreateStore();
        Assert.Null(await store.GetSpaceRevAsync(Space));

        var first = await store.RecordWriteAsync(Space, Alice, Rev1, [1]);
        var second = await store.RecordWriteAsync(Space, Bob, Rev1, [1]);
        var third = await store.RecordWriteAsync(Space, Alice, Rev2, [2]);

        Assert.Null(first!.PrevSpaceRev);
        Assert.Equal(first.SpaceRev, second!.PrevSpaceRev);
        Assert.Equal(second.SpaceRev, third!.PrevSpaceRev);
        Assert.True(first.SpaceRev.CompareTo(second.SpaceRev) < 0);
        Assert.True(second.SpaceRev.CompareTo(third.SpaceRev) < 0);
        Assert.Equal(third.SpaceRev, await store.GetSpaceRevAsync(Space));
    }

    [Fact]
    public async Task RecordWriteAsync_InDifferentSpaces_SequencesEachOnItsOwn()
    {
        var store = CreateStore();
        await store.RecordWriteAsync(Space, Alice, Rev1, [1]);

        var first = await store.RecordWriteAsync(OtherSpace, Alice, Rev1, [1]);

        Assert.Null(first!.PrevSpaceRev);
    }

    [Fact]
    public async Task RecordWriteAsync_RacingRevisionsOfOneRepo_KeepsTheNewest()
    {
        var store = CreateStore();
        var revisions = Enumerable.Range(0, 20).Select(i => Tid.FromInt64(Rev1.ToInt64() + (i << 10))).ToList();

        await Task.WhenAll(revisions.Select(rev => Task.Run(() => store.RecordWriteAsync(Space, Alice, rev, [1]))));

        var write = Assert.IsType<SpaceRepoWrite>(Assert.Single(await WritersAsync(store)));
        Assert.Equal(revisions[^1], write.RepoRev);
        Assert.Equal(await store.GetSpaceRevAsync(Space), write.SpaceRev);
    }

    [Fact]
    public async Task RecordWriteAsync_FromManyWritersAtOnce_ChainsEveryRevisionExactlyOnce()
    {
        const int writers = 20;
        var store = CreateStore();

        var sequences = await Task.WhenAll(Enumerable.Range(0, writers).Select(i =>
            Task.Run(async () => (await store.RecordWriteAsync(Space, Did.Parse($"did:plc:w{i}"), Rev1, [1]))!)));

        // Every write took a distinct revision, and each one's predecessor is another write's revision
        // (or none, once): the revisions form a single chain, so no checkpoint can skip a write.
        Assert.Equal(writers, sequences.Select(s => s.SpaceRev).Distinct().Count());
        Assert.Equal(
            sequences.Select(s => s.SpaceRev).Order().SkipLast(1).Prepend(null),
            sequences.OrderBy(s => s.SpaceRev).Select(s => s.PrevSpaceRev));
        Assert.Equal(sequences.Select(s => s.SpaceRev).Order(), (await WritersAsync(store)).Cast<SpaceWriterUpdate>().Select(w => w.SpaceRev));
    }

    [Fact]
    public async Task RemoveWriterAsync_AWriter_IsListedAsRemovedAtANewSpaceRevision()
    {
        var store = CreateStore();
        var written = await store.RecordWriteAsync(Space, Alice, Rev1, [1]);
        var checkpoint = (await store.ListWritersAsync(Space, 10, null)).Cursor;

        var removed = await store.RemoveWriterAsync(Space, Alice);

        Assert.Equal(written!.SpaceRev, removed!.PrevSpaceRev);
        var entry = Assert.IsType<SpaceRepoRemoved>(Assert.Single((await store.ListWritersAsync(Space, 10, checkpoint)).Repos));
        Assert.Equal((Alice, removed.SpaceRev), (entry.Repo, entry.SpaceRev));
        Assert.Equal(removed.SpaceRev, await store.GetSpaceRevAsync(Space));
    }

    [Fact]
    public async Task RemoveWriterAsync_ARepoOutsideTheWriterSet_ChangesNothing()
    {
        var store = CreateStore();
        await store.RecordWriteAsync(Space, Alice, Rev1, [1]);
        await store.RemoveWriterAsync(Space, Alice);
        var rev = await store.GetSpaceRevAsync(Space);

        Assert.Null(await store.RemoveWriterAsync(Space, Alice));
        Assert.Null(await store.RemoveWriterAsync(Space, Bob));
        Assert.Null(await store.RemoveWriterAsync(OtherSpace, Alice));

        Assert.Equal(rev, await store.GetSpaceRevAsync(Space));
        Assert.Single(await WritersAsync(store));
    }

    [Fact]
    public async Task RecordWriteAsync_ByARemovedWriter_RestoresItOnlyWithANewerRevision()
    {
        // A repo host's retry of the write it was removed after must not bring it back.
        var store = CreateStore();
        await store.RecordWriteAsync(Space, Alice, Rev2, [2]);
        var removed = await store.RemoveWriterAsync(Space, Alice);

        Assert.Null(await store.RecordWriteAsync(Space, Alice, Rev2, [2]));
        Assert.IsType<SpaceRepoRemoved>(Assert.Single(await WritersAsync(store)));

        var restored = await store.RecordWriteAsync(Space, Alice, Rev3, [3]);
        Assert.Equal(removed!.SpaceRev, restored!.PrevSpaceRev);
        var write = Assert.IsType<SpaceRepoWrite>(Assert.Single(await WritersAsync(store)));
        Assert.Equal(Rev3, write.RepoRev);
        Assert.Equal([3], write.Data);
    }

    [Fact]
    public async Task ListWritersAsync_PagesBySpaceRev_AndARepoThatAdvancesMovesToTheEnd()
    {
        var store = CreateStore();
        foreach (var did in new[] { "did:plc:c", "did:plc:a", "did:plc:b" })
            await store.RecordWriteAsync(Space, Did.Parse(did), Rev1, [1]);

        var first = await store.ListWritersAsync(Space, 2, null);
        Assert.Equal(["did:plc:c", "did:plc:a"], Repos(first));
        Assert.Equal(((SpaceWriterUpdate)first.Repos[^1]).SpaceRev.Value, first.Cursor);

        // c writes again while the caller is paging, and shows up a second time.
        await store.RecordWriteAsync(Space, Did.Parse("did:plc:c"), Rev2, [2]);
        var second = await store.ListWritersAsync(Space, 2, first.Cursor);
        Assert.Equal(["did:plc:b", "did:plc:c"], Repos(second));

        // A short page still carries its checkpoint; only an empty one has none.
        await store.RemoveWriterAsync(Space, Did.Parse("did:plc:a"));
        var third = await store.ListWritersAsync(Space, 2, second.Cursor);
        Assert.Equal(["did:plc:a"], Repos(third));
        Assert.NotNull(third.Cursor);

        var empty = await store.ListWritersAsync(Space, 2, third.Cursor);
        Assert.Empty(empty.Repos);
        Assert.Null(empty.Cursor);

        static IEnumerable<string> Repos(ListSpaceWritersResponse page) => page.Repos.Cast<SpaceWriterUpdate>().Select(w => w.Repo.Value);
    }

    [Fact]
    public async Task ListWritersAsync_UnknownSpace_IsEmptyWithNoCursor()
    {
        var page = await CreateStore().ListWritersAsync(Space, 10, null);

        Assert.Empty(page.Repos);
        Assert.Null(page.Cursor);
    }

    // ── Registrations ─────────────────────────────────────────

    [Fact]
    public async Task PutRegistrationAsync_IdentifiesARegistrationByEndpointAndToken()
    {
        var store = CreateStore();
        var otherToken = Syncer with { Token = "other" };
        var otherEndpoint = Syncer with { Endpoint = "https://other.example.com" };

        foreach (var endpoint in new[] { Syncer, otherToken, otherEndpoint })
            await store.PutRegistrationAsync(Space, endpoint, Expiry);
        await store.PutRegistrationAsync(OtherSpace, Syncer, Expiry);

        // Lapsed ones included: it is the caller who knows the time.
        Assert.Equal(
            new HashSet<SpaceNotifyEndpoint> { Syncer, otherToken, otherEndpoint },
            (await store.ListRegistrationsAsync(Space)).Select(r => r.Endpoint).ToHashSet());
        Assert.Single(await store.ListRegistrationsAsync(OtherSpace));
    }

    [Fact]
    public async Task PutRegistrationAsync_Again_RenewsAndOwesANewExpiryNotice()
    {
        var store = CreateStore();
        await store.PutRegistrationAsync(Space, Syncer, Expiry, "jti-1");
        Assert.Equal("jti-1", Assert.Single(await store.ListRegistrationsAsync(Space)).CredentialId);
        await store.MarkExpiryNotifiedAsync(Space, Assert.Single(await store.ListRegistrationsAsync(Space)));
        Assert.True(Assert.Single(await store.ListRegistrationsAsync(Space)).ExpiryNotified);

        await store.PutRegistrationAsync(Space, Syncer, Expiry.AddMinutes(10), "jti-2");

        Assert.Equal(new SpaceNotifyRegistration(Syncer, Expiry.AddMinutes(10), CredentialId: "jti-2"), Assert.Single(await store.ListRegistrationsAsync(Space)));
    }

    [Fact]
    public async Task MarkExpiryNotifiedAndRemove_ForARegistrationRenewedSince_LeaveItAlone()
    {
        var store = CreateStore();
        await store.PutRegistrationAsync(Space, Syncer, Expiry);
        var lapsed = Assert.Single(await store.ListRegistrationsAsync(Space));
        await store.PutRegistrationAsync(Space, Syncer, Expiry.AddMinutes(10));

        await store.MarkExpiryNotifiedAsync(Space, lapsed);
        await store.RemoveRegistrationAsync(Space, Syncer, lapsed.ExpiresAt);

        var renewed = Assert.Single(await store.ListRegistrationsAsync(Space));
        Assert.Equal(Expiry.AddMinutes(10), renewed.ExpiresAt);
        Assert.False(renewed.ExpiryNotified);

        await store.RemoveRegistrationAsync(Space, Syncer, renewed.ExpiresAt);
        Assert.Empty(await store.ListRegistrationsAsync(Space));
    }

    [Fact]
    public async Task RemoveRegistrationAsync_MatchesTheToken_AndIsIdempotent()
    {
        var store = CreateStore();
        await store.PutRegistrationAsync(Space, Syncer, Expiry);

        await store.RemoveRegistrationAsync(Space, Syncer with { Token = "guessed" });
        Assert.Single(await store.ListRegistrationsAsync(Space));

        await store.RemoveRegistrationAsync(Space, Syncer);
        await store.RemoveRegistrationAsync(Space, Syncer);
        Assert.Empty(await store.ListRegistrationsAsync(Space));
    }

    // ── Deletion ──────────────────────────────────────────────

    [Fact]
    public async Task ClearSpaceAsync_DropsWritersAndRegistrations_AndTheSpaceRevisionCarriesOn()
    {
        var store = CreateStore();
        await store.RecordWriteAsync(Space, Alice, Rev2, [1]);
        await store.RecordWriteAsync(OtherSpace, Alice, Rev2, [1]);
        await store.PutRegistrationAsync(Space, Syncer, Expiry);
        var rev = await store.GetSpaceRevAsync(Space);

        await store.ClearSpaceAsync(Space);
        await store.ClearSpaceAsync(Space);

        Assert.Empty(await WritersAsync(store));
        Assert.Empty(await store.ListRegistrationsAsync(Space));
        Assert.Single(await WritersAsync(store, OtherSpace));

        // A re-created space starts with no memory of what its writers had reached.
        var first = await store.RecordWriteAsync(Space, Alice, Rev1, [1]);
        Assert.True(first!.SpaceRev.CompareTo(rev) > 0);
    }
}
