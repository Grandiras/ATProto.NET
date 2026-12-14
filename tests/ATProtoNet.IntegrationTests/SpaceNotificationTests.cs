using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Threading.Channels;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Serialization;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Server.Xrpc;
using ATProtoNet.Spaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace ATProtoNet.IntegrationTests;

/// <summary>
/// A space's host registering an SDK receiver and calling it: every kind of notification that does not
/// take a credential's lifetime to produce.
/// </summary>
[Collection("Spaces")]
public class SpaceNotificationTests(SpaceNetworkFixture fixture)
{
    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task Writes_ArriveInSequence()
    {
        await using var syncer = await SyncerHost.StartAsync();
        var space = await fixture.CreateSpaceAsync("notify-writes", members: [fixture.Member]);
        await using var provider = syncer.CreateProvider(fixture);
        var credential = await provider.GetCredentialAsync(space);
        Assert.Null(credential.SpaceRev);

        await fixture.WriteAsync(fixture.Member, space, "one");
        var first = Assert.IsType<SpaceRepoWrite>(await syncer.NextAsync(space));
        await fixture.WriteAsync(fixture.Authority, space, "two");
        var second = Assert.IsType<SpaceRepoWrite>(await syncer.NextAsync(space));

        Assert.Equal(fixture.Member.Did, first.Repo);
        Assert.Null(first.PrevSpaceRev);
        Assert.Equal(fixture.Authority.Did, second.Repo);
        Assert.Equal(first.SpaceRev, second.PrevSpaceRev);

        using var reader = await provider.CreateReaderForRepoAsync(space, fixture.Member.Did);
        var commit = (await reader.Space.GetLatestCommitAsync(space, fixture.Member.Did)).Commit;
        Assert.Equal(commit.Rev, first.RepoRev);
        Assert.Equal(commit.Data, first.Data);

        Assert.False(SpaceSyncer.NeedsCatchUp(credential.SpaceRev, first));
        Assert.False(SpaceSyncer.NeedsCatchUp(first.SpaceRev, second));
        Assert.False(SpaceSyncer.NeedsCatchUp(second.SpaceRev, first));
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task AMissedNotification_ShowsAsAGapThatListChangedReposCloses()
    {
        await using var syncer = await SyncerHost.StartAsync();
        var space = await fixture.CreateSpaceAsync("notify-gap", members: [fixture.Member]);
        await using var provider = syncer.CreateProvider(fixture);
        await provider.GetCredentialAsync(space);

        await fixture.WriteAsync(fixture.Member, space, "seen");
        var checkpoint = Assert.IsType<SpaceRepoWrite>(await syncer.NextAsync(space)).SpaceRev;

        await fixture.WriteAsync(fixture.Member, space, "missed");
        await syncer.NextAsync(space);
        await fixture.WriteAsync(fixture.Authority, space, "noticed");
        var update = await syncer.NextAsync(space);

        Assert.True(SpaceSyncer.NeedsCatchUp(checkpoint, update));

        using var host = await provider.CreateReaderForRepoAsync(space, space.Authority);
        var changed = new List<Did>();
        await foreach (var writer in new SpaceSyncer(space, new InMemorySpaceRepoStore()).ListChangedReposAsync(host.Space, checkpoint))
            changed.Add(writer.Repo);
        Assert.Equal([fixture.Member.Did, fixture.Authority.Did], changed);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task RemovingAMember_IsSentAsARemovalInTheSameSequence()
    {
        await using var syncer = await SyncerHost.StartAsync();
        var space = await fixture.CreateSpaceAsync("notify-removed", members: [fixture.Member]);
        await using var provider = syncer.CreateProvider(fixture);
        await provider.GetCredentialAsync(space);
        await fixture.WriteAsync(fixture.Member, space, "about to leave");
        var write = Assert.IsType<SpaceRepoWrite>(await syncer.NextAsync(space));

        await fixture.Authority.Client.Memberspace.RemoveMembersAsync(space, [fixture.Member.Did]);

        var removed = Assert.IsType<SpaceRepoRemoved>(await syncer.NextAsync(space));
        Assert.Equal(fixture.Member.Did, removed.Repo);
        Assert.Equal(write.SpaceRev, removed.PrevSpaceRev);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task Deletion_IsSentAndConfirmedByTheNextAuthorization()
    {
        await using var syncer = await SyncerHost.StartAsync();
        var space = await fixture.CreateSpaceAsync("notify-deleted");
        await using var provider = syncer.CreateProvider(fixture);
        await provider.GetCredentialAsync(space);

        await fixture.Authority.Client.Space.DeleteSpaceAsync(space);

        Assert.IsType<SpaceDeletedUpdate>(await syncer.NextAsync(space));
        var refusal = await Assert.ThrowsAsync<SpaceCredentialException>(() => provider.GetCredentialAsync(space, forceRenew: true));
        Assert.Equal(SpaceErrors.SpaceDeleted, refusal.Error);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ARegistrationTheSyncerDoesNotRecognize_IsRefused()
    {
        await using var syncer = await SyncerHost.StartAsync();
        var space = await fixture.CreateSpaceAsync("notify-unconfirmed");

        // A token the receiver never issued, as when someone else names its endpoint.
        await using var provider = fixture.CreateProvider(fixture.Authority, new SpaceCredentialOptions
        {
            NotifyEndpointFactory = (_, _) => Task.FromResult<SpaceNotifyEndpoint?>(new(syncer.Url, "not-a-token-it-issued")),
        });

        var refusal = await Assert.ThrowsAsync<SpaceCredentialException>(() => provider.GetCredentialAsync(space));
        Assert.Equal(SpaceErrors.RegistrationNotConfirmed, refusal.Error);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task TheReceiver_RefusesACallWithAnotherToken()
    {
        await using var syncer = await SyncerHost.StartAsync();
        var space = await fixture.CreateSpaceAsync("notify-forged");
        syncer.TokenFor(space);

        using var http = new HttpClient();
        using var response = await http.PostAsJsonAsync(
            $"{syncer.Url}/xrpc/com.atproto.space.notifySpaceUpdate",
            new NotifySpaceUpdateRequest { Space = space, Token = "guess", Update = new SpaceDeletedUpdate() },
            AtProtoJsonDefaults.Options);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(syncer.HasUpdates);
    }

    // An application that syncs spaces: an ASP.NET Core host with the SDK's receiver, reachable on localhost.
    private sealed class SyncerHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ConcurrentDictionary<SpaceUri, string> _tokens = new();
        private readonly Channel<(SpaceUri Space, SpaceUpdate Update)> _updates = Channel.CreateUnbounded<(SpaceUri, SpaceUpdate)>();

        private SyncerHost(string url)
        {
            Url = url;
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls(url);
            builder.Services.AddSingleton(this);
            builder.Services.AddSpaceNotificationReceiver<Handler>();
            _app = builder.Build();
            _app.MapXrpcEndpoints();
        }

        public string Url { get; }

        public bool HasUpdates => _updates.Reader.TryPeek(out _);

        public static async Task<SyncerHost> StartAsync()
        {
            var host = new SyncerHost(SpaceNetworkFixture.NextLocalUrl());
            await host._app.StartAsync();
            return host;
        }

        public string TokenFor(SpaceUri space) =>
            _tokens.GetOrAdd(space, _ => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

        public SpaceCredentialProvider CreateProvider(SpaceNetworkFixture fixture) =>
            fixture.CreateProvider(fixture.Authority, new SpaceCredentialOptions
            {
                NotifyEndpointFactory = (space, _) => Task.FromResult<SpaceNotifyEndpoint?>(new(Url, TokenFor(space))),
            });

        public async Task<SpaceUpdate> NextAsync(SpaceUri space)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var (from, update) = await _updates.Reader.ReadAsync(timeout.Token);
            Assert.Equal(space, from);
            return update;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();

        private sealed class Handler(SyncerHost host) : ISpaceNotificationHandler
        {
            public ValueTask<string?> GetTokenAsync(SpaceUri space, CancellationToken cancellationToken) =>
                ValueTask.FromResult(host._tokens.GetValueOrDefault(space));

            public Task HandleAsync(SpaceUri space, SpaceUpdate update, CancellationToken cancellationToken) =>
                host._updates.Writer.WriteAsync((space, update), cancellationToken).AsTask();
        }
    }
}
