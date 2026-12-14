using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Memberspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;

namespace ATProtoNet.Tests.TestSupport;

/// <summary>
/// Behaviour every <see cref="ISpaceManagementStore"/> implementation must have. A derived class
/// supplies <see cref="CreateStore"/>; keep anything implementation-specific (schema,
/// cross-restart persistence) in that derived class instead.
/// </summary>
public abstract class SpaceManagementStoreContractTests
{
    protected static readonly SpaceUri Space = SpaceUri.Parse("at:space/did:plc:authority/com.example.forum/main");

    private static readonly Did Alice = Did.Parse("did:plc:alice");
    private static readonly Did Bob = Did.Parse("did:plc:bob");

    protected abstract ISpaceManagementStore CreateStore();

    protected static SpaceMember Member(Did did, bool read = true, bool write = true) => new() { Did = did, Read = read, Write = write };

    private async Task<ISpaceManagementStore> SeededAsync(SpacePolicy? policy = null)
    {
        var store = CreateStore();
        await store.CreateSpaceAsync(Space, policy ?? new MemberspacePolicy());
        return store;
    }

    private static async Task<IReadOnlyList<SpaceMember>> MembersAsync(ISpaceManagementStore store) =>
        (await store.ListMembersAsync(Space, 100, null)).Members;

    [Fact]
    public async Task GetSpaceAsync_UnknownSpace_IsNull()
    {
        Assert.Null(await CreateStore().GetSpaceAsync(Space));
    }

    [Fact]
    public async Task CreateSpaceAsync_FromSeveralCallersAtOnce_SucceedsOnce()
    {
        var store = CreateStore();

        var created = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => store.CreateSpaceAsync(Space, new PersonalspacePolicy()))));

        Assert.Single(created, won => won);
        Assert.False(await store.CreateSpaceAsync(Space, new MemberspacePolicy()));
        Assert.IsType<PersonalspacePolicy>((await store.GetSpaceAsync(Space))!.Policy);
    }

    [Fact]
    public async Task GetSpaceAsync_RoundTripsEveryPolicy()
    {
        var store = await SeededAsync(new MemberspacePolicy { PublicRead = true, AllowedApps = ["https://forum.example/client-metadata.json"] });
        var loaded = await store.GetSpaceAsync(Space);
        Assert.Equal(Space, loaded!.Space);
        Assert.False(loaded.Deleted);
        var memberspace = Assert.IsType<MemberspacePolicy>(loaded.Policy);
        Assert.Equal((true, false), (memberspace.PublicRead, memberspace.PublicWrite));
        Assert.Equal(["https://forum.example/client-metadata.json"], memberspace.AllowedApps);

        // No app is not the same as any app.
        await store.UpdateSpaceAsync(Space, new MemberspacePolicy { PublicWrite = true, AllowedApps = [] });
        memberspace = Assert.IsType<MemberspacePolicy>((await store.GetSpaceAsync(Space))!.Policy);
        Assert.Equal((false, true), (memberspace.PublicRead, memberspace.PublicWrite));
        Assert.Empty(memberspace.AllowedApps!);

        await store.UpdateSpaceAsync(Space, new ManagedspacePolicy { ManagingApp = "did:web:forum.example#forum" });
        Assert.Equal("did:web:forum.example#forum", Assert.IsType<ManagedspacePolicy>((await store.GetSpaceAsync(Space))!.Policy).ManagingApp);

        await store.UpdateSpaceAsync(Space, new PersonalspacePolicy());
        Assert.IsType<PersonalspacePolicy>((await store.GetSpaceAsync(Space))!.Policy);
    }

    [Fact]
    public async Task UpdateSpaceAsync_OfTheSamePolicy_KeepsTheMembers_AndAnotherPolicyDiscardsThemForGood()
    {
        var store = await SeededAsync();
        await store.PutMembersAsync(Space, [Member(Alice)]);

        await store.UpdateSpaceAsync(Space, new MemberspacePolicy { PublicRead = true });
        Assert.NotNull(await store.GetMemberAsync(Space, Alice));

        await store.UpdateSpaceAsync(Space, new PersonalspacePolicy());
        await store.UpdateSpaceAsync(Space, new MemberspacePolicy());
        Assert.Null(await store.GetMemberAsync(Space, Alice));
        Assert.Empty(await MembersAsync(store));
    }

    [Fact]
    public async Task DeleteSpaceAsync_FlagsRatherThanRemoves_AndRecreatingStartsFromScratch()
    {
        var store = await SeededAsync(new MemberspacePolicy { PublicRead = true });
        await store.PutMembersAsync(Space, [Member(Alice)]);

        await store.DeleteSpaceAsync(Space);
        await store.DeleteSpaceAsync(Space);
        Assert.True((await store.GetSpaceAsync(Space))!.Deleted);
        Assert.Null(await store.GetMemberAsync(Space, Alice));

        Assert.True(await store.CreateSpaceAsync(Space, new MemberspacePolicy()));
        var recreated = await store.GetSpaceAsync(Space);
        Assert.False(recreated!.Deleted);
        Assert.False(Assert.IsType<MemberspacePolicy>(recreated.Policy).PublicRead);
        Assert.Empty(await MembersAsync(store));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnyChange_ToASpaceThatDoesNotExistOrIsDeleted_IsANoOp(bool deleted)
    {
        var store = CreateStore();
        if (deleted)
        {
            await store.CreateSpaceAsync(Space, new MemberspacePolicy());
            await store.DeleteSpaceAsync(Space);
        }

        await store.PutMembersAsync(Space, [Member(Alice)]);
        await store.UpdateSpaceAsync(Space, new PersonalspacePolicy());
        Assert.Empty(await store.RemoveMembersAsync(Space, [Alice]));

        Assert.Null(await store.GetMemberAsync(Space, Alice));
        var space = await store.GetSpaceAsync(Space);
        if (deleted)
            Assert.IsType<MemberspacePolicy>(space!.Policy);
        else
            Assert.Null(space);
    }

    [Fact]
    public async Task PutMembersAsync_ReplacesBothFlags_AndTheLastEntryForADidCounts()
    {
        var store = await SeededAsync();
        await store.PutMembersAsync(Space, [Member(Alice, read: true, write: false), Member(Bob)]);

        await store.PutMembersAsync(Space, [Member(Alice), Member(Alice, read: false, write: false)]);

        Assert.Equal(
            [(Alice, false, false), (Bob, true, true)],
            (await MembersAsync(store)).Select(m => (m.Did, m.Read, m.Write)));
        var alice = await store.GetMemberAsync(Space, Alice);
        Assert.Equal((false, false), (alice!.Read, alice.Write));
    }

    [Fact]
    public async Task PutMembersAsync_RacingPutsOfTheSameMembers_LoseNone()
    {
        var store = await SeededAsync();
        var members = Enumerable.Range(0, 10).Select(i => Member(Did.Parse($"did:plc:m{i}"))).ToList();

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => store.PutMembersAsync(Space, members))));

        Assert.Equal(members.Select(m => m.Did), (await MembersAsync(store)).Select(m => m.Did));
    }

    [Fact]
    public async Task RemoveMembersAsync_ReturnsTheOnesThatWereMembers()
    {
        var store = await SeededAsync();
        await store.PutMembersAsync(Space, [Member(Alice)]);

        Assert.Equal([Alice], await store.RemoveMembersAsync(Space, [Bob, Alice, Alice]));

        Assert.Empty(await store.RemoveMembersAsync(Space, [Alice]));
        Assert.Null(await store.GetMemberAsync(Space, Alice));
    }

    [Fact]
    public async Task Members_AreKeptPerSpace()
    {
        var other = SpaceUri.Parse("at:space/did:plc:authority/com.example.forum/other");
        var store = await SeededAsync();
        await store.CreateSpaceAsync(other, new MemberspacePolicy());

        await store.PutMembersAsync(Space, [Member(Alice)]);

        Assert.Null(await store.GetMemberAsync(other, Alice));
        Assert.Empty((await store.ListMembersAsync(other, 10, null)).Members);
    }

    [Fact]
    public async Task ListMembersAsync_PagesByDid_AndTheCursorResumesWhereItLeftOff()
    {
        var store = await SeededAsync();
        await store.PutMembersAsync(Space, [.. new[] { "did:plc:c", "did:plc:a", "did:plc:b" }.Select(did => Member(Did.Parse(did), write: did == "did:plc:b"))]);

        var first = await store.ListMembersAsync(Space, 2, null);
        Assert.Equal(["did:plc:a", "did:plc:b"], first.Members.Select(m => m.Did.Value));
        Assert.Equal([false, true], first.Members.Select(m => m.Write));
        Assert.Equal("did:plc:b", first.Cursor);

        var second = await store.ListMembersAsync(Space, 2, first.Cursor);
        Assert.Equal(["did:plc:c"], second.Members.Select(m => m.Did.Value));
        Assert.Null(second.Cursor);
    }
}
