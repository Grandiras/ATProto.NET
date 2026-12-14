# Spaces (Permissioned Data)

AT Protocol's public data is signed, redistributable and readable by anyone. **Spaces** are the
protocol for everything else: personal data (bookmarks, drafts, mutes), gated content
(subscriber-only posts), socially shared data (private posts, stories) and groups (forums,
communities, group chats). Accounts, per-user repositories and Lexicon-typed records stay the same;
what a space adds is an access perimeter around a set of records.

> **Public beta.** This page describes the beta of
> [proposal 0016, *Atproto Spaces*](https://github.com/bluesky-social/proposals/tree/main/0016-permissioned-data).
> It is meant for production use but has seen limited deployment, and details may still change.
> Every PDS from `@atproto/pds` 0.6.0 (which reports version 0.4.6000 at `/xrpc/_health`) serves it. Nothing
> here talks to the earlier alpha.

> **Access control, not confidentiality.** Data in a space is **not end-to-end encrypted**. The PDS that
> stores it and every application admitted to the space can read it, which is what makes search,
> notifications and moderation possible on the server side.

## What a space is

A space is a perimeter, not a place. Each member keeps their own records for the space in their own
**space repo**, on their own PDS; the space is all of those repos together.

| Role | What it does | Who plays it |
| --- | --- | --- |
| **Space authority** | The DID the space belongs to. Decides who may read, and whose writes count | A user's own account, or one dedicated to the space |
| **Space host** | Answers for the authority: issues credentials, lists the writers, notifies syncers | The authority's PDS |
| **Repo host** | Stores a member's records and serves them to whoever holds a credential | That member's PDS |
| **Syncer** | Keeps a copy of the space by pulling every writer's repo | Your application |

An ordinary PDS account can be an authority without any setup.

## Addressing

Three values identify a space, and six a record in one:

```
Space:  at:space/{authority}/{spaceType}/{skey}
Record: at:space/{authority}/{spaceType}/{skey}/{author}/{collection}/{rkey}
```

```csharp
using ATProtoNet.Spaces;

var space = SpaceUri.Parse("at:space/did:plc:abc123/com.atmoboards.forum/default");

Console.WriteLine(space.Authority);   // did:plc:abc123
Console.WriteLine(space.SpaceType);   // com.atmoboards.forum, what kind of space it is
Console.WriteLine(space.Skey);        // default

var record = space.Record(Did.Parse("did:plc:alice"), Nsid.Parse("com.atmoboards.thread"), RecordKey.Parse("3l6oveex3ii2l"));
Console.WriteLine(record.Author);     // did:plc:alice, who wrote it
Console.WriteLine(record.Path);       // com.atmoboards.thread/3l6oveex3ii2l
```

There is no `at://` form of these, and neither the authority nor the author may be a handle.
`SpaceUri.IsSpaceUri(value)` tells the two kinds of address apart.

### Space addresses inside records

A Lexicon string of format `at-uri` may hold either kind of address, but the SDK's type for it,
`AtUri`, parses only `at://`. Where a record type is used inside a space, declare a field that points at
another record there as `SpaceRecordUri`. `atproto-lexgen` does so for the
[collections of a space type](lexicon-codegen.md#space-type-declarations) it generates in the same run:

```csharp
public class Reply : AtProtoRecord, IAtProtoRecord
{
    public static Nsid Collection { get; } = Nsid.Parse("com.atmoboards.reply");

    public override string Type => Collection;

    [JsonPropertyName("thread")]
    public required SpaceRecordUri Thread { get; init; }   // "at-uri" in the Lexicon

    [JsonPropertyName("text")]
    public required string Text { get; init; }
}
```

A field of format `space-ref`, which names a space and never a record, is a `SpaceUri`.

## Reading and writing your own data

An account reads and writes its own repo with its ordinary session. `client.Space` mirrors the public
repository methods, with the space in front:

```csharp
using ATProtoNet.Lexicon.Com.AtProto.Space;

var space = SpaceUri.Create(client.Did!, Nsid.Parse("com.example.bookmarks"), RecordKey.Self);
var bookmark = Nsid.Parse("com.example.bookmark");

var written = await client.Space.CreateRecordAsync(
    space, client.Did!, bookmark,
    new Dictionary<string, object>
    {
        ["$type"] = "com.example.bookmark",
        ["url"] = "https://atproto.com",
        ["createdAt"] = AtDatetime.Now(),
    });

await foreach (var record in client.Space.EnumerateRecordsAsync(space, client.Did!))
    Console.WriteLine(record.Path);

var one = await client.Space.GetRecordAsync(written.Uri);
await client.Space.DeleteRecordAsync(written.Uri);
```

- **A repo needs no creating.** It starts with the first record. Your own space has to exist first
  (next section); a space under another authority is not checked, so a write succeeds whether or not
  that authority will count it.
- **Batches** go through `ApplyWritesAsync`, with `SpaceCreateOp`, `SpaceUpdateOp` and `SpaceDeleteOp`.
  They land together under one revision.
- **Blobs** are uploaded with `client.Repo.UploadBlobAsync` and referenced from the record, which takes a
  `blob:` scope beside the `space:` one. Reading them back is `GetBlobAsync` and `ListBlobsAsync` on
  `client.Space`: the public sync methods never serve a blob that only a space record references.
- **`ListSpacesAsync`** lists the spaces the account owns or holds a repo in. It cannot list those it is
  merely a member of; only the authority knows that.

## Creating and managing a space

```csharp
using ATProtoNet.Lexicon.Com.AtProto.Memberspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;

// A null key generates a TID.
var forum = await client.Space.CreateSpaceAsync(
    Nsid.Parse("com.atmoboards.forum"), new MemberspacePolicy { PublishMembers = true }, RecordKey.Parse("default"));

await client.Memberspace.PutMembersAsync(forum,
[
    new SpaceMember { Did = Did.Parse("did:plc:alice"), Read = true, Write = true },
    new SpaceMember { Did = Did.Parse("did:plc:lurker"), Read = true, Write = false },
]);

await client.Space.UpdateSpaceAsync(forum, new MemberspacePolicy { PublicRead = true, PublishMembers = true });
```

The account that creates a space is its authority, and only that account manages it. The **policy**
decides who may read the space and whose writes are part of it. Every PDS supports three:

| Policy | Who reads and writes |
| --- | --- |
| `PersonalspacePolicy` | The authority alone |
| `MemberspacePolicy` | The accounts on a member list, each with its own `Read` and `Write` |
| `ManagedspacePolicy` | Whoever an app of yours says, asked each time |

The authority is always admitted, without being on any list. `UpdateSpaceAsync` replaces the whole
policy, so send every option you want to keep. The member list survives that, unless the new policy is
of another kind.

`MemberspacePolicy` has these options, all off by default:

| Option | Effect |
| --- | --- |
| `PublicRead` | Anyone may read, even an app that acts for no account |
| `PublicWrite` | Anyone's writes count, except a member's whose `Write` is off |
| `AllowedApps` | Only these OAuth client IDs may read, each proven by a [client attestation](#apps-that-must-prove-who-they-are) |
| `PublishPolicy`, `PublishMembers` | The PDS publishes the policy, or the member list, as records in the authority's own repo in the space, where readers can see them |

Write access cannot stop anyone writing into their own repo. It decides whose repos the authority lists
and announces, and therefore whose records a syncer sees. `client.Space.RemoveWriterAsync` takes a repo
off that list under any policy, until its account writes again.

Removing a member, or their `Read`, stops the next credential, not one already issued, which lasts ten
minutes by default. Removing their `Write` also removes their repo from the list. Their records stay in
their own repo either way.

### Deciding in your own app

A `ManagedspacePolicy` names a service, and the authority's PDS asks it about every credential request
and every writer. That suits rules no list can hold, such as followers or paid subscribers. The app
serves one method, called with [service auth](xrpc-handlers.md#serving-xrpc-to-other-services) from the
authority:

```csharp
using ATProtoNet.Lexicon.Com.AtProto.Managedspace;
using ATProtoNet.Server.Authentication;
using ATProtoNet.Server.Xrpc;

[RequireServiceAuth]
public sealed class CheckAccessEndpoint(ISubscriptions subscriptions) : IXrpcQuery<CheckAccessParams, CheckSpaceAccessResponse>
{
    public static Nsid Nsid { get; } = Nsid.Parse("com.atproto.managedspace.checkAccess");

    public async Task<CheckSpaceAccessResponse> HandleAsync(CheckAccessParams query, HttpContext context, CancellationToken ct)
    {
        // Only the space's own authority may ask about it.
        if (context.User.Identity?.Name != query.Space.Authority.Value)
            return new CheckSpaceAccessResponse { Read = false, Write = false };

        var subscriber = query.Repo is { } account && await subscriptions.IsActiveAsync(account, ct);
        return new CheckSpaceAccessResponse { Read = subscriber, Write = false };
    }
}

public sealed class CheckAccessParams
{
    [JsonPropertyName("space")] public required SpaceUri Space { get; init; }
    [JsonPropertyName("repo")] public Did? Repo { get; init; }           // null: the app named no account
    [JsonPropertyName("clientId")] public string? ClientId { get; init; } // the attested app, if it attested
}

public interface ISubscriptions
{
    Task<bool> IsActiveAsync(Did account, CancellationToken ct);
}
```

The policy then names it by DID and service entry:
`new ManagedspacePolicy { ManagingApp = "did:web:app.example.com#subscriptions" }`. An app that does not
answer is neither a yes nor a no: the PDS fails the request, and the caller tries again later.

## OAuth scopes

Access is granted by space **type**:

```csharp
using ATProtoNet.Auth.OAuth;

var scope = AtProtoScopes.Combine(
    AtProtoScopes.AtProto,

    // The user's own bookmarks, and creating the space they live in.
    AtProtoScopes.Space(
        "com.example.bookmarks",
        collections: ["com.example.bookmark"],
        manage: SpaceManage.Create),

    // Forums under any authority.
    AtProtoScopes.Space(
        "com.atmoboards.forum",
        authority: "*",
        collections: ["com.atmoboards.thread", "com.atmoboards.reply"]));
```

| Parameter | Default | Meaning |
| --- | --- | --- |
| `spaceType` | *(required)* | The type's NSID, or `*` |
| `authority` | `self` | The authority's DID, `self` for the user's own spaces, or `*` |
| `skey` | `*` | A space key, or `*` |
| `collections` | what the type's declaration lists | What the write actions may touch |
| `actions` | `SpaceAction.All` | `Read`, `ReadSelf`, `Create`, `Update`, `Delete` |
| `manage` | none | `Create`, `Update`, `Delete`, on the *spaces* |

**List the collections until your space type's Lexicon is published.** Without them the PDS looks the
[declaration](#space-type-declarations) up, and refuses the scope when it cannot. Listing them also pins
the grant: otherwise it widens whenever the declaration gains a collection.

`SpaceAction.Read` reads the whole space: it is what lets an app ask for a
[space credential](#reading-a-whole-space). `SpaceAction.ReadSelf` reads only the user's own repo, which
is enough for an export or a backup. Reading is never limited to some collections.

Creating, updating and deleting spaces, member lists and `RemoveWriterAsync` need the matching `manage`
operation (`Update` for the last two). A session signed in with the account's main password may do
everything. **App passwords are refused** on every Spaces method.

`ListSpacesAsync` has to be covered by the grant, so filter it by type (and authority). Unfiltered, it
takes `space:*?authority=*`.

## Space type declarations

A space type's NSID resolves to a Lexicon whose `main` definition has `"type": "space"`. It names the
kind of space on consent screens and lists the collections to expect in one:

<!-- snippet: JsonElement lexiconJson; -->
```csharp
var declaration = SpaceTypeDeclaration.FromLexicon(lexiconJson)!;

Console.WriteLine(declaration.Title);            // "AtmoBoards Forum", or null: consent screens then show the NSID
Console.WriteLine(declaration.GetTitle("es"));   // "Foro AtmoBoards", falling back to Title
var collections = declaration.Collections;       // what a scope without collections may write
```

The list is a recommendation. Any collection may be written into any space.

`atproto-lexgen` generates the declaration from its Lexicon and back; see
[Space type declarations](lexicon-codegen.md#space-type-declarations). Publish the Lexicon like any
other, with [`atproto-lexgen publish`](lexicon-codegen.md).

## Reading a whole space

Reading another member's repo takes a **space credential**. The user's PDS gives the app a single-use
delegation token, the authority exchanges that for a credential, and each member's PDS accepts the
credential. `SpaceCredentialProvider` does all of it:

<!-- snippet: SpaceUri space; -->
```csharp
await using var provider = new SpaceCredentialProvider(client);

using var host = await provider.CreateReaderForRepoAsync(space, space.Authority);
await foreach (var update in host.Space.EnumerateWritersAsync(space))
{
    // The other kind is a SpaceRepoRemoved: an account that is no longer part of the space.
    if (update is not SpaceRepoWrite writer)
        continue;

    using var reader = await provider.CreateReaderForRepoAsync(space, writer.Repo);
    await foreach (var record in reader.Space.EnumerateRecordsAsync(space, writer.Repo))
        Console.WriteLine($"{writer.Repo}: {record.Path}");
}
```

The provider keeps one credential per space and renews it when you next ask, a minute before it expires
(`SpaceCredentialOptions.RenewalWindow`). It is safe to share, and concurrent callers share one exchange.
A `SpaceReader` does not renew: it carries the credential it was made with, so create one per pass rather
than keep it.

One credential is enough for an application. It need not be obtained for each user: any one account that
may read the space will do, and the application serves the rest from its own copy. **Deciding which of your
users may see that copy is then your job**; the protocol does not answer it. Where a space sets
`PublicRead`, pass `null` for the client and no account is involved.

A refusal is a `SpaceCredentialException`, whose `Error` is one of `SpaceErrors`:

| Error | Meaning |
| --- | --- |
| `SpaceNotFound` | No such space, or the account may not read it. The authority does not say which |
| `SpaceDeleted` | The space is gone. [Drop your copy](#deletion-and-what-stays) |
| `AppNotAuthorized` | The space admits only some apps, and this one did not prove to be one of them |
| `RegistrationNotConfirmed` | Your [notification endpoint](#receiving-notifications) did not answer the space's host |

### What is verified

Space data carries no signatures, so that a leaked copy proves nothing about what its author wrote. A
reader is instead sure of what it read itself: it asks the repo host for a MAC on each response, made with
a key the author's DID document publishes (`#atproto_kem`) and a secret used once. A `SpaceReader` checks
this for you and throws `SpaceRepoVerificationException` when it does not hold, after refreshing the
author's DID document once in case the key was rotated.

| Method | Verified |
| --- | --- |
| `GetRecordAsync` | The record's address and CID, and its value against the CID |
| `GetLatestCommitAsync`, `ListRepoOpsAsync` | The repo's commit: its revision, and a digest over every record |
| `GetRepoAsync` | The commit, and with `ReadAsync` every record against it |
| `ListRecordsAsync`, `GetBlobAsync`, `ListBlobsAsync` | Nothing. Compare a listing with `GetLatestCommitAsync`, and a blob with its CID |

The digest is an `LtHash`, which depends only on which records the repo holds. `SpaceRepoCommit` computes it:

<!-- snippet: SpaceReader reader; SpaceUri space; Did author; IReadOnlyList<SpaceRecordView> listed; -->
```csharp
var latest = await reader.Space.GetLatestCommitAsync(space, author);
var mine = SpaceRepoCommit.FromRecords(listed.Select(record => (record.Collection, record.Rkey, record.Cid)));

if (mine.Matches(latest.Commit))
    Console.WriteLine($"The listing is the whole repo, as of {latest.Commit.Rev}");
```

A signed-in client's own `client.Space` asks for no MAC. It reads only its own account's repo, from its own
PDS.

### Apps that must prove who they are

A space with `AllowedApps` admits an app only with a client attestation: a token signed by a key in the
app's published OAuth client metadata, which makes it something only a confidential client can do.

<!-- snippet: string clientId; ATProtoNet.Crypto.AtProtoKey clientKey; -->
```csharp
var provider = new SpaceCredentialProvider(client, new SpaceCredentialOptions
{
    ClientAttestationFactory = (audience, ct) => Task.FromResult(SpaceTokens.Create(
        SpaceTokenType.ClientAttestation,
        issuer: clientId, subject: clientId, signingKey: clientKey, audience: audience,
        keyId: "key-1")),   // the key's kid in your JWKS
});
```

It is sent with every exchange once it is set, since nothing advertises which spaces want it.

### What goes on the wire

The credential is bound to a fresh key the provider generated, so a host that is shown it cannot use it
elsewhere. Each request carries an [HTTP message signature](https://www.rfc-editor.org/rfc/rfc9421) by that
key over the credential and the DID the request is for: the repo's owner, or the authority for
`listWriters`.

```http
GET /xrpc/com.atproto.space.getLatestCommit?space=at%3Aspace%2F…&repo=did%3Aplc%3Aalice
Authorization: Atproto-Space-Credential <credential>
Atproto-Space-Audience: did:plc:alice
Signature-Input: sig=("authorization" "atproto-space-audience");tag="atproto-space-credential"
Signature: sig=:…:
Accept-Signature: mac=("atproto-space-commit";sf);keyid="did:key:zDn…";tag="atproto-space-commit"
```

`SpaceHttpSignature` makes and checks the signature, for code that talks to a host without a `SpaceReader`.

## Syncing

There is no relay for spaces. An application keeps a copy by pulling each writer's repo from its own host.
Implement `ISpaceRepoStore` over your database, and `SpaceSyncer` does the rest:

<!-- snippet: SpaceUri space; ISpaceRepoStore store; SpaceCredentialProvider provider; Did writer; Tid? savedRev; byte[]? savedState; System.Func<Tid?, byte[], Task> saveAsync; -->
```csharp
var syncer = new SpaceSyncer(space, store);
var cursor = new SpaceRepoCursor(writer, savedRev, savedState);

using var reader = await provider.CreateReaderForRepoAsync(space, writer);
var result = await syncer.SyncRepoAsync(reader.Space, cursor);

await saveAsync(cursor.Rev, cursor.GetState());   // the next pass starts here
```

A pass reads the repo's operation log from the cursor's revision, hands each operation to
`ISpaceRepoStore.ApplyAsync`, and compares the digest of the result with the host's commit. Equal digests
mean the copy is exactly current. Any difference, whether from a lost operation, a log the host has cut
short or a corrupted copy, is repaired by downloading the whole repo (`ReplaceAsync`). So a pass can always
be repeated, and nothing depends on having seen every operation.

| `SpaceSyncOutcome` | Meaning |
| --- | --- |
| `UpToDate` | The copy matches the repo's commit |
| `Recovered` | It was replaced by a full download, and matches |
| `NoRepo` | The account has no repo in the space. What you held was dropped |
| `Unavailable` | The account is deactivated, suspended or taken down. The copy was kept; do not show it meanwhile |

Save the cursor after the store: an operation applied twice does no harm as long as `ApplyAsync` writes by
path. `SpaceRepoOpEntry.Value` is absent for a deletion, and where a later operation in the log replaced the
value.

A host that serves an older revision than the copy has lost writes or replays old ones: the pass throws
`SpaceRepoVerificationException` and leaves the cursor's revision alone. To accept what it has, start over with
`new SpaceRepoCursor(writer)`.

A full download is held in memory until it is verified. `SpaceSyncer.MaxRepoSize` limits it, to 256 MiB by
default.

### Which repos to sync

The authority's **writer set** lists the repos that are part of the space: accounts that have written at
least one record and that the policy admits. It is not a member list, and says nothing about readers.
Ignore a repo that is not in it.

Every change to the set has a **space revision** (`SpaceRev`), increasing across all writers. Keep the last
one you have fully processed as a checkpoint, and ask for what came after it:

<!-- snippet: SpaceSyncer syncer; SpaceReader host; Tid? checkpoint; System.Func<SpaceWriterUpdate, Task> applyAsync; -->
```csharp
await foreach (var update in syncer.ListChangedReposAsync(host.Space, checkpoint))
{
    await applyAsync(update);       // a SpaceRepoWrite: sync the repo; a SpaceRepoRemoved: drop it
    checkpoint = update.SpaceRev;   // and save it, only now
}
```

A `null` checkpoint lists everything. An authority may forget a removal after 72 hours, so when you have
been away for longer, pass `null` and drop the repos that are not listed.

### Account changes

Spaces do not announce that an account was deactivated or deleted, changed its handle or rotated its keys.
Those events are on the public firehose (`AccountEvent`, `IdentityEvent`), for members and authorities
alike, and an application that shows space data has to follow them: hide an inactive account's records, and
drop a deleted one's. See [Firehose Streaming](firehose.md).

## Receiving notifications

Instead of polling, a syncer names an HTTPS endpoint when it asks for a credential, and the space's host
calls it on every change. The registration lasts as long as the credential, so **it is kept alive by renewing
the credential**, about every ten minutes.

`AddSpaceNotificationReceiver` serves the two methods the host calls. The host checks the endpoint once, by
having it confirm a token of your choosing; after that the token is all that authenticates a call. Use a
different one for each space and keep it stable. Deriving it from one secret does both.

What follows is a complete syncer for a web application that has [`AddAtProto().WithOAuth().WithClientFactory()`](server.md)
set up, short of the database. Every call is only a prompt to look: the worker
catches up from its checkpoint whatever the notification said, which covers lost ones too.

```csharp
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Authentication;
using ATProtoNet.Server.Services;
using ATProtoNet.Server.Spaces;

/// <summary>The application's copy of the spaces it follows, over its own database.</summary>
public interface ISpaceCopy : ISpaceRepoStore   // DropAsync also forgets the repo's cursor
{
    Task<IReadOnlyList<SpaceUri>> ListSpacesAsync(CancellationToken ct);
    Task<Tid?> GetCheckpointAsync(SpaceUri space, CancellationToken ct);
    Task SaveCheckpointAsync(SpaceUri space, Tid spaceRev, CancellationToken ct);
    Task<SpaceRepoCursor?> GetCursorAsync(SpaceUri space, Did repo, CancellationToken ct);
    Task SaveCursorAsync(SpaceUri space, SpaceRepoCursor cursor, CancellationToken ct);
    Task DropSpaceAsync(SpaceUri space, CancellationToken ct);
}

/// <summary>The endpoint this application registers, and the spaces waiting for a look.</summary>
public sealed class SpaceInbox(IConfiguration configuration)
{
    private readonly byte[] _secret = Convert.FromBase64String(configuration["Spaces:NotifySecret"]!);

    public Channel<(SpaceUri Space, SpaceUpdate? Update)> Queue { get; } = Channel.CreateUnbounded<(SpaceUri, SpaceUpdate?)>();

    // The public base URL of this application, such as https://app.example.com.
    public SpaceNotifyEndpoint EndpointFor(SpaceUri space) => new(configuration["Spaces:PublicUrl"]!, TokenFor(space));

    public string TokenFor(SpaceUri space) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(space.Value)));
}

public sealed class SpaceNotificationHandler(SpaceInbox inbox, ISpaceCopy copy) : ISpaceNotificationHandler
{
    // Null refuses the call. That is also how to unregister: the host then drops the registration.
    public async ValueTask<string?> GetTokenAsync(SpaceUri space, CancellationToken ct) =>
        (await copy.ListSpacesAsync(ct)).Contains(space) ? inbox.TokenFor(space) : null;

    // The host waits ten seconds at most, so only take note here.
    public Task HandleAsync(SpaceUri space, SpaceUpdate update, CancellationToken ct) =>
        inbox.Queue.Writer.WriteAsync((space, update), ct).AsTask();
}

public sealed class SpaceSyncWorker(
    SpaceInbox inbox, ISpaceCopy copy, SpaceAccount account, IDidResolver didResolver, ILogger<SpaceSyncWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        AtProtoClient? client;
        while ((client = await account.CreateClientAsync(stoppingToken)) is null)
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);

        await using var session = client;
        await using var provider = new SpaceCredentialProvider(
            client,
            new SpaceCredentialOptions
            {
                NotifyEndpointFactory = (space, _) => Task.FromResult<SpaceNotifyEndpoint?>(inbox.EndpointFor(space)),
                RenewalWindow = TimeSpan.FromMinutes(2),   // longer than the timer's period
            },
            didResolver: didResolver);

        await Task.WhenAll(LookAtEverySpaceAsync(stoppingToken), WorkAsync(provider, stoppingToken));
    }

    // Once a minute, which renews the credentials that are about to expire, and the registrations with them.
    private async Task LookAtEverySpaceAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                foreach (var space in await copy.ListSpacesAsync(ct))
                    await inbox.Queue.Writer.WriteAsync((space, null), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Listing the spaces failed; it is tried again.");
            }
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task WorkAsync(SpaceCredentialProvider provider, CancellationToken ct)
    {
        await foreach (var (space, update) in inbox.Queue.Reader.ReadAllAsync(ct))
        {
            try
            {
                await SyncAsync(provider, space, update, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Syncing {Space} failed; it is tried again.", space);
            }
        }
    }

    private async Task SyncAsync(SpaceCredentialProvider provider, SpaceUri space, SpaceUpdate? update, CancellationToken ct)
    {
        SpaceCredential credential;
        try
        {
            // A deletion notice is unauthenticated like the rest. A new credential is what confirms it.
            credential = await provider.GetCredentialAsync(space, forceRenew: update is SpaceDeletedUpdate, ct);
        }
        catch (SpaceCredentialException ex) when (ex.Error == SpaceErrors.SpaceDeleted)
        {
            await copy.DropSpaceAsync(space, ct);
            return;
        }

        // On a timer tick there is work only if the credential was issued at a revision past the checkpoint.
        var checkpoint = await copy.GetCheckpointAsync(space, ct);
        var behind = credential.SpaceRev is { } rev && (checkpoint is null || rev.CompareTo(checkpoint) > 0);
        if (update is null && !behind)
            return;

        var syncer = new SpaceSyncer(space, copy);
        using var host = await provider.CreateReaderForRepoAsync(space, space.Authority, ct);
        await foreach (var changed in syncer.ListChangedReposAsync(host.Space, checkpoint, cancellationToken: ct))
        {
            if (changed is SpaceRepoWrite)
            {
                var cursor = await copy.GetCursorAsync(space, changed.Repo, ct) ?? new SpaceRepoCursor(changed.Repo);
                using var reader = await provider.CreateReaderForRepoAsync(space, changed.Repo, ct);
                await syncer.SyncRepoAsync(reader.Space, cursor, cancellationToken: ct);
                await copy.SaveCursorAsync(space, cursor, ct);
            }
            else
                await copy.DropAsync(space, changed.Repo, ct);

            await copy.SaveCheckpointAsync(space, changed.SpaceRev, ct);
        }
    }
}

/// <summary>The account the worker reads as, whose OAuth session the login stored.</summary>
public sealed class SpaceAccount(IConfiguration configuration, IAtProtoClientFactory clients)
{
    // Null until that account has signed in.
    public Task<AtProtoClient?> CreateClientAsync(CancellationToken ct)
    {
        var identity = new ClaimsIdentity(
            [new(AtProtoClaimTypes.Did, configuration["Spaces:Account"]!), new(AtProtoClaimTypes.AuthMethod, "oauth")], "background");
        return clients.CreateClientForUserAsync(new ClaimsPrincipal(identity), ct);
    }
}
```

<!-- snippet: System.Func<IServiceProvider, ISpaceCopy> createSpaceCopy; -->
```csharp
using ATProtoNet.Server;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Server.Xrpc;

builder.Services.AddAtProtoIdentity();
builder.Services.AddSingleton<SpaceInbox>();
builder.Services.AddSingleton<SpaceAccount>();
builder.Services.AddSingleton(createSpaceCopy);   // your ISpaceCopy
builder.Services.AddSpaceNotificationReceiver<SpaceNotificationHandler>();
builder.Services.AddHostedService<SpaceSyncWorker>();

var app = builder.Build();
app.MapXrpcEndpoints();   // serves com.atproto.space.confirmRegistration and notifySpaceUpdate
```

What to change for your application:

- **More than one instance** must not run the worker for the same space at once. Either instance may receive
  the calls, so share the queue or let the minute's check pick the work up.
- **A repo host that is down** stops this worker at that repo until it answers. With many writers, note the
  repo for a retry of its own and go on, rather than hold the checkpoint for it. Do the same for one that is
  `Unavailable`: it may come back without a new write.
- **Losing the session** of the account you read as means no more credentials. Where several users are
  members of a space, fall back to another's.

With many writers it also saves a request per notification to use what the notification says.
`SpaceSyncer.NeedsCatchUp(checkpoint, update)` is `true` when others were missed. When it is `false`, and
the update's `SpaceRev` is past the checkpoint, syncing that one repo is enough.

The kinds of `SpaceUpdate` are:

| Update | Meaning |
| --- | --- |
| `SpaceRepoWrite` | A repo advanced |
| `SpaceRepoRemoved` | A repo left the writer set. Drop it |
| `SpaceDeletedUpdate` | The space was deleted. Confirm it by asking for a credential |
| `SpaceRegistrationExpired` | Your registration lapsed; sent once, in place of an update. Ask for a credential and catch up |
| `UnknownSpaceUpdate` | A kind this version of the SDK does not know. Ignore it |

A PDS calls only public HTTPS addresses. One in development mode also calls `http://localhost`.

## Deletion, and what stays

<!-- snippet: SpaceUri space; -->
```csharp
await client.Space.DeleteSpaceAsync(space);                  // as the authority
await client.Space.ClearRecordsAsync(space, client.Did!);    // as any member, for their own records
```

Deleting a space deletes the authority's own records in it, stops credentials for good and tells the
registered syncers. **The other members' records stay** in their own repos. They are the members' data; they
become unreadable to everyone but their author. Nobody tells the members' PDSes, so an application should
tell its users, and offer to clear what they left.

Creating a space with the same type and key again makes whatever members still hold readable under the new
space's policy, so prefer a new key.

A syncer must delete its copy, and everything derived from it, once the authority answers `SpaceDeleted`.
Any other refusal says nothing about the space: keep the copy.

## Moving an account

An account moving to another PDS has one repo per space to take along, and for the spaces it is the authority
of, their configuration. On top of the usual migration, reserve a KEM key on the new host
(`Server.ReserveKemKeyAsync`) and publish it as `atproto_kem` in the DID document, then copy each space:

<!-- snippet: AtProtoClient oldHost, newHost; SpaceUri space; Did account; -->
```csharp
if (space.Authority == account)
    await using (var meta = await oldHost.Space.ExportSpaceMetaAsync(space))
        await newHost.Space.ImportSpaceMetaAsync(meta.Content);

await using (var repo = await oldHost.Space.GetRepoAsync(space, account))
    await newHost.Space.ImportRepoAsync(repo.Content);
// Then the blobs, through Space.ListBlobsAsync and Space.GetBlobAsync.
```

## Limits

| What | Limit |
| --- | --- |
| A space credential | 10 minutes by default, 60 at most |
| A delegation token | 60 seconds, one use |
| Members per `PutMembersAsync` or `RemoveMembersAsync` call | 100 |
| A space key | 512 characters |
| A notification token | 512 characters |
| A space type's `title` | 64 characters |
| A record in a repo archive | 1 MiB |
| Removals remembered in the writer set | 72 hours at least |

## Serving a space

`ATProtoNet.Server` has the other side of the protocol: a **space authority** that runs without a PDS, and a
**repo host**. Most applications need neither. A PDS is both already, and a `ManagedspacePolicy` covers
access rules of your own.

<!-- snippet: ATProtoNet.Crypto.AtProtoKey signingKey; -->
```csharp
using ATProtoNet.Server.Spaces;
using ATProtoNet.Server.Xrpc;

builder.Services
    .AddAtProtoSpaces(options => options.ServiceDid = Did.Parse("did:web:forum.example.com"))
    .AddSpaceAuthority<InMemorySpaceAuthorityStore>(signingKey)   // authorizeSpaceSync, listWriters, notifyRepoUpdate
    .AddSpaceManagement<InMemorySpaceManagementStore>()           // createSpace, putMembers, …
    .AddSpaceRepoHost<MyRepoHost>();                              // getRecord, getRepo, listRepoOps, …

var app = builder.Build();
app.MapXrpcEndpoints();
```

Register only what the service is. `AddAtProtoSpaces()` alone registers the verifiers
(`SpaceRequestAuthenticator` and the three it uses), for a service that only checks credentials.

The endpoints called with a credential, a delegation token or service auth check it themselves, and a
`RequireAuthorization()` on the group does not stand in front of them. The management endpoints are called by
the authority over its own session: they take the caller's DID from your application's authentication
(`ISpaceCallerResolver`) and are gated like any other endpoint of yours.

### The authority

The service is the authority of the spaces under **one DID**, `SpaceServerOptions.ServiceDid`. That DID's
document names the service as its `#atproto_pds` and holds the public half of `signingKey` as `#atproto`.
Without a `ServiceDid` the host does not start.

`AddSpaceManagement` brings the three baseline policies. To decide in your own code instead, leave it out and
register an `ISpaceAccessPolicy`:

```csharp
using ATProtoNet.Server.Spaces;

public sealed class ForumPolicy : ISpaceAccessPolicy
{
    public async Task<SpaceAccessDecision> EvaluateAsync(SpaceAccessRequest request, CancellationToken ct)
    {
        // Null when a credential request named no account.
        if (request.Account is null)
            return SpaceAccessDecision.Refuse(SpaceAccessOutcome.SpaceNotFound);

        return request.Access switch
        {
            SpaceAccessKind.Read when await IsSubscriberAsync(request.Account, ct) => SpaceAccessDecision.Granted,
            SpaceAccessKind.Write when await IsContributorAsync(request.Account, ct) => SpaceAccessDecision.Granted,
            // Not AccountNotAuthorized, which would tell a stranger that the space exists.
            SpaceAccessKind.Read => SpaceAccessDecision.Refuse(SpaceAccessOutcome.SpaceNotFound),
            _ => SpaceAccessDecision.Refuse(SpaceAccessOutcome.AccountNotAuthorized),
        };
    }

    // The forum's own membership rules.
    private static Task<bool> IsSubscriberAsync(Did account, CancellationToken ct) => Task.FromResult(true);
    private static Task<bool> IsContributorAsync(Did account, CancellationToken ct) => Task.FromResult(false);
}
```

- A **read** is asked once per credential; every repo host trusts the answer after that. To admit only some
  apps, check `request.AttestedClientId` and refuse with `AppNotAuthorized`.
- A **write** is asked when a repo host reports one. It comes from that host, not from an app, so it never
  carries an attestation.
- A refusal also ends a syncer's registration. If you cannot decide, because a service you depend on is
  down, throw an `XrpcException` with a 5xx status instead.

With a policy of your own, tell the authority store which spaces exist: `DeclareSpace` and `MarkDeleted` on
`InMemorySpaceAuthorityStore`, `DeclareSpaceAsync` and `MarkDeletedAsync` on the EF Core one. With
`AddSpaceManagement` it reads that from the management store, in whichever order the two were registered.

`SpaceSyncerNotifier` calls the registered syncers. An update is sent once, since a syncer that misses it sees
the gap. The notices that a registration expired and that the space was deleted are retried for 72 hours.

### The repo host

`ISpaceRepoHost` reads your store; the endpoints do the authentication, the MACs and the errors. It returns
`null` for a repo, record or blob it does not hold. A commit and an archive are built like this:

<!-- snippet: SpaceUri space; Did repo; Tid rev; IReadOnlyList<SpaceRepoRecord> records; -->
```csharp
using ATProtoNet.Server.Spaces;

var commit = SpaceRepoCommit
    .FromRecords(records.Select(record => (record.Collection, record.Rkey, record.Cid)))
    .ToCommit(space, repo, rev);
var content = new SpaceRepoContent(commit, new MemoryStream(SpaceRepoStar.Serialize(commit, records)));
```

Keep the `LtHash` state (`SpaceRepoCommit.SetHash`) with the repo and update it per write with `ApplyOp`,
rather than fold every record each time.

- **Each account needs a KEM key**: a P-256 key of its own, not its signing key, which the host returns from
  `GetKemKeyAsync` and the account's DID document publishes as `#atproto_kem`.
- **Serve a blob only when a record in that space references it.** That check is the access check.
- **Report every write** to the space's authority. That is what puts the repo in the writer set:

<!-- snippet: ATProtoNet.Server.Spaces.SpaceRepoUpdateNotifier notifier; SpaceUri space; Did repo; SpaceCommit commit; -->
```csharp
notifier.NotifyInBackground(space, repo, commit.Rev, commit.Data);
```

An authority accepts the report only from the writer, so register an `ISpaceAccountSigner` that signs as each
account you host, with its `#atproto` key:

```csharp
using System.Collections.Concurrent;
using ATProtoNet.Auth;
using ATProtoNet.Crypto;
using ATProtoNet.Server.Spaces;

public sealed class HostedAccountSigner(IAccountKeys keys) : ISpaceAccountSigner
{
    private readonly ConcurrentDictionary<Did, ServiceAuthGenerator> _signers = new();

    public async ValueTask<ServiceAuthGenerator?> GetSignerAsync(Did account, CancellationToken ct)
    {
        if (_signers.TryGetValue(account, out var signer))
            return signer;

        return await keys.GetSigningKeyAsync(account, ct) is { } key
            ? _signers.GetOrAdd(account, did => new ServiceAuthGenerator(did, key))
            : null;
    }
}

public interface IAccountKeys
{
    Task<AtProtoKey?> GetSigningKeyAsync(Did account, CancellationToken ct);
}
```

A report that fails is retried with growing delays for a day. The queue is in memory: after a restart, call
`NotifyInBackground` again for the repos whose last write you have no confirmation for. The authority ignores
a revision it already has.

### Revoking credentials

Ten minutes is the usual limit on a reader whose access has ended. An authority that cannot wait revokes
credentials by their `jti`, which the caller has to have recorded, because the authority keeps no list of what
it issued:

<!-- snippet: ATProtoNet.Server.Spaces.SpaceCredentialRevoker revoker; SpaceUri space; string credentialId; -->
```csharp
var hostsTold = await revoker.RevokeAsync(space, [credentialId]);
```

It is refused here at once, and the host of every writer is told, in one attempt each. A host that misses the
call accepts the credential until it expires. A repo host built with `AddSpaceRepoHost` honours revocations
and remembers them for as long as the credential could be valid (`CredentialRevoked`).
A syncer registered with a revoked credential is not notified any more.

### The stores

Each piece of state has an in-process default, for development and tests:

| State | Interface | Durable store |
| --- | --- | --- |
| Single-use tokens already spent | `IJtiReplayStore` | `EfCoreJtiReplayStore<T>`, or [over Redis](#a-replay-store-on-redis) |
| Revoked credentials | `ISpaceCredentialRevocationStore` | `EfCoreSpaceCredentialRevocationStore<T>` |
| Writer sets and registrations | `ISpaceAuthorityStore` | `EfCoreSpaceAuthorityStore<T>` |
| Spaces and member lists | `ISpaceManagementStore` | `EfCoreSpaceManagementStore<T>` |

Replace them all in production. The first two must be shared between instances: otherwise a token can be spent
once per instance, and a revoked credential is accepted by the others. The host logs a warning at startup while
either is the default it fell back to; registering the in-process one yourself silences it. A member list
cannot be rebuilt from the network once it is lost.

The durable ones are in the `ATProtoNet.Server.EntityFrameworkCore` package:

<!-- snippet: ATProtoNet.Crypto.AtProtoKey signingKey; -->
```csharp
using ATProtoNet.Server.EntityFrameworkCore;
using ATProtoNet.Server.Spaces;
using Microsoft.EntityFrameworkCore;

builder.Services.AddDbContextFactory<SpaceDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("spaces")));

builder.Services
    .AddAtProtoSpaces(options => options.ServiceDid = Did.Parse("did:web:forum.example.com"))
    .AddAtProtoEfCoreJtiReplayStore<SpaceDbContext>()
    .AddAtProtoEfCoreSpaceCredentialRevocationStore<SpaceDbContext>()
    .AddAtProtoEfCoreSpaceAuthority<SpaceDbContext>(signingKey)
    .AddAtProtoEfCoreSpaceManagement<SpaceDbContext>();
```

To keep the tables in a context of your own, call `SpaceDbContext.ConfigureSpaceModel(modelBuilder)` from its
`OnModelCreating`, or only the parts you register:

| Method | Tables |
| --- | --- |
| `ConfigureSpaceAuthorityModel` | `AtProtoSpaces`, `AtProtoSpaceWriters`, `AtProtoSpaceNotifyRegistrations` |
| `ConfigureSpaceManagementModel` | `AtProtoSpaceConfigurations`, `AtProtoSpaceMembers` |
| `ConfigureSpaceCredentialRevocationModel` | `AtProtoSpaceCredentialRevocations` |
| `JtiReplayDbContext.ConfigureJtiReplayModel` | `AtProtoJtiReplay` |

`AtProtoSpaceWriters.SpaceRev` is ordered and compared by the database, so the column needs an ordinal (binary)
collation. SQLite's default is one; on a server whose default is not, set it in your `OnModelCreating`. The
stores need a relational provider. For tests, use SQLite in memory.

#### Coming from the alpha

The tables changed with the beta: the subscriber and `simplespace` tables are gone, and the writer table has
other columns. Their rows are no use either, because every one is keyed by a space's old `at://` address.
**Drop the old tables and create the new ones**; do not migrate rows. The spaces themselves have to be created
again, and syncers start from a `null` checkpoint.

If EF Core's generated migration renames or alters a table that `ConfigureSpaceAuthorityModel` still uses,
delete its rows first:

```csharp
using Microsoft.EntityFrameworkCore.Migrations;

public partial class SpacesBeta : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DELETE FROM "AtProtoSpaceWriters" """);
        migrationBuilder.Sql("""DELETE FROM "AtProtoSpaces" """);
        migrationBuilder.Sql("""DELETE FROM "AtProtoSpaceCredentialRevocations" """);

        // … the changes `dotnet ef migrations add SpacesBeta` generated.
    }
}
```

#### A replay store on Redis

`SET key value NX EX ttl` is the whole check, atomic across instances, and the key expires with the token. The
SDK does not ship one, to keep `StackExchange.Redis` out of `ATProtoNet.Server`:

```csharp
using ATProtoNet.Server.Authentication;
using StackExchange.Redis;

public sealed class RedisJtiReplayStore(IConnectionMultiplexer redis) : IJtiReplayStore
{
    public async ValueTask<bool> TryConsumeAsync(
        string issuer, string tokenId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        // Redis refuses a TTL of zero or less, and an identifier never written could be spent twice.
        var ttl = expiresAt - DateTimeOffset.UtcNow;
        if (ttl < TimeSpan.FromSeconds(1))
            ttl = TimeSpan.FromSeconds(1);

        // Keyed on (iss, jti, exp) like the interface: two issuers picking one nonce is no collision.
        var key = $"atproto:jti:{issuer}|{tokenId}|{expiresAt.ToUnixTimeSeconds()}";
        return await redis.GetDatabase().StringSetAsync(key, RedisValue.EmptyString, ttl, when: When.NotExists);
    }
}
```

Register it with `Replace`, so it wins over the default whichever runs first. Service auth uses the same store.

```csharp
using Microsoft.Extensions.DependencyInjection.Extensions;

builder.Services.AddSingleton<IConnectionMultiplexer>(
    _ => ConnectionMultiplexer.Connect(builder.Configuration.GetConnectionString("redis")!));
builder.Services.Replace(ServiceDescriptor.Singleton<IJtiReplayStore, RedisJtiReplayStore>());
```

### Keys, DIDs and outbound calls

The verifiers resolve DID documents through a cache of their own, which keeps a document for five minutes
(`SpaceServerOptions.DidCache`). That is how long a key keeps verifying after its owner rotated it away. A
token that fails against a cached key is tried once more against a fresh document.

Every address the space server calls was chosen by someone else: a syncer's endpoint, a managing app, a client
ID. It connects only to public addresses over HTTPS and follows no redirects. `AddAtProtoIdentity(options => …)`
changes that for a local network (`AllowPrivateNetworks`), and the PLC directory with it; see
[Identity Resolution](did-resolution.md).

### What is not there

- **A PDS.** Writing records, `getDelegationToken`, `listSpaces`, OAuth scopes and the import and export of
  repos and spaces belong to the server that holds the accounts. This layer reads from your store.
- **Publishing.** `PublishPolicy` and `PublishMembers` mean writing records into the authority's repo, so
  `createSpace` and `updateSpace` refuse them with `UnsupportedPolicy`.
- **Several authorities in one service.** The authority endpoints answer for `ServiceDid` alone.
- **A durable queue.** Pending notifications do not survive a restart.

## See also

- [`samples/SpacesSample`](../samples/SpacesSample/Program.cs): personal data, sync and the credential
  exchange, against a PDS
- [Testing Against a Real Space Host](testing-spaces.md)
- [OAuth Authentication](oauth.md)
- [XRPC Endpoint Handlers](xrpc-handlers.md)
- [Firehose Streaming](firehose.md)
