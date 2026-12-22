#!/usr/bin/env bash
# Run one xUnit suite to its end (suites.yml). Usage: scripts/ci-suite.sh Core|Shell|...
# The build is done (Release). The status is dotnet test's own: nothing here turns a failure into a pass.
set -euo pipefail
suite="$1"
exec dotnet test "src/PsBash.$suite.Tests/PsBash.$suite.Tests.csproj" --no-build -c Release \
  --blame-hang-timeout 15m --blame-hang-dump-type none \
  --logger "trx;LogFileName=$suite.trx" ${SUITE_CONSOLE:+--logger "console;verbosity=$SUITE_CONSOLE"} \
  --results-directory "TestResults/$suite"
