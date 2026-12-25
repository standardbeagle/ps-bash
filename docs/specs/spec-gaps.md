# Spec gaps (oils corpus)

Real behaviour differences behind `## XFAIL ps-bash gap-oils-*` markers. Classification of the whole backlog: see
`docs/plans/2026-11-06-xfail-and-memory-strategy.md` (Phase 1).

## Arithmetic expansion error aborts the current command list (fatal-errors)

bash: `case $(( 42 / 0 )) in (*) echo hi;; esac` prints the error, skips the REST OF THE LINE/LIST (no `hi`) and
leaves `$?` = 1; the next line runs. ps-bash only sets `$?` = 1 and carries on into the `case`. Fixing it needs a
per-top-level-list catch emitted only for lists that contain an arithmetic expansion (about ten emit sites call
`Invoke-BashArith`); not started. `${x?msg}` already ends the script via `BashParamErrorException`.

## Associative array iteration order (implemented)

Associative arrays are `PsBash.Cmdlets.BashAssoc`: keys are case-sensitive and enumerate in bash 5.2's own order
(1024 buckets, FNV-1 over the key bytes with signed-char sign extension, newest key first inside a bucket, an existing
key keeps its place), so `${!A[@]}`, `${A[@]}`, `for k in "${!A[@]}"` and `declare -p A` list keys as bash does.
Verified against the oracle (`AssociativeArrayTests`: random keys, non-ASCII, delete and re-add, 60 keys). Not covered:
bash's table never rehashes, so any bash build that changes `ASSOC_HASH_BUCKETS` would reorder.

## Job start skew (background wait -n)

Background jobs run on pooled runspaces that are created one after another, so the second & starts ~140 ms after the first on a cold pool; cases that rely on a 60 ms completion gap (wait -n) can see the opposite order. wait -n itself now reaps in completion order. A fix is a pre-warmed pool (cost on every script that uses &) or process-mode jobs (PSBASH_BG_MODE=process, background-jobs.md section 11).

## Tilde expansion: what is and is not implemented

Audited against bash 5.2 with a 70-case differential sweep (`~`, `~/x`, `~+`, `~-`, quoted prefixes, assignments,
`PATH=~/a:~/b`, `a=~` arguments, arrays, `${v:-~}`, `${v#~}`, case patterns, here-strings, brace items, `[`/`[[`).
Implemented: an unquoted prefix expands; a quoted or substituted prefix (`~'x'`, `~"x"`, `~\x`, `~$u`) stays literal;
`~CURRENTUSER` is `$HOME`; `~/` keeps its slash; every tilde word is emitted as ONE string, so it is valid as an array
element or a test operand.
Gaps: `~otheruser` stays literal (no passwd database on Windows); `~N` / `~+N` / `~-N` (directory stack) stay literal;
`unset HOME; echo ~` uses the process home instead of the passwd entry; a failed `< ~/missing` redirect is reported by
the command (`cat: C:/home/...`) instead of by the shell (`bash: line N: ...: No such file or directory`).
Found on the way, not tilde: an unquoted `${v%pat}` / `${v#pat}` that expands to nothing is passed as an empty argument;
bash drops it from the word list (`t a ${HOME%$HOME} b` passes two arguments, ps-bash passes three).
## set -a (allexport)

set -a / set -o allexport (and the + forms) turn the allexport switch of the export table on and off (`environment-model.md` §3): a variable assigned while it is on is exported. Gap: re-assigning an unexported variable the value it already has, under set -a, does not export it.

## pushd from a folder whose name holds a backslash (Linux, macOS)

bash: `cd 'a\b'; pushd ../c; popd` comes back to `a\b`. ps-bash refuses the `pushd` with status 1 and moves nothing: the
directory stack is PowerShell's, whose location cannot be that folder, so `popd` would land in the folder before it.
`pushd 'a\b'` works. Closing the gap needs a directory stack of ps-bash's own. No oils case covers it; the refusal is
tested in `SessionDirectoryTests`. See `intentional-differences.md` and `paths.md`.
