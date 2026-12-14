using System.Collections.Concurrent;
using System.Net;
using System.Text;
using ATProtoNet.Http;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using static ATProtoNet.Tests.Server.Spaces.SpaceTestServer;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>A syncer's handler: it knows the token of one space, and keeps what it is told.</summary>
internal sealed class TestNotificationHandler(SpaceUri space, string token) : ISpaceNotificationHandler
{
    public ConcurrentQueue<(SpaceUri Space, SpaceUpdate Update)> Received { get; } = new();

    public ValueTask<string?> GetTokenAsync(SpaceUri asked, CancellationToken cancellationToken) =>
        ValueTask.FromResult(asked == space ? token : null);

    public Task HandleAsync(SpaceUri about, SpaceUpdate update, CancellationToken cancellationToken)
    {
        Received.Enqueue((about, update));
        return Task.CompletedTask;
    }
}

/// <summary>The syncer's side of the notifications: what a service that only syncs spaces serves.</summary>
public class SpaceNotificationReceiverTests : IAsyncLifetime
{
    private static readonly SpaceUri Space = SpaceNamed("default");

    private readonly TestNotificationHandler _handler = new(Space, Syncer.Token);
    private XrpcTestHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await XrpcTestHost.StartAsync(services =>
        services.AddSingleton<ISpaceNotificationHandler>(_handler).AddSpaceNotificationReceiver<TestNotificationHandler>());

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private Task<HttpResponseMessage> PostAsync(string nsid, string json) =>
        _host.Client.PostAsync($"/xrpc/{nsid}", new StringContent(json, Encoding.UTF8, "application/json"));

    private Task<HttpResponseMessage> ConfirmAsync(SpaceUri space, string? token, string challenge = "a-challenge") =>
        PostAsync("com.atproto.space.confirmRegistration", HttpStub.Json(new { space = space.Value, token, challenge }));

    private Task<HttpResponseMessage> NotifyAsync(SpaceUri space, string? token, string update) =>
        PostAsync("com.atproto.space.notifySpaceUpdate", $$"""{"space":"{{space}}","token":{{(token is null ? "null" : $"\"{token}\"")}},"update":{{update}}}""");

    [Fact]
    public async Task ConfirmRegistration_WithTheSpacesToken_EchoesTheChallenge()
    {
        using var response = await SucceedsAsync(ConfirmAsync(Space, Syncer.Token));

        Assert.Equal("""{"challenge":"a-challenge"}""", await response.Content.ReadAsStringAsync());
        Assert.Empty(_handler.Received);
    }

    [Theory]
    [InlineData("default", "guessed")]
    [InlineData("default", "syncer-toke")]
    [InlineData("default", "")]
    [InlineData("other", "syncer-token")] // a token is good for the space it was issued for
    [InlineData("other", "")]
    public async Task EitherMethod_WithATokenItDidNotIssueForTheSpace_IsRefused(string skey, string token)
    {
        await RefusedAsync(SpaceErrors.NotAuthorized, ConfirmAsync(SpaceNamed(skey), token));

        // A 4xx: refusing its expiry notice is how a syncer unregisters.
        await RefusedAsync(SpaceErrors.NotAuthorized, NotifyAsync(SpaceNamed(skey), token, """{"$type":"com.atproto.space.notifySpaceUpdate#spaceDeleted"}"""), HttpStatusCode.Forbidden);
        Assert.Empty(_handler.Received);
    }

    [Fact]
    public async Task NotifySpaceUpdate_HandsEveryKindOfUpdateToTheHandler()
    {
        foreach (var update in new[]
        {
            $$"""{"$type":"com.atproto.space.defs#repoWrite","repo":"{{Member}}","repoRev":"{{Rev1}}","data":{"$bytes":"AQID"},"spaceRev":"{{Rev3}}","prevSpaceRev":"{{Rev2}}"}""",
            $$"""{"$type":"com.atproto.space.defs#repoRemoved","repo":"{{Member}}","spaceRev":"{{Rev3}}"}""",
            """{"$type":"com.atproto.space.notifySpaceUpdate#spaceDeleted"}""",
            $$"""{"$type":"com.atproto.space.notifySpaceUpdate#registrationExpired","spaceRev":"{{Rev3}}"}""",
            """{"$type":"com.example.somethingNew","detail":1}""", // the union is open
        })
            await SucceedsAsync(NotifyAsync(Space, Syncer.Token, update));

        Assert.All(_handler.Received, received => Assert.Equal(Space, received.Space));
        Assert.Collection(
            _handler.Received.Select(received => received.Update),
            update =>
            {
                var write = Assert.IsType<SpaceRepoWrite>(update);
                Assert.Equal((Member, Rev1, Rev3, Rev2), (write.Repo, write.RepoRev, write.SpaceRev, write.PrevSpaceRev));
                Assert.Equal([1, 2, 3], write.Data);
            },
            update => Assert.Null(Assert.IsType<SpaceRepoRemoved>(update).PrevSpaceRev),
            update => Assert.IsType<SpaceDeletedUpdate>(update),
            update => Assert.Equal(Rev3, Assert.IsType<SpaceRegistrationExpired>(update).SpaceRev),
            update => Assert.Equal("com.example.somethingNew", Assert.IsType<UnknownSpaceUpdate>(update).Type));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"$type":"com.atproto.space.defs#repoWrite","repo":"alice.example.com"}""")]
    public async Task NotifySpaceUpdate_MalformedUpdate_IsARequestError(string update)
    {
        await RefusedAsync(XrpcErrors.InvalidRequest, NotifyAsync(Space, Syncer.Token, update));
        Assert.Empty(_handler.Received);
    }
}
