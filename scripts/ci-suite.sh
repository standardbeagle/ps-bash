#!/usr/bin/env bash
# Run one xUnit suite to its end (suites.yml). Usage: scripts/ci-suite.sh Core|Shell|...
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
dotnet test "src/PsBash.$suite.Tests/PsBash.$suite.Tests.csproj" --no-build -c Release \
  --blame-hang-timeout 15m --blame-hang-dump-type none \
  --logger "trx;LogFileName=$suite.trx" ${SUITE_CONSOLE:+--logger "console;verbosity=$SUITE_CONSOLE"} \
  --results-directory "TestResults/$suite"
