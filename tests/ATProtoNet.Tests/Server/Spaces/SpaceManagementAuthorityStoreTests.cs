using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>
/// The bridge between the two stores. Which spaces exist is what <c>createSpace</c> and
/// <c>deleteSpace</c> write to the management store; the writer set and the registrations are the
/// authority's own, and nothing copies one into the other.
/// </summary>
public class SpaceManagementAuthorityStoreTests
{
    private static readonly SpaceUri Space = SpaceUri.Parse("at:space/did:plc:authority/com.example.forum/main");

    private readonly InMemorySpaceManagementStore _spaces = new();
    private readonly InMemorySpaceAuthorityStore _inner = new();

    private SpaceManagementAuthorityStore Store => new(_inner, _spaces);

    [Fact]
    public async Task GetSpaceStateAsync_FollowsTheManagementStore()
    {
        // Read rather than copied, so deleting or re-creating a space needs no second write.
        Assert.Equal(SpaceAccessOutcome.SpaceNotFound, await Store.GetSpaceStateAsync(Space));

        await _spaces.CreateSpaceAsync(Space, new PersonalspacePolicy());
        Assert.Equal(SpaceAccessOutcome.Granted, await Store.GetSpaceStateAsync(Space));

        await _spaces.DeleteSpaceAsync(Space);
        Assert.Equal(SpaceAccessOutcome.SpaceDeleted, await Store.GetSpaceStateAsync(Space));

        await _spaces.CreateSpaceAsync(Space, new PersonalspacePolicy());
        Assert.Equal(SpaceAccessOutcome.Granted, await Store.GetSpaceStateAsync(Space));
    }

    [Fact]
    public async Task GetSpaceStateAsync_ForASpaceDeclaredToTheInnerStore_FallsThrough()
    {
        // A service may run a policy of its own alongside the baseline ones; those spaces are still
        // declared to the authority store directly.
        _inner.DeclareSpace(Space);

        Assert.Equal(SpaceAccessOutcome.Granted, await Store.GetSpaceStateAsync(Space));
    }
}

/// <summary>The bridge passes everything but existence through to the store it wraps, unchanged.</summary>
public sealed class SpaceManagementAuthorityStoreContractTests : SpaceAuthorityStoreContractTests
{
    private readonly InMemorySpaceAuthorityStore _inner = new();

    protected override ISpaceAuthorityStore CreateStore() => new SpaceManagementAuthorityStore(_inner, new InMemorySpaceManagementStore());

    protected override Task DeclareSpaceAsync(ISpaceAuthorityStore store, SpaceUri space)
    {
        _inner.DeclareSpace(space);
        return Task.CompletedTask;
    }

    protected override Task MarkDeletedAsync(ISpaceAuthorityStore store, SpaceUri space)
    {
        _inner.MarkDeleted(space);
        return Task.CompletedTask;
    }
}
