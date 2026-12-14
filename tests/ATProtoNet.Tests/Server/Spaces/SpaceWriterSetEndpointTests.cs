using System.Net;
using System.Text.Json;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using static ATProtoNet.Tests.Server.Spaces.SpaceTestServer;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>
/// The writer set over HTTP: <c>notifyRepoUpdate</c>, which is how a repo gets into it,
/// <c>listWriters</c>, which is how a syncer reads it, and the notifications in between.
/// </summary>
public class SpaceWriterSetEndpointTests : IAsyncLifetime
{
    private SpaceTestServer _server = null!;

    public async ValueTask InitializeAsync() => _server = await StartAsync();

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private static string ListWriters(SpaceUri space, int? limit = null, string? cursor = null) =>
        Url(SpaceNsids.ListWriters, ("space", space.Value), ("limit", limit?.ToString()), ("cursor", cursor));

    private async Task<ListSpaceWritersResponse> ListAsync(TestCredential credential, SpaceUri space, int? limit = null, string? cursor = null)
    {
        using var response = await SucceedsAsync(_server.GetAsync(credential, ListWriters(space, limit, cursor)));
        return await ReadAsync<ListSpaceWritersResponse>(response);
    }

    // ── listWriters ───────────────────────────────────────────

    [Fact]
    public async Task ListWriters_PagesBySpaceRevision_WithRemovalsInSequence()
    {
        var space = await _server.CreateSpaceAsync(new MemberspacePolicy { PublicRead = true, PublicWrite = true });
        var credential = await _server.CredentialAsync(space);
        Assert.Empty((await ListAsync(credential, space)).Repos);

        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member));
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Stranger));
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Authority));

        var first = await ListAsync(credential, space, limit: 1);
        var write = Assert.IsType<SpaceRepoWrite>(Assert.Single(first.Repos));
        Assert.Equal((Member, Rev1, write.SpaceRev.Value), (write.Repo, write.RepoRev, first.Cursor));
        Assert.Equal([1, 2, 3], write.Data);
        Assert.Null(write.PrevSpaceRev);

        // While the caller pages, the next writer is removed: it moves to the end, as a removal.
        await SucceedsAsync(_server.PostAsync(SpaceNsids.RemoveWriter, new { space = space.Value, repo = Stranger.Value }));
        var second = await ListAsync(credential, space, limit: 2, cursor: first.Cursor);
        Assert.Equal(
            [(typeof(SpaceRepoWrite), Authority), (typeof(SpaceRepoRemoved), Stranger)],
            second.Repos.Cast<SpaceWriterUpdate>().Select(w => (w.GetType(), w.Repo)));

        var last = await ListAsync(credential, space, cursor: second.Cursor);
        Assert.Empty(last.Repos);
        Assert.Null(last.Cursor);

        // A removed writer that writes again is back.
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Stranger, Rev2));
        Assert.Equal(Stranger, Assert.IsType<SpaceRepoWrite>(Assert.Single((await ListAsync(credential, space, cursor: second.Cursor)).Repos)).Repo);
    }

    [Theory]
    [InlineData("did:plc:aaaaaaaaaaaaaaaaaaaaaaaa", null)] // must not read as "nothing changed"
    [InlineData(null, 0)]
    public async Task ListWriters_WithACursorOrLimitOutsideTheLexicon_IsARequestError(string? cursor, int? limit)
    {
        var space = await _server.CreateSpaceAsync();
        var credential = await _server.CredentialAsync(space);

        await RefusedAsync(XrpcErrors.InvalidRequest, _server.GetAsync(credential, ListWriters(space, limit, cursor)));
    }

    [Fact]
    public async Task ListWriters_TakesACredentialForTheSpace_AddressedToItsAuthority()
    {
        var space = await _server.CreateSpaceAsync();
        var credential = await _server.CredentialAsync(space);
        var other = await _server.CreateSpaceAsync(skey: "other");

        using var anonymous = await _server.Client.GetAsync(ListWriters(space));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(SpaceHttpSignature.CredentialScheme, anonymous.Headers.WwwAuthenticate.ToString());

        await RefusedAsync(SpaceErrors.BadSpaceAudience, _server.GetAsync(credential, ListWriters(space), audience: Member));
        await RefusedAsync(SpaceErrors.NotAuthorized, _server.GetAsync(credential, ListWriters(other)), HttpStatusCode.Unauthorized);
    }

    // ── notifyRepoUpdate ──────────────────────────────────────

    [Theory]
    [InlineData("did:plc:bbbbbbbbbbbbbbbbbbbbbbbb#atproto_pds")]
    [InlineData("did:plc:bbbbbbbbbbbbbbbbbbbbbbbb")]
    public async Task NotifyRepoUpdate_FromTheWriter_AddressedEitherWay_IsRecorded(string audience)
    {
        var space = await _server.CreateSpaceAsync();

        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member, audience: audience));

        Assert.Equal([Member], await _server.WritersAsync(space));
    }

    [Theory]
    [InlineData("did:plc:bbbbbbbbbbbbbbbbbbbbbbbb#atproto_space_host", null, null)]
    [InlineData("did:plc:aaaaaaaaaaaaaaaaaaaaaaaa", null, null)]     // addressed to another authority
    [InlineData(null, "did:plc:eeeeeeeeeeeeeeeeeeeeeeee", null)]     // on another account's behalf
    [InlineData(null, "did:plc:bbbbbbbbbbbbbbbbbbbbbbbb", null)]     // even the authority's
    [InlineData(null, null, "com.atproto.space.notifyCredentialsRevoked")]
    public async Task NotifyRepoUpdate_NotProvablyFromTheWriter_IsRefused(string? audience, string? signer, string? lxm)
    {
        var space = await _server.CreateSpaceAsync();

        await RefusedAsync(SpaceErrors.NotAuthorized, _server.NotifyRepoUpdateAsync(
            space, Member, audience: audience, signer: signer is null ? null : Did.Parse(signer), lxm: lxm));

        Assert.Empty(await _server.WritersAsync(space));
    }

    [Fact]
    public async Task NotifyRepoUpdate_TokenMissingOrUsedBefore_IsRefused()
    {
        var space = await _server.CreateSpaceAsync();
        var body = new NotifyRepoUpdateRequest { Space = space, Repo = Member, RepoRev = Rev1, Data = [1] };
        var token = _server.ServiceToken(Member, space.HostAudience, SpaceNsids.NotifyRepoUpdate);

        await RefusedAsync(SpaceErrors.NotAuthorized, _server.SendAsync(SpaceNsids.NotifyRepoUpdate, body, bearer: null), HttpStatusCode.Unauthorized);
        await SucceedsAsync(_server.SendAsync(SpaceNsids.NotifyRepoUpdate, body, token));
        await RefusedAsync(SpaceErrors.NotAuthorized, _server.SendAsync(SpaceNsids.NotifyRepoUpdate, body, token));
    }

    [Theory]
    [InlineData("repoRev", "\"not-a-tid\"")]
    [InlineData("repo", "\"alice.example.com\"")]
    [InlineData("space", "\"at://did:plc:bbbbbbbbbbbbbbbbbbbbbbbb/space/com.atmoboards.forum/default\"")] // the alpha's form
    [InlineData("data", "null")]
    public async Task NotifyRepoUpdate_MalformedField_IsARequestError(string field, string value)
    {
        var fields = new Dictionary<string, string>
        {
            ["space"] = $"\"{SpaceNamed("default")}\"",
            ["repo"] = $"\"{Member}\"",
            ["repoRev"] = $"\"{Rev1}\"",
            ["data"] = """{"$bytes":"AQ"}""",
            [field] = value,
        };

        await RefusedAsync(XrpcErrors.InvalidRequest, _server.PostRawAsync(
            SpaceNsids.NotifyRepoUpdate, $"{{{string.Join(',', fields.Select(f => $"\"{f.Key}\":{f.Value}"))}}}"));
    }

    [Fact]
    public async Task NotifyRepoUpdate_WriterThePolicyDoesNotAdmit_IsRefusedForGood()
    {
        var members = await _server.CreateSpaceAsync(skey: "members", policy: new MemberspacePolicy(), members: Access(Member, write: false));
        var open = await _server.CreateSpaceAsync(skey: "open", policy: new MemberspacePolicy { PublicWrite = true }, members: Access(Member, write: false));
        var personal = await _server.CreateSpaceAsync(skey: "personal", policy: new PersonalspacePolicy());

        // A 4xx, so that the repo host stops retrying.
        await RefusedAsync(SpaceErrors.NotAuthorized, _server.NotifyRepoUpdateAsync(members, Stranger), HttpStatusCode.Forbidden);
        foreach (var space in new[] { members, open, personal })
            await RefusedAsync(SpaceErrors.NotAuthorized, _server.NotifyRepoUpdateAsync(space, Member), HttpStatusCode.Forbidden);
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(open, Stranger));
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(personal, Authority));

        Assert.Empty(await _server.WritersAsync(members));
        Assert.Equal([Stranger], await _server.WritersAsync(open));
        Assert.Equal([Authority], await _server.WritersAsync(personal));
    }

    [Fact]
    public async Task NotifyRepoUpdate_AppGatedSpace_AsksForNoAttestation()
    {
        var space = await _server.CreateSpaceAsync(new MemberspacePolicy { AllowedApps = [ClientId] }, members: Access(Member));

        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member));
    }

    [Fact]
    public async Task NotifyRepoUpdate_Managedspace_RecordsWhomTheAppLetsWrite_AndFailsForNowWhenItDoesNotAnswer()
    {
        var space = await _server.CreateSpaceAsync(new ManagedspacePolicy { ManagingApp = ManagingApp });
        _server.OnCheckAccess = _ => Task.FromResult(HttpStub.JsonResponse("""{"read":false,"write":true}"""));
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member));
        _server.Outbound.AssertGet(SpaceNsids.CheckAccess, $"space={space}&repo={Member}");

        _server.OnCheckAccess = _ => Task.FromResult(HttpStub.JsonResponse("""{"read":true,"write":false}"""));
        await RefusedAsync(SpaceErrors.NotAuthorized, _server.NotifyRepoUpdateAsync(space, Stranger), HttpStatusCode.Forbidden);

        // A 5xx, so that the repo host tries again.
        _server.OnCheckAccess = _ => throw new HttpRequestException("connection refused");
        await RefusedAsync(XrpcErrors.UpstreamFailure, _server.NotifyRepoUpdateAsync(space, Stranger), HttpStatusCode.BadGateway);
        Assert.Equal([Member], await _server.WritersAsync(space));
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(6, false)]
    public async Task NotifyRepoUpdate_RevisionAheadOfTheClock_IsAcceptedWithinFiveMinutes(int minutesAhead, bool accepted)
    {
        var space = await _server.CreateSpaceAsync();
        var ahead = DateTimeOffset.UtcNow.AddMinutes(minutesAhead) - DateTimeOffset.UnixEpoch;
        var call = _server.NotifyRepoUpdateAsync(space, Member, Tid.FromInt64(ahead.Ticks / 10 << 10));

        if (accepted)
            await SucceedsAsync(call);
        else
            await RefusedAsync(SpaceErrors.FutureRev, call, HttpStatusCode.BadRequest);
        Assert.Equal(accepted ? 1 : 0, (await _server.WritersAsync(space)).Count);
    }

    [Fact]
    public async Task NotifyRepoUpdate_ChecksRevisionsAndTokensAgainstTheRegisteredClock()
    {
        // 70 seconds on, a 60-second token has expired by more than the default tolerance, and is
        // accepted only under a SpaceServerOptions.ClockSkew that covers it.
        foreach (var (skew, accepted) in new[] { (5, false), (30, true) })
        {
            await using var server = await StartAsync(
                options => options.ClockSkew = TimeSpan.FromSeconds(skew),
                services => services.AddSingleton<TimeProvider>(new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(70))));
            var space = await server.CreateSpaceAsync();

            using var response = await server.NotifyRepoUpdateAsync(space, Member);

            Assert.Equal(accepted, response.IsSuccessStatusCode);
        }
    }

    [Theory]
    [InlineData(SpaceNsids.NotifyRepoUpdate)]
    [InlineData(SpaceNsids.ListWriters)]
    public async Task SpaceThatDoesNotExistOrIsDeleted_AnswersSpaceNotFound(string method)
    {
        // SpaceNotFound is the one error of the two that either Lexicon declares; SpaceDeleted is
        // authorizeSpaceSync's to say.
        var space = await _server.CreateSpaceAsync();
        var credential = await _server.CredentialAsync(space);
        await _server.DeleteSpaceAsync(space);

        Task<HttpResponseMessage> Call(SpaceUri target) => method == SpaceNsids.NotifyRepoUpdate
            ? _server.NotifyRepoUpdateAsync(target, Member)
            : _server.GetAsync(credential, ListWriters(target));

        if (method == SpaceNsids.NotifyRepoUpdate)
            await RefusedAsync(SpaceErrors.SpaceNotFound, Call(SpaceNamed("unknown")));
        await RefusedAsync(SpaceErrors.SpaceNotFound, Call(space));
    }

    [Fact]
    public async Task NotifyRepoUpdate_ForADeletedSpace_LeavesNothingForTheReCreatedOne()
    {
        var space = await _server.CreateSpaceAsync(new ManagedspacePolicy { ManagingApp = ManagingApp });

        // The space goes while the managing app thinks about it. The reference authority records the
        // writer in a transaction that checks the space again.
        _server.OnCheckAccess = async _ =>
        {
            await _server.DeleteSpaceAsync(space);
            return HttpStub.JsonResponse("""{"read":true,"write":true}""");
        };
        using (await _server.NotifyRepoUpdateAsync(space, Member))
        {
        }

        await _server.CreateSpaceAsync();
        Assert.Empty(await _server.WritersAsync(space));
    }

    // ── What syncers hear ─────────────────────────────────────

    [Fact]
    public async Task WriterSetChanges_ReachARegisteredSyncer_ChainedBySpaceRevision()
    {
        var space = await _server.CreateSpaceAsync();
        await _server.CredentialAsync(space, Member, Syncer);

        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member));
        var write = Assert.IsType<SpaceRepoWrite>((await _server.UpdatesAsync(1))[0]);
        await SucceedsAsync(_server.PostAsync(SpaceNsids.RemoveWriter, new { space = space.Value, repo = Member.Value }));
        var removal = Assert.IsType<SpaceRepoRemoved>((await _server.UpdatesAsync(2))[1]);
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member, Rev2));
        var restored = Assert.IsType<SpaceRepoWrite>((await _server.UpdatesAsync(3))[2]);

        Assert.Equal((Member, Rev1, null), (write.Repo, write.RepoRev, write.PrevSpaceRev));
        Assert.Equal([1, 2, 3], write.Data);
        Assert.Equal((Member, write.SpaceRev), (removal.Repo, removal.PrevSpaceRev));
        Assert.Equal((Rev2, removal.SpaceRev), (restored.RepoRev, restored.PrevSpaceRev));
        Assert.Equal((await _server.Writers.GetSpaceRevAsync(space))!, restored.SpaceRev);

        var request = _server.Outbound.To(SpaceNsids.NotifySpaceUpdate).First();
        Assert.Equal($"{Syncer.Endpoint}/xrpc/com.atproto.space.notifySpaceUpdate", request.Uri.ToString());
        Assert.Null(request.Authorization);
        Assert.Equal((space.Value, Syncer.Token), (request.JsonBody.GetProperty("space").GetString(), request.JsonBody.GetProperty("token").GetString()));
        var update = request.JsonBody.GetProperty("update");
        Assert.Equal("com.atproto.space.defs#repoWrite", update.GetProperty("$type").GetString());
        Assert.False(update.TryGetProperty("prevSpaceRev", out _));
    }

    [Fact]
    public async Task NotifyRepoUpdate_StaleOrRepeatedRevision_SucceedsWithoutBeingForwarded()
    {
        var space = await _server.CreateSpaceAsync();
        await _server.CredentialAsync(space, Member, Syncer);
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member, Rev2));
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member, Rev1));
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member, Rev2));
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member, Rev3));

        // The last one chains onto the first, so nothing in between was sequenced or sent.
        var updates = (await _server.UpdatesAsync(2)).Cast<SpaceRepoWrite>().OrderBy(u => u.SpaceRev).ToList();
        Assert.Equal([Rev2, Rev3], updates.Select(u => u.RepoRev));
        Assert.Equal(updates[0].SpaceRev, updates[1].PrevSpaceRev);
    }

    [Fact]
    public async Task NotifyRepoUpdate_FirstOneAfterARegistrationLapsed_SendsTheExpiryNoticeInItsPlace()
    {
        var space = await _server.CreateSpaceAsync();
        var lapsed = Syncer with { Token = "lapsed" };
        await _server.Writers.PutRegistrationAsync(space, Syncer, DateTimeOffset.UtcNow.AddMinutes(10));
        await _server.Writers.PutRegistrationAsync(space, lapsed, DateTimeOffset.UtcNow.AddMinutes(-1));

        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member, Rev1));
        var update = Assert.IsType<SpaceRepoWrite>(Assert.Single(await _server.UpdatesAsync(1, Syncer)));
        Assert.Equal(update.SpaceRev, Assert.IsType<SpaceRegistrationExpired>(Assert.Single(await _server.UpdatesAsync(1, lapsed))).SpaceRev);

        // Once. It is sent nothing more until it authorizes again, and then updates as before.
        await Eventually.HoldsAsync(
            async () => (await _server.Writers.ListRegistrationsAsync(space)).Single(r => r.Endpoint == lapsed).ExpiryNotified, "the notice is recorded");
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member, Rev2));
        await _server.UpdatesAsync(2, Syncer);
        Assert.Single(_server.Notifications(lapsed));

        await _server.CredentialAsync(space, Member, lapsed);
        await SucceedsAsync(_server.NotifyRepoUpdateAsync(space, Member, Rev3));
        Assert.Equal(Rev3, Assert.IsType<SpaceRepoWrite>((await _server.UpdatesAsync(2, lapsed))[1]).RepoRev);
    }
}
