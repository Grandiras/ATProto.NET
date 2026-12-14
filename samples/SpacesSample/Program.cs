// Spaces (permissioned data) sample. See docs/spaces.md for full documentation.
//
//   ATPROTO_PDS_URL=https://pds.example.com \
//   ATPROTO_TEST_HANDLE=alice.example.com ATPROTO_TEST_PASSWORD=... dotnet run
//
// The password must be the account's main one: a PDS refuses an app password on these methods. The PDS must
// support Spaces (@atproto/pds 0.6.0 or later). For one on a network of its own, also set ATPROTO_PLC_URL to
// its PLC directory; see docs/testing-spaces.md.
//
// It walks three things in order:
//   1. Personal data — a space anchored on the user's own DID, reachable with a session alone.
//   2. Sync — the set-hash comparison that tells a syncer whether its copy is current.
//   3. Shared reads — the credential exchange that reaches another member's repo.

using ATProtoNet;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;

var pdsUrl = Environment.GetEnvironmentVariable("ATPROTO_PDS_URL") ?? "http://localhost:2583";
var handle = Environment.GetEnvironmentVariable("ATPROTO_TEST_HANDLE");
var password = Environment.GetEnvironmentVariable("ATPROTO_TEST_PASSWORD");
var plcUrl = Environment.GetEnvironmentVariable("ATPROTO_PLC_URL");

Console.WriteLine("ATProto.NET Spaces Sample");
Console.WriteLine("=========================");
Console.WriteLine($"PDS: {pdsUrl}\n");

if (string.IsNullOrEmpty(handle) || string.IsNullOrEmpty(password))
{
    Console.Error.WriteLine("Set ATPROTO_TEST_HANDLE and ATPROTO_TEST_PASSWORD.");
    return 1;
}

using var client = new AtProtoClient(new AtProtoClientOptions { InstanceUrl = pdsUrl });
await client.LoginAsync(handle, password);

var did = client.Did!;
Console.WriteLine($"Signed in as {did}\n");

// ── 1. Personal data ──────────────────────────────────────────────────────
//
// A space anchored on the user's own DID needs no credential machinery: their PDS is both the
// space host and the repo host, so OAuth (or, here, a password session) is enough.

Console.WriteLine("── Creating a personal space ──");

// The policy decides who the authority gives credentials to and whose writes are part of the space. A
// personal space is its owner's alone; a memberspace has a member list, managed with client.Memberspace.
var type = Nsid.Parse("com.example.bookmarks");
var space = SpaceUri.Create(did, type, RecordKey.Parse("self"));
try
{
    await client.Space.CreateSpaceAsync(type, new PersonalspacePolicy(), space.Skey);
}
catch (XrpcException ex) when (ex.Is(SpaceErrors.SpaceAlreadyExists))
{
    Console.WriteLine("(it already exists)");
}

Console.WriteLine($"space:     {space}");
Console.WriteLine($"authority: {space.Authority}");
Console.WriteLine($"type:      {space.SpaceType}");
Console.WriteLine($"skey:      {space.Skey}\n");

var write = await client.Space.CreateRecordAsync(
    space, did, Nsid.Parse("com.example.bookmark"),
    new Dictionary<string, object>
    {
        // Records in a space are ordinary Lexicon-typed records; only the perimeter differs.
        ["$type"] = "com.example.bookmark",
        ["url"] = "https://atproto.com/guides/spaces",
        ["title"] = "Atproto Spaces",
        ["createdAt"] = AtDatetime.Now(),
    });

Console.WriteLine($"wrote {write.Uri.Path}  ({write.Cid})\n");

Console.WriteLine("── Reading it back ──");
await foreach (var record in client.Space.EnumerateRecordsAsync(space, did))
    Console.WriteLine($"  {record.Path}");

// listSpaces is "spaces I have written to or own", not "spaces I am a member of" — a PDS only tracks
// the former, since membership is the authority's business.
var spaces = await client.Space.ListSpacesAsync(spaceType: type);
Console.WriteLine($"\n{spaces.Spaces.Count} space(s) of this type hold data for this account.\n");

// ── 2. Sync ───────────────────────────────────────────────────────────────
//
// A syncer keeps a running set hash over its own copy. When it matches the repo's
// commit, the copy is exactly current — and that comparison, not having received every
// individual operation, is what makes the protocol self-healing.

Console.WriteLine("── Syncing ──");

var store = new ConsoleStore();
var syncer = new SpaceSyncer(space, store);
var cursor = new SpaceRepoCursor(did);

var result = await syncer.SyncRepoAsync(client.Space, cursor);

Console.WriteLine($"outcome: {result.Outcome}");
Console.WriteLine($"rev:     {cursor.Rev}");
Console.WriteLine($"digest:  {Convert.ToHexStringLower(cursor.Commit.Digest())[..16]}…");

if (result.Commit is not null)
{
    Console.WriteLine($"commit:  ver={result.Commit.Ver} rev={result.Commit.Rev} " +
                      $"data={Convert.ToHexStringLower(result.Commit.Data)[..16]}…");
    Console.WriteLine($"matches: {cursor.Commit.Matches(result.Commit)}");
}

// Persist these two together; a restart resumes from exactly here without re-reading the repo.
var (savedRev, savedState) = (cursor.Rev, cursor.GetState());
Console.WriteLine($"persisted {savedState.Length}-byte set-hash state at rev {savedRev}\n");

// ── 3. Shared reads ───────────────────────────────────────────────────────
//
// Reading another member's repo needs a space credential: the application asks the user's PDS
// for a delegation token, presents it to the space authority together with a fresh key, and gets
// back a credential bound to that key. Every repo it then reads is authenticated against the
// #atproto_kem key in its author's DID document.

Console.WriteLine("── Reading the space as a syncer would ──");

using var didResolver = new CachingDidResolver(plcUrl is null
    ? new IdentityResolverOptions()
    : new IdentityResolverOptions { PlcDirectoryUrl = new Uri(plcUrl), AllowPrivateNetworks = true });
await using var provider = new SpaceCredentialProvider(client, didResolver: didResolver);

try
{
    var credential = await provider.GetCredentialAsync(space);
    Console.WriteLine($"credential expires {credential.ExpiresAt:u}, bound to key {credential.Token.ConfirmationKeyId}");

    // The writer set: accounts that have written at least one record into the space and that its
    // policy admits. It is the sync boundary, not an access-control list — readers are
    // never enumerated.
    using var host = await provider.CreateReaderForRepoAsync(space, space.Authority);
    await foreach (var update in host.Space.EnumerateWritersAsync(space))
    {
        if (update is not SpaceRepoWrite writer)
            continue;

        Console.WriteLine($"\nwriter {writer.Repo} @ repoRev {writer.RepoRev}, spaceRev {writer.SpaceRev}");

        using var reader = await provider.CreateReaderForRepoAsync(space, writer.Repo);
        await using var download = await reader.Space.GetRepoAsync(space, writer.Repo);
        foreach (var record in (await download.ReadAsync()).Records)
            Console.WriteLine($"  {record.Path}");
    }
}
catch (SpaceCredentialException ex) when (ex.Error == SpaceErrors.SpaceDeleted)
{
    // The durable signal that a space is gone: a syncer that missed the deletion notice learns
    // it here, on its next renewal, and should drop every copy it holds.
    Console.WriteLine("The space was deleted — dropping every local copy.");
}
catch (SpaceCredentialException ex)
{
    // A refusal for any other reason says nothing about the space; keep what you hold.
    Console.WriteLine($"No credential ({ex.Error ?? "unknown"}): {ex.Message}");
}

Console.WriteLine("\n── Scopes an OAuth client would request ──");
Console.WriteLine("  " + ATProtoNet.Auth.OAuth.AtProtoScopes.Space("com.example.bookmarks"));
Console.WriteLine("  " + ATProtoNet.Auth.OAuth.AtProtoScopes.Space(
    "com.atmoboards.forum", authority: "*", actions: ATProtoNet.Auth.OAuth.SpaceAction.Read));

return 0;

/// <summary>
/// A syncer's copy of a space. The real thing writes to a database; this one narrates.
/// </summary>
internal sealed class ConsoleStore : ISpaceRepoStore
{
    public Task ApplyAsync(SpaceUri space, Did repo, SpaceRepoOpEntry op, CancellationToken cancellationToken)
    {
        var kind = (op.Prev, op.Cid) switch
        {
            (null, not null) => "create",
            (not null, not null) => "update",
            _ => "delete",
        };

        Console.WriteLine($"  [{kind}] {op.Collection}/{op.Rkey} @ {op.Rev}");
        return Task.CompletedTask;
    }

    public Task ReplaceAsync(SpaceUri space, Did repo, VerifiedSpaceRepo contents, CancellationToken cancellationToken)
    {
        // Reached when the oplog could not carry the copy forward — a dropped write, a compacted
        // oplog, or local corruption all land here, and all are repaired the same way.
        Console.WriteLine($"  [recover] {contents.Records.Count} record(s) at rev {contents.Commit.Rev}");
        return Task.CompletedTask;
    }

    public Task DropAsync(SpaceUri space, Did repo, CancellationToken cancellationToken)
    {
        Console.WriteLine($"  [drop] {repo}");
        return Task.CompletedTask;
    }
}
