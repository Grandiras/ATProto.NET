using System.Net;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using static ATProtoNet.Tests.Server.Spaces.SpaceTestServer;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>
/// The SDK's own syncer against its own space server, over HTTP: every check the client makes
/// — the credential's binding, the MACs, the records' CIDs, the set hash — on what the server really
/// sends, and every check the server makes on what the client really signs.
/// </summary>
public class SpaceEndToEndTests : IAsyncLifetime
{
    private SpaceTestServer _server = null!;
    private SpaceUri _space = null!;
    private XrpcTestHost _syncer = null!;
    private TestNotificationHandler _notifications = null!;
    private HttpClient _http = null!;

    public async ValueTask InitializeAsync()
    {
        _server = await StartAsync();
        _space = await _server.CreateSpaceAsync();

        // The syncer's own service, which the space server's calls to its endpoint reach.
        _notifications = new TestNotificationHandler(_space, Syncer.Token);
        _syncer = await XrpcTestHost.StartAsync(services => services
            .AddSingleton<ISpaceNotificationHandler>(_notifications).AddSpaceNotificationReceiver<TestNotificationHandler>());
        _server.OnConfirm = ForwardAsync;
        _server.OnNotify = request => ForwardAsync(request).GetAwaiter().GetResult();

        _http = new HttpClient(_server.CreateHandler());
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _syncer.DisposeAsync();
        await _server.DisposeAsync();
    }

    private Task<HttpResponseMessage> ForwardAsync(HttpStub.RecordedRequest request) =>
        _syncer.Client.PostAsync(request.Path, new ByteArrayContent(request.Body) { Headers = { ContentType = new("application/json") } });

    // A syncer acting for an account, whose PDS mints its delegation tokens.
    private SpaceCredentialProvider Provider(Did account, SpaceNotifyEndpoint? notify = null) => new(
        new HttpStub().On("com.atproto.space.getDelegationToken", _ =>
            HttpStub.JsonResponse(HttpStub.Json(new { token = _server.DelegationToken(account, _space) }))).CreateClient(),
        new SpaceCredentialOptions { NotifyEndpointFactory = (_, _) => Task.FromResult(notify) },
        _http,
        _server.Resolver);

    private void Write(string rkey, string text)
    {
        var (rev, data) = _server.Repos.Write(_space, Member, rkey, text);
        _server.Services.GetRequiredService<SpaceRepoUpdateNotifier>().NotifyInBackground(_space, Member, rev, data);
    }

    [Fact]
    public async Task EveryRead_ThroughASpaceReader_Verifies()
    {
        Write("3l6oveex3ii2l", "first");
        Write("3l6oveex3ii2m", "second");
        Write("3l6oveex3ii2l", "edited");
        await Eventually.HoldsAsync(async () => (await _server.WritersAsync(_space)).Count == 1, "the write is reported");
        await using var provider = Provider(Member);

        using var host = await provider.CreateReaderForRepoAsync(_space, Authority);
        var writers = new List<SpaceWriterUpdate>();
        await foreach (var writer in host.Space.EnumerateWritersAsync(_space))
            writers.Add(writer);
        Assert.Equal(Member, Assert.Single(writers).Repo);

        using var reader = await provider.CreateReaderForRepoAsync(_space, Member);
        var commit = (await reader.Space.GetLatestCommitAsync(_space, Member)).Commit;
        var record = await reader.Space.GetRecordAsync(_space, Member, TestRepoHost.Collection, RecordKey.Parse("3l6oveex3ii2l"));
        Assert.Equal("edited", record.Value.GetProperty("text").GetString());

        await using (var download = await reader.Space.GetRepoAsync(_space, Member))
        {
            var repo = await download.ReadAsync();
            Assert.Equal(commit.Data, repo.Commit.Data);
            Assert.Equal(2, repo.Records.Count);
        }

        // The operation log, page by page, adds up to the same digest.
        var replayed = new SpaceRepoCommit();
        string? cursor = null;
        do
        {
            var page = await reader.Space.ListRepoOpsAsync(_space, Member, limit: 1, cursor: cursor);
            replayed.ApplyOps(page.Ops.Select(op => op.ToRepoOp()));
            cursor = page.Cursor;
        }
        while (cursor is not null);
        Assert.True(replayed.Matches(commit));

        Assert.Equal(2, (await reader.Space.ListRecordsAsync(_space, Member)).Records.Count);
        Assert.Equal([TestRepoHost.Blob], (await reader.Space.ListBlobsAsync(_space, Member)).Cids);
        await using var blob = await reader.Space.GetBlobAsync(_space, Member, TestRepoHost.Blob);
    }

    [Fact]
    public async Task Read_AnsweredUnderAnotherKemKeyThanTheAccountPublishes_IsNotTrusted()
    {
        Write("3l6oveex3ii2l", "first");
        using var published = AtProtoCrypto.GenerateP256Key();
        _server.Resolver.PublishAccount(Member, _server.KeyOf(Member), BaseUrl, published);
        await using var provider = Provider(Authority);
        using var reader = await provider.CreateReaderForRepoAsync(_space, Member);

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => reader.Space.GetLatestCommitAsync(_space, Member));
        await Assert.ThrowsAsync<SpaceRepoVerificationException>(
            () => reader.Space.GetRecordAsync(_space, Member, TestRepoHost.Collection, RecordKey.Parse("3l6oveex3ii2l")));
    }

    [Fact]
    public async Task SyncerThatRegistered_HearsOfAWriteARemovalAndTheDeletion()
    {
        await using var provider = Provider(Member, Syncer);
        Assert.Null((await provider.GetCredentialAsync(_space)).SpaceRev);

        Write("3l6oveex3ii2l", "first");
        await ReceivedAsync(1);
        await SucceedsAsync(_server.PostAsync(SpaceNsids.RemoveWriter, new { space = _space.Value, repo = Member.Value }));
        await ReceivedAsync(2);
        await _server.DeleteSpaceAsync(_space);
        var updates = await ReceivedAsync(3);

        var write = Assert.IsType<SpaceRepoWrite>(updates[0]);
        Assert.Equal((await _server.Repos.GetLatestCommitAsync(_space, Member))!.Data, write.Data);
        Assert.False(SpaceSyncer.NeedsCatchUp(checkpoint: null, write));
        Assert.False(SpaceSyncer.NeedsCatchUp(write.SpaceRev, updates[1]));
        Assert.IsType<SpaceDeletedUpdate>(updates[2]);

        // Which it confirms by asking again.
        var ex = await Assert.ThrowsAsync<SpaceCredentialException>(() => provider.GetCredentialAsync(_space, forceRenew: true));
        Assert.Equal(SpaceErrors.SpaceDeleted, ex.Error);
    }

    [Fact]
    public async Task SyncerThatDidNotIssueTheToken_IsNotRegistered()
    {
        await using var provider = Provider(Member, Syncer with { Token = "someone-elses" });

        var ex = await Assert.ThrowsAsync<SpaceCredentialException>(() => provider.GetCredentialAsync(_space));

        Assert.Equal(SpaceErrors.RegistrationNotConfirmed, ex.Error);
        Assert.Empty(await _server.Writers.ListRegistrationsAsync(_space));
    }

    [Fact]
    public async Task SpaceReadByAnyone_TakesNoAccount()
    {
        await _server.Spaces.UpdateSpaceAsync(_space, new MemberspacePolicy { PublicRead = true });
        Write("3l6oveex3ii2l", "first");
        await using var provider = new SpaceCredentialProvider(client: null, httpClient: _http, didResolver: _server.Resolver);

        using var reader = await provider.CreateReaderForRepoAsync(_space, Member);

        Assert.Equal(Member, (await reader.Space.GetLatestCommitAsync(_space, Member)).Commit.Repo);
    }

    private async Task<IReadOnlyList<SpaceUpdate>> ReceivedAsync(int count)
    {
        await Eventually.HoldsAsync(() => _notifications.Received.Count >= count, $"{count} notifications");
        return [.. _notifications.Received.Select(received => received.Update)];
    }
}
