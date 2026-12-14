using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using ATProtoNet.Auth;
using ATProtoNet.Crypto;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Memberspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Serialization;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>
/// A space server under test, as a PDS runs one: the authority of its spaces and the host of its
/// accounts' repos, over HTTP. Whatever it calls in turn — syncers, managing apps, other hosts —
/// is answered by <see cref="Outbound"/>.
/// </summary>
internal sealed class SpaceTestServer : IAsyncDisposable
{
    public const string BaseUrl = "http://localhost";
    public const string ManagingApp = "did:web:app.example.com#forum";
    public const string ClientId = "https://client.example.com/client-metadata.json";

    /// <summary>The service's DID, the authority of every space it serves.</summary>
    public static readonly Did Authority = Did.Parse("did:plc:bbbbbbbbbbbbbbbbbbbbbbbb");

    public static readonly Did Member = Did.Parse("did:plc:aaaaaaaaaaaaaaaaaaaaaaaa");
    public static readonly Did Stranger = Did.Parse("did:plc:eeeeeeeeeeeeeeeeeeeeeeee");

    /// <summary>A syncer's endpoint, and the token it issued for the space under test.</summary>
    public static readonly SpaceNotifyEndpoint Syncer = new("https://syncer.example.com", "syncer-token");

    /// <summary>Successive repo revisions, all in the past.</summary>
    public static readonly Tid Rev1 = Tid.Parse("3l6oveex3ii2l");
    public static readonly Tid Rev2 = Tid.Parse("3l6oveex3ii2m");
    public static readonly Tid Rev3 = Tid.Parse("3l6oveex3ii2n");

    private readonly Dictionary<Did, AtProtoKey> _keys = new()
    {
        [Authority] = AtProtoCrypto.GenerateP256Key(),
        [Member] = AtProtoCrypto.GenerateK256Key(),
        [Stranger] = AtProtoCrypto.GenerateP256Key(),
    };

    private XrpcTestHost _host = null!;

    private SpaceTestServer()
    {
        foreach (var (did, key) in _keys)
            Resolver.PublishAccount(did, key, BaseUrl, Repos.KemKey);
        Resolver.Publish("did:web:app.example.com", new DidDocument
        {
            Id = Did.Parse("did:web:app.example.com"),
            Service = [new DidDocumentService { Id = "#forum", Type = "ForumService", Endpoint = "https://app.example.com" }],
        });
        Clients.Publish(ClientId, ClientKey.ToJsonWebKey("key-1"));

        Outbound
            .On(SpaceNsids.ConfirmRegistration, (request, _) => OnConfirm(request))
            .On(SpaceNsids.NotifySpaceUpdate, request => OnNotify(request))
            .On(SpaceNsids.CheckAccess, (request, _) => OnCheckAccess(request));
    }

    public StubDidResolver Resolver { get; } = new();
    public StubCallerResolver Caller { get; } = new();
    public FakeClientMetadataResolver Clients { get; } = new();
    public TestEcKey ClientKey { get; } = new();
    public TestRepoHost Repos { get; } = new();

    /// <summary>The spaces and their members, for seeding and inspecting them behind the endpoints.</summary>
    public InMemorySpaceManagementStore Spaces { get; } = new();

    /// <summary>The writer set and the registrations, with somewhere for a test to cut in.</summary>
    public HookedAuthorityStore Writers { get; } = new();

    /// <summary>Every call the server makes to anyone else.</summary>
    public HttpStub Outbound { get; } = new();

    /// <summary>How the syncer answers <c>confirmRegistration</c>: by echoing the challenge, unless a test says otherwise.</summary>
    public Func<HttpStub.RecordedRequest, Task<HttpResponseMessage>> OnConfirm { get; set; } = request =>
        Task.FromResult(HttpStub.JsonResponse(HttpStub.Json(new { challenge = request.JsonBody.GetProperty("challenge").GetString() })));

    /// <summary>How syncers answer <c>notifySpaceUpdate</c>.</summary>
    public Func<HttpStub.RecordedRequest, HttpResponseMessage> OnNotify { get; set; } = _ => HttpStub.Status(HttpStatusCode.OK);

    /// <summary>How the managing app answers <c>checkAccess</c>.</summary>
    public Func<HttpStub.RecordedRequest, Task<HttpResponseMessage>> OnCheckAccess { get; set; } = _ =>
        Task.FromResult(HttpStub.JsonResponse("""{"read":true,"write":true}"""));

    public HttpClient Client => _host.Client;

    public IServiceProvider Services => _host.Services;

    public HttpMessageHandler CreateHandler() => _host.CreateHandler();

    public static async Task<SpaceTestServer> StartAsync(
        Action<SpaceServerOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        var server = new SpaceTestServer();
        server._host = await XrpcTestHost.StartAsync(collection =>
        {
            collection.AddKeyedSingleton<IDidResolver>(SpaceServerExtensions.DidResolverKey, server.Resolver);
            collection.AddSingleton<ISpaceClientMetadataResolver>(server.Clients);
            collection.AddSingleton<ISpaceManagementStore>(server.Spaces);
            collection.AddSingleton(server.Writers);
            collection.AddSingleton<ISpaceCallerResolver>(server.Caller);
            collection.AddSingleton<ISpaceRepoHost>(server.Repos);
            services?.Invoke(collection);

            collection
                .AddAtProtoSpaces(options =>
                {
                    options.ServiceDid = Authority;
                    configure?.Invoke(options);
                })
                .AddSpaceAuthority<HookedAuthorityStore>(server._keys[Authority])
                .AddSpaceManagement<InMemorySpaceManagementStore>()
                .AddSpaceRepoHost<TestRepoHost>();
            collection.AddHttpClient(SpaceServerExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => server.Outbound);
        });
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        foreach (var key in _keys.Values)
            key.Dispose();
        ClientKey.Dispose();
        Repos.Dispose();
    }

    public AtProtoKey KeyOf(Did account) => _keys[account];

    // ── Spaces ────────────────────────────────────────────────

    public static SpaceUri SpaceNamed(string skey, Did? authority = null) =>
        SpaceUri.Create(authority ?? Authority, Nsid.Parse("com.atmoboards.forum"), RecordKey.Parse(skey));

    public static SpaceMember Access(Did did, bool read = true, bool write = true) => new() { Did = did, Read = read, Write = write };

    /// <summary>Creates a space behind the endpoints: a memberspace with <see cref="Member"/> on its list unless told otherwise.</summary>
    public async Task<SpaceUri> CreateSpaceAsync(SpacePolicy? policy = null, string skey = "default", params SpaceMember[] members)
    {
        var space = SpaceNamed(skey);
        Assert.True(await Spaces.CreateSpaceAsync(space, policy ?? new MemberspacePolicy()));
        await Spaces.PutMembersAsync(space, policy is null && members.Length == 0 ? [Access(Member)] : members);
        return space;
    }

    /// <summary>Calls a management method as an account, or as nobody.</summary>
    public Task<HttpResponseMessage> PostAsync(string nsid, object body, Did? caller = null)
    {
        Caller.Did = (caller ?? Authority).Value;
        return PostRawAsync(nsid, JsonSerializer.Serialize(body, body.GetType(), AtProtoJsonDefaults.Options));
    }

    public Task<HttpResponseMessage> PostRawAsync(string nsid, string json) =>
        Client.PostAsync($"/xrpc/{nsid}", new StringContent(json, Encoding.UTF8, "application/json"));

    public Task DeleteSpaceAsync(SpaceUri space) => SucceedsAsync(PostAsync(SpaceNsids.DeleteSpace, new SpaceReference(space)));

    /// <summary>The writer set, as <c>listWriters</c> would give it: the accounts whose repos are in the space.</summary>
    public async Task<IReadOnlyList<Did>> WritersAsync(SpaceUri space) =>
        [.. (await Writers.ListWritersAsync(space, 100, null)).Repos.OfType<SpaceRepoWrite>().Select(write => write.Repo)];

    // ── Authorization ─────────────────────────────────────────

    public string DelegationToken(Did account, SpaceUri space, string? audience = null, AtProtoKey? key = null) =>
        SpaceTokens.Create(SpaceTokenType.Delegation, account.Value, space.Value, key ?? _keys[account], audience ?? space.HostAudience);

    public string Attestation(SpaceUri space, TestEcKey? key = null, string clientId = ClientId)
    {
        var now = DateTimeOffset.UtcNow;
        return (key ?? ClientKey).SignJws(
            new Dictionary<string, object> { ["typ"] = SpaceTokens.ClientAttestationType, ["alg"] = "ES256", ["kid"] = "key-1" },
            new Dictionary<string, object>
            {
                ["iss"] = clientId,
                ["sub"] = clientId,
                ["aud"] = space.HostAudience,
                ["iat"] = now.ToUnixTimeSeconds(),
                ["exp"] = now.AddSeconds(60).ToUnixTimeSeconds(),
                ["jti"] = Guid.NewGuid().ToString("N"),
            });
    }

    /// <summary>Calls <c>authorizeSpaceSync</c>, acting for an account unless none is named.</summary>
    public Task<HttpResponseMessage> AuthorizeAsync(
        SpaceUri space, Did? account, SpaceNotifyEndpoint? notify = null, string? attestation = null, string? delegation = null, string? credentialKey = null) =>
        PostRawAsync(SpaceNsids.AuthorizeSpaceSync, JsonSerializer.Serialize(
            new AuthorizeSpaceSyncRequest
            {
                Space = space,
                CredentialKey = credentialKey ?? TestHolder.KeyId,
                DelegationToken = delegation ?? (account is null ? null : DelegationToken(account, space)),
                ClientAttestation = attestation,
                Notify = notify,
            },
            AtProtoJsonDefaults.Options));

    /// <summary>Obtains a credential the way a syncer does, bound to a key of its own.</summary>
    public async Task<TestCredential> CredentialAsync(SpaceUri space, Did? account = null, SpaceNotifyEndpoint? notify = null)
    {
        var holder = AtProtoCrypto.GenerateP256Key();
        using var response = await SucceedsAsync(AuthorizeAsync(space, account ?? Authority, notify, credentialKey: holder.ToDidKey()));
        var body = await ReadAsync<AuthorizeSpaceSyncResponse>(response);
        return new TestCredential(body.Credential, holder, body.SpaceRev);
    }

    // ── Reading with a credential ─────────────────────────────

    /// <summary>The URL of a query.</summary>
    public static string Url(string nsid, params (string Name, string? Value)[] parameters) =>
        $"/xrpc/{nsid}?{string.Join('&', parameters.Where(p => p.Value is not null).Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value!)}"))}";

    /// <summary>
    /// Sends a query as a credential holder does, addressed to the repo it names, or to the
    /// authority when it names none, unless the test says otherwise.
    /// </summary>
    public async Task<HttpResponseMessage> GetAsync(
        TestCredential credential, string url, Did? audience = null, string? accept = null, AtProtoKey? signer = null,
        string scheme = SpaceHttpSignature.CredentialScheme, Action<HttpRequestHeaders>? tamper = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var addressee = audience
            ?? (HttpUtility.ParseQueryString(new Uri(BaseUrl + url).Query)["repo"] is { } repo ? Did.Parse(repo) : Authority);
        var authorization = $"{scheme} {credential.Jwt}";
        var signature = SpaceHttpSignature.SignRequest(signer ?? credential.Holder, authorization, addressee);

        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        request.Headers.TryAddWithoutValidation(SpaceHttpSignature.AudienceHeader, addressee.Value);
        request.Headers.TryAddWithoutValidation("Signature-Input", signature.SignatureInput);
        request.Headers.TryAddWithoutValidation("Signature", signature.Signature);
        if (accept is not null)
            request.Headers.TryAddWithoutValidation(SpaceMac.RequestHeader, accept);
        tamper?.Invoke(request.Headers);

        return await Client.SendAsync(request);
    }

    // ── Calls from other services ─────────────────────────────

    /// <summary>Reports a write as the writer's PDS does.</summary>
    public Task<HttpResponseMessage> NotifyRepoUpdateAsync(
        SpaceUri space, Did repo, Tid? rev = null, string? audience = null, Did? signer = null, string? lxm = null, TimeSpan? expiresIn = null) =>
        SendAsync(
            SpaceNsids.NotifyRepoUpdate,
            new NotifyRepoUpdateRequest { Space = space, Repo = repo, RepoRev = rev ?? Rev1, Data = [1, 2, 3] },
            ServiceToken(signer ?? repo, audience ?? space.HostAudience, lxm ?? SpaceNsids.NotifyRepoUpdate, expiresIn));

    public string ServiceToken(Did signer, string audience, string lxm, TimeSpan? expiresIn = null) =>
        // Not disposed: that would dispose a key this fixture owns.
        new ServiceAuthGenerator(signer, _keys[signer]).CreateToken(audience, Nsid.Parse(lxm), expiresIn);

    public async Task<HttpResponseMessage> SendAsync(string nsid, object body, string? bearer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/xrpc/{nsid}")
        {
            Content = JsonContent.Create(body, body.GetType(), options: AtProtoJsonDefaults.Options),
        };
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await Client.SendAsync(request);
    }

    // ── What syncers were told ────────────────────────────────

    /// <summary>The bodies of the notifications sent so far, to one endpoint and token or to all.</summary>
    public IReadOnlyList<NotifySpaceUpdateRequest> Notifications(SpaceNotifyEndpoint? syncer = null) =>
    [
        .. Outbound.To(SpaceNsids.NotifySpaceUpdate)
            .Select(request => (request.Uri, Body: JsonSerializer.Deserialize<NotifySpaceUpdateRequest>(request.Body, AtProtoJsonDefaults.Options)!))
            .Where(call => syncer is null || (call.Body.Token == syncer.Token && call.Uri.Host == new Uri(syncer.Endpoint).Host))
            .Select(call => call.Body),
    ];

    /// <summary>Waits until a syncer has been sent this many updates, and returns them.</summary>
    public async Task<IReadOnlyList<SpaceUpdate>> UpdatesAsync(int count, SpaceNotifyEndpoint? syncer = null)
    {
        await Eventually.HoldsAsync(() => Notifications(syncer).Count >= count, $"{count} notifications, saw {Notifications(syncer).Count}");
        return [.. Notifications(syncer).Select(notification => notification.Update)];
    }

    // ── Responses ─────────────────────────────────────────────

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(AtProtoJsonDefaults.Options))!;

    public static async Task<HttpResponseMessage> SucceedsAsync(Task<HttpResponseMessage> call)
    {
        var response = await call;
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return response;
    }

    /// <summary>
    /// Asserts that a call was refused with an XRPC error. The status is asserted only where one is
    /// given: the protocol names the errors, not their statuses.
    /// </summary>
    public static async Task RefusedAsync(string error, Task<HttpResponseMessage> call, HttpStatusCode? status = null)
    {
        using var response = await call;
        Assert.False(response.IsSuccessStatusCode, $"Expected {error}, but the call succeeded.");
        Assert.Equal(error, (await XrpcTestHost.ReadErrorAsync(response)).Error);
        if (status is not null)
            Assert.Equal(status, response.StatusCode);
    }
}

/// <summary>A credential, the key it is bound to, and the space revision it was issued at.</summary>
internal sealed record TestCredential(string Jwt, AtProtoKey Holder, Tid? SpaceRev)
{
    public string Jti => SpaceTokens.Parse(SpaceTokenType.Credential, Jwt).TokenId!;
}

/// <summary>An in-memory authority store with somewhere for a test to cut in.</summary>
internal sealed class HookedAuthorityStore : ISpaceAuthorityStore
{
    private readonly InMemorySpaceAuthorityStore _inner = new();

    public InMemorySpaceAuthorityStore Inner => _inner;

    /// <summary>Runs after the registrations have been read and before the caller gets them.</summary>
    public Func<Task>? OnListedRegistrations { get; set; }

    public Task<SpaceAccessOutcome> GetSpaceStateAsync(SpaceUri space, CancellationToken cancellationToken = default) =>
        _inner.GetSpaceStateAsync(space, cancellationToken);

    public Task<Tid?> GetSpaceRevAsync(SpaceUri space, CancellationToken cancellationToken = default) =>
        _inner.GetSpaceRevAsync(space, cancellationToken);

    public Task<ListSpaceWritersResponse> ListWritersAsync(SpaceUri space, int limit, string? cursor, CancellationToken cancellationToken = default) =>
        _inner.ListWritersAsync(space, limit, cursor, cancellationToken);

    public Task<SpaceWriteSequence?> RecordWriteAsync(SpaceUri space, Did repo, Tid repoRev, byte[] data, CancellationToken cancellationToken = default) =>
        _inner.RecordWriteAsync(space, repo, repoRev, data, cancellationToken);

    public Task<SpaceWriteSequence?> RemoveWriterAsync(SpaceUri space, Did repo, CancellationToken cancellationToken = default) =>
        _inner.RemoveWriterAsync(space, repo, cancellationToken);

    public Task ClearSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default) => _inner.ClearSpaceAsync(space, cancellationToken);

    public Task PutRegistrationAsync(SpaceUri space, SpaceNotifyEndpoint endpoint, DateTimeOffset expiresAt, string? credentialId = null, CancellationToken cancellationToken = default) =>
        _inner.PutRegistrationAsync(space, endpoint, expiresAt, credentialId, cancellationToken);

    public Task MarkExpiryNotifiedAsync(SpaceUri space, SpaceNotifyRegistration registration, CancellationToken cancellationToken = default) =>
        _inner.MarkExpiryNotifiedAsync(space, registration, cancellationToken);

    public Task RemoveRegistrationAsync(SpaceUri space, SpaceNotifyEndpoint endpoint, DateTimeOffset? expiresAt = null, CancellationToken cancellationToken = default) =>
        _inner.RemoveRegistrationAsync(space, endpoint, expiresAt, cancellationToken);

    public async Task<IReadOnlyList<SpaceNotifyRegistration>> ListRegistrationsAsync(SpaceUri space, CancellationToken cancellationToken = default)
    {
        var registrations = await _inner.ListRegistrationsAsync(space, cancellationToken);
        if (OnListedRegistrations is { } hook)
            await hook();
        return registrations;
    }
}

/// <summary>A repo host with real repos in memory: every commit, archive and operation log it serves is one a syncer can verify.</summary>
internal sealed class TestRepoHost : ISpaceRepoHost, IDisposable
{
    public static readonly Nsid Collection = Nsid.Parse("com.atmoboards.thread");
    public static readonly Cid Blob = Cid.Parse("bafkreihdwdcefgh4dqkjv67uzcmw7ojee6xedzdetojuzjevtenxquvyku");

    private readonly ConcurrentDictionary<(SpaceUri Space, Did Repo), Repo> _repos = new();

    /// <summary>The key every hosted account publishes as <c>#atproto_kem</c>.</summary>
    public AtProtoKey KemKey { get; } = AtProtoCrypto.GenerateP256Key();

    /// <summary>Makes the host hold no KEM key, as for an account that never got one.</summary>
    public bool NoKemKey { get; set; }

    /// <summary>The accounts hosted here.</summary>
    public HashSet<Did> Accounts { get; } = [SpaceTestServer.Authority, SpaceTestServer.Member];

    /// <summary>The last list query's arguments.</summary>
    public (Nsid? Collection, bool ExcludeValues, int Limit, string? Cursor) LastQuery { get; private set; }

    public void Dispose() => KemKey.Dispose();

    /// <summary>Writes a record into a repo, and returns what its host reports to the authority.</summary>
    public (Tid Rev, byte[] Data) Write(SpaceUri space, Did did, string rkey, string text)
    {
        var repo = _repos.GetOrAdd((space, did), _ => new Repo());
        var value = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["$type"] = Collection.Value, ["text"] = text });
        var record = SpaceRepoRecord.Create(Collection, RecordKey.Parse(rkey), value);
        var rev = Tid.Next();

        lock (repo)
        {
            var op = new SpaceRepoOpEntry
            {
                Rev = rev,
                Collection = Collection,
                Rkey = record.Rkey,
                Cid = record.Cid,
                Prev = repo.Records.TryGetValue(rkey, out var previous) ? previous.Record.Cid : null,
                Value = value,
            };
            repo.Ops.Add(op);
            repo.Commit.ApplyOp(op.ToRepoOp());
            repo.Records[rkey] = (record, value);
            return (rev, repo.Commit.Digest());
        }
    }

    public Task<bool> HostsAccountAsync(Did did, CancellationToken cancellationToken = default) => Task.FromResult(Accounts.Contains(did));

    public ValueTask<AtProtoKey?> GetKemKeyAsync(Did did, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(NoKemKey ? null : KemKey);

    public Task<GetSpaceRecordResponse?> GetRecordAsync(SpaceUri space, Did repoDid, Nsid collection, RecordKey rkey, CancellationToken cancellationToken = default) =>
        Task.FromResult(_repos.TryGetValue((space, repoDid), out var repo) && repo.Records.TryGetValue(rkey.Value, out var record)
            ? new GetSpaceRecordResponse { Uri = space.Record(repoDid, collection, rkey), Cid = record.Record.Cid, Value = record.Value }
            : null);

    public Task<ListSpaceRecordsResponse> ListRecordsAsync(
        SpaceUri space, Did repoDid, Nsid? collection, bool excludeValues, int limit, string? cursor, CancellationToken cancellationToken = default)
    {
        LastQuery = (collection, excludeValues, limit, cursor);
        return Task.FromResult(new ListSpaceRecordsResponse
        {
            Records = _repos.TryGetValue((space, repoDid), out var repo)
                ? [.. repo.Records.Values.Select(r => new SpaceRecordView { Collection = Collection, Rkey = r.Record.Rkey, Cid = r.Record.Cid, Value = excludeValues ? null : r.Value })]
                : [],
        });
    }

    public Task<SpaceCommit?> GetLatestCommitAsync(SpaceUri space, Did repoDid, CancellationToken cancellationToken = default) =>
        Task.FromResult(_repos.TryGetValue((space, repoDid), out var repo) ? repo.ToCommit(space, repoDid) : null);

    public Task<SpaceRepoContent?> GetRepoAsync(SpaceUri space, Did repoDid, CancellationToken cancellationToken = default)
    {
        if (!_repos.TryGetValue((space, repoDid), out var repo))
            return Task.FromResult<SpaceRepoContent?>(null);

        var commit = repo.ToCommit(space, repoDid);
        return Task.FromResult<SpaceRepoContent?>(new SpaceRepoContent(
            commit, new MemoryStream(SpaceRepoStar.Serialize(commit, repo.Records.Values.Select(r => r.Record)))));
    }

    public Task<ListSpaceRepoOpsResponse?> ListRepoOpsAsync(
        SpaceUri space, Did repoDid, Tid? since, bool excludeValues, int limit, string? cursor, CancellationToken cancellationToken = default)
    {
        LastQuery = (null, excludeValues, limit, cursor);
        if (!_repos.TryGetValue((space, repoDid), out var repo))
            return Task.FromResult<ListSpaceRepoOpsResponse?>(null);

        // The cursor is the number of operations already served.
        var skip = cursor is null ? repo.Ops.Count(op => since is not null && op.Rev.CompareTo(since) <= 0) : int.Parse(cursor);
        var page = repo.Ops.Skip(skip).Take(limit).ToList();
        return Task.FromResult<ListSpaceRepoOpsResponse?>(new ListSpaceRepoOpsResponse
        {
            Ops = page,
            Commit = repo.ToCommit(space, repoDid),
            Cursor = skip + page.Count < repo.Ops.Count ? $"{skip + page.Count}" : null,
        });
    }

    public Task<ListSpaceBlobsResponse> ListBlobsAsync(SpaceUri space, Did repoDid, int limit, string? cursor, CancellationToken cancellationToken = default)
    {
        LastQuery = (null, false, limit, cursor);
        return Task.FromResult(new ListSpaceBlobsResponse { Cids = _repos.ContainsKey((space, repoDid)) ? [Blob] : [] });
    }

    public Task<SpaceBlobContent?> GetBlobAsync(SpaceUri space, Did repoDid, Cid cid, CancellationToken cancellationToken = default) =>
        Task.FromResult(_repos.ContainsKey((space, repoDid)) && cid == Blob
            ? new SpaceBlobContent(new MemoryStream("blob"u8.ToArray()), "text/plain", 4)
            : null);

    private sealed class Repo
    {
        public SortedDictionary<string, (SpaceRepoRecord Record, JsonElement Value)> Records { get; } = new(StringComparer.Ordinal);
        public List<SpaceRepoOpEntry> Ops { get; } = [];
        public SpaceRepoCommit Commit { get; } = new();

        public SpaceCommit ToCommit(SpaceUri space, Did did) => Commit.ToCommit(space, did, Ops[^1].Rev);
    }
}
