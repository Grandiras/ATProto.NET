using System.Net;
using System.Net.Sockets;
using ATProtoNet.Admin;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Server;
using ATProtoNet.Lexicon.Com.AtProto.Memberspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;

namespace ATProtoNet.IntegrationTests;

/// <summary>
/// An account on the space network, with a client already signed in as it.
/// </summary>
/// <param name="Client">A client authenticated as this account.</param>
/// <param name="Did">The account's DID.</param>
/// <param name="Handle">The account's handle.</param>
public sealed record SpaceActor(AtProtoClient Client, Did Did, string Handle)
{
    public override string ToString() => Handle;
}

/// <summary>
/// Provisions the accounts and spaces the space tests run against, and tears them
/// down again.
/// </summary>
/// <remarks>
/// <para>Three accounts, because a space is a three-party arrangement and a stub cannot tell
/// them apart: an <see cref="Authority"/> that owns the space and mints credentials, a
/// <see cref="Member"/> whose repo is read across the repo boundary, and an
/// <see cref="Outsider"/> the authority must refuse. Every test creates its own space so the
/// suite is order-independent, mirroring <c>packages/pds/tests/space/</c> upstream.</para>
/// <para>Accounts are provisioned through the admin API and deleted afterwards, so a run leaves
/// the server as it found it.</para>
/// </remarks>
public sealed class SpaceNetworkFixture : IAsyncLifetime
{
    /// <summary>The space type these tests use. Any NSID works; nothing resolves it.</summary>
    public static readonly Nsid SpaceType = Nsid.Parse("com.atprotonet.test.group");

    /// <summary>The record collection these tests write. Third-party, so the PDS reports <c>unknown</c> validation.</summary>
    public static readonly Nsid Collection = Nsid.Parse("com.atprotonet.test.spaceRecord");

    /// <summary>A second collection, so index ordering is exercised across more than one.</summary>
    public static readonly Nsid CollectionAlt = Nsid.Parse("com.atprotonet.test.spaceNote");

    private const string AccountPassword = "correct-horse-battery-staple";

    private readonly List<SpaceActor> _actors = [];
    private readonly List<(SpaceActor Owner, SpaceUri Space)> _spaces = [];
    private PdsAdminClient _admin = null!;
    private string _handleDomain = ".test";

    /// <summary>Owns every space these tests create, and is the authority that mints credentials for it.</summary>
    public SpaceActor Authority { get; private set; } = null!;

    /// <summary>A member of the spaces created with <see cref="CreateSpaceAsync"/>.</summary>
    public SpaceActor Member { get; private set; } = null!;

    /// <summary>Never a member of anything, and the party the refusal paths are asserted against.</summary>
    public SpaceActor Outsider { get; private set; } = null!;

    /// <summary>
    /// Resolves DIDs through the test network's own PLC directory, which is on a private network:
    /// hence the development opt-out.
    /// </summary>
    public CachingDidResolver DidResolver { get; private set; } = null!;

    /// <summary>The base URL of the PDS hosting every account here.</summary>
    public string PdsUrl => TestConfig.SpacesPdsUrl.TrimEnd('/');

    public async ValueTask InitializeAsync()
    {
        _admin = new PdsAdminClient(
            new PdsAdminOptions
            {
                Url = TestConfig.SpacesPdsUrl,
                AdminPassword = TestConfig.AdminPassword,
                AllowInsecureHttp = true,
            },
            null,
            null);

        var server = await _admin.DescribeServerAsync();
        _handleDomain = server.AvailableUserDomains[0];

        DidResolver = new CachingDidResolver(new IdentityResolverOptions
        {
            PlcDirectoryUrl = new Uri(TestConfig.PlcUrl),
            AllowPrivateNetworks = true,
        });

        Authority = await CreateActorAsync("authority");
        Member = await CreateActorAsync("member");
        Outsider = await CreateActorAsync("outsider");
    }

    /// <summary>Provisions a fresh account and signs a client in as it.</summary>
    public async Task<SpaceActor> CreateActorAsync(string name)
    {
        var handle = $"{name}-{Guid.NewGuid():N}"[..16].TrimEnd('-') + _handleDomain;

        var account = await _admin.CreateAccountAsync(new CreateAccountRequest
        {
            Handle = Handle.Parse(handle),
            Email = $"{Guid.NewGuid():N}@example.com",
            Password = AccountPassword,
        });

        var client = new AtProtoClient(new AtProtoClientOptions { InstanceUrl = TestConfig.SpacesPdsUrl, AutoRefreshSession = false });

        await client.LoginAsync(handle, AccountPassword);

        var actor = new SpaceActor(client, account.Did, handle);
        _actors.Add(actor);
        return actor;
    }

    /// <summary>
    /// Creates a space owned by <see cref="Authority"/>, with a key derived from the calling test.
    /// </summary>
    /// <param name="skey">The space key. Give each test its own so they stay order-independent.</param>
    /// <param name="policy">The space's policy. Defaults to a member list with no options set.</param>
    /// <param name="members">
    /// Accounts to put on the member list with read and write access. The owner is never one of
    /// them.
    /// </param>
    public async Task<SpaceUri> CreateSpaceAsync(string skey, SpacePolicy? policy = null, SpaceActor[]? members = null)
    {
        var space = await Authority.Client.Space.CreateSpaceAsync(
            SpaceType, policy ?? new MemberspacePolicy(), RecordKey.Parse(skey));
        _spaces.Add((Authority, space));

        if (members is not null)
            await PutMembersAsync(space, members.Select(member => (member, true, true)).ToArray());

        return space;
    }

    /// <summary>Puts accounts on the member list of a space of <see cref="Authority"/>'s.</summary>
    public Task PutMembersAsync(SpaceUri space, params (SpaceActor Actor, bool Read, bool Write)[] members) =>
        Authority.Client.Memberspace.PutMembersAsync(
            space, members.Select(m => new SpaceMember { Did = m.Actor.Did, Read = m.Read, Write = m.Write }));

    /// <summary>Writes one record to an actor's own repo in a space.</summary>
    public Task<SpaceWriteResult> WriteAsync(
        SpaceActor actor,
        SpaceUri space,
        string text,
        string? rkey = null,
        Nsid? collection = null)
        => actor.Client.Space.CreateRecordAsync(
            space,
            actor.Did,
            collection ?? Collection,
            new Dictionary<string, object>
            {
                ["$type"] = (collection ?? Collection).Value,
                ["text"] = text,
                ["createdAt"] = AtDatetime.Now(),
            },
            rkey is null ? null : RecordKey.Parse(rkey));

    /// <summary>
    /// A credential provider acting as <paramref name="actor"/>, resolving hosts through the test
    /// network's PLC.
    /// </summary>
    /// <param name="actor">The account whose session the delegation token is minted on, or <see langword="null"/> for none.</param>
    /// <param name="options">The provider's options.</param>
    /// <param name="httpClient">The client to reach hosts with, when a test tampers with what they answer.</param>
    /// <param name="didResolver">A resolver other than <see cref="DidResolver"/>.</param>
    public SpaceCredentialProvider CreateProvider(
        SpaceActor? actor, SpaceCredentialOptions? options = null, HttpClient? httpClient = null, IDidResolver? didResolver = null) =>
        new(actor?.Client, options, httpClient, didResolver ?? DidResolver);

    /// <summary>
    /// Reads a space's writer set as its authority would, until <paramref name="until"/> holds or ten seconds
    /// pass. A PDS reports its accounts' writes without making the write wait, so the set lags them.
    /// </summary>
    public async Task<IReadOnlyList<SpaceWriterUpdate>> ReadWritersAsync(
        SpaceUri space, Func<IReadOnlyList<SpaceWriterUpdate>, bool> until, SpaceActor? reader = null)
    {
        await using var provider = CreateProvider(reader ?? Authority);
        using var host = await provider.CreateReaderForRepoAsync(space, space.Authority);

        List<SpaceWriterUpdate> writers;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        do
        {
            writers = [];
            await foreach (var writer in host.Space.EnumerateWritersAsync(space))
                writers.Add(writer);
            if (until(writers))
                break;
            await Task.Delay(100);
        }
        while (DateTimeOffset.UtcNow < deadline);

        return writers;
    }

    /// <summary>Registers a fresh did:plc with the test network's PLC directory: an account whose keys the test holds, hosted at <paramref name="pdsUrl"/>.</summary>
    /// <param name="signingKey">The account's <c>#atproto</c> key.</param>
    /// <param name="kemKey">The account's <c>#atproto_kem</c> key, if it is to have one.</param>
    /// <param name="services">Further service entries, by ID without the <c>#</c>.</param>
    public async Task<Did> RegisterDidAsync(
        AtProtoKey signingKey, string pdsUrl, AtProtoKey? kemKey = null, params (string Id, string Type, string Url)[] services)
    {
        using var rotationKey = AtProtoCrypto.GenerateK256Key();
        var genesis = PlcOperationBuilder.CreateGenesisOperation(
            [rotationKey.ToDidKey()], signingKey.ToDidKey(), Handle.Parse($"w{Guid.NewGuid():N}"[..12] + ".test"), pdsUrl);
        if (kemKey is not null)
            genesis["verificationMethods"]!["atproto_kem"] = kemKey.ToDidKey();
        foreach (var (id, type, url) in services)
            genesis["services"]![id] = new System.Text.Json.Nodes.JsonObject { ["type"] = type, ["endpoint"] = url };

        using var http = new HttpClient();
        var plc = new PlcClient(http, new Uri(TestConfig.PlcUrl), new IdentityResolverOptions { AllowPrivateNetworks = true });
        return await plc.SubmitOperationAsync(PlcOperationBuilder.Sign(genesis, rotationKey));
    }

    /// <summary>A localhost URL nothing listens on yet, for a service the test hosts. A dev-mode PDS calls http on localhost.</summary>
    public static string NextLocalUrl()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return $"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}";
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (owner, space) in _spaces)
        {
            try
            {
                await owner.Client.Space.DeleteSpaceAsync(space);
            }
            catch
            {
                // Best-effort: a test that deleted its own space must not fail the teardown.
            }
        }

        foreach (var actor in _actors)
        {
            try
            {
                await _admin.DeleteAccountAsync(actor.Did);
            }
            catch
            {
                // Ditto — a failed delete must not mask a test result.
            }

            actor.Client.Dispose();
        }

        DidResolver?.Dispose();
        _admin.Dispose();
    }
}

/// <summary>
/// Collection definition so the space suites share one provisioned network.
/// </summary>
[CollectionDefinition("Spaces")]
public class SpaceCollection : ICollectionFixture<SpaceNetworkFixture>
{
}
