using System.Text.Json;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Memberspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Server.Xrpc;
using ATProtoNet.Spaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace ATProtoNet.IntegrationTests;

/// <summary>
/// The SDK's space server beside a reference PDS: each side verifying what the other signed.
/// </summary>
[Collection("Spaces")]
public class SpaceServerTests(SpaceNetworkFixture fixture)
{
    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task AnSdkAuthority_GatesASpaceWhoseMemberIsOnAReferencePds()
    {
        await using var server = await SpaceServer.StartAsync(fixture);
        var space = SpaceUri.Create(server.Did, SpaceNetworkFixture.SpaceType, RecordKey.Parse("sdk-authority"));
        var spaces = server.Services.GetRequiredService<ISpaceManagementStore>();
        await spaces.CreateSpaceAsync(space, new MemberspacePolicy());
        await spaces.PutMembersAsync(space, [new SpaceMember { Did = fixture.Member.Did, Read = true, Write = true }]);

        // The member's PDS reports the write to the SDK's authority, with service auth of its own.
        var written = await fixture.WriteAsync(fixture.Member, space, "on a reference PDS");
        var writers = await fixture.ReadWritersAsync(space, writers => writers.Count == 1, reader: fixture.Member);
        Assert.Equal(fixture.Member.Did, Assert.Single(writers).Repo);

        // A delegation token from the reference PDS, exchanged for the SDK's credential, presented to the
        // reference PDS.
        await using var provider = fixture.CreateProvider(fixture.Member);
        using var reader = await provider.CreateReaderForRepoAsync(space, fixture.Member.Did);
        Assert.Equal(written.Cid, (await reader.Space.GetRecordAsync(written.Uri)).Cid);

        await using var outsider = fixture.CreateProvider(fixture.Outsider);
        var refusal = await Assert.ThrowsAsync<SpaceCredentialException>(() => outsider.GetCredentialAsync(space));
        Assert.Equal(SpaceErrors.SpaceNotFound, refusal.Error);

        // Revoked by the authority, refused by the writer's PDS.
        var delivered = await server.Services.GetRequiredService<SpaceCredentialRevoker>()
            .RevokeAsync(space, [reader.Credential.Token.TokenId!]);
        Assert.Equal(1, delivered);
        var revoked = await Assert.ThrowsAnyAsync<Http.XrpcException>(() => reader.Space.GetRecordAsync(written.Uri));
        Assert.Equal(SpaceErrors.CredentialRevoked, revoked.Error);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task AnSdkRepoHost_ServesItsRepoForAReferenceAuthoritysCredential()
    {
        await using var server = await SpaceServer.StartAsync(fixture);
        var space = await fixture.CreateSpaceAsync("sdk-repo-host", new MemberspacePolicy { PublicWrite = true }, [fixture.Member]);
        server.Repo.Write(space, server.Did, "one", "hosted by the SDK");
        server.Repo.Write(space, server.Did, "two", "so is this");
        var commit = server.Repo.Commit;
        server.Services.GetRequiredService<SpaceRepoUpdateNotifier>().NotifyInBackground(space, server.Did, commit.Rev, commit.Data);

        // Found through the reference authority's writer set, read from the SDK's host.
        var writer = Assert.Single(await fixture.ReadWritersAsync(space, writers => writers.Count == 1));
        await using var provider = fixture.CreateProvider(fixture.Member);
        using var reader = await provider.CreateReaderForRepoAsync(space, writer.Repo);
        Assert.Equal(server.Url, reader.HostUrl);

        var record = await reader.Space.GetRecordAsync(
            space, server.Did, SpaceNetworkFixture.Collection, RecordKey.Parse("one"));
        Assert.Equal("hosted by the SDK", record.Value.GetProperty("text").GetString());

        var store = new InMemorySpaceRepoStore();
        var result = await new SpaceSyncer(space, store).SyncRepoAsync(reader.Space, new SpaceRepoCursor(server.Did));
        Assert.Equal(SpaceSyncOutcome.Recovered, result.Outcome);
        Assert.Equal(2, store.Count(server.Did));
    }

    // A service that is an authority for its own DID and hosts that account's one repo.
    private sealed class SpaceServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private SpaceServer(string url, Did did, AtProtoKey signingKey, AtProtoKey kemKey)
        {
            Url = url;
            Did = did;
            Repo = new SingleRepo(kemKey);

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls(url);
            builder.Services.AddAtProtoIdentity(options =>
            {
                options.PlcDirectoryUrl = new Uri(TestConfig.PlcUrl);
                options.AllowPrivateNetworks = true;
            });
            builder.Services.AddSingleton(Repo);
            builder.Services.AddSingleton<ISpaceAccountSigner>(new SingleAccountSigner(did, signingKey));
            builder.Services
                .AddAtProtoSpaces(options => options.ServiceDid = did)
                .AddSpaceAuthority<InMemorySpaceAuthorityStore>(signingKey)
                .AddSpaceManagement<InMemorySpaceManagementStore>()
                .AddSpaceRepoHost<SingleRepoHost>();

            _app = builder.Build();
            _app.MapXrpcEndpoints();
        }

        public string Url { get; }

        public Did Did { get; }

        public SingleRepo Repo { get; }

        public IServiceProvider Services => _app.Services;

        public static async Task<SpaceServer> StartAsync(SpaceNetworkFixture fixture)
        {
            var url = SpaceNetworkFixture.NextLocalUrl();
            var signingKey = AtProtoCrypto.GenerateK256Key();
            var kemKey = AtProtoCrypto.GenerateP256Key();
            var server = new SpaceServer(url, await fixture.RegisterDidAsync(signingKey, url, kemKey), signingKey, kemKey);
            await server._app.StartAsync();
            return server;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    private sealed class SingleRepo(AtProtoKey kemKey)
    {
        public AtProtoKey KemKey => kemKey;

        public List<SpaceRepoRecord> Records { get; } = [];

        public SpaceCommit Commit { get; private set; } = null!;

        public void Write(SpaceUri space, Did repo, string rkey, string text)
        {
            var value = JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                ["$type"] = SpaceNetworkFixture.Collection.Value,
                ["text"] = text,
            });
            Records.Add(SpaceRepoRecord.Create(SpaceNetworkFixture.Collection, RecordKey.Parse(rkey), value));
            Commit = SpaceRepoCommit.FromRecords(Records.Select(r => (r.Collection, r.Rkey, r.Cid))).ToCommit(space, repo, Tid.Next());
        }
    }

    // The smallest repo host: it keeps no operation log, so a syncer recovers the whole repo.
    private sealed class SingleRepoHost(SingleRepo repo) : ISpaceRepoHost
    {
        public Task<bool> HostsAccountAsync(Did did, CancellationToken cancellationToken = default) =>
            Task.FromResult(did == repo.Commit.Repo);

        public ValueTask<AtProtoKey?> GetKemKeyAsync(Did did, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<AtProtoKey?>(repo.KemKey);

        public Task<GetSpaceRecordResponse?> GetRecordAsync(
            SpaceUri space, Did repoDid, Nsid collection, RecordKey rkey, CancellationToken cancellationToken = default)
        {
            var record = repo.Records.Single(r => r.Collection == collection && r.Rkey == rkey);
            return Task.FromResult<GetSpaceRecordResponse?>(new GetSpaceRecordResponse
            {
                Uri = space.Record(repoDid, collection, rkey),
                Cid = record.Cid,
                Value = ATProtoNet.Repo.DagCborDecoder.Decode(record.Bytes),
            });
        }

        public Task<SpaceCommit?> GetLatestCommitAsync(SpaceUri space, Did repoDid, CancellationToken cancellationToken = default) =>
            Task.FromResult<SpaceCommit?>(repo.Commit);

        public Task<SpaceRepoContent?> GetRepoAsync(SpaceUri space, Did repoDid, CancellationToken cancellationToken = default) =>
            Task.FromResult<SpaceRepoContent?>(new SpaceRepoContent(
                repo.Commit, new MemoryStream(SpaceRepoStar.Serialize(repo.Commit, repo.Records))));

        public Task<ListSpaceRepoOpsResponse?> ListRepoOpsAsync(
            SpaceUri space, Did repoDid, Tid? since, bool excludeValues, int limit, string? cursor, CancellationToken cancellationToken = default) =>
            Task.FromResult<ListSpaceRepoOpsResponse?>(new ListSpaceRepoOpsResponse { Ops = [], Commit = repo.Commit });

        public Task<ListSpaceRecordsResponse> ListRecordsAsync(
            SpaceUri space, Did repoDid, Nsid? collection, bool excludeValues, int limit, string? cursor, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ListSpaceBlobsResponse> ListBlobsAsync(
            SpaceUri space, Did repoDid, int limit, string? cursor, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SpaceBlobContent?> GetBlobAsync(SpaceUri space, Did repoDid, Cid cid, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
