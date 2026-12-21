# Atmosphere Groups

An [Atmosphere group](https://atgrp.org) is an account of its own (a DID with a handle) that a
**group host** runs for the people in it: a hiking club, a family, a local party branch. The group owns
[spaces](spaces.md), and who may read and write each one follows from the **roles** its members hold,
not from a member list per space. One group can own spaces in several apps, so joining it is joining
all of them that are open to its members.

> **Beta.** This page follows the `org.atgrp.*` Lexicons of the reference group host,
> [`group-host`](https://knotless.dev/chadtmiller.com/group-host) 0.15.0
> (`ghcr.io/bluesky-social/group-host:0.15.0`), which the integration tests run against. The Lexicons
> under `org.atgrp.internal.*` are the host's own, and may change between its releases.

The types are in `ATProtoNet.Lexicon.Org.Atgrp`, and the calls on `client.Groups`:

```csharp
using ATProtoNet.Auth.OAuth;
using ATProtoNet.Lexicon.Org.Atgrp;
using ATProtoNet.Spaces;
```

## What a group is

| Part | What it is |
| --- | --- |
| **The group** | A DID whose PDS is the group host. Its records are written by the group itself, through an app's session as the group |
| **Meta space** | `at:space/{group}/org.atgrp.meta/self`: its profile, rules and settings |
| **Members space** | `at:space/{group}/org.atgrp.members/self`: its roles (`org.atgrp.role`) and memberships (`org.atgrp.membership`, keyed by the member's DID) |
| **Its other spaces** | Spaces apps make, under the policy `org.atgrp.policy` ([`GroupSpacePolicy`](#spaces-under-roles)) |
| **Members** | People on their own PDSes. Each writes a confirmation (`org.atgrp.confirmation`) in the members space, in their own repo |

`AtmosphereGroupSpaces.Meta(group)` and `AtmosphereGroupSpaces.Members(group)` give the two fixed spaces.
Every group has the roles `admin` and `member` (`GroupRoles`); every member holds `member`.

## Reaching a group's host

A group's DID document names its host as its PDS. `AtmosphereGroupHost` is that host's URL and service
DID, which every call takes:

<!-- snippet: Did group; ATProtoNet.Identity.IDidResolver didResolver; -->
```csharp
var host = await AtmosphereGroupHost.ResolveAsync(group, didResolver);
// or, knowing the host: await AtmosphereGroupHost.DescribeAsync(new Uri("https://groups.example.com"));

var about = await client.Groups.GetGroupAsync(host, group);
Console.WriteLine($"{about.Group.DisplayName}: {about.Group.MemberCount} members");
```

With no `HttpClient` of yours, `ResolveAsync` asks the host as identity fetches are made: over https, at a
public address, without following a redirect, since the URL comes from a DID document anyone can write.
Pass a client of your own for a host on a private network or on plain http, such as a test's.
`DescribeAsync` takes the URL as you give it.

A person's session lives on their own PDS, so `client.Groups` sends their calls there with
`atproto-proxy: {host DID}#atgrp`, and the PDS forwards them with service auth for that person. A session
the host itself holds (the group's own, from [`ProvisionGroupAsync`](#starting-a-group-from-an-app)) talks
to it directly, without a proxy, whatever the client's [default proxy](custom-xrpc.md) is. The reference
host takes only service auth for `GetGroupAsync` and the member list, so read those through a person's
session; the group's own session can list and deny join requests.

## Joining and leaving

A person asks to join; an open group admits them at once, one that approves its members queues the
request, and one that invites them refuses it without an invite:

<!-- snippet: AtmosphereGroupHost host; Did group; -->
```csharp
var outcome = await client.Groups.RequestJoinAsync(host, group, "Hi, I'm from the Sunday walks");
if (outcome.IsAdmitted)
    Console.WriteLine($"Member: {outcome.Membership!.Uri}");
else
    Console.WriteLine("Waiting for an admin");

// Later: withdraw the request, or leave.
await client.Groups.CancelJoinRequestAsync(host, group);
await client.Groups.LeaveGroupAsync(host, group);
```

Once admitted, the member confirms by writing their own `org.atgrp.confirmation`, at `self`, in the
group's members space:

<!-- snippet: Did group; Did me; -->
```csharp
await client.Space.PutRecordAsync(
    AtmosphereGroupSpaces.Members(group), me, GroupConfirmationRecord.Collection, GroupConfirmationRecord.Key,
    new GroupConfirmationRecord { CreatedAt = AtDatetime.Now() });
```

The last admin cannot leave (`LastConfigurer`): someone else must be able to run the group first.

Signing a person in for this, ask for the spaces your app reads and writes, and for the host's
permission set for people, `include:org.atgrp.authParticipate`
(`AtProtoScopes.PermissionSets.GroupsParticipate`), which covers joining, withdrawing and leaving. No
permission set covers reading a group, so add `rpc` scopes for the reads your app makes, and
`include:org.atgrp.authManageMembers` for people who answer join requests:

```csharp
var scope = AtProtoScopes.Combine(
    AtProtoScopes.AtProto,
    AtProtoScopes.Include(AtProtoScopes.PermissionSets.GroupsParticipate),
    AtProtoScopes.Rpc(["org.atgrp.internal.getGroup", "org.atgrp.internal.listMembers"], "*"),
    AtProtoScopes.Include(AtProtoScopes.PermissionSets.GroupsManageMembers));
```

The permission sets name every host (`aud` `*`), so these scopes do too: an app cannot know in advance
which host a group is on.

## Starting a group from an app

`OAuthClient.ProvisionGroupAsync` starts a group for a founder and, in the same call, gives your app an
OAuth session **as the group**. The founder vouches for themselves with service auth from their own PDS;
the host makes the group, makes the founder (and any stewards) admins, and grants your app the scope you
ask for, narrowed to what the founder's roles allow:

<!-- snippet: OAuthClient oauthClient; AtmosphereGroupHost host; -->
```csharp
// The founder is signed in on `client`.
var vouch = await client.Server.GetServiceAuthAsync(
    host.ServiceDid.Value, Nsid.Parse("org.atgrp.internal.provisionGroup"));

var group = await oauthClient.ProvisionGroupAsync(host.Endpoint, vouch.Token, new ProvisionGroupRequest
{
    Handle = Handle.Parse("hikers.groups.example.com"),
    DisplayName = "Sunday hikers",
    JoinPolicy = GroupJoinPolicy.Approval,
    Scope = "atproto space:com.example.trail?collection=*&manage=create&manage=update " +
            "space:org.atgrp.members?collection=org.atgrp.membership",
});

await using var asGroup = new AtProtoClient();
await asGroup.ApplySessionAsync(group.Session, oauthClient);
```

- **The host must trust your app.** It makes groups only for the clients its operator lists
  (`PROVISIONING_CLIENTS`), and only for founders it lets start groups (`NotAllowed` otherwise).
- **The scope must be in your client metadata.** The host refuses a scope your metadata does not declare
  (`InvalidScope`), and one without `atproto`. Leave `Scope` out to ask for `OAuthOptions.Scope`.
- **The session is a grant the founder holds.** It refreshes, persists and revokes like any other
  `OAuthSession`, at the host, which is the group's authorization server. The reference host lets a grant
  lapse after 14 days without a refresh for a public client and 90 days for a confidential one, and ends
  it when the founder leaves the group.
- A confidential client's assertion goes in the request body, addressed to the host's issuer, as it would
  to a token endpoint. A `use_dpop_nonce` answer is retried once with the nonce, sending the same service
  auth again.

`OAuthAuthorizationOptions.Scope` asks for another scope than your client's default for one
authorization: for instance, adding the groups permission set only when a person first joins a group.
Every scope it names must still be in your client metadata:

<!-- snippet: OAuthClient oauthClient; -->
```csharp
var authorization = await oauthClient.StartAuthorizationAsync(
    "alice.example.com", "https://app.example.com/oauth/callback",
    new OAuthAuthorizationOptions
    {
        Scope = AtProtoScopes.Combine(
            "atproto", "space:com.example.trail?collection=*",
            AtProtoScopes.Include(AtProtoScopes.PermissionSets.GroupsParticipate)),
    });
```

## Spaces under roles

Every space on a group host has the policy `org.atgrp.policy`, `GroupSpacePolicy`: one grant per role.

<!-- snippet: AtProtoClient asGroup; -->
```csharp
var board = await asGroup.Space.CreateSpaceAsync(Nsid.Parse("com.example.trail"), new GroupSpacePolicy
{
    Grants =
    [
        // Members read the space, and their own records in it count.
        new GroupPolicyGrant { Role = GroupRoles.Member, Read = true, Write = true },
        // Admins may also write the group's own records in it, through a session as the group.
        new GroupPolicyGrant
        {
            Role = GroupRoles.Admin, Read = true, Write = true,
            Permissions = ["space:com.example.trail?collection=com.example.trail.route"],
        },
    ],
});
```

- `Read` and `Write` are for members acting as **themselves**: reading the space, and having their own repo
  in its writer set. A member without a role the policy grants gets no credential for the space
  (`SpaceNotFound`), and losing that role removes their repo from the writers.
- `Permissions` is for acting **as the group** in the space. The group's own records there need a grant
  whose permissions name their collections, held by the member whose sign-in your app's session is.
- `Unlisted` leaves the space out of the group's index (`getGroup`) for anyone who may not read it.
- A policy may only name roles the group has, and a role in use cannot be deleted (`RoleInUse`).

To give one space its own audience, give it its own role. A role ID is 3 to 64 lowercase letters and
dashes, so it cannot carry a record key with digits: name it, and check it with `GroupRoles.IsValidId`.

<!-- snippet: AtProtoClient asGroup; Did group; Did member; -->
```csharp
var members = AtmosphereGroupSpaces.Members(group);
await asGroup.Space.PutRecordAsync(members, group, GroupRoleRecord.Collection, RecordKey.Parse("trail-crew"),
    new GroupRoleRecord { DisplayName = "Trail crew" });

// Admitting someone who asked, or changing their roles, is writing their membership as the group.
await asGroup.Space.PutRecordAsync(members, group, GroupMembershipRecord.Collection, RecordKey.Parse(member.Value),
    new GroupMembershipRecord { Roles = [GroupRoles.Member, "trail-crew"], CreatedAt = AtDatetime.Now() });
```

A membership can only be created for someone whose join request is waiting (`JoinRequestNotFound`), and
the writer's roles must allow `admit` (and `role.assign` to change roles). Deleting it removes the member.

## Running a group

<!-- snippet: AtmosphereGroupHost host; Did group; Did someone; -->
```csharp
var view = await client.Groups.GetGroupAsync(host, group);
foreach (var space in view.Spaces ?? [])
    Console.WriteLine($"{space.Uri}: {space.Policy?.Grants.Count} grants");
if (view.Group.Viewer is { } me && me.Actions.Contains(GroupActions.Admit))
    Console.WriteLine("You can let people in");

await foreach (var member in client.Groups.EnumerateMembersAsync(host, group))
    Console.WriteLine($"{member.Actor.Handle}: {string.Join(", ", member.Roles.Select(r => r.Role))}");

var waiting = await client.Groups.ListJoinRequestsAsync(host, group);
await client.Groups.DenyJoinRequestAsync(host, group, someone);
```

`GetGroupAsync` and the member list are a person's reads. `ListJoinRequestsAsync` and
`DenyJoinRequestAsync` take a person whose roles allow `admit`, or the group's own session.

A host's operators (`HOST_ADMINS`) let an account start groups with `AddFounderAsync`, through their own
PDS; with OAuth, that needs an `rpc` scope for `org.atgrp.internal.addFounder`.

The host's errors arrive as `XrpcException` by name; `AtmosphereGroupErrors` lists them.

## Testing

The integration tests start the reference group host beside the test PDS: see
[Testing against a real space host](testing-spaces.md).

## See also

- [Spaces](spaces.md): reading, syncing and writing the spaces a group owns.
- [OAuth](oauth.md): sessions, refresh and scopes.
