# Testing against a real space host

The unit tests for [spaces](spaces.md) stub the HTTP layer. They show that the SDK agrees with a reading of
the specification, not that a PDS accepts what it sends, or that the two compute the same digests and MACs.

`tests/ATProtoNet.IntegrationTests/` has the tests that do, marked `[RequiresFact(IntegrationRequirement.Spaces)]`.
They need a PDS that serves Spaces, and skip without one.

## What you need

- **A PDS.** `@atproto/pds` serves Spaces from version 0.6.0. The image `ghcr.io/bluesky-social/pds:latest` has
  it, and reports version `0.4.6000` at `/xrpc/_health`. These tests were written against
  `ghcr.io/bluesky-social/pds@sha256:5094def7910176782d073dd0c291015d642ae98028ff231f4f180f87907128e2`.
- **A PLC directory of its own.** The tests create accounts, and test accounts do not belong in the public
  directory. The npm package `@did-plc/server` has an in-memory one.
- **The PDS's admin password.** The tests provision their own accounts and delete them afterwards, so run them
  against a PDS kept for testing, never one with real accounts.

## In one command

CI runs these tests, with the others that need a PDS, on every pull request and before every release. The same
run locally, from the repository's root:

```bash
podman run --rm -v "$PWD":/src:ro,z --entrypoint sh \
  ghcr.io/bluesky-social/pds@sha256:5094def7910176782d073dd0c291015d642ae98028ff231f4f180f87907128e2 \
  -c 'apk add -q --no-cache dotnet10-sdk && cp -r /src /repo && sh /repo/tests/ATProtoNet.IntegrationTests/run.sh'
```

`tests/ATProtoNet.IntegrationTests/run.sh` starts the PLC directory and the PDS inside the PDS's own image and
runs the tests there too. They have to share one `localhost`, because the PDS calls services the tests host.
On linux/amd64 it also starts the reference [Atmosphere Groups](groups.md) host, `group-host` 0.15.0, on port
2600, for `AtmosphereGroupsTests`. That host is a glibc binary and the PDS image is Alpine, so the script takes
the binary and the four libraries it links from two of the host's image layers (pinned by digest, about 41 MB) and runs
it on its own loader. Its image is amd64 only; elsewhere the script says so and leaves those tests out.

To keep a network running between test runs, stand one up yourself, as follows.

## Standing one up

With Node.js, in an empty directory, start the PLC directory and leave it running:

```bash
npm install @did-plc/server@0.0.1
cat > plc.cjs <<'EOF'
const plc = require('@did-plc/server')
plc.PlcServer.create({ db: plc.Database.mock(), port: 2582 }).start().then(() => console.log('plc up'))
EOF
node plc.cjs
```

Then the PDS, on the host's network so that both reach each other on `localhost`:

```bash
podman run -d --name spaces-pds --network host --tmpfs /pds \
  -e PDS_HOSTNAME=localhost -e PDS_PORT=2583 -e PDS_DEV_MODE=true \
  -e PDS_DATA_DIRECTORY=/pds -e PDS_BLOBSTORE_DISK_LOCATION=/pds/blocks \
  -e PDS_DID_PLC_URL=http://localhost:2582 \
  -e PDS_SERVICE_HANDLE_DOMAINS=.test -e PDS_INVITE_REQUIRED=false \
  -e PDS_ADMIN_PASSWORD=admin-pass \
  -e PDS_JWT_SECRET=$(openssl rand -hex 16) \
  -e PDS_PLC_ROTATION_KEY_K256_PRIVATE_KEY_HEX=$(openssl rand -hex 32) \
  ghcr.io/bluesky-social/pds@sha256:5094def7910176782d073dd0c291015d642ae98028ff231f4f180f87907128e2

curl http://localhost:2583/xrpc/_health
```

`PDS_DEV_MODE` matters: it lets the PDS call services on `http://localhost`, which the notification tests and
the managing app in the policy tests are. Both servers keep everything in memory. Restart them together, since
a PDS whose PLC directory forgot its accounts cannot use them.

With Docker, the command is the same. On macOS and Windows the host network is the virtual machine's, so the
PDS cannot reach services on your `localhost` there without further setup.

## Running the tests

```bash
ATPROTO_TEST_SPACES=true \
ATPROTO_PDS_URL=http://localhost:2583 \
ATPROTO_PLC_URL=http://localhost:2582 \
ATPROTO_PDS_ADMIN_PASSWORD=admin-pass \
dotnet test tests/ATProtoNet.IntegrationTests/ --filter "FullyQualifiedName~Space"
```

| Variable | Meaning |
| --- | --- |
| `ATPROTO_TEST_SPACES` | `true` enables the space tests |
| `ATPROTO_SPACES_PDS_URL` | The PDS, when it is another than `ATPROTO_PDS_URL`. Default `http://localhost:2583` |
| `ATPROTO_PLC_URL` | The PLC directory that PDS registers accounts with. Default `http://localhost:2582` |
| `ATPROTO_PDS_ADMIN_PASSWORD` | Provisions and deletes the test accounts |
| `ATPROTO_GROUP_HOST_URL` | A group host on the same PLC, with `INVITE_REQUIRED=false` and `PROVISIONING_CLIENTS=*`, for `AtmosphereGroupsTests`. None by default, which skips them |
| `ATPROTO_GROUP_HANDLE_DOMAIN` | That host's `HANDLE_DOMAIN`. Default `.groups.test` |
| `ATPROTO_REQUIRE_INTEGRATION` | `1` makes a missing prerequisite a failure instead of a skip. `dotnet test --filter` succeeds when every matched test skips, so set it in a job that is meant to run them |

[`samples/SpacesSample`](../samples/SpacesSample/Program.cs) runs against the same network, with
`ATPROTO_PDS_URL`, `ATPROTO_PLC_URL` and an account of your own.

### In your own tests

Point the SDK at the local directory with one resolver, and give it to everything that reads a space:

```csharp
using ATProtoNet.Spaces;

using var didResolver = new CachingDidResolver(new IdentityResolverOptions
{
    PlcDirectoryUrl = new Uri("http://localhost:2582"),
    AllowPrivateNetworks = true,   // for tests only: it lifts the SSRF policy
});
await using var provider = new SpaceCredentialProvider(client, didResolver: didResolver);
```

A server takes the same options through `builder.Services.AddAtProtoIdentity(options => …)`.

## What the tests cover

`SpaceNetworkFixture` provisions three accounts: an **authority** that owns the spaces, a **member** whose repo
others read, and an **outsider** the authority must refuse. Every test creates its own space.

| Suite | What it checks |
| --- | --- |
| `SpaceCredentialTests` | The exchange from delegation token to credential, and its refusals: a token used twice or for another space, an app password, a request signed by another key or for another audience, a credential sent as a bearer token |
| `SpacePolicyTests` | Who each of the three policies admits, and whose writes it counts; member lists, published policies, a managing app served by the SDK |
| `SpaceRepoSyncTests` | Whole repos, incremental sync page by page, recovery after a divergence, cleared repos, blobs, and the writer set's checkpoints |
| `SpaceMacTests` | That a reader refuses commits, records and repos altered on the way, and refreshes a rotated key once |
| `SpaceNotificationTests` | A receiver hosted with `AddSpaceNotificationReceiver`: registration, the sequence of updates, a gap and its catch-up, removal and deletion |
| `SpaceDeletionTests` | What a deleted space leaves, clearing it, creating it again, and importing exported archives |
| `SpaceRepoUpdateNotifierTests` | An SDK repo host reporting writes to the reference authority, and what that refuses |
| `SpaceServerTests` | An SDK authority with a member on the reference PDS, revocation included, and an SDK repo host in a space of the reference authority |
| `AtmosphereGroupsTests` | A group an app starts with `ProvisionGroupAsync`, its session refreshed at the host, a space under `org.atgrp.policy`, a person asking to join through their PDS, admitted, confirming, writing in the space and leaving |

Not covered, because it takes a credential's ten minutes: the notice that a registration expired.

## Good to know

- **The writer set lags behind writes.** A PDS reports a write without making it wait, so a test that has just
  written waits for the entry (`SpaceNetworkFixture.ReadWritersAsync`). To assert that a writer is *absent*, wait
  for one that must appear first.
- **The local directory publishes keys in an older form.** It serves `EcdsaSecp256k1VerificationKey2019` and
  `EcdsaSecp256r1VerificationKey2019` entries, where plc.directory serves `Multikey`. The SDK reads both
  (`DidDocument.TryGetVerificationKey`).

The reference implementation's own tests, in `packages/pds/tests/space/` of
[bluesky-social/atproto](https://github.com/bluesky-social/atproto), are a good map of what else to check.
