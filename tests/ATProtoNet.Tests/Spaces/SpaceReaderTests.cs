using System.Net;
using System.Text.Json.Nodes;
using ATProtoNet.Crypto;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;

namespace ATProtoNet.Tests.Spaces;

/// <summary>
/// What a <see cref="SpaceReader"/> makes of a repo host's answers: every commit, repo and single record is
/// authenticated by a MAC asked for with a fresh key share, and one that fails is retried once under the
/// author's DID document fetched afresh (proposal 0016, "Requesting a MAC").
/// </summary>
public sealed class SpaceReaderTests : IDisposable
{
    private const string Path = "com.atmoboards.thread/a";

    private static readonly SpaceUri Space = StubRepoHost.Space;
    private static readonly Did Repo = StubRepoHost.Repo;

    private readonly StubRepoHost _host = new();

    public SpaceReaderTests() => _host.Write((Path, "hello"));

    public void Dispose() => _host.Dispose();

    /// <summary>The reads a MAC authenticates, each returning the CID, or digest, it was answered with.</summary>
    public static TheoryData<string> AuthenticatedReads() =>
        new(StubRepoHost.GetRecord, StubRepoHost.GetLatestCommit, StubRepoHost.ListRepoOps, StubRepoHost.GetRepo);

    private async Task<object> ReadAsync(string nsid, CancellationToken cancellationToken = default)
    {
        switch (nsid)
        {
            case StubRepoHost.GetRecord:
                return (await _host.Client.GetRecordAsync(Space.Record(Repo, Nsid.Parse("com.atmoboards.thread"), RecordKey.Parse("a")), cancellationToken)).Cid;
            case StubRepoHost.GetLatestCommit:
                return (await _host.Client.GetLatestCommitAsync(Space, Repo, cancellationToken)).Commit.Rev;
            case StubRepoHost.ListRepoOps:
                return (await _host.Client.ListRepoOpsAsync(Space, Repo, cancellationToken: cancellationToken)).Commit.Rev;
            default:
                await using (var response = await _host.Client.GetRepoAsync(Space, Repo, cancellationToken))
                    return (await response.ReadAsync(cancellationToken: cancellationToken)).Commit.Rev;
        }
    }

    private object Expected(string nsid) => nsid == StubRepoHost.GetRecord ? _host.Records.Single().Cid : _host.Rev;

    [Theory]
    [MemberData(nameof(AuthenticatedReads))]
    public async Task Read_WithAGoodMac_IsAnsweredInOneRequest(string nsid)
    {
        Assert.Equal(Expected(nsid), await ReadAsync(nsid));

        Assert.Single(_host.Stub.To(nsid));
        Assert.Equal(0, _host.Authors.Refreshes);
    }

    [Theory]
    [MemberData(nameof(AuthenticatedReads))]
    public async Task Read_EveryRequest_IsAddressedToTheRepoOwnerAndUsesAFreshKeyShare(string nsid)
    {
        await ReadAsync(nsid);
        await ReadAsync(nsid);

        Assert.Equal(2, _host.KeyShares(nsid).Distinct().Count());
        Assert.All(_host.Stub.To(nsid), request =>
        {
            Assert.Equal($"Atproto-Space-Credential {_host.Reader.Credential.Raw}", request.HeaderOrDefault("Authorization"));
            Assert.Equal(Repo.Value, request.HeaderOrDefault("Atproto-Space-Audience"));
            SpaceHttpSignature.VerifyRequest(
                request.HeaderOrDefault("Authorization")!, Repo, request.HeaderOrDefault("Signature-Input")!,
                request.HeaderOrDefault("Signature")!, _host.Reader.Credential.Token.ConfirmationKeyId!);
        });
    }

    // ── A MAC that fails ─────────────────────────────────────────

    public static TheoryData<string, string> Tampering()
    {
        var data = new TheoryData<string, string>();
        foreach (var row in AuthenticatedReads())
            foreach (var how in new[] { "drop the MAC", "another MAC", "another header", "another keyid", "two MACs" })
                data.Add(row.Data, how);
        return data;
    }

    [Theory]
    [MemberData(nameof(Tampering))]
    public async Task Read_WithABadMac_IsRetriedOnceUnderAFreshDocumentAndThenRefused(string nsid, string how)
    {
        using var other = AtProtoCrypto.GenerateP256Key();
        _host.TamperHeaders = headers =>
        {
            var covered = headers.Keys.Single(name => name.StartsWith("atproto-space-", StringComparison.Ordinal));
            switch (how)
            {
                case "drop the MAC": headers.Clear(); break;
                case "another MAC": headers["Signature"] = $"mac=:{Convert.ToBase64String(new byte[32])}:"; break;
                case "another header": headers[covered] += ", extra=1"; break;
                case "another keyid":
                    headers["Signature-Input"] = headers["Signature-Input"].Replace("keyid=\"did:key:", $"keyid=\"{other.ToDidKey()[..^1]}", StringComparison.Ordinal);
                    break;
                case "two MACs":
                    headers["Signature-Input"] += $", b={headers["Signature-Input"]["mac=".Length..]}";
                    headers["Signature"] += $", b={headers["Signature"]["mac=".Length..]}";
                    break;
            }
        };

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(nsid));

        Assert.Equal(1, _host.Authors.Refreshes);
        Assert.Equal(2, _host.KeyShares(nsid).Distinct().Count());
    }

    [Theory]
    [MemberData(nameof(AuthenticatedReads))]
    public async Task Read_AfterTheAuthorRotatedTheirKemKey_SucceedsUnderTheFreshDocument(string nsid)
    {
        // The cached DID document still names the old key, which the host no longer holds.
        using var retired = _host.KemKey;
        _host.KemKey = AtProtoCrypto.GenerateP256Key();
        _host.Authors.Rotate(Repo.Value, StubRepoHost.Document(_host.KemKey));

        Assert.Equal(Expected(nsid), await ReadAsync(nsid));

        Assert.Equal(1, _host.Authors.Refreshes);
        Assert.Equal(2, _host.KeyShares(nsid).Distinct().Count());
    }

    [Fact]
    public async Task Read_WhenTheCachedDocumentPredatesTheKemKey_ResolvesItAgain()
    {
        // An account gets its first #atproto_kem key some time after its document was cached.
        _host.Authors.Publish(Repo.Value, StubRepoHost.Document(null));
        _host.Authors.Rotate(Repo.Value, StubRepoHost.Document(_host.KemKey));

        Assert.Equal(_host.Rev, await ReadAsync(StubRepoHost.GetLatestCommit));
        Assert.Single(_host.Stub.To(StubRepoHost.GetLatestCommit));
    }

    [Theory]
    [InlineData(null, null)]                                                             // no entry
    [InlineData("Multikey", null)]                                                       // no key material
    [InlineData("Multikey", "zQ3shUAFRuXMv1vipFqLoFXTZhmEwwva1mQ4R4iXqF3882H8U")]        // K-256
    [InlineData("JsonWebKey2020", "zDnaehpewypegZXBqk8rh1EGpfU5c2vmdP6bXvg7sE2B2XiCW")] // a type it must not have
    public async Task Read_WhenTheAuthorPublishesNoUsableKemKey_IsRefusedWithoutARequest(string? type, string? multibase)
    {
        _host.Authors.Publish(Repo.Value, new DidDocument
        {
            Id = Repo,
            VerificationMethod = type is null ? [] : [new VerificationMethod { Id = "#atproto_kem", Type = type, PublicKeyMultibase = multibase }],
        });

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(StubRepoHost.GetLatestCommit));

        Assert.Empty(_host.Stub.Requests);
        Assert.Equal(1, _host.Authors.Refreshes);
    }

    [Fact]
    public async Task Read_AnErrorFromTheHost_IsNotRetried()
    {
        _host.Stub.On(StubRepoHost.GetLatestCommit, HttpStatusCode.BadRequest, """{"error":"RepoNotFound"}""");

        var ex = await Assert.ThrowsAnyAsync<XrpcException>(() => ReadAsync(StubRepoHost.GetLatestCommit));

        Assert.Equal(SpaceErrors.RepoNotFound, ex.Error);
        Assert.Single(_host.Stub.Requests);
        Assert.Equal(0, _host.Authors.Refreshes);
    }

    [Fact]
    public async Task Read_RetriedAfterA429_UsesAFreshKeyShare()
    {
        // "The syncer should derive a new shared_secret for every request, including retries."
        _host.Stub.On(StubRepoHost.GetLatestCommit, _ =>
        {
            var response = HttpStub.JsonResponse("""{"error":"RateLimitExceeded"}""", HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("Retry-After", "0");
            return response;
        });
        _host.Stub.On(StubRepoHost.GetLatestCommit, _host.Serve);

        Assert.Equal(_host.Rev, await ReadAsync(StubRepoHost.GetLatestCommit));

        var keyShares = _host.KeyShares(StubRepoHost.GetLatestCommit);
        Assert.Equal(2, keyShares.Count);
        Assert.Equal(2, keyShares.Distinct().Count());
    }

    [Theory]
    [MemberData(nameof(AuthenticatedReads))]
    public async Task Read_WhenCancelled_Throws(string nsid)
    {
        using var cancel = new CancellationTokenSource();
        _host.Stub.On(nsid, async (_, ct) =>
        {
            await cancel.CancelAsync();
            return await HttpStub.Never(ct);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(nsid, cancel.Token));
        Assert.Single(_host.Stub.Requests);
    }

    [Theory]
    [MemberData(nameof(AuthenticatedReads))]
    public async Task Read_Concurrently_KeepsEachResponsesMacApart(string nsid)
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => ReadAsync(nsid)));

        Assert.All(results, result => Assert.Equal(Expected(nsid), result));
        Assert.Equal(20, _host.KeyShares(nsid).Distinct().Count());
        Assert.Equal(0, _host.Authors.Refreshes);
    }

    // ── A good MAC over something else ───────────────────────────

    [Theory]
    [InlineData("ver", "2")]
    [InlineData("rev", "\"3l6oveex3ii2l\"")]
    [InlineData("repo", "\"did:plc:ewvi7nxzyoun6zhxrhs64oiz\"")]
    [InlineData("space", "\"at:space/did:plc:ewvi7nxzyoun6zhxrhs64oiz/com.atmoboards.forum/other\"")]
    [InlineData("data", "{\"$bytes\":\"AQID\"}")]
    public async Task GetLatestCommitAndListRepoOps_ABodyThatIsNotTheCommitOfTheMac_IsRefused(string field, string json)
    {
        var commit = _host.CommitJson();
        commit[field] = JsonNode.Parse(json);
        foreach (var nsid in new[] { StubRepoHost.GetLatestCommit, StubRepoHost.ListRepoOps })
        {
            var body = new JsonObject { ["commit"] = commit.DeepClone(), ["ops"] = new JsonArray() };
            _host.Stub.On(nsid, request => _host.Authenticated(request, StubRepoHost.Json(body)));

            await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(nsid));
        }
    }

    [Theory]
    [MemberData(nameof(AuthenticatedReads))]
    public async Task Read_AnotherAccountsOrSpacesAnswer_IsRefused(string nsid)
    {
        // The host vouches, under the right key, for what was not asked for.
        var space = SpaceUri.Parse($"{Space}2");
        Task Read() => nsid switch
        {
            StubRepoHost.GetRecord => _host.Client.GetRecordAsync(space.Record(Repo, Nsid.Parse("com.atmoboards.thread"), RecordKey.Parse("a"))),
            StubRepoHost.GetLatestCommit => _host.Client.GetLatestCommitAsync(space, Repo),
            StubRepoHost.ListRepoOps => _host.Client.ListRepoOpsAsync(space, Repo),
            _ => _host.Client.GetRepoAsync(space, Repo),
        };

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(Read);
    }

    [Fact]
    public async Task GetRecord_AValueThatIsNotTheCids_IsRefused()
    {
        _host.Stub.On(StubRepoHost.GetRecord, request =>
        {
            var record = _host.Records.Single();
            var body = StubRepoHost.RecordJson(record);
            body["value"]!["text"] = "another value";
            return _host.Authenticated(request, StubRepoHost.Json(body), record);
        });

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(StubRepoHost.GetRecord));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"text\"")]
    [InlineData("[]")]
    [InlineData("{\"$link\":\"bafyreicnt42y6vo6pfpvyro234ac4o6ijug6adwwrh7awflgrqlt4zibxq\"}")]
    [InlineData("{\"n\":1.5}")]
    [InlineData("{\"b\":{\"$bytes\":\"!\"}}")]
    public async Task GetRecord_AValueThatIsNoRecord_IsRefused(string json)
    {
        _host.Stub.On(StubRepoHost.GetRecord, request =>
        {
            var record = _host.Records.Single();
            var body = StubRepoHost.RecordJson(record);
            body["value"] = JsonNode.Parse(json);
            return _host.Authenticated(request, StubRepoHost.Json(body), record);
        });

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(StubRepoHost.GetRecord));
    }

    [Fact]
    public async Task GetRecord_AnotherRecordOfTheRepo_IsRefused()
    {
        _host.Write(("com.atmoboards.thread/b", "another"));
        var other = _host.Records.Last();
        _host.Stub.On(StubRepoHost.GetRecord, request => _host.Authenticated(request, StubRepoHost.Json(StubRepoHost.RecordJson(other)), other));

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(StubRepoHost.GetRecord));
    }

    // ── getRepo ──────────────────────────────────────────────────

    [Fact]
    public async Task GetRepo_AnArchiveOfAnotherRevisionThanTheMac_IsRefused()
    {
        var stale = _host.Star();
        _host.Write(("com.atmoboards.thread/b", "newer"));
        _host.Stub.On(StubRepoHost.GetRepo, request => _host.Authenticated(request, new HttpResponseMessage { Content = new ByteArrayContent(stale) }));

        await using var response = await _host.Client.GetRepoAsync(Space, Repo);

        Assert.Equal(_host.Rev, response.Commit!.Rev);
        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => response.ReadAsync());
    }

    [Fact]
    public async Task GetRepo_AnArchiveDeclaredOverTheLimit_IsRefusedBeforeItIsRead()
    {
        await using var response = await _host.Client.GetRepoAsync(Space, Repo);
        var length = _host.Star().Length;
        Assert.Equal(length, response.ContentLength);

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => response.ReadAsync(length - 1));
        Assert.Single((await response.ReadAsync(length)).Records);
    }

    // ── Requests no MAC is asked for ─────────────────────────────

    [Fact]
    public async Task SpaceHostRequest_IsAddressedToTheAuthorityAndAsksForNoMac()
    {
        _host.Stub.On("com.atproto.space.listWriters", """{"repos":[]}""");

        await _host.Client.ListWritersAsync(Space);

        Assert.Equal(Space.Authority.Value, _host.Stub.Last.HeaderOrDefault("Atproto-Space-Audience"));
        Assert.Null(_host.Stub.Last.HeaderOrDefault("Accept-Signature"));
    }

    [Fact]
    public async Task SessionClient_ReadingItsOwnRepo_AsksForNoMac()
    {
        // With a session rather than a space credential, the account's own PDS answers without one.
        using var session = new XrpcTestClient();
        session.On(StubRepoHost.GetLatestCommit, new JsonObject { ["commit"] = _host.CommitJson() }.ToJsonString());

        var response = await session.Client.Space.GetLatestCommitAsync(Space, Repo);

        Assert.Equal(_host.Rev, response.Commit.Rev);
        Assert.Null(session.Last.HeaderOrDefault("Accept-Signature"));
    }
}
