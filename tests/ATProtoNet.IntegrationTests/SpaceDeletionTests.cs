using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;

namespace ATProtoNet.IntegrationTests;

/// <summary>
/// What a deleted space leaves behind, and what each member does about their own records.
/// </summary>
[Collection("Spaces")]
public class SpaceDeletionTests(SpaceNetworkFixture fixture)
{
    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task DeleteSpaceAsync_AnswersSpaceDeletedWhoeverAsks()
    {
        var space = await fixture.CreateSpaceAsync("deleted-credential", members: [fixture.Member]);
        await using var provider = fixture.CreateProvider(fixture.Member);
        await provider.GetCredentialAsync(space);

        await fixture.Authority.Client.Space.DeleteSpaceAsync(space);
        await fixture.Authority.Client.Space.DeleteSpaceAsync(space);

        // A syncer that missed the notice can tell this from an authority that is merely down, even one
        // that has no account left to ask with.
        var refusal = await Assert.ThrowsAsync<SpaceCredentialException>(() => provider.GetCredentialAsync(space, forceRenew: true));
        Assert.Equal(SpaceErrors.SpaceDeleted, refusal.Error);

        await using var anonymous = fixture.CreateProvider(actor: null);
        refusal = await Assert.ThrowsAsync<SpaceCredentialException>(() => anonymous.GetCredentialAsync(space));
        Assert.Equal(SpaceErrors.SpaceDeleted, refusal.Error);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task DeleteSpaceAsync_DeletesTheAuthoritysRecordsAndKeepsTheMembers()
    {
        var space = await fixture.CreateSpaceAsync("deleted-records", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Authority, space, "the authority's");
        var kept = await fixture.WriteAsync(fixture.Member, space, "the member's own");

        await fixture.Authority.Client.Space.DeleteSpaceAsync(space);

        Assert.Equal(kept.Cid, (await fixture.Member.Client.Space.GetRecordAsync(kept.Uri)).Cid);

        var gone = await Assert.ThrowsAnyAsync<XrpcException>(
            () => fixture.Authority.Client.Space.GetLatestCommitAsync(space, fixture.Authority.Did));
        Assert.Equal(SpaceErrors.RepoNotFound, gone.Error);

        // The member finds the leftovers among their spaces and clears them.
        Assert.Contains(space, await SpacesOfMemberAsync());
        await fixture.Member.Client.Space.ClearRecordsAsync(space, fixture.Member.Did);
        Assert.Empty((await fixture.Member.Client.Space.ListRecordsAsync(space, fixture.Member.Did)).Records);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ASpaceCreatedAgain_StartsWithNoMembersOverTheRecordsStillHeld()
    {
        var space = await fixture.CreateSpaceAsync("deleted-again", members: [fixture.Member]);
        var kept = await fixture.WriteAsync(fixture.Member, space, "from before");
        await fixture.Authority.Client.Space.DeleteSpaceAsync(space);

        Assert.Equal(space, await fixture.Authority.Client.Space.CreateSpaceAsync(
            space.SpaceType, new MemberspacePolicy(), space.Skey));

        Assert.Empty((await fixture.Authority.Client.Memberspace.ListMembersAsync(space)).Members);

        // What a member still holds under the space becomes readable under its new policy.
        await using var provider = fixture.CreateProvider(fixture.Authority);
        using var reader = await provider.CreateReaderForRepoAsync(space, fixture.Member.Did);
        Assert.Equal(kept.Cid, (await reader.Space.GetRecordAsync(kept.Uri)).Cid);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task AnAuthority_CannotWriteIntoItsOwnSpaceBeforeItExists()
    {
        var space = SpaceUri.Create(fixture.Authority.Did, SpaceNetworkFixture.SpaceType, RecordKey.Parse("never-created"));

        var refusal = await Assert.ThrowsAnyAsync<XrpcException>(() => fixture.WriteAsync(fixture.Authority, space, "too early"));
        Assert.Equal(SpaceErrors.SpaceNotFound, refusal.Error);

        // A member's PDS does not check another authority's space.
        await fixture.WriteAsync(fixture.Member, space, "nobody's space");
        await fixture.Member.Client.Space.ClearRecordsAsync(space, fixture.Member.Did);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ArchivesOfASpace_ImportWhereTheyCameFrom()
    {
        // Migration copies a space with its meta archive, then each repo in it; here to the same host, over a
        // space that was deleted in between.
        var space = await fixture.CreateSpaceAsync("deleted-import", members: [fixture.Member]);
        var written = await fixture.WriteAsync(fixture.Authority, space, "moves along");

        using var meta = new MemoryStream();
        await using (var export = await fixture.Authority.Client.Space.ExportSpaceMetaAsync(space))
            await export.Content.CopyToAsync(meta);
        using var repo = new MemoryStream();
        await using (var export = await fixture.Authority.Client.Space.GetRepoAsync(space, fixture.Authority.Did))
            await export.Content.CopyToAsync(repo);

        await fixture.Authority.Client.Space.DeleteSpaceAsync(space);
        meta.Position = repo.Position = 0;
        await fixture.Authority.Client.Space.ImportSpaceMetaAsync(meta);
        await fixture.Authority.Client.Space.ImportRepoAsync(repo);

        Assert.Equal(fixture.Member.Did, Assert.Single((await fixture.Authority.Client.Memberspace.ListMembersAsync(space)).Members).Did);
        Assert.Equal(written.Cid, (await fixture.Authority.Client.Space.GetRecordAsync(written.Uri)).Cid);
    }

    private async Task<IReadOnlyList<SpaceUri>> SpacesOfMemberAsync()
    {
        var spaces = new List<SpaceUri>();
        string? cursor = null;
        do
        {
            var page = await fixture.Member.Client.Space.ListSpacesAsync(cursor: cursor);
            spaces.AddRange(page.Spaces.Select(view => view.Space));
            cursor = page.Cursor;
        }
        while (cursor is not null);
        return spaces;
    }
}
