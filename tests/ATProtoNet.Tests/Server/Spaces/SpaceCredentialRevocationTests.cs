using System.Net;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Authentication;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using static ATProtoNet.Tests.Server.Spaces.SpaceTestServer;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>
/// Revoking credentials before they expire: <c>notifyCredentialsRevoked</c> as a repo host serves it,
/// and <see cref="SpaceCredentialRevoker"/>, which is how an authority sends it.
/// </summary>
public class SpaceCredentialRevocationTests : IAsyncLifetime
{
    private SpaceTestServer _server = null!;
    private SpaceUri _space = null!;

    public async ValueTask InitializeAsync()
    {
        _server = await StartAsync();
        _server.Outbound.On(SpaceNsids.NotifyCredentialsRevoked, _ => HttpStub.Status(HttpStatusCode.OK));
        _space = await _server.CreateSpaceAsync();
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private SpaceCredentialRevoker Revoker => _server.Services.GetRequiredService<SpaceCredentialRevoker>();

    private Task<HttpResponseMessage> NotifyRevokedAsync(
        SpaceUri space, IReadOnlyList<string> jtis, Did? signer = null, string? audience = null, string lxm = SpaceNsids.NotifyCredentialsRevoked) =>
        _server.SendAsync(
            SpaceNsids.NotifyCredentialsRevoked, new NotifyCredentialsRevokedRequest(space, jtis),
            _server.ServiceToken(signer ?? Authority, audience ?? Member.Value, lxm));

    private Task<HttpResponseMessage> ReadAsync(TestCredential credential) =>
        _server.GetAsync(credential, Url(SpaceNsids.ListRecords, ("space", _space.Value), ("repo", Member.Value)));

    private Task<HttpResponseMessage> ListWritersAsync(TestCredential credential) =>
        _server.GetAsync(credential, Url(SpaceNsids.ListWriters, ("space", _space.Value)));

    [Fact]
    public async Task NotifyCredentialsRevoked_ByTheAuthority_RefusesThoseCredentialsAndNoOther()
    {
        var revoked = await _server.CredentialAsync(_space);
        var second = await _server.CredentialAsync(_space);
        var untouched = await _server.CredentialAsync(_space);
        await SucceedsAsync(ReadAsync(revoked)); // so that it is cached

        await SucceedsAsync(NotifyRevokedAsync(_space, [revoked.Jti]));
        await SucceedsAsync(NotifyRevokedAsync(_space, [revoked.Jti, second.Jti, second.Jti, "never-seen"])); // a retry may overlap

        await RefusedAsync(SpaceErrors.CredentialRevoked, ReadAsync(revoked), HttpStatusCode.Unauthorized);
        await RefusedAsync(SpaceErrors.CredentialRevoked, ReadAsync(second), HttpStatusCode.Unauthorized);
        await SucceedsAsync(ReadAsync(untouched));
    }

    [Fact]
    public async Task NotifyCredentialsRevoked_ForAnotherSpace_LeavesTheCredentialAlone()
    {
        var credential = await _server.CredentialAsync(_space);

        await SucceedsAsync(NotifyRevokedAsync(SpaceNamed("other"), [credential.Jti]));

        await SucceedsAsync(ReadAsync(credential));
    }

    [Fact]
    public async Task NotifyCredentialsRevoked_NotFromTheAuthorityToAnAccountHostedHere_IsRefused()
    {
        var credential = await _server.CredentialAsync(_space);

        await RefusedAsync(SpaceErrors.NotAuthorized, NotifyRevokedAsync(_space, [credential.Jti], signer: Member));
        await RefusedAsync(SpaceErrors.NotAuthorized, NotifyRevokedAsync(_space, [credential.Jti], audience: Stranger.Value));
        await RefusedAsync(SpaceErrors.NotAuthorized, NotifyRevokedAsync(_space, [credential.Jti], audience: "did:web:pds.example.com"));
        await RefusedAsync(SpaceErrors.NotAuthorized, NotifyRevokedAsync(_space, [credential.Jti], audience: $"{Member}#atproto_pds"));
        await RefusedAsync(SpaceErrors.NotAuthorized, NotifyRevokedAsync(_space, [credential.Jti], lxm: SpaceNsids.NotifyRepoUpdate));
        await RefusedAsync(
            SpaceErrors.NotAuthorized,
            _server.SendAsync(SpaceNsids.NotifyCredentialsRevoked, new NotifyCredentialsRevokedRequest(_space, [credential.Jti]), bearer: null));

        await SucceedsAsync(ReadAsync(credential));
    }

    [Fact]
    public async Task NotifyCredentialsRevoked_ReplayedToken_IsRefused()
    {
        var token = _server.ServiceToken(Authority, Member.Value, SpaceNsids.NotifyCredentialsRevoked);
        var body = new NotifyCredentialsRevokedRequest(_space, ["a"]);

        await SucceedsAsync(_server.SendAsync(SpaceNsids.NotifyCredentialsRevoked, body, token));
        await RefusedAsync(SpaceErrors.NotAuthorized, _server.SendAsync(SpaceNsids.NotifyCredentialsRevoked, body, token));
    }

    public static TheoryData<string[], bool> Batches => new()
    {
        { [], false },
        { [.. Enumerable.Range(0, 100).Select(i => $"jti-{i}")], true },
        { [.. Enumerable.Range(0, 101).Select(i => $"jti-{i}")], false },
        { ["a", ""], false },
    };

    [Theory]
    [MemberData(nameof(Batches))]
    public async Task NotifyCredentialsRevoked_TakesOneToAHundredIdentifiers(string[] jtis, bool accepted)
    {
        if (accepted)
            await SucceedsAsync(NotifyRevokedAsync(_space, jtis));
        else
            await RefusedAsync(XrpcErrors.InvalidRequest, NotifyRevokedAsync(_space, jtis), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task NotifyCredentialsRevoked_IsKeptForAsLongAsAnyCredentialCouldVerify()
    {
        await SucceedsAsync(NotifyRevokedAsync(_space, ["retained"]));
        var store = _server.Services.GetRequiredService<ISpaceCredentialRevocationStore>();
        var now = DateTimeOffset.UtcNow;

        // An hour, plus 5 s of skew at issuance and 5 s at expiry.
        Assert.True(await store.IsRevokedAsync(_space, "retained", now.AddSeconds(3600)));
        Assert.True(await store.IsRevokedAsync(_space, "retained", now.AddSeconds(3609)));
        Assert.False(await store.IsRevokedAsync(_space, "retained", now.AddSeconds(3611)));

        // A configured skew below the one credentials are checked with must not shorten it.
        Assert.True(SpaceCredentialRevocation.RetainUntil(now, new SpaceServerOptions { ClockSkew = TimeSpan.Zero }) >= now.AddSeconds(3610));
    }

    [Fact]
    public async Task RevokeAsync_TellsTheHostOfEveryWriter_AndRefusesTheCredentialHere()
    {
        var credential = await _server.CredentialAsync(_space);
        foreach (var repo in new[] { Member, Authority, Stranger })
            await _server.Writers.RecordWriteAsync(_space, repo, Rev1, [1]);
        await _server.Writers.RemoveWriterAsync(_space, Stranger);
        _server.Resolver.PublishAccount(Member, _server.KeyOf(Member), "https://member.example.com");

        var delivered = await Revoker.RevokeAsync(_space, [credential.Jti, .. Enumerable.Range(0, 100).Select(i => $"jti-{i}")]);

        // Two hosts, two batches of at most a hundred.
        Assert.Equal(4, delivered);
        var calls = _server.Outbound.To(SpaceNsids.NotifyCredentialsRevoked).ToList();
        Assert.Equal([1, 1, 100, 100], calls.Select(c => c.JsonBody.GetProperty("credentials").GetArrayLength()).Order());
        Assert.Equal(["localhost", "member.example.com"], calls.Select(c => c.Uri.Host).Distinct().Order());
        foreach (var call in calls)
        {
            var audience = call.Uri.Host == "localhost" ? Authority : Member;
            var caller = await new ServiceAuthVerifier(_server.Resolver, new InMemoryJtiReplayStore()).VerifyAsync(
                call.Headers.Authorization!.Parameter!, [audience.Value], Nsid.Parse(SpaceNsids.NotifyCredentialsRevoked));
            Assert.Equal(Authority, caller.Issuer);
        }

        // The authority's own endpoints refuse it too, without being told.
        await RefusedAsync(SpaceErrors.CredentialRevoked, ListWritersAsync(credential));
    }

    [Fact]
    public async Task RevokeAsync_HostsThatCannotBeTold_AreNotCounted()
    {
        _server.Outbound.Fallback(_ => throw new InvalidOperationException("unexpected call"));
        await _server.Writers.RecordWriteAsync(_space, Did.Parse("did:plc:cccccccccccccccccccccccc"), Rev1, [1]); // does not resolve
        await _server.Writers.RecordWriteAsync(_space, Member, Rev1, [1]);

        Assert.Equal(1, await Revoker.RevokeAsync(_space, ["a"]));
        Assert.Equal(0, await Revoker.RevokeAsync(_space, []));
        await Assert.ThrowsAsync<ArgumentException>(() => Revoker.RevokeAsync(_space, [" "]));
        await Assert.ThrowsAsync<ArgumentException>(() => Revoker.RevokeAsync(SpaceNamed("default", Member), ["a"]));
    }

    [Fact]
    public async Task RevokeAsync_CredentialOfASyncersLatestAuthorization_DropsItsRegistration()
    {
        // "The space host should also drop a registration early if it revokes the credential from its latest
        // authorization": the syncer is cut off, and that includes what the notifications tell it.
        var other = Syncer with { Token = "other" };
        await _server.CredentialAsync(_space, Member, Syncer);
        var latest = await _server.CredentialAsync(_space, Member, Syncer);
        await _server.CredentialAsync(_space, Member, other);

        await Revoker.RevokeAsync(_space, [latest.Jti]);

        Assert.Equal([other], (await _server.Writers.ListRegistrationsAsync(_space)).Select(r => r.Endpoint));
    }
}
