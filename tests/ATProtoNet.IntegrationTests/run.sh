#!/bin/sh
# Runs the integration tests that need a PDS, the Spaces ones included, against the reference PDS and a PLC
# directory of its own. It runs *inside* the PDS image: the PDS calls services the tests host, on
# http://localhost, and the tests reach it at the http://localhost URL its accounts' DID documents name, so
# everything has to share one localhost. Both workflows call it; docs/testing-spaces.md has the command to run
# it locally.
set -eu

tests=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
plc= pds= groups= groups6=
trap 'kill $plc $pds $groups $groups6 2>/dev/null || true' EXIT

cd "$work"
npm install --no-audit --no-fund --loglevel=error @did-plc/server@0.0.1
node -e "const plc = require('@did-plc/server'); plc.PlcServer.create({ db: plc.Database.mock(), port: 2582 }).start()" > plc.log 2>&1 &
plc=$!

mkdir pds
cd /app
# Fixed secrets: the server and everything on it are gone when this ends.
PDS_HOSTNAME=localhost PDS_PORT=2583 PDS_DEV_MODE=true \
  PDS_DATA_DIRECTORY="$work/pds" PDS_BLOBSTORE_DISK_LOCATION="$work/pds/blocks" \
  PDS_DID_PLC_URL=http://localhost:2582 PDS_SERVICE_HANDLE_DOMAINS=.test \
  PDS_ADMIN_PASSWORD=ci-admin-password PDS_JWT_SECRET=00112233445566778899aabbccddeeff \
  PDS_PLC_ROTATION_KEY_K256_PRIVATE_KEY_HEX=0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef \
  LOG_ENABLED=true LOG_LEVEL=warn node index.ts > "$work/pds.log" 2>&1 &
pds=$!

# The group host for the Atmosphere Groups tests: ghcr.io/bluesky-social/group-host 0.15.0 (linux/amd64), pinned
# by digest. This image is Alpine and the host links glibc, so its binary runs on the loader and the four
# libraries its own image ships, taken from the image's first layer (Debian) and its last (the host).
group_tests=
if [ "$(uname -m)" = x86_64 ]; then
  image=bluesky-social/group-host
  registry=https://ghcr.io/v2/$image
  digest=sha256:1478298fcb0614a7a98805a3eb3b9a4e3aa1c42bf127dcef65b2d0c11c24cd11
  token=$(wget -qO- "https://ghcr.io/token?scope=repository:$image:pull" \
    | node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>console.log(JSON.parse(s).token))')
  layers=$(wget -qO- --header "Authorization: Bearer $token" \
      --header 'Accept: application/vnd.oci.image.manifest.v1+json' "$registry/manifests/$digest" \
    | node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>console.log(JSON.parse(s).layers.map(l=>l.digest).join("\n")))')
  blob() { wget -qO- --header "Authorization: Bearer $token" "$registry/blobs/$1"; }
  mkdir -p "$work/group-host/lib" "$work/group-host/data"
  blob "$(echo "$layers" | head -n 1)" | tar -xzf - -C "$work/group-host/lib" --strip-components=3 \
    usr/lib/x86_64-linux-gnu/ld-linux-x86-64.so.2 usr/lib/x86_64-linux-gnu/libc.so.6 \
    usr/lib/x86_64-linux-gnu/libm.so.6 usr/lib/x86_64-linux-gnu/libgcc_s.so.1
  blob "$(echo "$layers" | tail -n 1)" | tar -xzf - -C "$work/group-host" --strip-components=3 usr/local/bin/group-host

  # Groups for any client without an invite; handles and did:web on this localhost; no DNS (an unreachable
  # server answers at once).
  PORT=2600 PUBLIC_URL=http://localhost:2600 DATA_DIR="$work/group-host/data" \
    PLC_URL=http://localhost:2582 DID_WEB_SCHEME=http HANDLE_DOMAIN=.groups.test \
    HANDLE_RESOLVERS=http://localhost:2583 DNS_SERVERS=127.0.0.1:1 RATE_LIMITS=off \
    INVITE_REQUIRED=false PROVISIONING_CLIENTS='*' \
    "$work/group-host/lib/ld-linux-x86-64.so.2" --library-path "$work/group-host/lib" "$work/group-host/group-host" \
    > "$work/group-host.log" 2>&1 &
  groups=$!
  # The host listens on 0.0.0.0 alone. Where localhost is also ::1, as in CI's container, a client may try
  # only that (busybox wget does), so [::1]:2600 is relayed to it; with no ::1 the relay just exits.
  node -e 'const net = require("net");
    net.createServer((c) => {
      const u = net.connect(2600, "127.0.0.1");
      c.pipe(u).pipe(c);
      u.on("error", () => c.destroy());
      c.on("error", () => u.destroy());
    }).on("error", () => process.exit(0)).listen(2600, "::1")' &
  groups6=$!
  group_tests="|FullyQualifiedName~AtmosphereGroups"
else
  echo "The group host image is linux/amd64 only, so the Atmosphere Groups tests do not run on $(uname -m)."
fi

up() {
  wget -qO- http://localhost:2582/_health && wget -qO- http://localhost:2583/xrpc/_health &&
    { [ -z "$groups" ] || wget -qO- http://localhost:2600/xrpc/_health; }
}
tries=0
until up; do
  tries=$((tries + 1))
  [ $tries -lt 60 ] || {
    echo "The test network did not come up."
    cat "$work/plc.log" "$work/pds.log" "$work/group-host.log" 2>/dev/null
    exit 1
  }
  sleep 1
done 2>/dev/null

# BlueskyFeatureTests and the Jetstream tests stay out: this network has no app view and no relay.
# ATPROTO_REQUIRE_INTEGRATION and TreatNoTestsAsError keep a drifted variable or a renamed class from passing
# by running nothing.
ATPROTO_PDS_URL=http://localhost:2583 ATPROTO_PLC_URL=http://localhost:2582 \
  ATPROTO_PDS_ADMIN_PASSWORD=ci-admin-password ATPROTO_TEST_SPACES=true ATPROTO_REQUIRE_INTEGRATION=1 \
  ATPROTO_GROUP_HOST_URL=${groups:+http://localhost:2600} ATPROTO_GROUP_HANDLE_DOMAIN=.groups.test \
  dotnet test "$tests" --configuration Release --verbosity normal \
  --filter "FullyQualifiedName~PdsAdminTests|FullyQualifiedName~AuthenticationTests|FullyQualifiedName~RepositoryTests|FullyQualifiedName~CustomRecordTests|FullyQualifiedName~IdentityResolutionTests|FullyQualifiedName~.Space$group_tests" \
  -- RunConfiguration.TreatNoTestsAsError=true || {
    status=$?
    tail -n 100 "$work/pds.log"
    [ -z "$groups" ] || tail -n 100 "$work/group-host.log"
    exit $status
  }
