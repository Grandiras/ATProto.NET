using System.Net;
using System.Text.Json;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Serialization;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using static ATProtoNet.Tests.Server.Spaces.SpaceTestServer;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>
/// The delivery of what an authority tells its syncers: updates on a best-effort basis, and the
/// notices that a registration expired or the space was deleted until they arrive.
/// </summary>
public class SpaceSyncerNotifierTests
{
    private static readonly SpaceUri Space = SpaceNamed("default");
    private static readonly SpaceNotifyEndpoint Other = new("https://other.example.com/base/", "other-token");

    private readonly HookedAuthorityStore _store = new();
    private readonly HttpStub _syncers = new HttpStub().Fallback(_ => HttpStub.Status(HttpStatusCode.OK));

    private SpaceSyncerNotifier Notifier(TimeProvider? clock = null) => new(_store, new HttpClient(_syncers), clock);

    private static SpaceRepoWrite Write(int n) => new() { Repo = Member, RepoRev = Rev1, Data = [1], SpaceRev = Tid.FromInt64(Rev1.ToInt64() + (n << 10)) };

    private Task RegisterAsync(SpaceNotifyEndpoint syncer, DateTimeOffset expiresAt) => _store.PutRegistrationAsync(Space, syncer, expiresAt);

    private async Task<SpaceNotifyRegistration?> RegistrationAsync(SpaceNotifyEndpoint? syncer = null) =>
        (await _store.ListRegistrationsAsync(Space)).SingleOrDefault(r => r.Endpoint == (syncer ?? Syncer));

    private IReadOnlyList<SpaceUpdate> UpdatesTo(SpaceNotifyEndpoint syncer) =>
    [
        .. _syncers.Requests.Where(r => r.Uri.Host == new Uri(syncer.Endpoint).Host)
            .Select(r => JsonSerializer.Deserialize<NotifySpaceUpdateRequest>(r.Body, AtProtoJsonDefaults.Options)!)
            .Where(body => body.Token == syncer.Token)
            .Select(body => body.Update),
    ];

    private void Answer(params HttpStatusCode[] statuses)
    {
        var answered = -1;
        _syncers.Fallback(_ => HttpStub.Status(statuses[Math.Min(Interlocked.Increment(ref answered), statuses.Length - 1)]));
    }

    // ── Updates ───────────────────────────────────────────────

    [Fact]
    public async Task NotifyUpdateAsync_ReachesEveryActiveRegistration_WithItsOwnToken()
    {
        await RegisterAsync(Syncer, DateTimeOffset.UtcNow.AddMinutes(1));
        await RegisterAsync(Other, DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.Equal(2, await Notifier().NotifyUpdateAsync(Space, Write(1)));

        Assert.Equal(Write(1).SpaceRev, Assert.IsType<SpaceRepoWrite>(Assert.Single(UpdatesTo(Syncer))).SpaceRev);
        Assert.IsType<SpaceRepoWrite>(Assert.Single(UpdatesTo(Other)));
        Assert.Contains("https://other.example.com/base/xrpc/com.atproto.space.notifySpaceUpdate", _syncers.Uris.Select(u => u.ToString()));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task NotifyUpdateAsync_RejectedUpdate_IsSentOnceAndCostsNobodyTheirRegistration(HttpStatusCode status)
    {
        // One that misses it finds the gap in prevSpaceRev.
        var clock = new InstantTimeProvider();
        _syncers.Fallback(r => r.Uri.Host == "syncer.example.com" ? HttpStub.Status(status) : HttpStub.Status(HttpStatusCode.OK));
        await RegisterAsync(Syncer, DateTimeOffset.UtcNow.AddMinutes(1));
        await RegisterAsync(Other, DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.Equal(1, await Notifier(clock).NotifyUpdateAsync(Space, Write(1)));

        Assert.Single(UpdatesTo(Syncer));
        Assert.Empty(clock.Delays);
        Assert.NotNull(await RegistrationAsync());
    }

    [Fact]
    public async Task NotifyUpdateAsync_HostileOrSlowSyncer_DoesNotKeepTheOthersWaiting()
    {
        var release = new TaskCompletionSource();
        var slow = Syncer with { Token = "slow" };
        _syncers.Fallback(async (request, _) =>
        {
            if (request.Uri.Host == "explode.example.com")
                throw new NotSupportedException("boom");
            if (request.JsonBody.GetProperty("token").GetString() == slow.Token)
                await release.Task;
            return HttpStub.Status(HttpStatusCode.OK);
        });
        foreach (var syncer in new[] { slow, new SpaceNotifyEndpoint("https://explode.example.com", "t"), Other })
            await RegisterAsync(syncer, DateTimeOffset.UtcNow.AddMinutes(1));

        var delivery = Notifier().NotifyUpdateAsync(Space, Write(1));
        await Eventually.HoldsAsync(() => UpdatesTo(Other).Count == 1, "the fast syncer is told while the slow one is still thinking");
        Assert.False(delivery.IsCompleted);

        release.SetResult();
        Assert.Equal(2, await delivery);
    }

    [Fact]
    public async Task NotifyUpdateAsync_StoreFailure_IsCountedAsNothingDelivered()
    {
        // Nobody awaits it, so a fault would go unobserved.
        _store.OnListedRegistrations = () => throw new InvalidOperationException("down");

        Assert.Equal(0, await Notifier().NotifyUpdateAsync(Space, Write(1)));
    }

    // ── Expiry notices ────────────────────────────────────────

    [Fact]
    public async Task NotifyUpdateAsync_LapsedRegistration_IsSentOneExpiryNoticeInPlaceOfUpdates_UntilItIsRenewed()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var notifier = Notifier(clock);
        await RegisterAsync(Syncer, clock.GetUtcNow().AddMinutes(10));

        // Until the instant it lapses, however long after that the next update comes.
        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(1));
        Assert.Equal(1, await notifier.NotifyUpdateAsync(Space, Write(1)));
        clock.Advance(TimeSpan.FromDays(30));
        Assert.Equal(0, await notifier.NotifyUpdateAsync(Space, Write(2)));
        await Eventually.HoldsAsync(async () => (await RegistrationAsync())!.ExpiryNotified, "the notice is recorded");
        Assert.Equal(0, await notifier.NotifyUpdateAsync(Space, Write(3)));

        await RegisterAsync(Syncer, clock.GetUtcNow().AddMinutes(10));
        Assert.Equal(1, await notifier.NotifyUpdateAsync(Space, Write(4)));
        clock.Advance(TimeSpan.FromMinutes(10));
        await notifier.NotifyUpdateAsync(Space, Write(5));
        await Eventually.HoldsAsync(async () => (await RegistrationAsync())!.ExpiryNotified, "the second lapse is noticed too");

        var updates = UpdatesTo(Syncer);
        Assert.Equal(
            [typeof(SpaceRepoWrite), typeof(SpaceRegistrationExpired), typeof(SpaceRepoWrite), typeof(SpaceRegistrationExpired)],
            updates.Select(u => u.GetType()));
        Assert.Equal([Write(2).SpaceRev, Write(5).SpaceRev], updates.OfType<SpaceRegistrationExpired>().Select(u => u.SpaceRev));
    }

    [Theory]
    [InlineData(408)]
    [InlineData(425)] // the reference retries 408, 425, 429, 500, 502, 503, 504, 522 and 524
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task ExpiryNotice_TransientFailure_IsRetriedUntilDelivered(int status)
    {
        Answer((HttpStatusCode)status, (HttpStatusCode)status, HttpStatusCode.OK);
        await RegisterAsync(Syncer, DateTimeOffset.UtcNow.AddMinutes(-1));

        await Notifier(new InstantTimeProvider()).NotifyUpdateAsync(Space, Write(1));

        await Eventually.HoldsAsync(async () => await RegistrationAsync() is null or { ExpiryNotified: true }, "the notice ends one way or the other");
        Assert.NotNull(await RegistrationAsync());
        Assert.Equal(3, UpdatesTo(Syncer).Count);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(410)]
    [InlineData(501)] // serves no such method
    public async Task ExpiryNotice_Rejected_UnregistersTheSyncer(int status)
    {
        // Which is how a syncer unregisters.
        Answer((HttpStatusCode)status);
        await RegisterAsync(Syncer, DateTimeOffset.UtcNow.AddMinutes(-1));

        await Notifier(new InstantTimeProvider()).NotifyUpdateAsync(Space, Write(1));

        await Eventually.HoldsAsync(async () => await RegistrationAsync() is null, "the registration is dropped");
        Assert.Single(UpdatesTo(Syncer));
    }

    [Fact]
    public async Task ExpiryNotice_SyncerOutOfReach_IsRetriedForThreeDaysBeforeItIsUnregistered()
    {
        var clock = new InstantTimeProvider();
        _syncers.Fallback(_ => throw new HttpRequestException("connection refused"));
        await RegisterAsync(Syncer, DateTimeOffset.UtcNow.AddMinutes(-1));

        await Notifier(clock).NotifyUpdateAsync(Space, Write(1));

        await Eventually.HoldsAsync(async () => await RegistrationAsync() is null, "the syncer is given up on");
        AssertBackoff(clock.Delays, TimeSpan.FromMinutes(1), TimeSpan.FromHours(12), window: TimeSpan.FromHours(72));
        Assert.Equal(clock.Delays.Count + 1, UpdatesTo(Syncer).Count);
    }

    [Theory]
    [InlineData("renewed")]
    [InlineData("gone")]
    public async Task ExpiryNotice_RegistrationChangedWhileRetrying_IsNotOwedAnyMore(string change)
    {
        var renewal = DateTimeOffset.UtcNow.AddYears(1);
        var clock = new InstantTimeProvider();
        _syncers.Fallback(async (_, _) =>
        {
            if (change == "renewed")
                await RegisterAsync(Syncer, renewal);
            else
                await _store.ClearSpaceAsync(Space);
            return HttpStub.Status(HttpStatusCode.ServiceUnavailable);
        });
        await RegisterAsync(Syncer, DateTimeOffset.UtcNow.AddMinutes(-1));
        var notifier = Notifier(clock);

        await notifier.NotifyUpdateAsync(Space, Write(1));
        await Eventually.HoldsAsync(() => clock.Delays.Count == 1, "the first attempt fails");

        // Nothing is marked or dropped either: the next lapse starts over.
        if (change == "renewed")
        {
            Assert.Equal(new SpaceNotifyRegistration(Syncer, renewal), await RegistrationAsync());
            _syncers.Fallback(_ => HttpStub.Status(HttpStatusCode.OK));
            await notifier.NotifyUpdateAsync(Space, Write(2));
            Assert.Equal([typeof(SpaceRegistrationExpired), typeof(SpaceRepoWrite)], UpdatesTo(Syncer).Select(u => u.GetType()));
        }
        else
        {
            Assert.Null(await RegistrationAsync());
            Assert.Single(UpdatesTo(Syncer));
        }
    }

    [Fact]
    public async Task ExpiryNotice_UpdateWhileOneIsStillBeingRetried_SendsNoSecond()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        Answer(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
        await RegisterAsync(Syncer, clock.GetUtcNow().AddMinutes(-1));
        var notifier = Notifier(clock);

        await notifier.NotifyUpdateAsync(Space, Write(1));
        await Eventually.HoldsAsync(() => UpdatesTo(Syncer).Count == 1, "the first attempt");
        await notifier.NotifyUpdateAsync(Space, Write(2));
        await notifier.NotifyUpdateAsync(Space, Write(3));
        Assert.Single(UpdatesTo(Syncer));

        await Eventually.HoldsAsync(
            async () =>
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                return (await RegistrationAsync())!.ExpiryNotified;
            },
            "the retry is delivered");
        Assert.Equal(2, UpdatesTo(Syncer).Count);
    }

    [Fact]
    public async Task ExpiryNotice_RegistrationThatLapsedAgainWhileAnOldNoticeWaits_IsSentForTheNewLapse()
    {
        // Retries are up to twelve hours apart and a registration lasts ten minutes, so one can be renewed
        // and lapse again between two of them. "On the next update to the space" the syncer is owed a notice
        // again; the old one will find it is not owed any more and send nothing.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        Answer(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
        var notifier = Notifier(clock);
        notifier.RetryBaseDelay = TimeSpan.FromHours(12);
        await RegisterAsync(Syncer, clock.GetUtcNow().AddMinutes(-1));
        await notifier.NotifyUpdateAsync(Space, Write(1));
        await Eventually.HoldsAsync(() => UpdatesTo(Syncer).Count == 1, "the first attempt");

        await RegisterAsync(Syncer, clock.GetUtcNow().AddMinutes(10));
        clock.Advance(TimeSpan.FromMinutes(11));
        await notifier.NotifyUpdateAsync(Space, Write(2));

        await Eventually.HoldsAsync(() => UpdatesTo(Syncer).Count == 2, "a notice for the second lapse");
        Assert.Equal(Write(2).SpaceRev, Assert.IsType<SpaceRegistrationExpired>(UpdatesTo(Syncer)[1]).SpaceRev);
    }

    [Fact]
    public async Task ExpiryNotice_TwoUpdatesAtOnce_AreOneLapse()
    {
        // The second update reads the registrations before the first one's notice is recorded, and acts on
        // them after. The reference authority claims a lapse in the database, so each is noticed once.
        await RegisterAsync(Syncer, DateTimeOffset.UtcNow.AddMinutes(-1));
        var notifier = Notifier();
        var read = new TaskCompletionSource();
        var proceed = new TaskCompletionSource();
        _store.OnListedRegistrations = () =>
        {
            _store.OnListedRegistrations = null;
            read.SetResult();
            return proceed.Task;
        };

        var second = notifier.NotifyUpdateAsync(Space, Write(2));
        await read.Task;
        await notifier.NotifyUpdateAsync(Space, Write(1));
        await Eventually.HoldsAsync(async () => (await RegistrationAsync())!.ExpiryNotified, "the first notice is recorded");
        proceed.SetResult();
        await second;

        Assert.Single(UpdatesTo(Syncer));
    }

    // ── Deletion notices ──────────────────────────────────────

    private Task NotifyDeletedAsync(TimeProvider clock, params SpaceNotifyEndpoint[] syncers) =>
        Notifier(clock).NotifyDeletedAsync(Space, syncers.Select(s => new SpaceNotifyRegistration(s, DateTimeOffset.UnixEpoch, ExpiryNotified: true)));

    [Fact]
    public async Task NotifyDeletedAsync_RetriesEachSyncerOnItsOwn()
    {
        var failures = 0;
        _syncers.Fallback(r => r.Uri.Host switch
        {
            "syncer.example.com" => Interlocked.Increment(ref failures) < 4 ? throw new HttpRequestException("down") : HttpStub.Status(HttpStatusCode.OK),
            "gone.example.com" => HttpStub.Status(HttpStatusCode.NotFound),
            _ => HttpStub.Status(HttpStatusCode.OK),
        });
        _store.OnListedRegistrations = () => throw new InvalidOperationException("the registrations went with the space");
        var gone = new SpaceNotifyEndpoint("https://gone.example.com", "t");
        await MarkDeletedAsync();

        await NotifyDeletedAsync(new InstantTimeProvider(), Syncer, Other, gone);

        Assert.All(UpdatesTo(Syncer), u => Assert.IsType<SpaceDeletedUpdate>(u));
        Assert.Equal((4, 1, 1), (UpdatesTo(Syncer).Count, UpdatesTo(Other).Count, UpdatesTo(gone).Count));
    }

    [Fact]
    public async Task NotifyDeletedAsync_SyncerOutOfReach_IsRetriedForThreeDays()
    {
        var clock = new InstantTimeProvider();
        Answer(HttpStatusCode.ServiceUnavailable);
        await MarkDeletedAsync();

        await NotifyDeletedAsync(clock, Syncer);

        AssertBackoff(clock.Delays, TimeSpan.FromMinutes(1), TimeSpan.FromHours(12), window: TimeSpan.FromHours(72));
    }

    [Fact]
    public async Task NotifyDeletedAsync_SpaceCreatedAgainWhileRetrying_IsNotSentAnyMore()
    {
        await MarkDeletedAsync();
        _syncers.Fallback(_ =>
        {
            _store.Inner.DeclareSpace(Space);
            return HttpStub.Status(HttpStatusCode.ServiceUnavailable);
        });

        await NotifyDeletedAsync(new InstantTimeProvider(), Syncer);

        Assert.Single(_syncers.Requests);
    }

    private Task MarkDeletedAsync()
    {
        _store.Inner.MarkDeleted(Space);
        return Task.CompletedTask;
    }

    // Each delay doubles up to the cap, jittered to between half and all of it, and the last attempt comes
    // after the window has closed.
    internal static void AssertBackoff(IReadOnlyList<TimeSpan> delays, TimeSpan first, TimeSpan cap, TimeSpan window)
    {
        var expected = first;
        foreach (var delay in delays)
        {
            Assert.InRange(delay, expected / 2, expected);
            expected = expected * 2 < cap ? expected * 2 : cap;
        }

        var total = delays.Aggregate(TimeSpan.Zero, (sum, delay) => sum + delay);
        Assert.InRange(total, window, window + cap);
    }
}
