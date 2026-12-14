using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;

namespace ATProtoNet.Tests.Spaces;

/// <summary>
/// How <see cref="SpaceCredentialProvider"/> mints and keeps credentials: one mint per space at a
/// time, no space waiting on another's, and replaced credentials released once they expire.
/// </summary>
public sealed class SpaceCredentialMintTests : IDisposable
{
    private const string Authority = "did:plc:bbbbbbbbbbbbbbbbbbbbbbbb";
    private const string AuthorityHost = "https://authority.example.com";
    private const string Authorize = "com.atproto.space.authorizeSpaceSync";

    private readonly FakeSpaceNetwork _network = new();
    private readonly AtProtoClient _client;

    public SpaceCredentialMintTests()
    {
        _client = new AtProtoClient(
            new AtProtoClientOptions { InstanceUrl = "https://pds.example.com", AutoRefreshSession = false },
            new HttpClient(_network.Stub));
    }

    public void Dispose()
    {
        _client.Dispose();
        _network.Dispose();
    }

    private static SpaceUri Space(string skey) => SpaceUri.Parse($"at:space/{Authority}/com.atmoboards.forum/{skey}");

    private SpaceCredentialProvider CreateProvider(TimeSpan? renewalWindow = null, SpaceCredentialOptions? options = null) =>
        new(
            _client,
            options ?? new SpaceCredentialOptions
            {
                HostResolver = (_, _) => Task.FromResult(AuthorityHost),
                RenewalWindow = renewalWindow ?? TimeSpan.FromMinutes(1),
            },
            new HttpClient(_network.Stub));

    [Fact]
    public async Task GetCredentialAsync_ConcurrentCallersForOneSpace_ShareOneMint()
    {
        await using var provider = CreateProvider();
        var gate = _network.Gate(Space("a"));

        var callers = Enumerable.Range(0, 5).Select(_ => provider.GetCredentialAsync(Space("a"))).ToList();
        await _network.WaitForMintAsync(Space("a"));
        gate.SetResult();

        var credentials = await Task.WhenAll(callers);

        Assert.All(credentials, c => Assert.Same(credentials[0], c));
        Assert.Equal(1, _network.MintCount(Space("a")));
    }

    [Fact]
    public async Task GetCredentialAsync_ASlowMintForOneSpace_DoesNotHoldUpAnother()
    {
        await using var provider = CreateProvider();
        var gate = _network.Gate(Space("slow"));

        var slow = provider.GetCredentialAsync(Space("slow"));
        await _network.WaitForMintAsync(Space("slow"));

        // Completes while the other space's authority is still answering.
        var fast = await provider.GetCredentialAsync(Space("fast")).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(Space("fast"), fast.Space);
        Assert.False(slow.IsCompleted);

        gate.SetResult();
        Assert.Equal(Space("slow"), (await slow).Space);
    }

    [Fact]
    public async Task GetCredentialAsync_ForcedRenewal_KeepsTheLiveCredentialItReplacedForItsReaders()
    {
        await using var provider = CreateProvider();

        var first = await provider.GetCredentialAsync(Space("a"));
        var renewed = await provider.GetCredentialAsync(Space("a"), forceRenew: true);

        Assert.NotSame(first, renewed);
        Assert.Equal(1, provider.SupersededCount);

        // A reader created before the renewal still signs with the first key.
        Assert.Equal(64, first.Key.Sign("request"u8).Length);
    }

    [Fact]
    public async Task GetCredentialAsync_ReplacingAnExpiredCredential_ReleasesItsKey()
    {
        // A replaced credential that has expired is refused by every host, so nothing can use its
        // key any more: it is disposed rather than kept for the provider's lifetime.
        await using var provider = CreateProvider();
        _network.Age = SpaceTokens.DefaultCredentialLifetime * 2;

        var expired = await provider.GetCredentialAsync(Space("a"));
        _network.Age = TimeSpan.Zero;
        var current = await provider.GetCredentialAsync(Space("a"));

        Assert.NotSame(expired, current);
        Assert.Equal(0, provider.SupersededCount);
        Assert.Throws<ObjectDisposedException>(() => expired.Key.Sign("request"u8.ToArray()));
    }

    // ── What the authority is sent ───────────────────────────────

    [Fact]
    public async Task GetCredentialAsync_SendsTheKeyAndTheDelegationToken_AndNothingItWasNotConfiguredWith()
    {
        await using var provider = CreateProvider();

        var credential = await provider.GetCredentialAsync(Space("a"));

        Assert.StartsWith("did:key:zDn", credential.Token.ConfirmationKeyId, StringComparison.Ordinal);
        Assert.Equal(credential.Key.ToDidKey(), credential.Token.ConfirmationKeyId);
        Assert.Equal(SpaceTokens.DefaultCredentialLifetime, credential.ExpiresAt - credential.Token.IssuedAt);
        _network.Stub.AssertGet("com.atproto.space.getDelegationToken", $"space={Space("a")}");
        var request = _network.Stub.AssertPost(Authorize, HttpStub.Json(new
        {
            space = Space("a").Value,
            credentialKey = credential.Key.ToDidKey(),
            delegationToken = "delegation",
        }));
        Assert.StartsWith(AuthorityHost, request.Uri.AbsoluteUri, StringComparison.Ordinal);
        Assert.Null(request.Authorization);
    }

    [Fact]
    public async Task GetCredentialAsync_AsAConfidentialSyncer_AttestsTheAppAndRegistersWithEveryCredential()
    {
        var audiences = new List<string>();
        await using var provider = CreateProvider(options: new SpaceCredentialOptions
        {
            HostResolver = (_, _) => Task.FromResult(AuthorityHost),
            ClientAttestationFactory = (audience, _) =>
            {
                audiences.Add(audience);
                return Task.FromResult($"attestation-{audiences.Count}");
            },
            NotifyEndpointFactory = (space, _) => Task.FromResult<SpaceNotifyEndpoint?>(
                space == Space("a") ? new SpaceNotifyEndpoint("https://syncer.example.com", "secret") : null),
        });

        await provider.GetCredentialAsync(Space("a"));
        await provider.GetCredentialAsync(Space("a"), forceRenew: true);
        await provider.GetCredentialAsync(Space("b"));

        // Both assertions are single-use, so each request carries its own; the registration is renewed with each.
        var bodies = _network.Stub.To(Authorize).Select(r => r.JsonBody).ToList();
        Assert.All(audiences, audience => Assert.Equal($"{Authority}#atproto_pds", audience));
        Assert.Equal(["attestation-1", "attestation-2", "attestation-3"], bodies.Select(b => b.GetProperty("clientAttestation").GetString()!));
        Assert.Equal(3, _network.Stub.To("com.atproto.space.getDelegationToken").Count());
        Assert.All(bodies[..2], body =>
        {
            Assert.Equal("https://syncer.example.com", body.GetProperty("notify").GetProperty("endpoint").GetString());
            Assert.Equal("secret", body.GetProperty("notify").GetProperty("token").GetString());
        });
        Assert.False(bodies[2].TryGetProperty("notify", out _));
    }

    [Fact]
    public async Task GetCredentialAsync_ActingForNoAccount_SendsNoDelegationToken()
    {
        // A publicRead space issues a credential to any requester.
        await using var provider = new SpaceCredentialProvider(
            client: null, new SpaceCredentialOptions { HostResolver = (_, _) => Task.FromResult(AuthorityHost) }, new HttpClient(_network.Stub));

        Assert.Equal(Space("a"), (await provider.GetCredentialAsync(Space("a"))).Space);
        Assert.False(_network.Stub.AssertPost(Authorize).JsonBody.TryGetProperty("delegationToken", out _));
        Assert.Single(_network.Stub.Requests);
    }

    // ── What the authority answers ───────────────────────────────

    [Theory]
    [InlineData("3l6oveex3ii2l")]
    [InlineData(null)]
    public async Task GetCredentialAsync_TheSpacesRevision_IsKeptWithTheCredential(string? spaceRev)
    {
        await using var provider = CreateProvider();
        _network.SpaceRev = spaceRev;

        Assert.Equal(spaceRev, (await provider.GetCredentialAsync(Space("a"))).SpaceRev?.Value);
    }

    [Fact]
    public async Task GetCredentialAsync_ACredentialForAnotherKeyOrSpace_IsRefused()
    {
        await using var provider = CreateProvider();
        using var other = AtProtoCrypto.GenerateP256Key();

        _network.Issue = (space, _) => _network.Credential(space, other.ToDidKey());
        await Assert.ThrowsAsync<SpaceCredentialException>(() => provider.GetCredentialAsync(Space("a")));

        _network.Issue = (_, keyId) => _network.Credential(Space("b"), keyId);
        await Assert.ThrowsAsync<SpaceCredentialException>(() => provider.GetCredentialAsync(Space("a")));
    }

    [Theory]
    [InlineData("""{"credential":"not a token"}""")]
    [InlineData("""{"credential":""}""")]
    [InlineData("""{"credential":null}""")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("<html>")]
    public async Task GetCredentialAsync_AnAnswerThatIsNoCredential_ThrowsAnSdkException(string answer)
    {
        // Every failure the SDK reports derives from AtProtoException (docs/error-handling.md).
        _network.Answer = answer;
        await using var provider = CreateProvider();

        await Assert.ThrowsAnyAsync<AtProtoException>(() => provider.GetCredentialAsync(Space("a")));
    }

    [Theory]
    [InlineData(SpaceErrors.NotAuthorized)]
    [InlineData(SpaceErrors.SpaceDeleted)]
    [InlineData(SpaceErrors.RegistrationNotConfirmed)]
    public async Task GetCredentialAsync_ARefusal_NamesItsError(string error)
    {
        await using var provider = CreateProvider();
        _network.Refuse = error;

        Assert.Equal(error, (await Assert.ThrowsAsync<SpaceCredentialException>(() => provider.GetCredentialAsync(Space("a")))).Error);
    }

    [Fact]
    public async Task GetCredentialAsync_ARenewalThatFails_KeepsTheCredentialHeld()
    {
        // "A request that fails for any other reason says nothing about the space."
        await using var provider = CreateProvider();
        var held = await provider.GetCredentialAsync(Space("a"));

        _network.Refuse = SpaceErrors.SpaceNotFound;
        await Assert.ThrowsAsync<SpaceCredentialException>(() => provider.GetCredentialAsync(Space("a"), forceRenew: true));

        Assert.Same(held, await provider.GetCredentialAsync(Space("a")));
    }

    [Fact]
    public async Task GetCredentialAsync_ARenewalAnsweredSpaceDeleted_ForgetsTheCredential()
    {
        // The reference drops the credential of a deleted space, so that the next call asks again rather than
        // hand out one for a space that is gone (lex-space: "forgets the credential of a deleted space").
        await using var provider = CreateProvider();
        await provider.GetCredentialAsync(Space("a"));

        _network.Refuse = SpaceErrors.SpaceDeleted;
        await Assert.ThrowsAsync<SpaceCredentialException>(() => provider.GetCredentialAsync(Space("a"), forceRenew: true));

        await Assert.ThrowsAsync<SpaceCredentialException>(() => provider.GetCredentialAsync(Space("a")));
    }

    [Fact]
    public async Task GetCredentialAsync_AForcedRenewal_ResolvesTheAuthorityAfresh()
    {
        // The authority may have moved to another PDS, whose credentials the old one no longer issues
        // (lex-space: "re-resolves the space authority when renewing").
        using var key = AtProtoCrypto.GenerateP256Key();
        var resolver = new StubDidResolver();
        resolver.Publish(Did.Parse(Authority), key.ToDidKey(), "https://old.example.com");
        await using var provider = new SpaceCredentialProvider(_client, httpClient: new HttpClient(_network.Stub), didResolver: resolver);
        await provider.GetCredentialAsync(Space("a"));
        resolver.Rotate(Authority, StubDidResolver.AccountDocument(Authority, key, AuthorityHost));

        await provider.GetCredentialAsync(Space("a"), forceRenew: true);

        Assert.Equal(["old.example.com", "authority.example.com"], _network.Stub.To(Authorize).Select(r => r.Uri.Host));
    }

    // ── Renewal ──────────────────────────────────────────────────

    [Fact]
    public async Task GetCredentialAsync_EachCredentialGetsAFreshKey()
    {
        await using var provider = CreateProvider();

        var first = await provider.GetCredentialAsync(Space("a"));
        var second = await provider.GetCredentialAsync(Space("a"), forceRenew: true);

        Assert.NotEqual(first.Token.ConfirmationKeyId, second.Token.ConfirmationKeyId);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(90)]
    [InlineData(600)]
    public async Task GetCredentialAsync_CredentialWithinItsRealLifetime_IsReusedWhateverTheWindow(int seconds)
    {
        // Renewal follows the expiry the authority actually granted: a credential shorter than the
        // renewal window is renewed half-way through its life, not on every call.
        await using var provider = CreateProvider(renewalWindow: TimeSpan.FromMinutes(5));
        _network.Lifetime = TimeSpan.FromSeconds(seconds);

        var first = await provider.GetCredentialAsync(Space("a"));
        var second = await provider.GetCredentialAsync(Space("a"));

        Assert.Same(first, second);
        Assert.Equal(1, _network.MintCount(Space("a")));
    }

    [Theory]
    [InlineData(600, 535, false)] // 65 s left: outside the minute's window
    [InlineData(600, 545, true)]  // 55 s left
    [InlineData(60, 25, false)]   // a short one is renewed half-way through
    [InlineData(60, 35, true)]
    public async Task GetCredentialAsync_CredentialNearItsRealExpiry_IsRenewed(int lifetime, int age, bool renewed)
    {
        await using var provider = CreateProvider();
        (_network.Lifetime, _network.Age) = (TimeSpan.FromSeconds(lifetime), TimeSpan.FromSeconds(age));

        var first = await provider.GetCredentialAsync(Space("a"));
        var second = await provider.GetCredentialAsync(Space("a"));

        Assert.Equal(renewed, !ReferenceEquals(first, second));
        Assert.Equal(renewed ? 2 : 1, _network.MintCount(Space("a")));
    }

    [Fact]
    public async Task GetCredentialAsync_AFailingMint_IsSharedByItsWaiters()
    {
        // A refusal costs one exchange, and one delegation token, not one per waiter.
        await using var provider = CreateProvider();
        _network.Refuse = SpaceErrors.NotAuthorized;
        var gate = _network.Gate(Space("a"));

        var callers = Enumerable.Range(0, 5).Select(_ => provider.GetCredentialAsync(Space("a"))).ToList();
        await _network.WaitForMintAsync(Space("a"));
        gate.SetResult();

        foreach (var caller in callers)
            await Assert.ThrowsAsync<SpaceCredentialException>(() => caller);
        Assert.Equal(1, _network.MintCount(Space("a")));

        // The failure is not remembered: the next call tries again.
        _network.Refuse = null;
        Assert.Equal(Space("a"), (await provider.GetCredentialAsync(Space("a"))).Space);
        Assert.Equal(2, _network.MintCount(Space("a")));
    }

    [Fact]
    public async Task GetCredentialAsync_TheFirstWaiterCancelling_DoesNotCancelTheMintForTheOthers()
    {
        await using var provider = CreateProvider();
        var gate = _network.Gate(Space("a"));
        using var cancel = new CancellationTokenSource();

        var first = provider.GetCredentialAsync(Space("a"), cancellationToken: cancel.Token);
        await _network.WaitForMintAsync(Space("a"));
        var second = provider.GetCredentialAsync(Space("a"));

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        gate.SetResult();
        Assert.Equal(Space("a"), (await second).Space);
        Assert.Equal(1, _network.MintCount(Space("a")));
    }

    [Fact]
    public async Task Dispose_WhileAMintIsInFlight_StopsItAndStoresNothing()
    {
        var provider = CreateProvider();
        _network.Gate(Space("a"));

        var pending = provider.GetCredentialAsync(Space("a"));
        await _network.WaitForMintAsync(Space("a"));
        provider.Dispose();

        var ex = await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(ex is OperationCanceledException or ObjectDisposedException, ex?.ToString());
        Assert.Equal(0, provider.SupersededCount);
    }

    [Fact]
    public async Task GetCredentialAsync_AfterDispose_Throws()
    {
        var provider = CreateProvider();
        var credential = await provider.GetCredentialAsync(Space("a"));
        provider.Dispose();
        provider.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => provider.GetCredentialAsync(Space("a")));
        Assert.Throws<ObjectDisposedException>(() => credential.Key.Sign("request"u8));
    }

    [Fact]
    public async Task GetCredentialAsync_ConcurrentRenewalsOfManySpaces_MintOncePerSpaceAndRound()
    {
        // A forced renewal joins the mint in flight, so a round of them costs one exchange per space.
        await using var provider = CreateProvider();
        var spaces = Enumerable.Range(0, 8).Select(i => Space($"s{i}")).ToList();
        var gates = spaces.Select(_network.Gate).ToList();

        var callers = spaces.SelectMany(space => Enumerable.Range(0, 10).Select(i => provider.GetCredentialAsync(space, forceRenew: i % 2 == 0))).ToList();
        foreach (var space in spaces)
            await _network.WaitForMintAsync(space);
        gates.ForEach(gate => gate.SetResult());
        var credentials = await Task.WhenAll(callers);

        Assert.Equal(spaces.Count, credentials.Distinct().Count());
        Assert.All(spaces, space => Assert.Equal(1, _network.MintCount(space)));
        Assert.Equal(0, provider.SupersededCount);
    }

    /// <summary>
    /// A PDS that hands out delegation tokens and an authority that mints credentials bound to the key
    /// each request names.
    /// </summary>
    private sealed class FakeSpaceNetwork : IDisposable
    {
        private readonly AtProtoKey _authorityKey = AtProtoCrypto.GenerateP256Key();
        private readonly Dictionary<string, TaskCompletionSource> _gates = [];
        private readonly Dictionary<string, TaskCompletionSource> _started = [];
        private readonly Dictionary<string, int> _mints = [];

        public FakeSpaceNetwork()
        {
            Stub.On("com.atproto.space.getDelegationToken", """{"token":"delegation"}""");
            Stub.On(Authorize, MintAsync);
            Issue = Credential;
        }

        public HttpStub Stub { get; } = new();

        public TimeSpan Lifetime { get; set; } = SpaceTokens.DefaultCredentialLifetime;

        /// <summary>How long ago the credentials it mints were issued.</summary>
        public TimeSpan Age { get; set; }

        /// <summary>The space revision sent with a credential.</summary>
        public string? SpaceRev { get; set; }

        /// <summary>Refuses every credential request with this error.</summary>
        public string? Refuse { get; set; }

        /// <summary>The whole answer to every credential request, in place of a credential.</summary>
        public string? Answer { get; set; }

        /// <summary>Mints the credential for a request's space and key.</summary>
        public Func<SpaceUri, string, string> Issue { get; set; }

        public TaskCompletionSource Gate(SpaceUri space)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gates)
                _gates[space.Value] = gate;
            return gate;
        }

        public Task WaitForMintAsync(SpaceUri space) => Started(space).Task.WaitAsync(TimeSpan.FromSeconds(10));

        public int MintCount(SpaceUri space)
        {
            lock (_mints)
                return _mints.GetValueOrDefault(space.Value);
        }

        private TaskCompletionSource Started(SpaceUri space)
        {
            lock (_started)
            {
                if (!_started.TryGetValue(space.Value, out var started))
                    _started[space.Value] = started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return started;
            }
        }

        private async Task<HttpResponseMessage> MintAsync(HttpStub.RecordedRequest request, CancellationToken cancellationToken)
        {
            var space = SpaceUri.Parse(request.JsonBody.GetProperty("space").GetString()!);

            lock (_mints)
                _mints[space.Value] = _mints.GetValueOrDefault(space.Value) + 1;
            Started(space).TrySetResult();

            TaskCompletionSource? gate;
            lock (_gates)
                _gates.TryGetValue(space.Value, out gate);
            if (gate is not null)
                await gate.Task.WaitAsync(cancellationToken);

            if (Refuse is not null)
                return HttpStub.ErrorResponse(HttpStatusCode.BadRequest, Refuse);
            if (Answer is not null)
                return HttpStub.JsonResponse(Answer);

            var credential = Issue(space, request.JsonBody.GetProperty("credentialKey").GetString()!);
            return HttpStub.JsonResponse(JsonSerializer.Serialize(
                new { credential, spaceRev = SpaceRev }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));
        }

        public string Credential(SpaceUri space, string keyId)
        {
            var issued = DateTimeOffset.UtcNow - Age;
            return TestJws.Mint(
                new Dictionary<string, object> { ["typ"] = SpaceTokens.CredentialType, ["alg"] = "ES256", ["kid"] = "#atproto" },
                new Dictionary<string, object>
                {
                    ["iss"] = Authority,
                    ["sub"] = space.Value,
                    ["cnf"] = new Dictionary<string, string> { ["kid"] = keyId },
                    ["iat"] = issued.ToUnixTimeSeconds(),
                    ["exp"] = issued.ToUnixTimeSeconds() + (long)Lifetime.TotalSeconds,
                    ["jti"] = Guid.NewGuid().ToString("N"),
                },
                input => _authorityKey.Sign(input));
        }

        public void Dispose()
        {
            _authorityKey.Dispose();
            Stub.Dispose();
        }
    }
}
