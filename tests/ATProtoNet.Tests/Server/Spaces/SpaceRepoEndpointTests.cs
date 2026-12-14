using System.Net;
using System.Text.Json;
using ATProtoNet.Crypto;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;
using static ATProtoNet.Tests.Server.Spaces.SpaceTestServer;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>
/// The repo host's reads over HTTP: what a request must be signed with, the MAC a commit or record
/// is answered with, and what each method serves. <see cref="SpaceEndToEndTests"/> makes the same
/// reads with the SDK's own client.
/// </summary>
public class SpaceRepoEndpointTests : IAsyncLifetime
{
    private const string Rkey = "3l6oveex3ii2l";

    private SpaceTestServer _server = null!;
    private SpaceUri _space = null!;
    private TestCredential _credential = null!;

    public async ValueTask InitializeAsync()
    {
        _server = await StartAsync();
        _space = await _server.CreateSpaceAsync();
        _server.Repos.Write(_space, Member, Rkey, "hello");
        _credential = await _server.CredentialAsync(_space);
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    // The profile of the MAC each method must be asked for, or null where the response carries none.
    private static SpaceMacProfile? ProfileOf(string method) => method switch
    {
        SpaceNsids.GetRecord => SpaceMacProfile.Record,
        SpaceNsids.GetLatestCommit or SpaceNsids.GetRepo or SpaceNsids.ListRepoOps => SpaceMacProfile.Commit,
        _ => null,
    };

    private string ReadUrl(string method, Did? repo = null, SpaceUri? space = null, string rkey = Rkey) => Url(
        method, ("space", (space ?? _space).Value), ("repo", (repo ?? Member).Value),
        ("collection", method == SpaceNsids.GetRecord ? TestRepoHost.Collection.Value : null),
        ("rkey", method == SpaceNsids.GetRecord ? rkey : null),
        ("cid", method == SpaceNsids.GetBlob ? TestRepoHost.Blob.Value : null));

    private static string? Accept(string method) => ProfileOf(method) is { } profile ? SpaceMac.FormatRequest(profile, TestHolder.KeyId) : null;

    public static TheoryData<string> Reads =>
    [
        SpaceNsids.GetRecord, SpaceNsids.ListRecords, SpaceNsids.GetLatestCommit, SpaceNsids.GetRepo,
        SpaceNsids.ListRepoOps, SpaceNsids.GetBlob, SpaceNsids.ListBlobs,
    ];

    public static TheoryData<string> AuthenticatedReads =>
        [SpaceNsids.GetRecord, SpaceNsids.GetLatestCommit, SpaceNsids.GetRepo, SpaceNsids.ListRepoOps];

    // ── The credential and its signature ──────────────────────

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Read_WithASignedCredential_IsServed_AndWithoutOneIsNot(string method)
    {
        await SucceedsAsync(_server.GetAsync(_credential, ReadUrl(method), accept: Accept(method)));

        using var anonymous = await _server.Client.GetAsync(ReadUrl(method));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(SpaceHttpSignature.CredentialScheme, anonymous.Headers.WwwAuthenticate.ToString());
    }

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Read_OfAnotherSpaceOrAccountThanItWasSignedFor_IsRefused(string method)
    {
        // A host may serve several spaces and accounts; a credential reads one space, and a
        // signature one account's repo in it. Not the authority's DID, nor the host's.
        await RefusedAsync(SpaceErrors.NotAuthorized, _server.GetAsync(_credential, ReadUrl(method, space: SpaceNamed("other")), accept: Accept(method)));
        await RefusedAsync(SpaceErrors.BadSpaceAudience, _server.GetAsync(_credential, ReadUrl(method), audience: Authority, accept: Accept(method)));
        await RefusedAsync(SpaceErrors.BadSpaceAudience, _server.GetAsync(_credential, ReadUrl(method), audience: Stranger, accept: Accept(method)));
    }

    [Fact]
    public async Task Read_SignedWithAnotherKey_IsRefused()
    {
        // A host handed the credential to serve its own repo cannot read the rest of the space with it.
        using var thief = AtProtoCrypto.GenerateP256Key();

        await RefusedAsync(
            SpaceErrors.BadSpaceSignature, _server.GetAsync(_credential, ReadUrl(SpaceNsids.ListRecords), signer: thief), HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("Authorization", "repeat")]
    [InlineData("Atproto-Space-Audience", "repeat")]
    [InlineData("Atproto-Space-Audience", "remove")]
    [InlineData("Atproto-Space-Audience", "did:plc:eeeeeeeeeeeeeeeeeeeeeeee")] // changed after signing
    [InlineData("Atproto-Space-Audience", "pds.example.com")]
    [InlineData("Signature-Input", "remove")]
    [InlineData("Signature", "remove")]
    [InlineData("Signature", "sig=:AAAA:")]
    public async Task Read_WithASignatureFieldRepeatedMissingOrChanged_IsRefused(string header, string change)
    {
        await RefusedAsync(SpaceErrors.BadSpaceSignature, _server.GetAsync(_credential, ReadUrl(SpaceNsids.ListRecords), tamper: headers =>
        {
            var value = headers.GetValues(header).Single();
            if (change != "repeat")
                headers.Remove(header);
            if (change != "remove")
                headers.TryAddWithoutValidation(header, change == "repeat" ? value : change);
        }), HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("Atproto-Space-Credential", true)]
    [InlineData("atproto-space-credential", true)]
    [InlineData("Atproto-Space", false)] // the alpha's
    [InlineData("DPoP", false)]
    [InlineData("Bearer", false)]
    public async Task Read_TakesACredentialUnderItsOwnSchemeInAnyCase(string scheme, bool accepted)
    {
        var call = _server.GetAsync(_credential, ReadUrl(SpaceNsids.ListRecords), scheme: scheme);

        if (accepted)
            await SucceedsAsync(call);
        else
            await RefusedAsync(SpaceErrors.NotAuthorized, call, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Read_OneSignature_ServesEveryRequestToTheSameAudience()
    {
        // Neither method, URL, nonce nor time is signed, so it is reusable until the credential expires.
        var authorization = $"{SpaceHttpSignature.CredentialScheme} {_credential.Jwt}";
        var signature = SpaceHttpSignature.SignRequest(_credential.Holder, authorization, Member);

        foreach (var method in new[] { SpaceNsids.ListRecords, SpaceNsids.ListRecords, SpaceNsids.ListBlobs })
            await SucceedsAsync(_server.GetAsync(_credential, ReadUrl(method), tamper: headers =>
            {
                headers.Remove("Signature");
                headers.TryAddWithoutValidation("Signature", signature.Signature);
            }));
    }

    [Theory]
    [InlineData(-20, 10, "authority")]        // expired ten minutes ago
    [InlineData(10, 10, "authority")]         // not issued yet
    [InlineData(0, 10, "stranger")]           // signed by someone else
    public async Task Read_WithACredentialThatDoesNotVerify_IsRefused(int issuedMinutesAgo, int lifetimeMinutes, string signer)
    {
        var issued = DateTimeOffset.UtcNow.AddMinutes(issuedMinutesAgo);
        var jwt = TestJws.Mint(
            new Dictionary<string, object> { ["typ"] = SpaceTokens.CredentialType, ["alg"] = "ES256", ["kid"] = "#atproto" },
            new Dictionary<string, object>
            {
                ["iss"] = Authority.Value,
                ["sub"] = _space.Value,
                ["cnf"] = new Dictionary<string, string> { ["kid"] = _credential.Holder.ToDidKey() },
                ["iat"] = issued.ToUnixTimeSeconds(),
                ["exp"] = issued.AddMinutes(lifetimeMinutes).ToUnixTimeSeconds(),
                ["jti"] = Guid.NewGuid().ToString("N"),
            },
            input => _server.KeyOf(signer == "stranger" ? Stranger : Authority).Sign(input));

        await RefusedAsync(
            SpaceErrors.NotAuthorized, _server.GetAsync(_credential with { Jwt = jwt }, ReadUrl(SpaceNsids.ListRecords)), HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("space", "not-a-space-uri")]
    [InlineData("space", null)]
    [InlineData("repo", "alice.example.com")] // a handle can be reassigned
    [InlineData("repo", null)]
    public async Task Read_WithAMalformedAddress_IsARequestErrorBeforeAnyAuthentication(string parameter, string? value)
    {
        var parameters = new Dictionary<string, string?> { ["space"] = _space.Value, ["repo"] = Member.Value, [parameter] = value };

        await RefusedAsync(
            XrpcErrors.InvalidRequest, _server.Client.GetAsync(Url(SpaceNsids.ListRecords, [.. parameters.Select(p => (p.Key, p.Value))])), HttpStatusCode.BadRequest);
    }

    // ── MACs ──────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(AuthenticatedReads))]
    public async Task AuthenticatedRead_CarriesAMacTheSyncerCanVerify(string method)
    {
        var (keyShare, secret) = SpaceKem.Encapsulate(_server.Repos.KemKey.ToDidKey());
        var accept = SpaceMac.FormatRequest(ProfileOf(method)!, keyShare);

        using var response = await SucceedsAsync(_server.GetAsync(_credential, ReadUrl(method), accept: accept));
        string? Header(string name) => response.Headers.TryGetValues(name, out var values) ? string.Join(", ", values) : null;

        if (method == SpaceNsids.GetRecord)
        {
            var record = await ReadAsync<GetSpaceRecordResponse>(response);
            SpaceMac.VerifyRecord(_space.Record(Member, TestRepoHost.Collection, RecordKey.Parse(Rkey)), record.Cid, Header, keyShare, secret);
        }
        else
        {
            var expected = (await _server.Repos.GetLatestCommitAsync(_space, Member))!;
            Assert.True(SpaceMac.VerifyCommit(Header, keyShare, secret).Describes(expected));

            // Anyone else's secret, such as one derived from another account's key, does not fit.
            using var otherKey = AtProtoCrypto.GenerateP256Key();
            Assert.Throws<SpaceRepoVerificationException>(() => SpaceMac.VerifyCommit(Header, keyShare, SpaceKem.Encapsulate(otherKey.ToDidKey()).SharedSecret));
        }

        Assert.Contains("Accept-Signature", response.Headers.Vary);
        var exposed = Header("Access-Control-Expose-Headers")!.Split(',', StringSplitOptions.TrimEntries);
        Assert.Superset(
            new HashSet<string>(["Signature-Input", "Signature", ProfileOf(method)!.Name], StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(exposed, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AuthenticatedRead_AnswersWithTheRequestedLabelAndParameters()
    {
        // As in the proposal's example, among requests for signatures that mean nothing here.
        var accept = $"sig1=(\"@status\");tag=\"app\", my-mac=(\"atproto-space-commit\";sf);keyid=\"{TestHolder.KeyId}\";alg=\"hmac-sha256\";tag=\"atproto-space-commit\"";

        using var response = await SucceedsAsync(_server.GetAsync(_credential, ReadUrl(SpaceNsids.GetLatestCommit), accept: accept));

        Assert.Equal(
            $"my-mac=(\"atproto-space-commit\";sf);keyid=\"{TestHolder.KeyId}\";alg=\"hmac-sha256\";tag=\"atproto-space-commit\"",
            response.Headers.GetValues("Signature-Input").Single());
        Assert.StartsWith("my-mac=:", response.Headers.GetValues("Signature").Single(), StringComparison.Ordinal);
        var commit = (await _server.Repos.GetLatestCommitAsync(_space, Member))!;
        Assert.Equal(
            $"ver=1, repo=\"{Member}\", space=\"{_space}\", rev=\"{commit.Rev}\", data=:{Convert.ToBase64String(commit.Data)}:",
            response.Headers.GetValues("Atproto-Space-Commit").Single());
    }

    public static TheoryData<string, string?> UnusableMacRequests()
    {
        var data = new TheoryData<string, string?>();
        foreach (var method in new[] { SpaceNsids.GetRecord, SpaceNsids.GetLatestCommit, SpaceNsids.GetRepo, SpaceNsids.ListRepoOps })
        {
            data.Add(method, null);
            data.Add(method, "");
        }

        const string commit = "mac=(\"atproto-space-commit\";sf)";
        var key = TestHolder.KeyId;
        foreach (var accept in new[]
        {
            "not a dictionary (",
            SpaceMac.FormatRequest(SpaceMacProfile.Record, key),                                    // the other profile's
            $"{commit};tag=\"atproto-space-commit\"",                                               // no key share
            $"{commit};keyid=\"did:key:nope\";tag=\"atproto-space-commit\"",
            $"{commit};keyid=\"{AtProtoCrypto.GenerateK256Key().ToDidKey()}\";tag=\"atproto-space-commit\"",
            $"{commit};keyid=\"{key}\";alg=\"ecdsa-p256-sha256\";tag=\"atproto-space-commit\"",
            $"{commit};keyid=\"{key}\";created=1738368000;tag=\"atproto-space-commit\"",            // a parameter it may not ask for
            $"mac=(\"atproto-space-commit\");keyid=\"{key}\";tag=\"atproto-space-commit\"",         // not as a structured field
            $"mac=(\"atproto-space-commit\";sf \"date\");keyid=\"{key}\";tag=\"atproto-space-commit\"",
            $"{commit};keyid=\"{key}\";tag=\"atproto-space-commit\", b=(\"atproto-space-commit\";sf);keyid=\"{key}\";tag=\"atproto-space-commit\"",
        })
            data.Add(SpaceNsids.GetLatestCommit, accept);
        return data;
    }

    [Theory]
    [MemberData(nameof(UnusableMacRequests))]
    public async Task AuthenticatedRead_WithoutAUsableMacRequest_AnswersInvalidSpaceMac(string method, string? accept)
    {
        await RefusedAsync(SpaceErrors.InvalidSpaceMac, _server.GetAsync(_credential, ReadUrl(method), accept: accept), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AuthenticatedRead_OfAnAccountWithoutAKemKey_FailsRatherThanAnsweringWithoutAMac()
    {
        _server.Repos.NoKemKey = true;

        using var response = await _server.GetAsync(_credential, ReadUrl(SpaceNsids.GetLatestCommit), accept: Accept(SpaceNsids.GetLatestCommit));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    // ── What is served ────────────────────────────────────────

    [Theory]
    [InlineData(SpaceNsids.GetLatestCommit, SpaceErrors.RepoNotFound)]
    [InlineData(SpaceNsids.GetRepo, SpaceErrors.RepoNotFound)]
    [InlineData(SpaceNsids.ListRepoOps, SpaceErrors.RepoNotFound)]
    [InlineData(SpaceNsids.GetRecord, SpaceErrors.RecordNotFound)]
    [InlineData(SpaceNsids.GetBlob, SpaceErrors.BlobNotFound)]
    public async Task Read_OfWhatIsNotThere_SaysSo(string method, string error)
    {
        await RefusedAsync(error, _server.GetAsync(_credential, ReadUrl(method, repo: Stranger), accept: Accept(method)));
    }

    [Fact]
    public async Task GetRepo_IsAStarArchiveOfTheWholeRepo()
    {
        _server.Repos.Write(_space, Member, "3l6oveex3ii2a", "another");

        using var response = await SucceedsAsync(_server.GetAsync(_credential, ReadUrl(SpaceNsids.GetRepo), accept: Accept(SpaceNsids.GetRepo)));

        Assert.Equal(SpaceRepoStar.ContentType, response.Content.Headers.ContentType?.MediaType);
        var star = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal([0x2A, 0x6C, 0x01, 0x00], star[..4]);
        Assert.Equal(star.Length, response.Content.Headers.ContentLength);
        var repo = await SpaceRepoStar.ReadAsync(new MemoryStream(star), _space, Member);
        Assert.Equal(["3l6oveex3ii2a", Rkey], repo.Records.Select(r => r.Rkey.Value));
    }

    [Fact]
    public async Task GetBlob_IsServedUnderItsOwnType()
    {
        using var response = await SucceedsAsync(_server.GetAsync(_credential, ReadUrl(SpaceNsids.GetBlob)));

        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("blob", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ListRepoOps_WritesNullForTheCidsADeleteOrCreateLacks()
    {
        using var response = await SucceedsAsync(_server.GetAsync(_credential, ReadUrl(SpaceNsids.ListRepoOps), accept: Accept(SpaceNsids.ListRepoOps)));

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.Null, body.GetProperty("ops")[0].GetProperty("prev").ValueKind);
        Assert.Equal(1, body.GetProperty("commit").GetProperty("ver").GetInt32());
    }

    [Theory]
    [InlineData(SpaceNsids.ListRecords, null, null, 50)]
    [InlineData(SpaceNsids.ListRecords, 7, true, 7)]
    [InlineData(SpaceNsids.ListRepoOps, null, null, 100)]
    [InlineData(SpaceNsids.ListRepoOps, 1000, false, 1000)]
    [InlineData(SpaceNsids.ListBlobs, null, null, 500)]
    public async Task Lists_HandTheHostTheQuerysLimitAndFlags_OrTheLexiconsDefaults(string method, int? limit, bool? excludeValues, int expectedLimit)
    {
        var url = ReadUrl(method) + (limit is null ? "" : $"&limit={limit}") + (excludeValues is null ? "" : $"&excludeValues={(excludeValues.Value ? "true" : "false")}") + "&cursor=0";

        await SucceedsAsync(_server.GetAsync(_credential, url, accept: Accept(method)));

        Assert.Equal((expectedLimit, excludeValues ?? false, "0"), (_server.Repos.LastQuery.Limit, _server.Repos.LastQuery.ExcludeValues, _server.Repos.LastQuery.Cursor));
        await RefusedAsync(XrpcErrors.InvalidRequest, _server.GetAsync(_credential, ReadUrl(method) + "&limit=0", accept: Accept(method)));
    }
}
