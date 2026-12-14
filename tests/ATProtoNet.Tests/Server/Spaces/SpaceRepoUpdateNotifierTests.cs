using System.Net;
using System.Text.Json;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Serialization;
using ATProtoNet.Server.Authentication;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using static ATProtoNet.Tests.Server.Spaces.SpaceTestServer;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>The repo host's side of <c>notifyRepoUpdate</c>: telling a space's authority, until it has heard.</summary>
public sealed class SpaceRepoUpdateNotifierTests : IDisposable
{
    private const string AuthorityPds = "https://pds.example.com";

    private static readonly SpaceUri Space = SpaceNamed("default");

    private readonly AtProtoKey _authorityKey = AtProtoCrypto.GenerateP256Key();
    private readonly AtProtoKey _writerKey = AtProtoCrypto.GenerateK256Key();
    private readonly StubDidResolver _resolver = new();
    private readonly HttpStub _authority = new HttpStub().Fallback(_ => HttpStub.Status(HttpStatusCode.OK));
    private readonly CapturingLoggerProvider _logs = new();

    public SpaceRepoUpdateNotifierTests() =>
        _resolver.PublishAccount(Authority, _authorityKey, AuthorityPds).PublishAccount(Member, _writerKey, AuthorityPds);

    public void Dispose()
    {
        _authorityKey.Dispose();
        _writerKey.Dispose();
    }

    private SpaceRepoUpdateNotifier Notifier(TimeProvider? clock = null, ISpaceAccountSigner? signer = null) => new(
        _resolver, new HttpClient(_authority), signer ?? new TestAccountSigner().Add(Member, _writerKey), clock,
        LoggerFactory.Create(builder => builder.AddProvider(_logs)).CreateLogger<SpaceRepoUpdateNotifier>());

    private IEnumerable<Tid> SentRevisions =>
        _authority.Requests.Select(r => JsonSerializer.Deserialize<NotifyRepoUpdateRequest>(r.Body, AtProtoJsonDefaults.Options)!.RepoRev);

    private Task GivenUpAsync() =>
        Eventually.HoldsAsync(() => _logs.Entries.Any(e => e.Message.StartsWith("Gave up", StringComparison.Ordinal)), "the notifier gives up");

    [Fact]
    public async Task NotifyAsync_GoesToTheAuthoritysPds_SignedByTheWriter()
    {
        Assert.True(await Notifier().NotifyAsync(Space, Member, Rev1, [1, 2, 3]));

        var request = _authority.AssertPost(
            SpaceNsids.NotifyRepoUpdate, $$"""{"space":"{{Space}}","repo":"{{Member}}","repoRev":"{{Rev1}}","data":{"$bytes":"AQID"} }""");
        Assert.Equal($"{AuthorityPds}/xrpc/com.atproto.space.notifyRepoUpdate", request.Uri.ToString());
        var caller = await new ServiceAuthVerifier(_resolver, new InMemoryJtiReplayStore()).VerifyAsync(
            request.Headers.Authorization!.Parameter!, [Space.HostAudience, Authority.Value], Nsid.Parse(SpaceNsids.NotifyRepoUpdate));
        Assert.Equal(Member, caller.Issuer);
    }

    [Fact]
    public async Task NotifyAsync_WithoutTheWritersKey_SendsNothing()
    {
        // An authority accepts it from nobody else.
        Assert.False(await Notifier(signer: new TestAccountSigner()).NotifyAsync(Space, Member, Rev1, [1]));
        Assert.False(await Notifier(signer: new TestAccountSigner { Override = new(Authority, _authorityKey) }).NotifyAsync(Space, Member, Rev1, [1]));
        Assert.Empty(_authority.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task NotifyAsync_Failure_IsReportedAndNotRetried(HttpStatusCode status)
    {
        _authority.Fallback(_ => HttpStub.Status(status));

        Assert.False(await Notifier().NotifyAsync(Space, Member, Rev1, [1]));
        Assert.Single(_authority.Requests);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(425)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(0)] // no answer
    public async Task NotifyInBackground_TransientFailure_IsRetriedUntilDelivered(int status)
    {
        var attempts = 0;
        _authority.Fallback(_ => Interlocked.Increment(ref attempts) >= 4 ? HttpStub.Status(HttpStatusCode.OK)
            : status == 0 ? throw new HttpRequestException("down")
            : HttpStub.Status((HttpStatusCode)status));

        Notifier(new InstantTimeProvider()).NotifyInBackground(Space, Member, Rev1, [1]);

        await Eventually.HoldsAsync(() => _authority.Requests.Count == 4, "the fourth attempt, which succeeds");
    }

    [Theory]
    [InlineData(400)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task NotifyInBackground_RefusedByTheAuthority_IsDropped(int status)
    {
        _authority.Fallback(_ => HttpStub.Status((HttpStatusCode)status));

        Notifier(new InstantTimeProvider()).NotifyInBackground(Space, Member, Rev1, [1]);

        await GivenUpAsync();
        Assert.Single(_authority.Requests);
    }

    [Fact]
    public async Task NotifyInBackground_AuthorityThatDoesNotResolveYet_IsRetried()
    {
        var resolutions = 0;
        var resolver = new StubDidResolver((did, _) => Interlocked.Increment(ref resolutions) switch
        {
            1 => Task.FromException<DidDocument>(new DidResolutionException("the directory is down", DidResolutionErrorKind.NotFound, did)),
            2 => Task.FromResult(new DidDocument { Id = did }), // no PDS
            _ => Task.FromResult(StubDidResolver.AccountDocument(did, _authorityKey, AuthorityPds)),
        });
        var notifier = new SpaceRepoUpdateNotifier(
            resolver, new HttpClient(_authority), new TestAccountSigner().Add(Member, _writerKey), new InstantTimeProvider());

        notifier.NotifyInBackground(Space, Member, Rev1, [1]);

        await Eventually.HoldsAsync(() => _authority.Requests.Count == 1, "the delivery once it resolves");
    }

    [Fact]
    public async Task NotifyInBackground_AuthorityOutOfReach_IsRetriedForADay()
    {
        var clock = new InstantTimeProvider();
        _authority.Fallback(_ => HttpStub.Status(HttpStatusCode.BadGateway));

        Notifier(clock).NotifyInBackground(Space, Member, Rev1, [1]);

        await GivenUpAsync();
        SpaceSyncerNotifierTests.AssertBackoff(clock.Delays, TimeSpan.FromSeconds(5), TimeSpan.FromHours(1), window: TimeSpan.FromHours(24));
    }

    [Fact]
    public async Task NotifyInBackground_NewerRevisionWhileRetrying_ReplacesTheOlderOne()
    {
        // Per repo and space: an older or equal revision arriving late changes nothing.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var failing = true;
        _authority.Fallback(_ => HttpStub.Status(failing ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));
        var notifier = Notifier(clock);

        notifier.NotifyInBackground(Space, Member, Rev1, [1]);
        await Eventually.HoldsAsync(() => _authority.Requests.Count == 1, "the first attempt");
        failing = false;
        notifier.NotifyInBackground(Space, Member, Rev3, [3]);
        notifier.NotifyInBackground(Space, Member, Rev2, [2]);
        await AdvanceUntilAsync(clock, () => _authority.Requests.Count == 2);
        Assert.Equal([Rev1, Rev3], SentRevisions);
    }

    [Fact]
    public async Task NotifyInBackground_NewerRevisionWhileTheOlderIsInFlight_IsSentToo()
    {
        var release = new TaskCompletionSource();
        _authority.Fallback(async (_, _) =>
        {
            await release.Task;
            return HttpStub.Status(HttpStatusCode.Forbidden); // whatever became of the older one
        });
        var notifier = Notifier(new InstantTimeProvider());

        notifier.NotifyInBackground(Space, Member, Rev1, [1]);
        await Eventually.HoldsAsync(() => _authority.Requests.Count == 1, "the first attempt");
        notifier.NotifyInBackground(Space, Member, Rev2, [2]);
        release.SetResult();

        await GivenUpAsync();
        Assert.Equal([Rev1, Rev2], SentRevisions);
    }

    private static Task AdvanceUntilAsync(FakeTimeProvider clock, Func<bool> condition) => Eventually.HoldsAsync(
        () =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return condition();
        },
        "the retry");

    // ── A service that is its own authority ───────────────────

    [Fact]
    public async Task NotifyInBackground_OnTheAuthorityItself_RecordsTheWriteAndTellsSyncersWithoutCallingItself()
    {
        await using var server = await StartAsync();
        var space = await server.CreateSpaceAsync();
        await server.CredentialAsync(space, Member, Syncer);
        var notifier = server.Services.GetRequiredService<SpaceRepoUpdateNotifier>();

        Assert.True(await notifier.NotifyAsync(space, Member, Rev1, [1]));
        notifier.NotifyInBackground(space, Authority, Rev1, [2]);

        var writes = (await server.UpdatesAsync(2)).Cast<SpaceRepoWrite>().OrderBy(w => w.SpaceRev).ToList();
        Assert.Equal([Member, Authority], writes.Select(w => w.Repo));
        Assert.Equal(writes[0].SpaceRev, writes[1].PrevSpaceRev);
        Assert.Empty(server.Outbound.To(SpaceNsids.NotifyRepoUpdate));

        // It is held to the space's policy like anyone's.
        Assert.False(await notifier.NotifyAsync(space, Stranger, Rev1, [1]));
        Assert.Equal([Member, Authority], await server.WritersAsync(space));
    }

    [Fact]
    public async Task NotifyInBackground_OnTheAuthorityItself_IsRetriedThroughAManagingAppOutage()
    {
        await using var server = await StartAsync(services: s => s.AddSingleton<TimeProvider>(new InstantTimeProvider()));
        var space = await server.CreateSpaceAsync(new ManagedspacePolicy { ManagingApp = ManagingApp });
        var asked = 0;
        server.OnCheckAccess = _ => Task.FromResult(Interlocked.Increment(ref asked) < 3
            ? HttpStub.Status(HttpStatusCode.InternalServerError)
            : HttpStub.JsonResponse("""{"read":true,"write":true}"""));

        server.Services.GetRequiredService<SpaceRepoUpdateNotifier>().NotifyInBackground(space, Member, Rev1, [1]);

        await Eventually.HoldsAsync(async () => (await server.WritersAsync(space)).Count == 1, "the write is recorded");
        Assert.Equal(3, asked);
    }
}
