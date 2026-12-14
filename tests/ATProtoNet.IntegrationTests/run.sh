#!/bin/sh
# Runs the integration tests that need a PDS, the Spaces ones included, against the reference PDS and a PLC
# directory of its own. It runs *inside* the PDS image: the PDS calls services the tests host, on
# http://localhost, and the tests reach it at the http://localhost URL its accounts' DID documents name, so
# everything has to share one localhost. Both workflows call it; docs/testing-spaces.md has the command to run
# it locally.
set -eu

tests=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
plc= pds=
trap 'kill $plc $pds 2>/dev/null || true' EXIT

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

up() { wget -qO- http://localhost:2582/_health && wget -qO- http://localhost:2583/xrpc/_health; }
tries=0
until up; do
  tries=$((tries + 1))
  [ $tries -lt 60 ] || { echo "The test network did not come up."; cat "$work/plc.log" "$work/pds.log"; exit 1; }
  sleep 1
done 2>/dev/null

# BlueskyFeatureTests and the Jetstream tests stay out: this network has no app view and no relay.
# ATPROTO_REQUIRE_INTEGRATION and TreatNoTestsAsError keep a drifted variable or a renamed class from passing
# by running nothing.
ATPROTO_PDS_URL=http://localhost:2583 ATPROTO_PLC_URL=http://localhost:2582 \
  ATPROTO_PDS_ADMIN_PASSWORD=ci-admin-password ATPROTO_TEST_SPACES=true ATPROTO_REQUIRE_INTEGRATION=1 \
  dotnet test "$tests" --configuration Release --verbosity normal \
  --filter "FullyQualifiedName~PdsAdminTests|FullyQualifiedName~AuthenticationTests|FullyQualifiedName~RepositoryTests|FullyQualifiedName~CustomRecordTests|FullyQualifiedName~IdentityResolutionTests|FullyQualifiedName~.Space" \
  -- RunConfiguration.TreatNoTestsAsError=true || { status=$?; tail -n 100 "$work/pds.log"; exit $status; }
