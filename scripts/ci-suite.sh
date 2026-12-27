#!/usr/bin/env bash
# Run one xUnit suite to its end (suites.yml, quick.yml). Usage: scripts/ci-suite.sh Core|Shell|...
# The build is done (Release). The status is dotnet test's own: nothing here turns a failure into a pass.
set -euo pipefail
suite="$1"
if [ "$suite" = Differential ]; then
  # Its tests share a warm host (the golden files' tests have another, which is not covered here). When that host dies, its
  # log and the crash report (stacks only) say why; they are uploaded when the job fails. The dump itself holds the
  # environment, and artifacts are public: it stays on the machine.
  mkdir -p TestResults/diag
  export PSBASH_HOST_LOG="$PWD/TestResults/diag/host.log"
  if [ "${RUNNER_OS:-}" != Windows ]; then # no crash reports there
    dumps=$(mktemp -d)
    export DOTNET_DbgEnableMiniDump=1 DOTNET_DbgMiniDumpType=1 DOTNET_EnableCrashReport=1 DOTNET_DbgMiniDumpName="$dumps/%e.%p"
    trap 'cp "$dumps"/*.crashreport.json TestResults/diag/ 2>/dev/null || true' EXIT
  fi
fi
if [ "$suite" = Cmdlets ]; then
  # The `bash -c` tests start the launcher from the PATH and skip without it. It is this commit's, by its full path.
  launcher="$PWD/src/PsBash.Shell/bin/Release/net10.0/ps-bash"
  if [ "${RUNNER_OS:-}" = Windows ]; then launcher="$launcher.exe"; fi
  [ -x "$launcher" ] || { echo "::error::no launcher at $launcher"; exit 1; }
  export PATH="$(dirname "$launcher"):$PATH"
  found="$(command -v ps-bash)"
  echo "ps-bash under test: $found"
  [ "$found" -ef "$launcher" ] || { echo "::error::the PATH finds $found, not $launcher"; exit 1; }
fi
dotnet test "src/PsBash.$suite.Tests/PsBash.$suite.Tests.csproj" --no-build -c Release \
  --blame-hang-timeout 15m --blame-hang-dump-type none \
  --logger "trx;LogFileName=$suite.trx" ${SUITE_CONSOLE:+--logger "console;verbosity=$SUITE_CONSOLE"} \
  --results-directory "TestResults/$suite"
