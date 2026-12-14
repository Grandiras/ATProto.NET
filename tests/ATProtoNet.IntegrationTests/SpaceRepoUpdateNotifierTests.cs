using ATProtoNet.Auth;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;

namespace ATProtoNet.IntegrationTests;

/// <summary>
/// An SDK repo host telling a reference space authority about its accounts' writes.
/// </summary>
/// <remarks>
/// The writer is a DID the test registers with the network's own PLC directory, with a signing key the test
/// holds, standing in for an account an SDK-based PDS hosts.
/// </remarks>
[Collection("Spaces")]
public class SpaceRepoUpdateNotifierTests(SpaceNetworkFixture fixture)
{
    private static readonly byte[] Digest = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task NotifyAsync_SignedAsTheWriter_PutsTheRepoInTheWriterSet()
    {
        using var key = AtProtoCrypto.GenerateK256Key();
        var writer = await RegisterWriterAsync(key);
        var space = await fixture.CreateSpaceAsync("update-writer", new MemberspacePolicy { PublicWrite = true });
        var rev = Tid.Next();

        Assert.True(await CreateNotifier(writer, key).NotifyAsync(space, writer, rev, Digest));

        var listed = Assert.IsType<SpaceRepoWrite>(Assert.Single(await fixture.ReadWritersAsync(space, writers => writers.Count == 1)));
        Assert.Equal(writer, listed.Repo);
        Assert.Equal(rev, listed.RepoRev);
        Assert.Equal(Digest, listed.Data);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task NotifyAsync_IgnoresARevisionTheAuthorityAlreadyHas()
    {
        using var key = AtProtoCrypto.GenerateP256Key();
        var writer = await RegisterWriterAsync(key);
        var space = await fixture.CreateSpaceAsync("update-stale", new MemberspacePolicy { PublicWrite = true });
        var notifier = CreateNotifier(writer, key);
        var older = Tid.Next();
        var newer = Tid.Next();

        await notifier.NotifyAsync(space, writer, newer, Digest);
        await notifier.NotifyAsync(space, writer, older, new byte[32]);

        var listed = Assert.IsType<SpaceRepoWrite>(Assert.Single(await fixture.ReadWritersAsync(space, writers => writers.Count == 1)));
        Assert.Equal(newer, listed.RepoRev);
        Assert.Equal(Digest, listed.Data);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task NotifyAsync_ReportsWhatTheAuthorityRefuses()
    {
        using var key = AtProtoCrypto.GenerateK256Key();
        using var otherKey = AtProtoCrypto.GenerateK256Key();
        var writer = await RegisterWriterAsync(key);
        var open = await fixture.CreateSpaceAsync("update-refused", new MemberspacePolicy { PublicWrite = true });
        var closed = await fixture.CreateSpaceAsync("update-refused-member");
        var future = Tid.FromInt64(Tid.Next().ToInt64() + (3600L * 1_000_000 << 10));

        Assert.False(await CreateNotifier(writer, otherKey).NotifyAsync(open, writer, Tid.Next(), Digest));
        Assert.False(await CreateNotifier(writer, key).NotifyAsync(open, writer, future, Digest));
        Assert.False(await CreateNotifier(writer, key).NotifyAsync(closed, writer, Tid.Next(), Digest));

        // The host holds no key for the account, so there is nobody to sign as.
        Assert.False(await CreateNotifier(writer, key).NotifyAsync(open, fixture.Member.Did, Tid.Next(), Digest));

        Assert.Empty(await fixture.ReadWritersAsync(open, _ => true));
        Assert.Empty(await fixture.ReadWritersAsync(closed, _ => true));
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task NotifyInBackground_DeliversTheLatestRevision()
    {
        using var key = AtProtoCrypto.GenerateK256Key();
        var writer = await RegisterWriterAsync(key);
        var space = await fixture.CreateSpaceAsync("update-background", new MemberspacePolicy { PublicWrite = true });
        var notifier = CreateNotifier(writer, key);
        var revs = Enumerable.Range(0, 5).Select(_ => Tid.Next()).ToList();

        foreach (var rev in revs)
            notifier.NotifyInBackground(space, writer, rev, Digest);

        var writers = await fixture.ReadWritersAsync(space, writers => writers.SingleOrDefault() is SpaceRepoWrite w && w.RepoRev == revs[^1]);
        Assert.Equal(revs[^1], Assert.IsType<SpaceRepoWrite>(Assert.Single(writers)).RepoRev);
    }

    private SpaceRepoUpdateNotifier CreateNotifier(Did writer, AtProtoKey key) =>
        new(fixture.DidResolver, new HttpClient(), new SingleAccountSigner(writer, key));

    private Task<Did> RegisterWriterAsync(AtProtoKey key) => fixture.RegisterDidAsync(key, "https://sdk-host.example.com");
}

/// <summary>Signs as the one account whose key it holds.</summary>
internal sealed class SingleAccountSigner(Did account, AtProtoKey key) : ISpaceAccountSigner
{
    private readonly ServiceAuthGenerator _generator = new(account, key);

    public ValueTask<ServiceAuthGenerator?> GetSignerAsync(Did requested, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(requested == account ? _generator : null);
}
