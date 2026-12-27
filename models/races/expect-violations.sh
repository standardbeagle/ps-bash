#!/bin/bash
# Every variant in unprotected/ lacks one protection and must break an invariant; a deadlock or a model error does not count.
# A model with variants in its own file is checked with them. Exit 0 when all do.
here=$(cd "$(dirname "$0")" && pwd); status=0
for m in "$here"/unprotected/*.kdl; do
  out=$(statewalk check "$m" 2>&1); rc=$?; broken=$(grep -m1 "^VIOLATION invariant" <<<"$out")
  if [ $rc -eq 1 ] && [ -n "$broken" ]; then echo "${m##*/}: breaks, as it must (${broken#VIOLATION invariant })"
  else echo "${m##*/}: exit $rc, expected 1 and a broken invariant"; tail -5 <<<"$out"; status=1; fi
done
for m in $(grep -l '^variant ' "$here"/*.kdl); do
  if out=$(statewalk check "$m" --variants 2>&1); then echo "${m##*/}: holds, and its variants break"
  else echo "${m##*/}: the model or one of its variants is not as it says"; tail -8 <<<"$out"; status=1; fi
done
exit $status
