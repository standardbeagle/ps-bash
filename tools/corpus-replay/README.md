# corpus-replay

Uses the Bash calls of recorded Claude Code sessions as a test set for ps-bash. The last results are in
`docs/testing/agent-call-corpus-report.md`.

    tools/corpus-replay/replay.sh ~/.claude/projects ~/.cache/corpus --model claude-opus-5-6

| Layer | Question | Runs anything? | Result |
|---|---|---|---|
| `read` | Does ps-bash read what `bash -n` reads, and is the PowerShell it writes valid? | no | `read.txt`, `read.tsv` |
| `compact` | How many characters does compact output save, and what did it drop that the session used later? | no | `compact.txt`, `compact-losses.tsv` |
| `live` | Do bash and ps-bash give the same stdout, stderr and exit code? | yes, in a container | `pick.txt`, `live.txt`, `live.jsonl` |

`--layers read,compact` runs some of them; `--commands-only MODEL` takes a model's commands without its sessions' text.
Instead of the transcripts the first argument can be a folder `extract.py` has filled, so that extracting and replaying can happen
on different machines. `corpus-replay show <set> <id>` prints a recorded call; `corpus-replay one` explains how layer 1
reads the command on its stdin. `CORPUS_REPO_REV` pins the repository copy, so that
the same calls give the same cases while ps-bash changes. Needs the .NET SDK, Python 3, and for `live` also docker and clang.

## Safety

- Transcripts hold secrets and private names. The work folder must lie outside the repository, is readable by its owner only, and is
  to be deleted when the work is done. Nothing recorded belongs in a test, a commit or an issue: write a new, small text that shows the
  same fault.
- No recorded command runs as it was. `AllowList.cs` lets through only commands made wholly of reading programs and counts the rest by
  reason; `PickLayer.cs` replaces their paths and search words by ones of the repository copy. They run without network, home folder,
  capabilities or a writable disk (`live.py`).
- Tests: `src/PsBash.Core.Tests/CorpusReplayTests.cs`.
