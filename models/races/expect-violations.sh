#!/bin/bash
# Every variant in unprotected/ lacks one protection and must break its invariant. Exit 0 when all do.
here=$(cd "$(dirname "$0")" && pwd); status=0
for m in "$here"/unprotected/*.kdl; do
  statewalk check "$m" >/dev/null 2>&1; rc=$?
  if [ $rc -eq 1 ]; then echo "${m##*/}: breaks, as it must"; else echo "${m##*/}: exit $rc, expected 1 (a violation)"; status=1; fi
done
exit $status
