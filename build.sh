#!/usr/bin/env bash
# The CI of ATProto.NET: every job is a function here, and .forgejo/workflows/*.yml only call
# them, so the same checks run locally (design/04-testing.md, "CI shape").
#
#   ./build.sh <job> [args]     jobs: build test lexicons integration
#                               api aot aspire changelog nightly release <version>
set -euo pipefail
cd "$(dirname "$0")"

CONFIG="${CONFIGURATION:-Release}"
RESULTS="artifacts/test-results"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

# The unit, conformance and architecture test projects (everything but integration tests,
# benchmarks and the AOT smoke app).
unit_test_projects() {
  find tests -name '*.csproj' \
    | grep -E '/(ATProtoNet\.Tests|ATProtoNet\.[A-Za-z]+\.Tests|ATProtoNet\.Conformance\.[A-Za-z]+)\.csproj$' \
    | sort
}

# Runs the integration tests that carry one of the given Requirement traits, refusing to skip
# (ATPROTO_REQUIRE_INTEGRATION) or to match nothing (TreatNoTestsAsError).
integration() {
  local filter="$1" project=tests/ATProtoNet.IntegrationTests
  if [[ ! -d $project ]]; then echo "No integration tests yet ($project arrives in phase 5)."; return; fi
  ATPROTO_REQUIRE_INTEGRATION=1 dotnet test "$project" -c "$CONFIG" --filter "$filter" \
    --logger trx --results-directory "$RESULTS" -- RunConfiguration.TreatNoTestsAsError=true
}

job_build() {
  dotnet restore
  dotnet build --no-restore -c "$CONFIG" -warnaserror
}

job_test() {
  local project
  for project in $(unit_test_projects); do
    dotnet test "$project" --no-build -c "$CONFIG" --logger trx --results-directory "$RESULTS" \
      --collect "XPlat Code Coverage" --blame-hang-timeout 5m -- RunConfiguration.TreatNoTestsAsError=true
  done
}

# The vendored files must match their CIDs in lexicons.json and the checked-in com.atproto code must
# be current (LEX-23, LEX-28). Compiling every vendored Lexicon is part of `test`
# (tests/ATProtoNet.Lexicon.Tests).
job_lexicons() {
  dotnet build tools/ATProtoNet.Lexicon.Cli -c "$CONFIG" -warnaserror
  dotnet "tools/ATProtoNet.Lexicon.Cli/bin/$CONFIG/net11.0/ATProtoNet.Lexicon.Cli.dll" generate --unit AtProto --out src/ATProtoNet/Generated --check \
    || { echo "src/ATProtoNet/Generated is stale: run atproto-lexgen generate --unit AtProto --out src/ATProtoNet/Generated --clean"; exit 1; }
}

# Starts the reference PDS and an in-memory PLC directory, and sets the variables that point the integration
# tests at them. Only inside the PDS image: the PDS calls services the tests host on http://localhost, and its
# accounts' DID documents name a http://localhost URL, so everything has to share one localhost.
test_network() {
  local network tries=0
  [[ -f /app/index.ts ]] || { echo "Run this job inside the reference PDS image (CONTRIBUTING.md, Build and test)."; exit 1; }
  network=$(mktemp -d)
  trap 'kill $(jobs -p) 2> /dev/null || true' EXIT

  (cd "$network" && npm install --no-audit --no-fund --loglevel=error @did-plc/server@0.0.1)
  (cd "$network" && exec node -e "const plc = require('@did-plc/server'); plc.PlcServer.create({ db: plc.Database.mock(), port: 2582 }).start()") &> "$network/plc.log" &

  export ATPROTO_PDS_URL=http://localhost:2583 ATPROTO_PLC_URL=http://localhost:2582
  export ATPROTO_PDS_ADMIN_PASSWORD=ci-admin-password ATPROTO_TEST_SPACES=true
  # Fixed secrets: the server and everything on it are gone when the job ends.
  (cd /app && mkdir "$network/pds" && PDS_HOSTNAME=localhost PDS_PORT=2583 PDS_DEV_MODE=true \
    PDS_DATA_DIRECTORY="$network/pds" PDS_BLOBSTORE_DISK_LOCATION="$network/pds/blocks" \
    PDS_DID_PLC_URL="$ATPROTO_PLC_URL" PDS_SERVICE_HANDLE_DOMAINS=.test PDS_ADMIN_PASSWORD="$ATPROTO_PDS_ADMIN_PASSWORD" \
    PDS_JWT_SECRET=00112233445566778899aabbccddeeff \
    PDS_PLC_ROTATION_KEY_K256_PRIVATE_KEY_HEX=0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef \
    LOG_ENABLED=true LOG_LEVEL=warn exec node index.ts) &> "$network/pds.log" &

  until wget -qO /dev/null "$ATPROTO_PLC_URL/_health" && wget -qO /dev/null "$ATPROTO_PDS_URL/xrpc/_health"; do
    (( ++tries < 60 )) || { echo "The test network did not come up."; cat "$network"/*.log; exit 1; }
    sleep 1
  done 2> /dev/null
}

# Every test that needs a PDS. Two runs, so that neither set can be missing unnoticed.
job_integration() {
  test_network
  integration "Requirement=Pds|Requirement=PdsAdmin"
  integration "Requirement=Spaces"
}

# The baseline itself is enforced by the build (RS0016/RS0017). From 0.9.0 on, this job also
# validates the packages against the last release.
job_api() {
  local project
  for project in src/*/; do
    [[ -f $project/PublicAPI.Shipped.txt && -f $project/PublicAPI.Unshipped.txt ]] || { echo "$project has no public API baseline"; exit 1; }
  done
  echo "Public API baselines present; package validation starts with 0.9.0."
}

job_aot() {
  local out=artifacts/aot
  dotnet publish tests/AotSmoke -c "$CONFIG" -o "$out" -warnaserror
  "$out/AotSmoke"
}

job_aspire() { echo "ATProtoNet.Aspire.Hosting is ported in phase 11; nothing to check yet."; }

# A pull request adds a bullet under ## [Unreleased], unless it carries the no-changelog label.
job_changelog() {
  local base="${BASE_REF:?BASE_REF names the target branch}"
  [[ ",${PR_LABELS:-}," == *",no-changelog,"* ]] && { echo "Labelled no-changelog."; return; }
  git fetch --depth=1 origin "$base"
  local before after
  before=$(git show FETCH_HEAD:CHANGELOG.md | unreleased_bullets)
  after=$(unreleased_bullets < CHANGELOG.md)
  (( after > before )) || { echo "CHANGELOG.md: add a bullet under ## [Unreleased], or label the PR no-changelog."; exit 1; }
}

unreleased_bullets() { awk '/^## \[Unreleased\]/{on=1; next} /^## \[/{on=0} on && /^- /{n++} END{print n+0}'; }

job_nightly() {
  integration "Requirement=Jetstream|Requirement=JetstreamArchive|Requirement=Bluesky|Requirement=Tranquil"
  echo "Benchmarks against the 0.8 baseline start with phase 1 (tests/ATProtoNet.Benchmarks/README.md)."
}

# Builds, tests and packs <version>; pushes the packages and creates the Forgejo release when
# NUGET_API_KEY (Forgejo feed and API) is set.
job_release() {
  local version="${1:?usage: build.sh release <version>}" notes=artifacts/release-notes.md
  awk -v v="$version" '$0 ~ "^## \\[" v "\\]" {on=1; next} /^## \[/{if (on) exit} on' CHANGELOG.md > "$notes"
  grep -q '[^[:space:]]' "$notes" || { echo "CHANGELOG.md has no section for $version"; exit 1; }
  dotnet build -c "$CONFIG" -warnaserror -p:Version="$version"
  job_test
  dotnet pack --no-build -c "$CONFIG" -p:Version="$version" -o artifacts/packages
  [[ -n ${NUGET_API_KEY:-} ]] || { echo "No NUGET_API_KEY: packed, not published."; return; }
  dotnet nuget push 'artifacts/packages/*.nupkg' --source https://git.grandiras.net/api/packages/Grandiras/nuget --api-key "$NUGET_API_KEY" --skip-duplicate
  local prerelease=false; [[ $version == *-* ]] && prerelease=true
  curl -fsS -X POST https://git.grandiras.net/api/v1/repos/Grandiras/ATProto.NET/releases \
    -H "Authorization: token $NUGET_API_KEY" -H "Content-Type: application/json" \
    -d "$(jq -n --arg tag "v$version" --arg body "$(cat "$notes")" --argjson pre "$prerelease" \
      '{tag_name: $tag, name: $tag, body: $body, draft: false, prerelease: $pre}')"
}

mkdir -p artifacts
job="${1:?usage: build.sh <job> [args]}"; shift
declare -F "job_$job" > /dev/null || { echo "unknown job: $job"; exit 2; }
"job_$job" "$@"
