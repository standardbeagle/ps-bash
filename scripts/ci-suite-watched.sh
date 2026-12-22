#!/usr/bin/env bash
# Run one xUnit suite in the background and record what the machine does, so that the evidence of a hang leaves the
# machine while it still answers (suites.yml, macOS). In December 2026 a macOS machine went silent in the Shell suite: the
# job had no log, no test name and no hang report. The status is ci-suite.sh's own.
#   ci-suite-watched.sh start SUITE     starts it
#   ci-suite-watched.sh wait SECONDS    waits at most so long; sets SUITE_DONE=1 for the next steps when it has ended
#   ci-suite-watched.sh finish          waits for the end, prints the whole output, exits with the suite's status
# No environment variable is printed or stored: the files are public.
set -euo pipefail
dir=TestResults; log=$dir/console.log; ended=$dir/exit-code
finished='^ +(Passed|Failed|Skipped) '

# What every process of the suite is doing. Nothing here is waited for: the machine may be the thing that hangs.
snapshot() {
  local to="$dir/diag/$1" p n
  mkdir -p "$to"
  # The names of all processes, but the arguments only of the suite's programs: the runner's could hold a token. They are
  # chosen by the program's name, since many command lines on the machine name a folder called ps-bash.
  ps -axo pid,ppid,etime,stat,comm > "$to/processes.txt"
  tail -5 "$log" > "$to/last-lines.txt"
  for p in $(ps -ax -o pid= -o comm= | awk '{p = $1; sub(/^ *[0-9]+ +/, ""); sub(/.*\//, "")} /^(ps-bash|testhost|dotnet)/ {print p}' | head -20); do
    ps -o pid= -o command= -p "$p" >> "$to/commands.txt" 2>/dev/null || true
    n=$(basename "$(ps -o comm= -p "$p" 2>/dev/null || echo gone)")
    if command -v sample >/dev/null; then sample "$p" 1 -file "$to/$p-$n.sample.txt" >/dev/null 2>&1 & fi
    { lsof -n -P -p "$p" 2>/dev/null | grep -E 'ttys|ptmx|PIPE|unix' > "$to/$p-$n.handles.txt"; } &
  done
  sleep 8
}

free_mb() { # macOS only; empty elsewhere
  command -v vm_stat >/dev/null || return 0
  vm_stat | awk '/page size of/ {s=$8} /Pages (free|inactive)/ {gsub(/\./, "", $3); n += $3} END {print int(n * s / 1048576)}'
}

watch() {
  local start now size last=-1 quiet taken=0
  start=$(date +%s); quiet=$start
  printf 'seconds\tfinished-tests\tprocesses\tterminals\tfree-MB\n' > "$dir/diag/load.tsv"
  while [ ! -e "$ended" ]; do
    sleep 10; now=$(date +%s); size=$(wc -c < "$log")
    printf '%s\t%s\t%s\t%s\t%s\n' $((now - start)) "$(grep -cE "$finished" "$log" || true)" \
      "$(ps -ax | wc -l | tr -d ' ')" "$(ps -axo tty | sort -u | grep -c '[0-9]' || true)" "$(free_mb)" >> "$dir/diag/load.tsv"
    if [ "$size" != "$last" ]; then
      last=$size; quiet=$now; taken=0
    elif [ $((now - quiet)) -ge 120 ] && [ "$taken" -lt 3 ]; then
      snapshot "$((now - start))s"; quiet=$now; taken=$((taken + 1))
    fi
  done
}

case "${1:-}" in
  start)
    rm -f "$ended"; mkdir -p "$dir/diag"; : > "$log"
    # `&` makes a program ignore SIGINT and SIGQUIT, and all it starts inherit that: every Ctrl+C test failed. So they are
    # set back first (and SIGHUP, which nohup ignores, SIGPIPE and SIGXFSZ, which Python does), and `suite` checks it, as a child of what was started.
    # The status is stored under its final name only when it is complete.
    SUITE_CONSOLE=normal nohup python3 -c 'import os, signal, sys
for name in ("SIGINT", "SIGQUIT", "SIGHUP", "SIGPIPE", "SIGXFSZ"): signal.signal(getattr(signal, name), signal.SIG_DFL)
os.execvp(sys.argv[1], sys.argv[1:])' bash -c \
      './scripts/ci-suite-watched.sh suite "$1" > "$2" 2>&1; echo $? > "$3.new"; mv "$3.new" "$3"' _ "$2" "$log" "$ended" > /dev/null 2>&1 &
    nohup "$0" watch > "$dir/diag/watch.log" 2>&1 &
    ;;
  suite) # started by `start`
    python3 -c 'import signal, sys
bad = [n for n in ("SIGINT", "SIGQUIT", "SIGHUP") if signal.getsignal(getattr(signal, n)) is signal.SIG_IGN]
sys.exit("::error::" + " and ".join(bad) + " ignored here, so Ctrl+C would reach no program under test; the suite was not started" if bad else 0)'
    exec ./scripts/ci-suite.sh "$2"
    ;;
  watch) watch ;;
  wait)
    until=$(($(date +%s) + $2))
    while [ ! -e "$ended" ] && [ "$(date +%s)" -lt "$until" ]; do sleep 2; done
    echo "$(grep -cE "$finished" "$log" || true) tests finished; the last: $(grep -E "$finished" "$log" | tail -1 || true)"
    if [ -e "$ended" ]; then echo "SUITE_DONE=1" >> "$GITHUB_ENV"; fi
    ;;
  finish)
    while [ ! -e "$ended" ]; do sleep 5; done # the step's own limit ends this
    cat "$log"
    exit "$(cat "$ended")"
    ;;
  *) echo "usage: $0 start SUITE | wait SECONDS | finish" >&2; exit 2 ;;
esac
