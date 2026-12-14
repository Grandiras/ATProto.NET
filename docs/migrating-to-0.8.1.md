# Migrating to 0.8.1

0.8.1 moves Spaces from the alpha 0.8.0 targeted to the public beta, which Bluesky intends for
production: [proposal 0016](https://github.com/bluesky-social/proposals/tree/main/0016-permissioned-data)
as of December 2026, served by `@atproto/pds` 0.6.0 and later. The beta changed every part of the wire
format, so 0.8.0 works with no released PDS and 0.8.1 with no alpha host. Although this is a patch
release, the Spaces API breaks with it. Everything outside Spaces stays compatible.

An application that does not use Spaces has nothing to do. [Spaces](spaces.md) describes the new API
as a whole.

## Addresses

| Before | After |
| --- | --- |
| `at://{authority}/space/{type}/{skey}` | `at:space/{authority}/{type}/{skey}` |
| `at://{authority}/space/{type}/{skey}/{author}/{collection}/{rkey}` | `at:space/{authority}/{type}/{skey}/{author}/{collection}/{rkey}` |
| `SpaceUri.Marker` | `SpaceUri.Prefix` (`at:space/`) |

`SpaceUri` and `SpaceRecordUri` parse only the new form. Nothing written by an alpha host carries over,
so drop stored addresses, cursors and copies of alpha spaces instead of rewriting them.

## Creating and managing spaces

`com.atproto.simplespace` is gone, and with it `client.SimpleSpace`. Spaces are managed through
`client.Space`, member lists through `client.Memberspace`, and one policy object replaces the read
policy, write policy and app access.

| Before | After |
| --- | --- |
| `SimpleSpace.CreateSpaceAsync(type, skey, readPolicy, writePolicy, appAccess)` | `Space.CreateSpaceAsync(type, policy, skey)`, which returns the `SpaceUri` |
| `SimpleSpace.UpdateSpaceAsync(space, readPolicy, …)`, omitted ones unchanged | `Space.UpdateSpaceAsync(space, policy)`, which replaces the policy as a whole |
| `SimpleSpace.GetSpaceAsync`, `DeleteSpaceAsync` | `Space.GetSpaceAsync`, `DeleteSpaceAsync` |
| `SimpleSpace.PutMemberAsync(space, did, read, write)` | `Memberspace.PutMembersAsync(space, members)`, up to 100 `SpaceMember`s |
| `SimpleSpace.RemoveMemberAsync(space, did)` | `Memberspace.RemoveMembersAsync(space, dids)` |
| `SimpleSpace.ListMembersAsync`, `EnumerateMembersAsync` | `Memberspace.ListMembersAsync`, `EnumerateMembersAsync` |
| `SimpleSpace.CheckUserAccessAsync(space, user, access, clientId)` | `Managedspace.CheckAccessAsync(space, repo, clientId)`, which answers `Read` and `Write` together |
| `SimpleSpaceErrors.*` | `SpaceErrors.*`; `NotSpaceOwner` is `NotAuthorized` |

| Policies before | After |
| --- | --- |
| `MemberListPolicy` for reading and writing | `new MemberspacePolicy()` |
| `PublicPolicy` for reading, for writing | `MemberspacePolicy.PublicRead`, `PublicWrite` |
| `AllowListAppAccess { Allowed = … }` | `MemberspacePolicy.AllowedApps` |
| `ManagingAppPolicy { ManagingApp = … }` | `new ManagedspacePolicy { ManagingApp = … }`; the service fragment is required |
| a member list with nobody on it | `new PersonalspacePolicy()` |

These calls need an OAuth session with a `manage` grant, or one signed in with the account's main
password. A PDS refuses app passwords.

## Reading a space

| Before | After |
| --- | --- |
| `Space.GetSpaceCredentialAsync` | `Space.AuthorizeSpaceSyncAsync`; `SpaceCredentialProvider` runs the exchange as before |
| `Space.ListReposAsync`, `EnumerateReposAsync`, `SpaceRepoView` | `Space.ListWritersAsync`, `EnumerateWritersAsync`, `SpaceWriterUpdate` |
| `SpaceRepoView.Did`, `Hash` | `SpaceRepoWrite.Repo`, `Data` |
| `SignedSpaceCommit`, its `Hash` | `SpaceCommit`, its `Data` |
| `SpaceCommitVerifier`, `SpaceCommitContext`, `SpaceRepoCommit.Sign` | gone: a `SpaceReader` verifies what it reads, and `SpaceRepoCommit.ToCommit` builds a commit |
| `Space.GetRepoAsync` and `SpaceRepoCar.Verify` | `Space.GetRepoAsync`, and `ReadAsync` on what it returns |
| `SpaceRepoCar.Serialize` | `SpaceRepoStar.Serialize` |
| `VerifiedSpaceRepo.Index` | `VerifiedSpaceRepo.Records` |
| `ListSpacesAsync(did: …)`, `SpaceView.Uri` | `ListSpacesAsync(spaceDid: …)`, `SpaceView.Space` |
| `SpaceReader.SimpleSpace` | gone |

Things that compile but changed:

- **The writer set lists removals.** A `SpaceRepoRemoved` entry is a repo that has left the space. Test
  for `SpaceRepoWrite` before reading one, and drop your copy of a removed one.
- **A `SpaceReader` verifies.** `GetRecordAsync`, `GetLatestCommitAsync`, `GetRepoAsync` and
  `ListRepoOpsAsync` ask the host for a MAC and check it against the author's `#atproto_kem` key, and
  throw `SpaceRepoVerificationException` when it fails. They resolve the author's DID document for it
  with the provider's `IDidResolver`, even where `SpaceCredentialOptions.HostResolver` names the host.
- **An account without access is answered `SpaceNotFound`**, not `UserNotAuthorized`, which is now
  called `AccountNotAuthorized`.
- **A configured client attestation is always sent**, not only after a refusal.

The `reverse` parameter of `ListRecordsAsync`, the `since` of `ListBlobsAsync` and the `excludeValues` of
`GetRepoAsync` no longer exist in the protocol.

## Syncing

- `new SpaceSyncer(space, store, didResolver)` is `new SpaceSyncer(space, store)`. Pass it a
  `SpaceReader`'s client, which does the verifying.
- `SpaceSyncOutcome.Partial` is gone: `SyncRepoAsync` reads every page of the operation log.
- `SpaceSyncOutcome.Unavailable` is new, for an account that is taken down, suspended or deactivated.
  The copy is kept; do not show it meanwhile. `NoRepo` now always means that what was held was dropped.
- `SpaceSyncer.NeedsCatchUp` takes a `SpaceUpdate`, and `ListChangedReposAsync` yields
  `SpaceWriterUpdate`s.

## Notifications to a syncer

`RegisterNotifyAsync` and `UnregisterNotifyAsync` are gone. Set
`SpaceCredentialOptions.NotifyEndpointFactory` and the registration is part of every credential request.
It lasts only as long as the latest credential, ten minutes by default, so keep renewing it. The calls
arrive without service auth, carrying the token the syncer chose. `AddSpaceNotificationReceiver` in
`ATProtoNet.Server` serves them.

## Space type declarations

`SpaceTypeDeclaration.Name`, `LocalizedNames` and `GetName` are `Title` (optional now),
`LocalizedTitles` and `GetTitle`, as the Lexicon's `name` is `title`. Regenerate code made by
`atproto-lexgen`.

## Serving spaces

| Before | After |
| --- | --- |
| `AddSpaceAuthority<T>(signingKey, serviceAuthKey)` | `AddSpaceAuthority<T>(signingKey)`, the authority's `#atproto` key |
| `SpaceServerOptions.CredentialKeyId`, `SpaceAuthority.SigningKeyId`, `HostServiceId` | gone: an authority signs with `#atproto` and is hosted at `#atproto_pds` |
| `SpaceServerOptions.NotifyRegistrationLifetime` | gone: a registration lasts as long as its credential |
| `AddSimpleSpace<T>()`, `ISimpleSpaceStore`, `InMemorySimpleSpaceStore` | `AddSpaceManagement<T>()`, `ISpaceManagementStore`, `InMemorySpaceManagementStore` |
| `SimpleSpaceRecord` | `SpaceConfiguration` |
| `SimpleSpaceAccessPolicy`, `ISimpleSpaceManagingAppClient` | `BaselineSpaceAccessPolicy`, `ISpaceManagingAppClient` |
| `SpaceAccessRequest.UserDid` | `Account`, which is null for a request without a delegation token |
| `SpaceWriteNotifier` on a repo host, `EnsureAuthoritySubscribedAsync` | `SpaceRepoUpdateNotifier`, with nothing to subscribe |
| `SpaceWriteNotifier` on an authority | `SpaceSyncerNotifier` |
| `SpaceRequestAuthenticator.AuthenticateCredentialRequestAsync` | `AuthenticateSyncRequestAsync` |

An `ISpaceAuthorityStore` of your own gains `GetSpaceRevAsync`, `RemoveWriterAsync`, `ClearSpaceAsync` and
the registration methods, and an `ISpaceRepoHost` gains `GetKemKeyAsync`: the private key whose public
half each account's DID document must publish as `#atproto_kem`. `GetRepoAsync` returns a STAR archive
together with its commit.

### EF Core schema

The tables `AtProtoSpaceSubscribers`, `AtProtoSimpleSpaces` and `AtProtoSimpleSpaceMembers` are
replaced by `AtProtoSpaceNotifyRegistrations`, `AtProtoSpaceConfigurations` and `AtProtoSpaceMembers`.
`AtProtoSpaceWriters.Hash` is now `Data`, and the table gains `Removed`. Add a migration, and have it
empty `AtProtoSpaces`, `AtProtoSpaceWriters` and `AtProtoSpaceCredentialRevocations`: their rows are
keyed by alpha addresses that no longer parse.
